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
        Assert.Equal(vhdx, ImageBuilder.ResolveBuildImageInput(vhdx, work, logs.Add));

        // Valid UDF ISO extracts install.wim into workDir.
        var payload = DeterministicBytes(4096, seed: 99);
        var udfIso = Path.Combine(tmp.Path, "valid.iso");
        File.WriteAllBytes(udfIso, new UdfImageBuilder(false, false, false)
            .WithSingleExtentFile("install.wim", payload, 40)
            .Build());
        var resolved = ImageBuilder.ResolveBuildImageInput(udfIso, work, logs.Add);
        Assert.Equal(Path.Combine(work, "install.wim"), resolved);
        Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(resolved)));

        // Exotic unrecognized format (> 34 KB, no UDF AVDP, no ISO9660 CD001) throws NotSupportedException -> falls back to .iso.
        var exoticIso = Path.Combine(tmp.Path, "exotic.iso");
        File.WriteAllBytes(exoticIso, new byte[40 * SectorSize]);
        logs.Clear();
        var fallback = ImageBuilder.ResolveBuildImageInput(exoticIso, work, logs.Add);
        Assert.Equal(exoticIso, fallback);
        Assert.Contains(logs, l => l.Contains("falling back to Windows ISO mount", StringComparison.OrdinalIgnoreCase));

        // Corrupt ISO (InvalidDataException) also falls back safely to Windows ISO mount with a warning.
        var corruptIso = Path.Combine(tmp.Path, "corrupt.iso");
        File.WriteAllBytes(corruptIso, new byte[4096]);
        logs.Clear();
        Assert.Equal(corruptIso, ImageBuilder.ResolveBuildImageInput(corruptIso, work, logs.Add));
        Assert.Contains(logs, l => l.Contains("falling back to Windows ISO mount", StringComparison.OrdinalIgnoreCase));

        // Missing install.wim in a valid UDF (FileNotFoundException) fails fast and does NOT fall back.
        var missingWimIso = Path.Combine(tmp.Path, "no-wim.iso");
        File.WriteAllBytes(missingWimIso, new UdfImageBuilder(false, false, false)
            .WithSingleExtentFile("readme.txt", DeterministicBytes(512, 5), 40)
            .Build());
        Assert.Throws<FileNotFoundException>(() => ImageBuilder.ResolveBuildImageInput(missingWimIso, Path.Combine(tmp.Path, "work2"), logs.Add));

        // Cancellation fails fast and does NOT fall back.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => ImageBuilder.ResolveBuildImageInput(udfIso, Path.Combine(tmp.Path, "work3"), logs.Add, cts.Token));

        // Disk-space failure (IOException) fails fast and does NOT fall back.
        Assert.Throws<IOException>(() => ImageBuilder.ResolveBuildImageInput(udfIso, Path.Combine(tmp.Path, "work4"), logs.Add, reserveFreeBytes: long.MaxValue / 2));

        // BuildImageArgs appends -DeleteExtractedSource only when requested.
        Assert.DoesNotContain("-DeleteExtractedSource", ImageBuilder.BuildImageArgs("b.ps1", "a.wim", "o.vhdx", "p.txt"));
        Assert.Contains("-DeleteExtractedSource", ImageBuilder.BuildImageArgs("b.ps1", "a.wim", "o.vhdx", "p.txt", deleteExtractedSource: true));
    }

    [Fact]
    public void ExtractsFromUdf250MetadataPartitionWithMirrorFallbackAndHandlesNoMirrorSentinel()
    {
        var payload = DeterministicBytes(9_500, seed: 251);

        // Happy path: Type 2 "*UDF Metadata Partition" spanning 2 non-contiguous physical extents,
        // with install.wim data extents stored in Type 1 physical partition 0 via Long ADs.
        var iso = BuildUdf250MetadataPartitionImage(payload, corruptPrimaryMetadata: false, mirrorLoc: 25);
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(iso, writable: false))
        {
            var extracted = IsoReader.ExtractInstallImage(ms, tmp.Path);
            Assert.Equal("install.wim", Path.GetFileName(extracted));
            Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(extracted)));
        }

        // Mirror fallback: corrupt primary MetadataFileLoc -> falls back to MetadataMirrorLoc and succeeds.
        var isoMirror = BuildUdf250MetadataPartitionImage(payload, corruptPrimaryMetadata: true, mirrorLoc: 25);
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(isoMirror, writable: false))
        {
            var extracted = IsoReader.ExtractInstallImage(ms, tmp.Path);
            Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(extracted)));
        }

        // L1: MetadataMirrorLoc == 0xFFFFFFFF ("no mirror") must surface the primary parse error,
        // not attempt to read block 4294967295.
        var isoNoMirror = BuildUdf250MetadataPartitionImage(payload, corruptPrimaryMetadata: true, mirrorLoc: uint.MaxValue);
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(isoNoMirror, writable: false))
        {
            var ex = Assert.Throws<InvalidDataException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
            Assert.DoesNotContain("4294967295", ex.Message, StringComparison.Ordinal);
        }

        // Unsupported Type 2 partition map (e.g. "*UDF Virtual Partition") -> NotSupportedException.
        var isoVirtual = BuildUdf250MetadataPartitionImage(payload, corruptPrimaryMetadata: false, mirrorLoc: 25, partitionTypeId: "*UDF Virtual Partition");
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(isoVirtual, writable: false))
        {
            Assert.Throws<NotSupportedException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
        }
    }

    [Fact]
    public void UdfMetadataPartitionRejectsNonShortAdsAndResolvesLargeExtentTableQuickly()
    {
        var payload = DeterministicBytes(4096, seed: 252);

        // H2: Metadata File Entry using Long ADs (adType = 1) must be rejected immediately (UDF 2.50 §2.2.13.1).
        var badAdIso = BuildUdf250MetadataPartitionImage(payload, corruptPrimaryMetadata: false, mirrorLoc: uint.MaxValue, metadataUsesLongAd: true);
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(badAdIso, writable: false))
        {
            var ex = Assert.Throws<InvalidDataException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
            Assert.Contains("Short Allocation Descriptors", ex.Message, StringComparison.Ordinal);
        }

        // H2: 5,000-extent Metadata Partition resolves in O(log M) via binary search (well under 1s).
        var manyExtentsIso = BuildUdf250MetadataPartitionImage(payload, corruptPrimaryMetadata: false, mirrorLoc: uint.MaxValue, leadingSparseMetadataExtents: 5_000);
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(manyExtentsIso, writable: false))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var extracted = IsoReader.ExtractInstallImage(ms, tmp.Path);
            sw.Stop();
            Assert.Equal(Sha256Hex(payload), Sha256Hex(File.ReadAllBytes(extracted)));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Large metadata partition took too long: {sw.Elapsed}");
        }
    }

    [Fact]
    public void Iso9660RejectsInterleavedFilesAndSkipsAssociatedFileRecords()
    {
        // H4: Interleaved INSTALL.WIM (FileUnitSize=1, InterleaveGapSize=1) must throw NotSupportedException,
        // never silently copy gap blocks.
        var payload = DeterministicBytes(4096, seed: 404);
        var interleavedIso = BuildIso9660Image(
            dirName: "SOURCES",
            fileName: "INSTALL.WIM;1",
            payload: payload,
            extentSizes: [4096],
            extentLbas: [30],
            joliet: false,
            fileUnitSize: 1,
            interleaveGapSize: 1);
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(interleavedIso, writable: false))
        {
            Assert.Throws<NotSupportedException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
        }

        // H5: Associated File record (flags & 0x04) preceding real INSTALL.WIM must be skipped.
        var realPayload = Encoding.ASCII.GetBytes("REAL_INSTALL_WIM_PAYLOAD_1234567890");
        var assocPayload = Encoding.ASCII.GetBytes("ASSOCIATED_WRONG_RESOURCE_FORK_DATA");
        var assocIso = BuildIso9660Image(
            dirName: "SOURCES",
            fileName: "INSTALL.WIM;1",
            payload: realPayload,
            extentSizes: [realPayload.Length],
            extentLbas: [40],
            joliet: false,
            precedingAssociatedPayload: assocPayload,
            precedingAssociatedLba: 35);
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(assocIso, writable: false))
        {
            var extracted = IsoReader.ExtractInstallImage(ms, tmp.Path);
            Assert.Equal(Sha256Hex(realPayload), Sha256Hex(File.ReadAllBytes(extracted)));
        }
    }

    [Fact]
    public void ExtractsFromOffsetsAbove4GiBInBothUdfAndIso9660()
    {
        // H7: Virtual 6 GiB sparse stream exercises 64-bit offsets, end-of-disc AVDP past 4 GiB,
        // and multi-extent payloads located past 4 GiB and 5 GiB.
        const long sixGiB = 6L << 30;
        var udfPayload = DeterministicBytes(10_000, seed: 6464);

        using (var sparse = new SparseSectorStream(sixGiB))
        using (var tmp = new TempDir())
        {
            PopulateLargeUdfPast4GiB(sparse, udfPayload);
            var extracted = IsoReader.ExtractInstallImage(sparse, tmp.Path);
            Assert.Equal("install.wim", Path.GetFileName(extracted));
            Assert.Equal(Sha256Hex(udfPayload), Sha256Hex(File.ReadAllBytes(extracted)));
        }

        var isoPayload = DeterministicBytes(7_500, seed: 9664);
        using (var sparse = new SparseSectorStream(sixGiB))
        using (var tmp = new TempDir())
        {
            PopulateLargeIso9660Past4GiB(sparse, isoPayload);
            var extracted = IsoReader.ExtractInstallImage(sparse, tmp.Path);
            Assert.Equal("install.wim", Path.GetFileName(extracted));
            Assert.Equal(Sha256Hex(isoPayload), Sha256Hex(File.ReadAllBytes(extracted)));
        }
    }

    [Fact]
    public void CoversBridgeFallbackVdpCrcJolietFallbackMultiSectorDirOstaAndExistingFileSafety()
    {
        // UDF-to-ISO9660 bridge fallback when UDF has no sources\install.wim but ISO9660 bridge does.
        var bridgePayload = DeterministicBytes(3000, seed: 301);
        var udfNoWim = new UdfImageBuilder(false, false, false)
            .WithSingleExtentFile("readme.txt", DeterministicBytes(256, 1), 40)
            .Build();
        var iso9660 = BuildIso9660Image("SOURCES", "INSTALL.WIM;1", bridgePayload, [bridgePayload.Length], [60], joliet: false);
        // Overlay ISO9660 PVD (sectors 16..18) and its directory/data sectors (20, 21, 60) onto the UDF image (UDF VDS is at 32/48, partition starts at 270).
        Buffer.BlockCopy(iso9660, 16 * SectorSize, udfNoWim, 16 * SectorSize, 3 * SectorSize);
        Buffer.BlockCopy(iso9660, 20 * SectorSize, udfNoWim, 20 * SectorSize, 2 * SectorSize);
        Buffer.BlockCopy(iso9660, 60 * SectorSize, udfNoWim, 60 * SectorSize, 2 * SectorSize);
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(udfNoWim, writable: false))
        {
            var extracted = IsoReader.ExtractInstallImage(ms, tmp.Path);
            Assert.Equal(Sha256Hex(bridgePayload), Sha256Hex(File.ReadAllBytes(extracted)));
        }

        // Tag 3 VDP continuation succeeds; cyclic VDP fails closed.
        var vdpPayload = DeterministicBytes(2048, seed: 302);
        var vdpIso = new UdfImageBuilder(false, false, false)
            .WithVdpContinuation()
            .WithSingleExtentFile("install.wim", vdpPayload, 40)
            .Build();
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(vdpIso, writable: false))
        {
            var extracted = IsoReader.ExtractInstallImage(ms, tmp.Path);
            Assert.Equal(Sha256Hex(vdpPayload), Sha256Hex(File.ReadAllBytes(extracted)));
        }

        var cyclicVdpIso = new UdfImageBuilder(false, false, false)
            .WithCyclicVdp()
            .WithSingleExtentFile("install.wim", vdpPayload, 40)
            .Build();
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(cyclicVdpIso, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
        }

        // Bad descriptor CRC on consumed Tag 6 LVD is rejected; unused Tag 4 with bad CRC does not break VDS.
        var badCrcIso = new UdfImageBuilder(false, false, false)
            .WithSingleExtentFile("install.wim", vdpPayload, 40)
            .Build();
        badCrcIso[33 * SectorSize + 8] ^= 0xFF; // corrupt LVD CRC in Main VDS
        badCrcIso[49 * SectorSize + 8] ^= 0xFF; // and in Reserve VDS
        // Recompute tag checksum so checksum passes and CRC check is specifically exercised.
        RecomputeTagChecksum(badCrcIso.AsSpan(33 * SectorSize, 16));
        RecomputeTagChecksum(badCrcIso.AsSpan(49 * SectorSize, 16));
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(badCrcIso, writable: false))
        {
            Assert.Throws<InvalidDataException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
        }

        // ISO9660 Joliet-to-PVD fallback + multi-sector directory with zero padding across sector boundary.
        var pvdPayload = DeterministicBytes(2500, seed: 303);
        var multiSecIso = BuildIso9660JolietFallbackMultiSectorImage(pvdPayload);
        using (var tmp = new TempDir())
        using (var ms = new MemoryStream(multiSecIso, writable: false))
        {
            var extracted = IsoReader.ExtractInstallImage(ms, tmp.Path);
            Assert.Equal(Sha256Hex(pvdPayload), Sha256Hex(File.ReadAllBytes(extracted)));
        }

        // OSTA Compressed Unicode edge cases.
        Assert.Equal("", IsoReader.DecodeOstaCompressedUnicode([]));
        Assert.Equal("", IsoReader.DecodeOstaCompressedUnicode([254, 1, 2]));
        Assert.Equal("", IsoReader.DecodeOstaCompressedUnicode([255, 1, 2]));
        Assert.Throws<InvalidDataException>(() => IsoReader.DecodeOstaCompressedUnicode([16, 0x00, 0x41, 0x00]));
        Assert.Throws<InvalidDataException>(() => IsoReader.DecodeOstaCompressedUnicode([9, (byte)'a']));

        // M1 + L3: reserveFreeBytes enforces headroom, and existing output file is not clobbered or deleted on error.
        var simpleIso = new UdfImageBuilder(false, false, false)
            .WithSingleExtentFile("install.wim", vdpPayload, 40)
            .Build();
        using (var tmp = new TempDir())
        {
            using (var ms = new MemoryStream(simpleIso, writable: false))
            {
                Assert.Throws<IOException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path, overrideFreeBytes: 4096, reserveFreeBytes: 4096));
            }

            var existingPath = Path.Combine(tmp.Path, "install.wim");
            File.WriteAllText(existingPath, "preexisting");
            using (var ms = new MemoryStream(simpleIso, writable: false))
            {
                Assert.Throws<IOException>(() => IsoReader.ExtractInstallImage(ms, tmp.Path));
            }
            Assert.Equal("preexisting", File.ReadAllText(existingPath));
        }
    }

    [Fact]
    public void SweepOrphanSetupTempsDeletesOnlyGuidFoldersAndRespectsMutex()
    {
        using var tmp = new TempDir();
        var orphan1 = Path.Combine(tmp.Path, "setup-" + Guid.NewGuid().ToString("N"));
        var orphan2 = Path.Combine(tmp.Path, "setup-" + Guid.NewGuid().ToString("N"));
        var evalCache = Path.Combine(tmp.Path, "setup-eval-cache");
        var unrelated = Path.Combine(tmp.Path, "other-dir");
        Directory.CreateDirectory(orphan1);
        Directory.CreateDirectory(orphan2);
        Directory.CreateDirectory(evalCache);
        Directory.CreateDirectory(unrelated);
        File.WriteAllText(Path.Combine(orphan1, "install.wim"), "stale");
        File.WriteAllText(Path.Combine(evalCache, "windows11-enterprise-eval.iso"), "cached");

        // While mutex is held by a live setup thread, sweep must skip everything.
        var mutexName = "Local\\vmlab-test-setup-sweep-" + Guid.NewGuid().ToString("N");
        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        Exception? holderError = null;
        var holder = new Thread(() =>
        {
            try
            {
                using var m = new Mutex(false, mutexName);
                if (!m.WaitOne(TimeSpan.FromSeconds(15))) return;
                try { held.Set(); release.Wait(TimeSpan.FromSeconds(30)); }
                finally { m.ReleaseMutex(); }
            }
            catch (Exception ex) { holderError = ex; }
        }) { IsBackground = true };
        holder.Start();
        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(15)));
            Setup.SweepOrphanSetupTemps(tmp.Path, mutexName);
            Assert.True(Directory.Exists(orphan1));
            Assert.True(Directory.Exists(orphan2));
        }
        finally
        {
            release.Set();
            Assert.True(holder.Join(TimeSpan.FromSeconds(10)));
        }
        Assert.Null(holderError);

        // Once mutex is free, sweep removes setup-<32hex> dirs while preserving setup-eval-cache and unrelated dirs.
        Setup.SweepOrphanSetupTemps(tmp.Path, mutexName);
        Assert.False(Directory.Exists(orphan1));
        Assert.False(Directory.Exists(orphan2));
        Assert.True(Directory.Exists(evalCache));
        Assert.True(File.Exists(Path.Combine(evalCache, "windows11-enterprise-eval.iso")));
        Assert.True(Directory.Exists(unrelated));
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
        bool _vdpContinuation;
        bool _cyclicVdp;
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
        public UdfImageBuilder WithVdpContinuation() { _vdpContinuation = true; return this; }
        public UdfImageBuilder WithCyclicVdp() { _cyclicVdp = true; return this; }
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
            else if (_cyclicVdp)
            {
                WriteVdpSector(img, mainVdsSector, nextSector: mainVdsSector, nextLen: 16 * SectorSize);
                WriteVdpSector(img, reserveVdsSector, nextSector: reserveVdsSector, nextLen: 16 * SectorSize);
            }
            else if (_vdpContinuation)
            {
                // Main VDS at 32 has Tag 5 PD at 32 + Tag 3 VDP at 33 redirecting to sector 70 where Tag 6 LVD lives.
                var pd = new byte[SectorSize];
                BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(16, 4), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(pd.AsSpan(22, 2), 0);
                BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(188, 4), partStartSector);
                BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(192, 4), partLenSectors);
                WriteTag(pd, tagId: 5, location: mainVdsSector, crcLen: 496);
                WriteSector(img, mainVdsSector, pd);
                WriteVdpSector(img, mainVdsSector + 1, nextSector: 70, nextLen: 4 * SectorSize);
                WriteLvdSector(img, sector: 70, fsdBlock);
                var term = new byte[SectorSize];
                WriteTag(term, tagId: 8, location: 71, crcLen: 496);
                WriteSector(img, 71, term);
                // Leave reserve VDS empty so the test proves Tag 3 VDP continuation succeeded.
            }
            else
            {
                WriteVds(img, mainVdsSector, partStartSector, partLenSectors, fsdBlock);
            }
            if (!_cyclicVdp && !_vdpContinuation)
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
            WriteLvdSector(img, vdsSector + 1, fsdBlock);

            // Terminating Descriptor (Tag 8) at vdsSector + 2
            var term = new byte[SectorSize];
            WriteTag(term, tagId: 8, location: vdsSector + 2, crcLen: 496);
            WriteSector(img, vdsSector + 2, term);
        }

        static void WriteVdpSector(byte[] img, uint sector, uint nextSector, uint nextLen)
        {
            var vdp = new byte[SectorSize];
            BinaryPrimitives.WriteUInt32LittleEndian(vdp.AsSpan(16, 4), 3); // VDSN
            BinaryPrimitives.WriteUInt32LittleEndian(vdp.AsSpan(20, 4), nextLen);
            BinaryPrimitives.WriteUInt32LittleEndian(vdp.AsSpan(24, 4), nextSector);
            WriteTag(vdp, tagId: 3, location: sector, crcLen: 496);
            WriteSector(img, sector, vdp);
        }

        static void WriteLvdSector(byte[] img, uint sector, uint fsdBlock)
        {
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
            WriteTag(lvd, tagId: 6, location: sector, crcLen: 446 - 16);
            WriteSector(img, sector, lvd);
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
    // Synthetic UDF 2.50 Metadata Partition & >4 GiB Helpers
    // ------------------------------------------------------------------------

    static byte[] BuildUdf250MetadataPartitionImage(
        byte[] payload,
        bool corruptPrimaryMetadata,
        uint mirrorLoc,
        string partitionTypeId = "*UDF Metadata Partition",
        bool metadataUsesLongAd = false,
        int leadingSparseMetadataExtents = 0)
    {
        const uint mainVdsSector = 32;
        const uint partStartSector = 270;
        const uint partLenSectors = 250;
        const int totalSectors = (int)(partStartSector + partLenSectors + 2);
        var img = new byte[totalSectors * SectorSize];

        const uint metaPrimaryFeBlock = 20;
        const uint metaExtent1Block = 40; // 3 metadata blocks: FSD(0), RootEFE(1), RootDir(2)
        const uint metaExtent2Block = 60; // 3 metadata blocks: SourcesEFE(3), SourcesDir(4), FileEFE(5)
        const uint aedBaseBlock = 80;     // AEDs for leading sparse extents when testing large metadata tables
        const uint payloadBlock1 = 150;
        const uint payloadBlock2 = 170;

        // AVDP at sector 256
        var avdp = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(avdp.AsSpan(16, 4), 8 * SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(avdp.AsSpan(20, 4), mainVdsSector);
        WriteUdfTag(avdp, tagId: 2, location: 256, crcLen: 496);
        avdp.CopyTo(img, 256 * SectorSize);

        // Partition Descriptor (Tag 5) at 32
        var pd = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(16, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pd.AsSpan(22, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(188, 4), partStartSector);
        BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(192, 4), partLenSectors);
        WriteUdfTag(pd, tagId: 5, location: mainVdsSector, crcLen: 496);
        pd.CopyTo(img, (int)(mainVdsSector * SectorSize));

        // Logical Volume Descriptor (Tag 6) at 33 with Map 0 = Type 1 Physical, Map 1 = Type 2 Metadata
        uint metaBaseLogicalBlock = (uint)leadingSparseMetadataExtents;
        var lvd = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(16, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(212, 4), SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(248, 4), SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(252, 4), metaBaseLogicalBlock); // FSD block in Metadata Partition (partRef 1)
        BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(256, 2), 1); // FSD partRef = 1 (Metadata Partition)
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(264, 4), 6 + 64); // MapTableLength
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(268, 4), 2); // NumberOfPartitionMaps
        // Map 0: Type 1 Physical -> PartitionNumber 0
        lvd[440] = 1; lvd[441] = 6;
        BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(442, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(444, 2), 0);
        // Map 1: Type 2 Metadata/Custom -> PartitionNumber 0
        int m1 = 446;
        lvd[m1] = 2; lvd[m1 + 1] = 64;
        Encoding.ASCII.GetBytes(partitionTypeId).CopyTo(lvd, m1 + 5);
        BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(m1 + 36, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(m1 + 38, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(m1 + 40, 4), metaPrimaryFeBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(m1 + 44, 4), mirrorLoc);
        WriteUdfTag(lvd, tagId: 6, location: mainVdsSector + 1, crcLen: (ushort)(440 + 70 - 16));
        lvd.CopyTo(img, (int)((mainVdsSector + 1) * SectorSize));

        var term = new byte[SectorSize];
        WriteUdfTag(term, tagId: 8, location: mainVdsSector + 2, crcLen: 496);
        term.CopyTo(img, (int)((mainVdsSector + 2) * SectorSize));

        // Build Metadata File Entry (FileType 250) at metaPrimaryFeBlock (and mirrorLoc if valid)
        var metaAds = new List<(uint RawLen, uint Block)>();
        for (int s = 0; s < leadingSparseMetadataExtents; s++)
            metaAds.Add(((1u << 30) | (uint)SectorSize, 0)); // 1-block sparse extent each
        metaAds.Add(((uint)(3 * SectorSize), metaExtent1Block));
        metaAds.Add(((uint)(3 * SectorSize), metaExtent2Block));

        void WriteMetadataFe(uint feBlock, bool corrupt)
        {
            if (corrupt)
            {
                // Write invalid tag checksum at feBlock
                img[(partStartSector + feBlock) * SectorSize] = 0xAA;
                return;
            }
            var fe = new byte[SectorSize];
            fe[27] = 250; // Metadata File
            ushort adType = metadataUsesLongAd ? (ushort)1 : (ushort)0;
            int step = metadataUsesLongAd ? 16 : 8;
            BinaryPrimitives.WriteUInt16LittleEndian(fe.AsSpan(34, 2), adType);
            BinaryPrimitives.WriteUInt64LittleEndian(fe.AsSpan(56, 8), (ulong)(leadingSparseMetadataExtents + 6) * SectorSize);

            int maxPerFe = (SectorSize - 216) / step;
            int adLen;
            if (metaAds.Count <= maxPerFe)
            {
                adLen = metaAds.Count * step;
                for (int i = 0; i < metaAds.Count; i++)
                {
                    var dst = fe.AsSpan(216 + i * step, step);
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), metaAds[i].RawLen);
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), metaAds[i].Block);
                }
            }
            else
            {
                // Chain via Tag 258 AEDs (each holds up to (2048-24)/8 - 1 = 252 Short ADs + 1 continuation AD)
                int perAed = (SectorSize - 24) / step - 1;
                uint nextAedBlock = aedBaseBlock;
                // FE points directly to first AED
                BinaryPrimitives.WriteUInt32LittleEndian(fe.AsSpan(216, 4), (3u << 30) | (uint)SectorSize);
                BinaryPrimitives.WriteUInt32LittleEndian(fe.AsSpan(220, 4), nextAedBlock);
                adLen = step;

                int idx = 0;
                while (idx < metaAds.Count)
                {
                    uint curAed = nextAedBlock++;
                    int remain = metaAds.Count - idx;
                    bool hasMore = remain > perAed;
                    int take = hasMore ? perAed : remain;
                    var aed = new byte[SectorSize];
                    int aedAdCount = take + (hasMore ? 1 : 0);
                    int aedAdLen = aedAdCount * step;
                    BinaryPrimitives.WriteUInt32LittleEndian(aed.AsSpan(20, 4), (uint)aedAdLen);
                    for (int k = 0; k < take; k++)
                    {
                        var dst = aed.AsSpan(24 + k * step, step);
                        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), metaAds[idx + k].RawLen);
                        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), metaAds[idx + k].Block);
                    }
                    if (hasMore)
                    {
                        var dst = aed.AsSpan(24 + take * step, step);
                        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), (3u << 30) | (uint)SectorSize);
                        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), nextAedBlock);
                    }
                    WriteUdfTag(aed, tagId: 258, location: curAed, crcLen: (ushort)(8 + aedAdLen));
                    aed.CopyTo(img, (int)((partStartSector + curAed) * SectorSize));
                    idx += take;
                }
            }

            BinaryPrimitives.WriteUInt32LittleEndian(fe.AsSpan(208, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(fe.AsSpan(212, 4), (uint)adLen);
            WriteUdfTag(fe, tagId: 266, location: feBlock, crcLen: (ushort)(216 + adLen - 16));
            fe.CopyTo(img, (int)((partStartSector + feBlock) * SectorSize));
        }

        WriteMetadataFe(metaPrimaryFeBlock, corruptPrimaryMetadata);
        if (mirrorLoc != uint.MaxValue && mirrorLoc != metaPrimaryFeBlock)
            WriteMetadataFe(mirrorLoc, corrupt: false);

        // Populate Metadata Extent 1 (blocks 0, 1, 2 relative to metaBaseLogicalBlock): FSD, RootEFE, RootDir
        var fsd = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(fsd.AsSpan(400, 4), SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(fsd.AsSpan(404, 4), metaBaseLogicalBlock + 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fsd.AsSpan(408, 2), 1);
        WriteUdfTag(fsd, tagId: 256, location: metaBaseLogicalBlock, crcLen: 496);
        fsd.CopyTo(img, (int)((partStartSector + metaExtent1Block + 0) * SectorSize));

        var rootDir = BuildSingleFid("sources", isDir: true, icbPartRef: 1, icbBlock: metaBaseLogicalBlock + 3, tagLoc: metaBaseLogicalBlock + 2);
        rootDir.CopyTo(img, (int)((partStartSector + metaExtent1Block + 2) * SectorSize));
        WriteLongAdEfe(img, partStartSector + metaExtent1Block + 1, metaBaseLogicalBlock + 1, fileType: 4, (ulong)rootDir.Length,
            [((uint)rootDir.Length, metaBaseLogicalBlock + 2, (ushort)1)]);

        // Populate Metadata Extent 2 (blocks 3, 4, 5 relative to metaBaseLogicalBlock): SourcesEFE, SourcesDir, FileEFE
        var srcDir = BuildSingleFid("install.wim", isDir: false, icbPartRef: 1, icbBlock: metaBaseLogicalBlock + 5, tagLoc: metaBaseLogicalBlock + 4);
        srcDir.CopyTo(img, (int)((partStartSector + metaExtent2Block + 1) * SectorSize));
        WriteLongAdEfe(img, partStartSector + metaExtent2Block + 0, metaBaseLogicalBlock + 3, fileType: 4, (ulong)srcDir.Length,
            [((uint)srcDir.Length, metaBaseLogicalBlock + 4, (ushort)1)]);

        // Split payload across two physical blocks in partRef 0 (Type 1 Physical)
        int part1 = Math.Min(4096, payload.Length);
        int part2 = payload.Length - part1;
        payload.AsSpan(0, part1).CopyTo(img.AsSpan((int)((partStartSector + payloadBlock1) * SectorSize), part1));
        var fileAds = new List<(uint RawLen, uint Block, ushort PartRef)> { ((uint)part1, payloadBlock1, (ushort)0) };
        if (part2 > 0)
        {
            payload.AsSpan(part1, part2).CopyTo(img.AsSpan((int)((partStartSector + payloadBlock2) * SectorSize), part2));
            fileAds.Add(((uint)part2, payloadBlock2, (ushort)0));
        }
        WriteLongAdEfe(img, partStartSector + metaExtent2Block + 2, metaBaseLogicalBlock + 5, fileType: 5, (ulong)payload.Length, fileAds);

        return img;
    }

    static byte[] BuildSingleFid(string name, bool isDir, ushort icbPartRef, uint icbBlock, uint tagLoc)
    {
        var raw = Encoding.Latin1.GetBytes(name);
        var encoded = new byte[1 + raw.Length];
        encoded[0] = 8;
        raw.CopyTo(encoded, 1);
        int padded = (38 + encoded.Length + 3) & ~3;
        var fid = new byte[padded];
        BinaryPrimitives.WriteUInt16LittleEndian(fid.AsSpan(16, 2), 1);
        fid[18] = isDir ? (byte)0x02 : (byte)0x00;
        fid[19] = (byte)encoded.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(fid.AsSpan(20, 4), SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(fid.AsSpan(24, 4), icbBlock);
        BinaryPrimitives.WriteUInt16LittleEndian(fid.AsSpan(28, 2), icbPartRef);
        encoded.CopyTo(fid, 38);
        WriteUdfTag(fid, tagId: 257, location: tagLoc, crcLen: (ushort)(padded - 16));
        return fid;
    }

    static void WriteLongAdEfe(byte[] img, uint physSector, uint tagLoc, byte fileType, ulong infoLen, List<(uint RawLen, uint Block, ushort PartRef)> ads)
    {
        var buf = new byte[SectorSize];
        buf[27] = fileType;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(34, 2), 1); // Long AD
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(56, 8), infoLen);
        int adLen = ads.Count * 16;
        for (int i = 0; i < ads.Count; i++)
        {
            var dst = buf.AsSpan(216 + i * 16, 16);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), ads[i].RawLen);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(4, 4), ads[i].Block);
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(8, 2), ads[i].PartRef);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(208, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(212, 4), (uint)adLen);
        WriteUdfTag(buf, tagId: 266, location: tagLoc, crcLen: (ushort)(216 + adLen - 16));
        buf.CopyTo(img, (int)(physSector * SectorSize));
    }

    static void WriteUdfTag(Span<byte> buf, ushort tagId, uint location, ushort crcLen)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(0, 2), tagId);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(2, 2), 3);
        buf[5] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(6, 2), 1);
        ushort crc = IsoReader.ComputeUdfCrc(buf.Slice(16, crcLen));
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(8, 2), crc);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(10, 2), crcLen);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(12, 4), location);
        RecomputeTagChecksum(buf.Slice(0, 16));
    }

    static void RecomputeTagChecksum(Span<byte> tag)
    {
        int sum = 0;
        for (int i = 0; i < 16; i++)
        {
            if (i == 4) continue;
            sum += tag[i];
        }
        tag[4] = (byte)(sum & 0xFF);
    }

    static void PopulateLargeUdfPast4GiB(SparseSectorStream stream, byte[] payload)
    {
        // Place AVDP ONLY at the final sector past 4 GiB, partition starting at 4.2 GiB,
        // and multi-extent install.wim across blocks at ~4.5 GiB and ~5.2 GiB.
        long totalSectors = stream.Length / SectorSize;
        uint avdpSector = (uint)(totalSectors - 1); // 3,145,727 (> 4 GiB)
        const uint mainVdsSector = 32;
        uint partStartSector = (uint)((4L << 30) / SectorSize + 1024); // > 4 GiB
        uint partLenSectors = (uint)(totalSectors - partStartSector - 10);

        var avdp = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(avdp.AsSpan(16, 4), 8 * SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(avdp.AsSpan(20, 4), mainVdsSector);
        WriteUdfTag(avdp, tagId: 2, location: avdpSector, crcLen: 496);
        stream.WriteSector(avdpSector, avdp);

        var pd = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(16, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pd.AsSpan(22, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(188, 4), partStartSector);
        BinaryPrimitives.WriteUInt32LittleEndian(pd.AsSpan(192, 4), partLenSectors);
        WriteUdfTag(pd, tagId: 5, location: mainVdsSector, crcLen: 496);
        stream.WriteSector(mainVdsSector, pd);

        var lvd = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(16, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(212, 4), SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(248, 4), SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(252, 4), 0); // FSD block 0
        BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(256, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(264, 4), 6);
        BinaryPrimitives.WriteUInt32LittleEndian(lvd.AsSpan(268, 4), 1);
        lvd[440] = 1; lvd[441] = 6;
        BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(442, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(lvd.AsSpan(444, 2), 0);
        WriteUdfTag(lvd, tagId: 6, location: mainVdsSector + 1, crcLen: 446 - 16);
        stream.WriteSector(mainVdsSector + 1, lvd);

        var fsd = new byte[SectorSize];
        BinaryPrimitives.WriteUInt32LittleEndian(fsd.AsSpan(400, 4), SectorSize);
        BinaryPrimitives.WriteUInt32LittleEndian(fsd.AsSpan(404, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fsd.AsSpan(408, 2), 0);
        WriteUdfTag(fsd, tagId: 256, location: 0, crcLen: 496);
        stream.WriteSector(partStartSector + 0, fsd);

        // Inline directories for root (block 1) and sources (block 2)
        var rootDir = BuildSingleFid("sources", isDir: true, icbPartRef: 0, icbBlock: 2, tagLoc: 1);
        stream.WriteSector(partStartSector + 1, BuildInlineFe(1, fileType: 4, rootDir));

        var srcDir = BuildSingleFid("install.wim", isDir: false, icbPartRef: 0, icbBlock: 3, tagLoc: 2);
        stream.WriteSector(partStartSector + 2, BuildInlineFe(2, fileType: 4, srcDir));

        // File FE at block 3 with 2 extents placed past 4.5 GiB and 5.2 GiB
        uint ext1Block = 200_000; // ~4.4 GiB
        uint ext2Block = 600_000; // ~5.2 GiB
        int len1 = 4096;
        int len2 = payload.Length - len1;
        stream.WriteBytes((long)(partStartSector + ext1Block) * SectorSize, payload.AsSpan(0, len1));
        stream.WriteBytes((long)(partStartSector + ext2Block) * SectorSize, payload.AsSpan(len1, len2));

        var fileFe = new byte[SectorSize];
        fileFe[27] = 5;
        BinaryPrimitives.WriteUInt16LittleEndian(fileFe.AsSpan(34, 2), 0); // Short AD
        BinaryPrimitives.WriteUInt64LittleEndian(fileFe.AsSpan(56, 8), (ulong)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(fileFe.AsSpan(172, 4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(fileFe.AsSpan(176, 4), (uint)len1);
        BinaryPrimitives.WriteUInt32LittleEndian(fileFe.AsSpan(180, 4), ext1Block);
        BinaryPrimitives.WriteUInt32LittleEndian(fileFe.AsSpan(184, 4), (uint)len2);
        BinaryPrimitives.WriteUInt32LittleEndian(fileFe.AsSpan(188, 4), ext2Block);
        WriteUdfTag(fileFe, tagId: 261, location: 3, crcLen: 176 + 16 - 16);
        stream.WriteSector(partStartSector + 3, fileFe);
    }

    static byte[] BuildInlineFe(uint tagLoc, byte fileType, byte[] inlineData)
    {
        var fe = new byte[SectorSize];
        fe[27] = fileType;
        BinaryPrimitives.WriteUInt16LittleEndian(fe.AsSpan(34, 2), 3); // inline
        BinaryPrimitives.WriteUInt64LittleEndian(fe.AsSpan(56, 8), (ulong)inlineData.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(fe.AsSpan(172, 4), (uint)inlineData.Length);
        inlineData.CopyTo(fe, 176);
        WriteUdfTag(fe, tagId: 261, location: tagLoc, crcLen: (ushort)(176 + inlineData.Length - 16));
        return fe;
    }

    static void PopulateLargeIso9660Past4GiB(SparseSectorStream stream, byte[] payload)
    {
        const uint rootLba = 20;
        const uint sourcesLba = 21;
        uint lba1 = (uint)((4L << 30) / SectorSize + 500);  // > 4 GiB
        uint lba2 = (uint)((5L << 30) / SectorSize + 1000); // > 5 GiB

        var pvd = new byte[SectorSize];
        pvd[0] = 1;
        "CD001"u8.CopyTo(pvd.AsSpan(1, 5));
        pvd[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(pvd.AsSpan(128, 2), SectorSize);
        WriteIsoDirRec(pvd.AsSpan(156, 34), [0x00], rootLba, SectorSize, isDir: true, moreExtents: false);
        stream.WriteSector(16, pvd);

        var term = new byte[SectorSize];
        term[0] = 255;
        "CD001"u8.CopyTo(term.AsSpan(1, 5));
        term[6] = 1;
        stream.WriteSector(17, term);

        var root = new byte[SectorSize];
        int pos = 0;
        pos += WriteIsoDirRec(root.AsSpan(pos), [0x00], rootLba, SectorSize, isDir: true, moreExtents: false);
        pos += WriteIsoDirRec(root.AsSpan(pos), [0x01], rootLba, SectorSize, isDir: true, moreExtents: false);
        WriteIsoDirRec(root.AsSpan(pos), "SOURCES"u8, sourcesLba, SectorSize, isDir: true, moreExtents: false);
        stream.WriteSector(rootLba, root);

        int len1 = 4096;
        int len2 = payload.Length - len1;
        var src = new byte[SectorSize];
        pos = 0;
        pos += WriteIsoDirRec(src.AsSpan(pos), [0x00], sourcesLba, SectorSize, isDir: true, moreExtents: false);
        pos += WriteIsoDirRec(src.AsSpan(pos), [0x01], rootLba, SectorSize, isDir: true, moreExtents: false);
        pos += WriteIsoDirRec(src.AsSpan(pos), "INSTALL.WIM;1"u8, lba1, (uint)len1, isDir: false, moreExtents: true);
        WriteIsoDirRec(src.AsSpan(pos), "INSTALL.WIM;1"u8, lba2, (uint)len2, isDir: false, moreExtents: false);
        stream.WriteSector(sourcesLba, src);

        stream.WriteBytes((long)lba1 * SectorSize, payload.AsSpan(0, len1));
        stream.WriteBytes((long)lba2 * SectorSize, payload.AsSpan(len1, len2));
    }

    static byte[] BuildIso9660JolietFallbackMultiSectorImage(byte[] payload)
    {
        const uint jolietRootLba = 20;
        const uint pvdRootLba = 21;
        const uint pvdSourcesLba = 22; // 2-sector directory (sectors 22 and 23)
        const uint fileLba = 30;
        var img = new byte[40 * SectorSize];

        // Sector 16: PVD with 2-sector SOURCES directory; Sector 17: Joliet SVD without SOURCES (forces fallback to PVD)
        WriteIsoVd(img, sector: 16, type: 1, rootLba: pvdRootLba, rootSize: SectorSize, isJoliet: false);
        WriteIsoVd(img, sector: 17, type: 2, rootLba: jolietRootLba, rootSize: SectorSize, isJoliet: true);
        WriteIsoTerminator(img, sector: 18);

        // Joliet root: only . and .. (no sources)
        var jRoot = img.AsSpan((int)(jolietRootLba * SectorSize), SectorSize);
        int pos = WriteIsoDirRec(jRoot, [0x00], jolietRootLba, SectorSize, isDir: true, moreExtents: false);
        WriteIsoDirRec(jRoot[pos..], [0x01], jolietRootLba, SectorSize, isDir: true, moreExtents: false);

        // PVD root: points to 2-sector SOURCES directory
        var pRoot = img.AsSpan((int)(pvdRootLba * SectorSize), SectorSize);
        pos = WriteIsoDirRec(pRoot, [0x00], pvdRootLba, SectorSize, isDir: true, moreExtents: false);
        pos += WriteIsoDirRec(pRoot[pos..], [0x01], pvdRootLba, SectorSize, isDir: true, moreExtents: false);
        WriteIsoDirRec(pRoot[pos..], "SOURCES"u8, pvdSourcesLba, 2 * SectorSize, isDir: true, moreExtents: false);

        // Sector 22: . and .. followed by zero padding to end of sector; Sector 23: INSTALL.WIM;1
        var srcSec1 = img.AsSpan((int)(pvdSourcesLba * SectorSize), SectorSize);
        pos = WriteIsoDirRec(srcSec1, [0x00], pvdSourcesLba, 2 * SectorSize, isDir: true, moreExtents: false);
        WriteIsoDirRec(srcSec1[pos..], [0x01], pvdRootLba, SectorSize, isDir: true, moreExtents: false);
        var srcSec2 = img.AsSpan((int)((pvdSourcesLba + 1) * SectorSize), SectorSize);
        WriteIsoDirRec(srcSec2, "INSTALL.WIM;1"u8, fileLba, (uint)payload.Length, isDir: false, moreExtents: false);

        payload.CopyTo(img, (int)(fileLba * SectorSize));
        return img;
    }

    sealed class SparseSectorStream(long length) : Stream
    {
        readonly Dictionary<long, byte[]> _sectors = [];
        long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > length) throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public void WriteSector(long sector, ReadOnlySpan<byte> data)
        {
            var copy = new byte[SectorSize];
            data.Slice(0, Math.Min(SectorSize, data.Length)).CopyTo(copy);
            _sectors[sector] = copy;
        }

        public void WriteBytes(long offset, ReadOnlySpan<byte> data)
        {
            int src = 0;
            while (src < data.Length)
            {
                long sector = (offset + src) / SectorSize;
                int inSector = (int)((offset + src) % SectorSize);
                int chunk = Math.Min(SectorSize - inSector, data.Length - src);
                if (!_sectors.TryGetValue(sector, out var buf))
                {
                    buf = new byte[SectorSize];
                    _sectors[sector] = buf;
                }
                data.Slice(src, chunk).CopyTo(buf.AsSpan(inSector, chunk));
                src += chunk;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= length) return 0;
            int toRead = (int)Math.Min(count, length - _position);
            int total = 0;
            while (total < toRead)
            {
                long sector = _position / SectorSize;
                int inSector = (int)(_position % SectorSize);
                int chunk = Math.Min(SectorSize - inSector, toRead - total);
                if (_sectors.TryGetValue(sector, out var sec))
                    Buffer.BlockCopy(sec, inSector, buffer, offset + total, chunk);
                else
                    Array.Clear(buffer, offset + total, chunk);
                _position += chunk;
                total += chunk;
            }
            return total;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            Position = target;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------------------
    // Synthetic ISO9660 / Joliet Image Builder
    // ------------------------------------------------------------------------

    static byte[] BuildIso9660Image(
        string dirName,
        string fileName,
        byte[] payload,
        int[] extentSizes,
        uint[] extentLbas,
        bool joliet,
        byte fileUnitSize = 0,
        byte interleaveGapSize = 0,
        byte[]? precedingAssociatedPayload = null,
        uint precedingAssociatedLba = 0)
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

        // 'sources' directory at sourcesLba with optional associated record and multi-extent file records
        var srcSector = img.AsSpan((int)(sourcesLba * SectorSize), SectorSize);
        pos = 0;
        pos += WriteIsoDirRec(srcSector[pos..], [0x00], sourcesLba, SectorSize, isDir: true, moreExtents: false);
        pos += WriteIsoDirRec(srcSector[pos..], [0x01], rootLba, SectorSize, isDir: true, moreExtents: false);
        byte[] fileId = joliet ? Encoding.BigEndianUnicode.GetBytes(fileName) : Encoding.Latin1.GetBytes(fileName);

        if (precedingAssociatedPayload is not null)
        {
            pos += WriteIsoDirRec(srcSector[pos..], fileId, precedingAssociatedLba, (uint)precedingAssociatedPayload.Length, isDir: false, moreExtents: false, isAssociated: true);
            precedingAssociatedPayload.CopyTo(img.AsSpan((int)(precedingAssociatedLba * SectorSize), precedingAssociatedPayload.Length));
        }

        int srcOff = 0;
        for (int i = 0; i < extentSizes.Length; i++)
        {
            int sz = extentSizes[i];
            uint lba = extentLbas[i];
            bool more = i < extentSizes.Length - 1;
            pos += WriteIsoDirRec(srcSector[pos..], fileId, lba, (uint)sz, isDir: false, moreExtents: more, fileUnitSize: fileUnitSize, interleaveGapSize: interleaveGapSize);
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

    static int WriteIsoDirRec(
        Span<byte> dst,
        ReadOnlySpan<byte> id,
        uint lba,
        uint dataLen,
        bool isDir,
        bool moreExtents,
        bool isAssociated = false,
        byte fileUnitSize = 0,
        byte interleaveGapSize = 0)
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
        if (isAssociated) flags |= 0x04;
        if (moreExtents) flags |= 0x80;
        dst[25] = flags;
        dst[26] = fileUnitSize;
        dst[27] = interleaveGapSize;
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
