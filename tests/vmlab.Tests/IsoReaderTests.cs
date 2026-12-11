using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Vmlab.Tests;

public class IsoReaderTests
{
    const int SectorSize = 2048;

    [Fact]
    public void UdfCrcMatchesEcma167StandardTestVector()
    {
        // OSTA UDF / ECMA-167 4/7.2 standard test vector: { 0x70, 0x6A, 0x77 } -> 0x3299.
        Assert.Equal((ushort)0x3299, IsoReader.ComputeUdfCrc([0x70, 0x6A, 0x77]));
    }

    [Fact]
    public void ExtractsMultiExtentInstallWimFromUdf102FileEntryWith8BitOstaUnicode()
    {
        var payload = DeterministicBytes(12_345, seed: 102); // spans 3 non-contiguous extents (4096 + 4096 + 4153)
        var otherEsd = DeterministicBytes(1024, seed: 999);

        var iso = new UdfImageBuilder(useExtendedFileEntry: false, useLongAd: false, use16BitUnicode: false)
            .WithDeletedAndParentEntries()
            .WithMultiExtentFile("install.wim", payload, [4096, 4096, 4153], [60, 20, 40])
            .WithSingleExtentFile("install.esd", otherEsd, 80)
            .Build();

        using var tmp = new TempDir();
        var isoPath = Path.Combine(tmp.Path, "win11-udf102.iso");
        File.WriteAllBytes(isoPath, iso);

        var progress = new List<string>();
        var extracted = IsoReader.ExtractInstallImage(isoPath, Path.Combine(tmp.Path, "out"), progress.Add);

        Assert.Equal("install.wim", Path.GetFileName(extracted));
        Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(extracted)));
        Assert.Contains(progress, p => p.StartsWith("Extracting install.wim (", StringComparison.Ordinal));
        Assert.Contains(progress, p => p.EndsWith("100%", StringComparison.Ordinal));
    }

    [Fact]
    public void ExtractsInstallEsdFromUdf250ExtendedFileEntryWithLongAdsUtf16BeAndAedContinuation()
    {
        var payload = DeterministicBytes(10_500, seed: 250); // spans 3 extents, with 2nd & 3rd in a Tag 258 AED

        var iso = new UdfImageBuilder(useExtendedFileEntry: true, useLongAd: true, use16BitUnicode: true)
            .WithAedContinuation()
            .WithMultiExtentFile("install.esd", payload, [4096, 4096, 2308], [70, 30, 50])
            .Build();

        using var tmp = new TempDir();
        var isoPath = Path.Combine(tmp.Path, "win11-udf250.iso");
        File.WriteAllBytes(isoPath, iso);

        var extracted = IsoReader.ExtractInstallImage(isoPath, Path.Combine(tmp.Path, "out"));

        Assert.Equal("install.esd", Path.GetFileName(extracted));
        Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(extracted)));
    }

    [Fact]
    public void ExtractsFromUdfWithInlineDirectorySparseExtentAvdpAtEndAndReserveVdsFallback()
    {
        var head = DeterministicBytes(2048, seed: 7);
        var tail = DeterministicBytes(1500, seed: 8);
        var expected = new byte[2048 + 4096 + 1500];
        Buffer.BlockCopy(head, 0, expected, 0, head.Length);
        // Middle 4096 bytes are sparse zeros (extent type 1).
        Buffer.BlockCopy(tail, 0, expected, 2048 + 4096, tail.Length);

        var iso = new UdfImageBuilder(useExtendedFileEntry: false, useLongAd: false, use16BitUnicode: false)
            .WithInlineDirectories()
            .WithAvdpAtEndOnly()
            .WithCorruptMainVdsUseReserve()
            .WithSparseMiddleFile("install.wim", head, 4096, tail, block1: 50, block2: 30)
            .Build();

        using var tmp = new TempDir();
        using var ms = new MemoryStream(iso, writable: false);
        var extracted = IsoReader.ExtractInstallImage(ms, tmp.Path);

        Assert.Equal("install.wim", Path.GetFileName(extracted));
        Assert.Equal(Sha256Hex(expected), Sha256Hex(File.ReadAllBytes(extracted)));
    }

    [Fact]
    public void ExtractsMultiExtentInstallWimFromIso9660Fallback()
    {
        var payload = DeterministicBytes(9_000, seed: 9660); // 3 extents: 4096 + 2048 + 2856
        var iso = BuildIso9660Image(
            dirName: "SOURCES",
            fileName: "INSTALL.WIM;1",
            payload: payload,
            extentSizes: [4096, 2048, 2856],
            extentLbas: [50, 25, 35],
            joliet: false);

        using var tmp = new TempDir();
        var isoPath = Path.Combine(tmp.Path, "win-iso9660.iso");
        File.WriteAllBytes(isoPath, iso);

        var extracted = IsoReader.ExtractInstallImage(isoPath, Path.Combine(tmp.Path, "out"));

        Assert.Equal("install.wim", Path.GetFileName(extracted));
        Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(extracted)));
    }

    [Fact]
    public void ExtractsInstallEsdFromIso9660JolietVolume()
    {
        var payload = DeterministicBytes(5_000, seed: 1234);
        var iso = BuildIso9660Image(
            dirName: "Sources",
            fileName: "Install.esd;1",
            payload: payload,
            extentSizes: [2048, 2952],
            extentLbas: [40, 30],
            joliet: true);

        using var tmp = new TempDir();
        using var ms = new MemoryStream(iso, writable: false);
        var extracted = IsoReader.ExtractInstallImage(ms, tmp.Path);

        Assert.Equal("install.esd", Path.GetFileName(extracted));
        Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(extracted)));
    }

    [Fact]
    public void RejectsTruncatedIsoFile()
    {
        using var tmp = new TempDir();
        var isoPath = Path.Combine(tmp.Path, "truncated.iso");
        File.WriteAllBytes(isoPath, new byte[4096]);

        Assert.Throws<InvalidDataException>(() => IsoReader.ExtractInstallImage(isoPath, Path.Combine(tmp.Path, "out")));
    }

    [Fact]
    public void RejectsBogusSectorOffsetsBeyondEof()
    {
        var payload = DeterministicBytes(2048, seed: 42);
        var iso = new UdfImageBuilder(useExtendedFileEntry: false, useLongAd: false, use16BitUnicode: false)
            .WithMultiExtentFile("install.wim", payload, [2048], [999_999], allowOutOfBoundsBlock: true)
            .Build();

        using var tmp = new TempDir();
        using var ms = new MemoryStream(iso, writable: false);
        Assert.Throws<InvalidDataException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
    }

    [Fact]
    public void RejectsCyclicAllocationExtentDescriptorQuickly()
    {
        var payload = DeterministicBytes(2048, seed: 55);
        var iso = new UdfImageBuilder(useExtendedFileEntry: true, useLongAd: true, use16BitUnicode: false)
            .WithCyclicAed()
            .WithMultiExtentFile("install.wim", payload, [2048], [40])
            .Build();

        using var tmp = new TempDir();
        using var ms = new MemoryStream(iso, writable: false);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = Assert.Throws<InvalidDataException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
        sw.Stop();

        Assert.Contains("Cyclic", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Cyclic AED check took too long: {sw.Elapsed}");
    }

    [Fact]
    public void RejectsHugeBogusFileLengthExceedingStreamBounds()
    {
        var payload = DeterministicBytes(2048, seed: 77);
        var iso = new UdfImageBuilder(useExtendedFileEntry: false, useLongAd: false, use16BitUnicode: false)
            .WithBogusInfoLength(100UL * 1024 * 1024 * 1024) // 100 GB declared in a ~600 KB ISO
            .WithMultiExtentFile("install.wim", payload, [2048], [40])
            .Build();

        using var tmp = new TempDir();
        using var ms = new MemoryStream(iso, writable: false);

        var ex = Assert.Throws<InvalidDataException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
        Assert.Contains("exceeds ISO size", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ThrowsFileNotFoundWhenInstallImageMissingFromValidUdf()
    {
        var dummy = DeterministicBytes(1024, seed: 11);
        var iso = new UdfImageBuilder(useExtendedFileEntry: false, useLongAd: false, use16BitUnicode: false)
            .WithSingleExtentFile("readme.txt", dummy, 40)
            .Build();

        using var tmp = new TempDir();
        using var ms = new MemoryStream(iso, writable: false);
        Assert.Throws<FileNotFoundException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
    }

    [Fact]
    public void ChecksDiskSpaceAndCleansUpPartialFileOnCancel()
    {
        var payload = DeterministicBytes(8192, seed: 88);
        var iso = new UdfImageBuilder(useExtendedFileEntry: false, useLongAd: false, use16BitUnicode: false)
            .WithMultiExtentFile("install.wim", payload, [4096, 4096], [40, 50])
            .Build();

        using var tmp = new TempDir();
        var outDir = Path.Combine(tmp.Path, "out");

        // Insufficient disk space fails before writing any file.
        using (var ms = new MemoryStream(iso, writable: false))
        {
            Assert.Throws<IOException>(() => IsoReader.ExtractInstallImage(ms, outDir, overrideFreeBytes: 1024));
            Assert.False(File.Exists(Path.Combine(outDir, "install.wim")));
        }

        // Cancelling mid-extraction removes the partial output file.
        using (var cts = new CancellationTokenSource())
        using (var ms = new MemoryStream(iso, writable: false))
        {
            Assert.Throws<OperationCanceledException>(() =>
                IsoReader.ExtractInstallImage(ms, outDir, progress: msg =>
                {
                    if (msg.Contains("50%")) cts.Cancel();
                }, cancel: cts.Token));
            Assert.False(File.Exists(Path.Combine(outDir, "install.wim")));
        }
    }

    [Fact]
    public void SetupResolveBuildImageInputExtractsUdfAndFallsBackOnlyOnNotSupported()
    {
        using var tmp = new TempDir();
        var work = Path.Combine(tmp.Path, "work");
        var logs = new List<string>();

        // Non-ISO input passes through untouched.
        var vhdx = Path.Combine(tmp.Path, "win.vhdx");
        Assert.Equal(vhdx, Setup.ResolveBuildImageInput(vhdx, work, logs.Add));

        // Valid UDF ISO extracts install.wim into workDir.
        var payload = DeterministicBytes(4096, seed: 99);
        var udfIso = Path.Combine(tmp.Path, "valid.iso");
        File.WriteAllBytes(udfIso, new UdfImageBuilder(false, false, false)
            .WithSingleExtentFile("install.wim", payload, 40)
            .Build());
        var resolved = Setup.ResolveBuildImageInput(udfIso, work, logs.Add);
        Assert.Equal(Path.Combine(work, "install.wim"), resolved);
        Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(resolved)));

        // Exotic unrecognized format (> 34 KB, no UDF AVDP, no ISO9660 CD001) throws NotSupportedException -> falls back to .iso.
        var exoticIso = Path.Combine(tmp.Path, "exotic.iso");
        File.WriteAllBytes(exoticIso, new byte[40 * SectorSize]);
        logs.Clear();
        var fallback = Setup.ResolveBuildImageInput(exoticIso, work, logs.Add);
        Assert.Equal(exoticIso, fallback);
        Assert.Contains(logs, l => l.Contains("falling back to Windows ISO mount", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------------
    // Synthetic UDF Image Builder
    // ------------------------------------------------------------------------

    sealed class UdfImageBuilder
    {
        readonly bool _useEfe;
        readonly bool _useLongAd;
        readonly bool _use16Bit;
        bool _includeDeletedAndParent;
        bool _useAed;
        bool _cyclicAed;
        bool _inlineDirs;
        bool _avdpAtEndOnly;
        bool _corruptMainVds;
        ulong? _bogusInfoLength;

        readonly List<FileSpec> _files = [];

        record FileSpec(
            string Name,
            byte[] Payload,
            int[]? ExtentSizes,
            uint[]? ExtentBlocks,
            bool AllowOutOfBounds,
            byte[]? SparseHead = null,
            int SparseZeroLen = 0,
            byte[]? SparseTail = null);

        public UdfImageBuilder(bool useExtendedFileEntry, bool useLongAd, bool use16BitUnicode)
        {
            _useEfe = useExtendedFileEntry;
            _useLongAd = useLongAd;
            _use16Bit = use16BitUnicode;
        }

        public UdfImageBuilder WithDeletedAndParentEntries() { _includeDeletedAndParent = true; return this; }
        public UdfImageBuilder WithAedContinuation() { _useAed = true; return this; }
        public UdfImageBuilder WithCyclicAed() { _cyclicAed = true; return this; }
        public UdfImageBuilder WithInlineDirectories() { _inlineDirs = true; return this; }
        public UdfImageBuilder WithAvdpAtEndOnly() { _avdpAtEndOnly = true; return this; }
        public UdfImageBuilder WithCorruptMainVdsUseReserve() { _corruptMainVds = true; return this; }
        public UdfImageBuilder WithBogusInfoLength(ulong len) { _bogusInfoLength = len; return this; }

        public UdfImageBuilder WithSingleExtentFile(string name, byte[] payload, uint block) =>
            WithMultiExtentFile(name, payload, [payload.Length], [block]);

        public UdfImageBuilder WithMultiExtentFile(string name, byte[] payload, int[] sizes, uint[] blocks, bool allowOutOfBoundsBlock = false)
        {
            _files.Add(new FileSpec(name, payload, sizes, blocks, allowOutOfBoundsBlock));
            return this;
        }

        public UdfImageBuilder WithSparseMiddleFile(string name, byte[] head, int zeroLen, byte[] tail, uint block1, uint block2)
        {
            _files.Add(new FileSpec(name, [], null, [block1, block2], false, head, zeroLen, tail));
            return this;
        }

        public byte[] Build()
        {
            const uint mainVdsSector = 32;
            const uint reserveVdsSector = 48;
            const uint partStartSector = 270;
            const uint partLenSectors = 200;
            const int totalSectors = (int)(partStartSector + partLenSectors + 2); // last sector = 471

            var img = new byte[totalSectors * SectorSize];

            // Partition-relative blocks:
            // 0 = FSD (Tag 256)
            // 1 = Root dir FE/EFE
            // 2 = Root dir FID stream (when not inline)
            // 3 = 'sources' dir FE/EFE
            // 4 = 'sources' dir FID stream (when not inline)
            // 10 + i = File i FE/EFE
            // 15 = AED #1 (Tag 258)
            // 16 = AED #2 (Tag 258, for cycle test)
            const uint fsdBlock = 0;
            const uint rootFeBlock = 1;
            const uint rootDataBlock = 2;
            const uint sourcesFeBlock = 3;
            const uint sourcesDataBlock = 4;
            const uint aed1Block = 15;
            const uint aed2Block = 16;

            // AVDP at sector 256 (or last sector only if requested).
            uint avdpSector = _avdpAtEndOnly ? (uint)(totalSectors - 1) : 256u;
            var avdp = new byte[SectorSize];
            BinaryPrimitives.WriteUInt32LittleEndian(avdp.AsSpan(16, 4), 16 * SectorSize);
            BinaryPrimitives.WriteUInt32LittleEndian(avdp.AsSpan(20, 4), mainVdsSector);
            BinaryPrimitives.WriteUInt32LittleEndian(avdp.AsSpan(24, 4), 16 * SectorSize);
            BinaryPrimitives.WriteUInt32LittleEndian(avdp.AsSpan(28, 4), reserveVdsSector);
            WriteTag(avdp, tagId: 2, location: avdpSector, crcLen: 496);
            WriteSector(img, avdpSector, avdp);

            // Main VDS (corrupt if testing Reserve VDS fallback).
            if (_corruptMainVds)
            {
                var badLvd = new byte[SectorSize];
                BinaryPrimitives.WriteUInt32LittleEndian(badLvd.AsSpan(212, 4), 12345); // invalid non-power-of-2 block size
                WriteTag(badLvd, tagId: 6, location: mainVdsSector, crcLen: 496);
                WriteSector(img, mainVdsSector, badLvd);
            }
            else
            {
                WriteVds(img, mainVdsSector, partStartSector, partLenSectors, fsdBlock);
            }
            WriteVds(img, reserveVdsSector, partStartSector, partLenSectors, fsdBlock);

            // FSD (Tag 256)
            var fsd = new byte[SectorSize];
            BinaryPrimitives.WriteUInt32LittleEndian(fsd.AsSpan(400, 4), SectorSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fsd.AsSpan(404, 4), rootFeBlock);
            BinaryPrimitives.WriteUInt16LittleEndian(fsd.AsSpan(408, 2), 0);
            WriteTag(fsd, tagId: 256, location: fsdBlock, crcLen: 496);
            WriteSector(img, partStartSector + fsdBlock, fsd);

            // Root directory FIDs -> 'sources'
            using var rootFids = new MemoryStream();
            if (_includeDeletedAndParent)
            {
                WriteFid(rootFids, "", isDir: true, isDeleted: false, isParent: true, icbBlock: rootFeBlock, rootDataBlock);
                WriteFid(rootFids, "sources", isDir: true, isDeleted: true, isParent: false, icbBlock: 99, rootDataBlock);
            }
            WriteFid(rootFids, "sources", isDir: true, isDeleted: false, isParent: false, icbBlock: sourcesFeBlock, rootDataBlock);
            var rootDirBytes = rootFids.ToArray();
            WriteDirectoryFe(img, partStartSector, rootFeBlock, rootDataBlock, rootDirBytes);

            // 'sources' directory FIDs -> files
            using var srcFids = new MemoryStream();
            if (_includeDeletedAndParent)
            {
                WriteFid(srcFids, "", isDir: true, isDeleted: false, isParent: true, icbBlock: rootFeBlock, sourcesDataBlock);
                WriteFid(srcFids, "install.wim", isDir: false, isDeleted: true, isParent: false, icbBlock: 99, sourcesDataBlock);
            }
            for (int i = 0; i < _files.Count; i++)
            {
                uint fileFeBlock = (uint)(10 + i);
                WriteFid(srcFids, _files[i].Name, isDir: false, isDeleted: false, isParent: false, icbBlock: fileFeBlock, sourcesDataBlock);
            }
            var srcDirBytes = srcFids.ToArray();
            WriteDirectoryFe(img, partStartSector, sourcesFeBlock, sourcesDataBlock, srcDirBytes);

            // File entries and payload extents
            for (int i = 0; i < _files.Count; i++)
            {
                var spec = _files[i];
                uint fileFeBlock = (uint)(10 + i);
                var ads = new List<(uint RawLen, uint Block)>();
                ulong totalInfoLen;

                if (spec.SparseHead is not null && spec.SparseTail is not null)
                {
                    WriteBytesAtBlock(img, partStartSector + spec.ExtentBlocks![0], spec.SparseHead);
                    WriteBytesAtBlock(img, partStartSector + spec.ExtentBlocks[1], spec.SparseTail);
                    ads.Add(((uint)spec.SparseHead.Length, spec.ExtentBlocks[0]));
                    ads.Add(((1u << 30) | (uint)spec.SparseZeroLen, 0)); // type 1: allocated, not recorded (sparse zeros)
                    ads.Add(((uint)spec.SparseTail.Length, spec.ExtentBlocks[1]));
                    totalInfoLen = (ulong)(spec.SparseHead.Length + spec.SparseZeroLen + spec.SparseTail.Length);
                }
                else
                {
                    int srcOff = 0;
                    for (int e = 0; e < spec.ExtentSizes!.Length; e++)
                    {
                        int sz = spec.ExtentSizes[e];
                        uint blk = spec.ExtentBlocks![e];
                        if (!spec.AllowOutOfBounds)
                            WriteBytesAtBlock(img, partStartSector + blk, spec.Payload.AsSpan(srcOff, sz));
                        ads.Add(((uint)sz, blk));
                        srcOff += sz;
                    }
                    totalInfoLen = (ulong)spec.Payload.Length;
                }

                if (_bogusInfoLength.HasValue && i == 0)
                    totalInfoLen = _bogusInfoLength.Value;

                if (_cyclicAed && i == 0)
                {
                    // FE points to AED1 -> AED2 -> AED1 (2-node cycle)
                    var feAds = new List<(uint, uint)> { ((3u << 30) | (uint)SectorSize, aed1Block) };
                    WriteFileEntry(img, partStartSector + fileFeBlock, fileFeBlock, fileType: 5, totalInfoLen, feAds, inlineData: null);
                    WriteAed(img, partStartSector + aed1Block, aed1Block, [((3u << 30) | (uint)SectorSize, aed2Block)]);
                    WriteAed(img, partStartSector + aed2Block, aed2Block, [((3u << 30) | (uint)SectorSize, aed1Block)]);
                }
                else if (_useAed && i == 0 && ads.Count >= 2)
                {
                    // Put first extent in FE + continuation AD pointing to AED1 containing the remaining extents.
                    var feAds = new List<(uint, uint)> { ads[0], ((3u << 30) | (uint)SectorSize, aed1Block) };
                    WriteFileEntry(img, partStartSector + fileFeBlock, fileFeBlock, fileType: 5, totalInfoLen, feAds, inlineData: null);
                    WriteAed(img, partStartSector + aed1Block, aed1Block, ads.Skip(1).ToList());
                }
                else
                {
                    WriteFileEntry(img, partStartSector + fileFeBlock, fileFeBlock, fileType: 5, totalInfoLen, ads, inlineData: null);
                }
            }

            return img;
        }

        void WriteVds(byte[] img, uint vdsSector, uint partStartSector, uint partLenSectors, uint fsdBlock)
        {
            // Partition Descriptor (Tag 5) at vdsSector + 0
            var pd = new byte[SectorSize];
            BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(16, 4), 1); // VDSN
            BinaryPrimitives.WriteUInt16LittleEndian(pd.AsSpan(22, 2), 0); // PartitionNumber = 0
            BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(188, 4), partStartSector);
            BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(192, 4), partLenSectors);
            WriteTag(pd, tagId: 5, location: vdsSector, crcLen: 496);
            WriteSector(img, vdsSector, pd);

            // Logical Volume Descriptor (Tag 6) at vdsSector + 1
            var lvd = new byte[SectorSize];
            BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(16, 4), 2); // VDSN
            BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(212, 4), SectorSize); // LogicalBlockSize = 2048
            BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(248, 4), SectorSize); // FSD len
            BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(252, 4), fsdBlock); // FSD block
            BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(256, 2), 0); // FSD partRef
            BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(264, 4), 6); // MapTableLength = 6
            BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(268, 4), 1); // NumberOfPartitionMaps = 1
            // Type 1 Physical Partition Map at offset 440
            lvd[440] = 1; // Type 1
            lvd[441] = 6; // Length 6
            BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(442, 2), 1); // VolSeqNum
            BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(444, 2), 0); // PartitionNumber = 0
            WriteTag(lvd, tagId: 6, location: vdsSector + 1, crcLen: 446 - 16);
            WriteSector(img, vdsSector + 1, lvd);

            // Terminating Descriptor (Tag 8) at vdsSector + 2
            var term = new byte[SectorSize];
            WriteTag(term, tagId: 8, location: vdsSector + 2, crcLen: 496);
            WriteSector(img, vdsSector + 2, term);
        }

        void WriteDirectoryFe(byte[] img, uint partStartSector, uint feBlock, uint dataBlock, byte[] dirBytes)
        {
            if (_inlineDirs)
            {
                WriteFileEntry(img, partStartSector + feBlock, feBlock, fileType: 4, (ulong)dirBytes.Length, ads: null, inlineData: dirBytes);
            }
            else
            {
                WriteBytesAtBlock(img, partStartSector + dataBlock, dirBytes);
                WriteFileEntry(img, partStartSector + feBlock, feBlock, fileType: 4, (ulong)dirBytes.Length, [((uint)dirBytes.Length, dataBlock)], inlineData: null);
            }
        }

        void WriteFileEntry(byte[] img, uint physSector, uint tagLoc, byte fileType, ulong infoLen, List<(uint RawLen, uint Block)>? ads, byte[]? inlineData)
        {
            var buf = new byte[SectorSize];
            ushort tagId = _useEfe ? (ushort)266 : (ushort)261;
            int baseOff = _useEfe ? 216 : 176;
            ushort adType = inlineData is not null ? (ushort)3 : (_useLongAd ? (ushort)1 : (ushort)0);

            buf[27] = fileType;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(34, 2), adType);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(56, 8), infoLen);

            int adLen;
            if (inlineData is not null)
            {
                inlineData.CopyTo(buf, baseOff);
                adLen = inlineData.Length;
            }
            else
            {
                int step = _useLongAd ? 16 : 8;
                adLen = ads!.Count * step;
                for (int i = 0; i < ads.Count; i++)
                {
                    var dst = buf.AsSpan(baseOff + i * step, step);
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), ads[i].RawLen);
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), ads[i].Block);
                    if (_useLongAd) BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(8, 2), 0);
                }
            }

            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(baseOff - 8, 4), 0); // L_EA
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(baseOff - 4, 4), (uint)adLen); // L_AD
            WriteTag(buf, tagId: tagId, location: tagLoc, crcLen: (ushort)(baseOff + adLen - 16));
            WriteSector(img, physSector, buf);
        }

        void WriteAed(byte[] img, uint physSector, uint tagLoc, List<(uint RawLen, uint Block)> ads)
        {
            var buf = new byte[SectorSize];
            int step = _useLongAd ? 16 : 8;
            int adLen = ads.Count * step;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), (uint)adLen);
            for (int i = 0; i < ads.Count; i++)
            {
                var dst = buf.AsSpan(24 + i * step, step);
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), ads[i].RawLen);
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), ads[i].Block);
                if (_useLongAd) BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(8, 2), 0);
            }
            WriteTag(buf, tagId: 258, location: tagLoc, crcLen: (ushort)(8 + adLen));
            WriteSector(img, physSector, buf);
        }

        void WriteFid(Stream dst, string name, bool isDir, bool isDeleted, bool isParent, uint icbBlock, uint tagLoc)
        {
            byte[] encoded = name.Length == 0 ? [] : EncodeOsta(name, _use16Bit);
            int unpadded = 38 + encoded.Length;
            int padded = (unpadded + 3) & ~3;
            var fid = new byte[padded];

            BinaryPrimitives.WriteUInt16LittleEndian(fid.AsSpan(16, 2), 1); // FileVersionNumber
            byte chars = 0;
            if (isDir) chars |= 0x02;
            if (isDeleted) chars |= 0x04;
            if (isParent) chars |= 0x08;
            fid[18] = chars;
            fid[19] = (byte)encoded.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(fid.AsSpan(20, 4), SectorSize);
            BinaryPrimitives.WriteUInt32LittleEndian(fid.AsSpan(24, 4), icbBlock);
            BinaryPrimitives.WriteUInt16LittleEndian(fid.AsSpan(28, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(fid.AsSpan(36, 2), 0); // L_IU
            encoded.CopyTo(fid, 38);

            WriteTag(fid, tagId: 257, location: tagLoc, crcLen: (ushort)(padded - 16));
            dst.Write(fid, 0, fid.Length);
        }

        static byte[] EncodeOsta(string name, bool utf16Be)
        {
            if (utf16Be)
            {
                var raw = Encoding.BigEndianUnicode.GetBytes(name);
                var res = new byte[1 + raw.Length];
                res[0] = 16;
                raw.CopyTo(res, 1);
                return res;
            }
            else
            {
                var raw = Encoding.Latin1.GetBytes(name);
                var res = new byte[1 + raw.Length];
                res[0] = 8;
                raw.CopyTo(res, 1);
                return res;
            }
        }

        static void WriteTag(Span<byte> buf, ushort tagId, uint location, ushort crcLen)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(0, 2), tagId);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(2, 2), 2); // DescriptorVersion
            buf[5] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(6, 2), 1);
            ushort crc = IsoReader.ComputeUdfCrc(buf.Slice(16, crcLen));
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(8, 2), crc);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(10, 2), crcLen);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(12, 4), location);
            int sum = 0;
            for (int i = 0; i < 16; i++)
            {
                if (i == 4) continue;
                sum += buf[i];
            }
            buf[4] = (byte)(sum & 0xFF);
        }

        static void WriteSector(byte[] img, uint sector, ReadOnlySpan<byte> data) =>
            data.CopyTo(img.AsSpan((int)(sector * SectorSize), SectorSize));

        static void WriteBytesAtBlock(byte[] img, uint sector, ReadOnlySpan<byte> data) =>
            data.CopyTo(img.AsSpan((int)(sector * SectorSize), data.Length));
    }

    // ------------------------------------------------------------------------
    // Synthetic ISO9660 / Joliet Image Builder
    // ------------------------------------------------------------------------

    static byte[] BuildIso9660Image(string dirName, string fileName, byte[] payload, int[] extentSizes, uint[] extentLbas, bool joliet)
    {
        const uint rootLba = 20;
        const uint sourcesLba = 21;
        const int totalSectors = 80;
        var img = new byte[totalSectors * SectorSize];

        // Primary Volume Descriptor at sector 16 (empty root when Joliet test puts files in Joliet SVD only).
        WriteIsoVd(img, sector: 16, type: 1, rootLba: joliet ? 22u : rootLba, rootSize: SectorSize, isJoliet: false);
        if (joliet)
            WriteIsoVd(img, sector: 17, type: 2, rootLba: rootLba, rootSize: SectorSize, isJoliet: true);
        WriteIsoTerminator(img, sector: joliet ? 18u : 17u);

        // Root directory at rootLba
        var rootSector = img.AsSpan((int)(rootLba * SectorSize), SectorSize);
        int pos = 0;
        pos += WriteIsoDirRec(rootSector[pos..], [0x00], rootLba, SectorSize, isDir: true, moreExtents: false);
        pos += WriteIsoDirRec(rootSector[pos..], [0x01], rootLba, SectorSize, isDir: true, moreExtents: false);
        byte[] dirId = joliet ? Encoding.BigEndianUnicode.GetBytes(dirName) : Encoding.Latin1.GetBytes(dirName);
        WriteIsoDirRec(rootSector[pos..], dirId, sourcesLba, SectorSize, isDir: true, moreExtents: false);

        // 'sources' directory at sourcesLba with multi-extent file records
        var srcSector = img.AsSpan((int)(sourcesLba * SectorSize), SectorSize);
        pos = 0;
        pos += WriteIsoDirRec(srcSector[pos..], [0x00], sourcesLba, SectorSize, isDir: true, moreExtents: false);
        pos += WriteIsoDirRec(srcSector[pos..], [0x01], rootLba, SectorSize, isDir: true, moreExtents: false);
        byte[] fileId = joliet ? Encoding.BigEndianUnicode.GetBytes(fileName) : Encoding.Latin1.GetBytes(fileName);

        int srcOff = 0;
        for (int i = 0; i < extentSizes.Length; i++)
        {
            int sz = extentSizes[i];
            uint lba = extentLbas[i];
            bool more = i < extentSizes.Length - 1;
            pos += WriteIsoDirRec(srcSector[pos..], fileId, lba, (uint)sz, isDir: false, moreExtents: more);
            payload.AsSpan(srcOff, sz).CopyTo(img.AsSpan((int)(lba * SectorSize), sz));
            srcOff += sz;
        }

        return img;
    }

    static void WriteIsoVd(byte[] img, uint sector, byte type, uint rootLba, uint rootSize, bool isJoliet)
    {
        var vd = img.AsSpan((int)(sector * SectorSize), SectorSize);
        vd[0] = type;
        "CD001"u8.CopyTo(vd.Slice(1, 5));
        vd[6] = 1;
        if (isJoliet)
        {
            vd[88] = 0x25; vd[89] = 0x2F; vd[90] = 0x45; // UCS-2 Level 3
        }
        BinaryPrimitives.WriteUInt16LittleEndian(vd.Slice(128, 2), SectorSize);
        BinaryPrimitives.WriteUInt16BigEndian(vd.Slice(130, 2), SectorSize);
        WriteIsoDirRec(vd.Slice(156, 34), [0x00], rootLba, rootSize, isDir: true, moreExtents: false);
    }

    static void WriteIsoTerminator(byte[] img, uint sector)
    {
        var vd = img.AsSpan((int)(sector * SectorSize), SectorSize);
        vd[0] = 255;
        "CD001"u8.CopyTo(vd.Slice(1, 5));
        vd[6] = 1;
    }

    static int WriteIsoDirRec(Span<byte> dst, ReadOnlySpan<byte> id, uint lba, uint dataLen, bool isDir, bool moreExtents)
    {
        int len = 33 + id.Length + ((id.Length & 1) == 0 ? 1 : 0);
        dst[0] = (byte)len;
        dst[1] = 0; // EAR length
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(2, 4), lba);
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(6, 4), lba);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(10, 4), dataLen);
        BinaryPrimitives.WriteUInt32BigEndian(dst.Slice(14, 4), dataLen);
        byte flags = 0;
        if (isDir) flags |= 0x02;
        if (moreExtents) flags |= 0x80;
        dst[25] = flags;
        dst[32] = (byte)id.Length;
        id.CopyTo(dst.Slice(33, id.Length));
        return len;
    }

    static byte[] DeterministicBytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vmlab-iso-test-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
    }
}
