using System.Buffers.Binary;
using System.Text;

namespace Vmlab;

// Zero-dependency, Native AOT-compatible reader that extracts sources\install.wim (or sources\install.esd)
// directly from Windows ISOs (UDF 1.02+/2.x ECMA-167 with ISO9660/Joliet ECMA-119 fallback), avoiding
// Mount-DiskImage and its Virtual Disk Service (0x80070079) timeouts.
static class IsoReader
{
    const int SectorSize = 2048;
    const long MinIsoBytes = 17L * SectorSize;
    const int StreamBufferSize = 4 * 1024 * 1024;
    const int MaxDirectoryBytes = 16 * 1024 * 1024;
    const int MaxExtents = 65_536;
    const int MaxAedDepth = 1_024;
    const int MaxAedExtentBytes = 1024 * 1024;
    const int MaxVdsSectors = 256;
    const int MaxVdpRedirects = 16;
    const int MaxIsoVolumeDescriptors = 64;
    const int MinBlockSize = 512;
    const int MaxBlockSize = 65_536;

    static readonly ushort[] UdfCrcTable = BuildUdfCrcTable();

    internal readonly record struct DataExtent(long Offset, long Length, bool IsSparse);
    internal sealed record LocatedImage(string FileName, ulong FileSize, List<DataExtent> Extents, byte[]? InlineData = null);

    public static string ExtractInstallImage(
        string isoPath,
        string outputDir,
        Action<string>? progress = null,
        CancellationToken cancel = default,
        long reserveFreeBytes = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(isoPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDir);
        cancel.ThrowIfCancellationRequested();

        if (!File.Exists(isoPath))
            throw new FileNotFoundException($"ISO file not found: {isoPath}", isoPath);

        using var iso = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.RandomAccess);
        return ExtractInstallImage(iso, outputDir, progress, cancel, overrideFreeBytes: null, reserveFreeBytes: reserveFreeBytes);
    }

    internal static string ExtractInstallImage(
        Stream iso,
        string outputDir,
        Action<string>? progress = null,
        CancellationToken cancel = default,
        long? overrideFreeBytes = null,
        long reserveFreeBytes = 0)
    {
        cancel.ThrowIfCancellationRequested();
        if (!iso.CanRead || !iso.CanSeek)
            throw new ArgumentException("ISO stream must support reading and seeking.", nameof(iso));
        if (iso.Length < MinIsoBytes)
            throw new InvalidDataException($"ISO image is truncated ({iso.Length} bytes; expected at least {MinIsoBytes} bytes).");

        LocatedImage? located = null;
        FileNotFoundException? udfNotFound = null;

        if (TryFindUdfAvdp(iso, out var avdp))
        {
            try
            {
                located = LocateInUdf(iso, avdp, cancel);
            }
            catch (FileNotFoundException ex)
            {
                // UDF parsed cleanly without sources\install.wim|esd; allow ISO9660 bridge check before reporting not found.
                udfNotFound = ex;
            }
        }

        if (located is null)
        {
            if (TryReadIso9660Volumes(iso, out var pvd, out var joliet, cancel))
            {
                located = LocateInIso9660(iso, pvd, joliet, cancel);
            }
            else if (udfNotFound is not null)
            {
                throw udfNotFound;
            }
            else
            {
                throw new NotSupportedException("ISO image does not contain a recognized UDF or ISO9660 filesystem.");
            }
        }

        return WriteLocatedImage(iso, located, outputDir, progress, cancel, overrideFreeBytes, reserveFreeBytes);
    }

    static string WriteLocatedImage(
        Stream iso,
        LocatedImage located,
        string outputDir,
        Action<string>? progress,
        CancellationToken cancel,
        long? overrideFreeBytes,
        long reserveFreeBytes)
    {
        cancel.ThrowIfCancellationRequested();
        var fullOutputDir = Path.GetFullPath(outputDir);
        if (Directory.Exists(fullOutputDir) && File.GetAttributes(fullOutputDir).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"{fullOutputDir} is a link (junction or symlink), which vmlab never makes.");
        Directory.CreateDirectory(fullOutputDir);

        var outputPath = Path.Combine(fullOutputDir, located.FileName);
        if (File.Exists(outputPath) || Directory.Exists(outputPath))
        {
            var existingAttr = File.GetAttributes(outputPath);
            if (existingAttr.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"{outputPath} is a link (junction or symlink), which vmlab never makes.");
            throw new IOException($"Destination file already exists: {outputPath}");
        }

        long? availBytes = overrideFreeBytes;
        var driveProbePath = fullOutputDir.StartsWith(@"\\?\", StringComparison.Ordinal) ? fullOutputDir[4..] : fullOutputDir;
        if (availBytes is null && driveProbePath.Length >= 3 && char.IsAsciiLetter(driveProbePath[0]) && driveProbePath[1] == ':')
        {
            availBytes = new DriveInfo(driveProbePath).AvailableFreeSpace;
        }
        ulong reserve = reserveFreeBytes > 0 ? (ulong)reserveFreeBytes : 0UL;
        ulong requiredBytes = ulong.MaxValue - located.FileSize < reserve ? ulong.MaxValue : located.FileSize + reserve;
        if (availBytes.HasValue && (availBytes.Value < 0 || (ulong)availBytes.Value < requiredBytes))
        {
            var root = Path.GetPathRoot(driveProbePath) ?? fullOutputDir;
            throw new IOException(
                $"Not enough free disk space on {root} to extract {located.FileName} " +
                $"({FormatSize(requiredBytes)} needed, {FormatSize((ulong)Math.Max(0, availBytes.Value))} available).");
        }

        var sizeLabel = FormatSize(located.FileSize);
        progress?.Invoke($"Extracting {located.FileName} ({sizeLabel})...");

        bool created = false;
        try
        {
            using (var dst = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.SequentialScan))
            {
                created = true;
                ulong remaining = located.FileSize;
                ulong written = 0;
                int shownStep = 0;

                void ReportProgress()
                {
                    if (located.FileSize == 0) return;
                    int step = (int)(written * 10 / located.FileSize);
                    if (step > 10) step = 10;
                    if (step > shownStep)
                    {
                        shownStep = step;
                        progress?.Invoke($"Extracting {located.FileName} ({sizeLabel})... {shownStep * 10}%");
                    }
                }

                if (located.InlineData is not null)
                {
                    cancel.ThrowIfCancellationRequested();
                    int len = (int)located.FileSize;
                    dst.Write(located.InlineData, 0, len);
                    written += (ulong)len;
                    ReportProgress();
                }
                else
                {
                    int bufLen = (int)Math.Min((ulong)StreamBufferSize, Math.Max(4096UL, located.FileSize));
                    var buffer = new byte[bufLen];
                    byte[]? zeroBuffer = null;

                    foreach (var ext in located.Extents)
                    {
                        if (remaining == 0) break;
                        long toTransfer = (long)Math.Min((ulong)ext.Length, remaining);

                        if (ext.IsSparse)
                        {
                            zeroBuffer ??= new byte[Math.Min(StreamBufferSize, 256 * 1024)];
                            long left = toTransfer;
                            while (left > 0)
                            {
                                cancel.ThrowIfCancellationRequested();
                                int chunk = (int)Math.Min(left, zeroBuffer.Length);
                                dst.Write(zeroBuffer, 0, chunk);
                                left -= chunk;
                                remaining -= (ulong)chunk;
                                written += (ulong)chunk;
                                ReportProgress();
                            }
                        }
                        else
                        {
                            if (ext.Offset < 0 || ext.Offset > iso.Length || toTransfer > iso.Length - ext.Offset)
                                throw new InvalidDataException($"ISO extent at offset {ext.Offset} (length {toTransfer}) exceeds image size ({iso.Length}).");

                            iso.Seek(ext.Offset, SeekOrigin.Begin);
                            long left = toTransfer;
                            while (left > 0)
                            {
                                cancel.ThrowIfCancellationRequested();
                                int want = (int)Math.Min(left, buffer.Length);
                                int got = iso.Read(buffer, 0, want);
                                if (got == 0)
                                    throw new InvalidDataException("Unexpected end of ISO image while extracting install image.");
                                dst.Write(buffer, 0, got);
                                left -= got;
                                remaining -= (ulong)got;
                                written += (ulong)got;
                                ReportProgress();
                            }
                        }
                    }

                    if (remaining != 0)
                        throw new InvalidDataException($"ISO file extents ended {remaining} bytes short of declared size ({located.FileSize}).");
                }
            }

            return outputPath;
        }
        catch
        {
            if (created)
                try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            throw;
        }
    }

    // ------------------------------------------------------------------------
    // UDF 1.02+ / 2.x (ECMA-167)
    // ------------------------------------------------------------------------

    readonly record struct UdfAvdp(uint MainVdsLen, uint MainVdsLoc, uint ReserveVdsLen, uint ReserveVdsLoc);
    readonly record struct UdfPartition(ushort PartitionNumber, uint StartSector, uint LengthSectors, uint Vdsn);

    enum UdfPartitionMapKind { Physical, Metadata, Unsupported }
    readonly record struct UdfPartitionMap(UdfPartitionMapKind Kind, ushort PartitionNumber, uint MetadataFileLoc, uint MetadataMirrorLoc, string? UnsupportedName);
    readonly record struct UdfLvd(uint Vdsn, int BlockSize, uint FsdLen, uint FsdBlock, ushort FsdPartRef, List<UdfPartitionMap> PartitionMaps);
    readonly record struct UdfDirEntry(string Name, bool IsDirectory, ushort PartRef, uint Block);
    sealed record UdfFileEntry(byte FileType, ulong InfoLength, List<DataExtent> Extents, byte[]? InlineData);

    static bool TryFindUdfAvdp(Stream iso, out UdfAvdp avdp)
    {
        avdp = default;
        long totalSectors = iso.Length / SectorSize;
        ReadOnlySpan<long> candidates = [256, totalSectors - 1, totalSectors - 257];
        var buf = new byte[SectorSize];

        for (int i = 0; i < candidates.Length; i++)
        {
            long sector = candidates[i];
            if (sector < 0 || sector >= totalSectors) continue;
            bool duplicate = false;
            for (int j = 0; j < i; j++)
            {
                if (candidates[j] == sector) { duplicate = true; break; }
            }
            if (duplicate) continue;

            if (!TryReadExact(iso, sector * SectorSize, buf)) continue;
            if (!IsValidUdfDescriptorTag(buf, expectedTagId: 2, expectedLocation: (uint)sector, checkCrc: true))
                continue;

            uint mainLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4));
            uint mainLoc = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(20, 4));
            uint resLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(24, 4));
            uint resLoc = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(28, 4));
            avdp = new UdfAvdp(mainLen, mainLoc, resLen, resLoc);
            return true;
        }

        return false;
    }

    static LocatedImage LocateInUdf(Stream iso, UdfAvdp avdp, CancellationToken cancel)
    {
        Exception? mainErr = null;
        Dictionary<ushort, UdfPartition>? partitions = null;
        UdfLvd? lvd = null;

        try
        {
            if (TryReadUdfVds(iso, avdp.MainVdsLoc, avdp.MainVdsLen, cancel, out var p, out var l))
            {
                partitions = p;
                lvd = l;
            }
        }
        catch (InvalidDataException ex)
        {
            mainErr = ex;
        }

        if (partitions is null || lvd is null)
        {
            if (avdp.ReserveVdsLen >= SectorSize)
            {
                if (TryReadUdfVds(iso, avdp.ReserveVdsLoc, avdp.ReserveVdsLen, cancel, out var rp, out var rl))
                {
                    partitions = rp;
                    lvd = rl;
                }
            }
        }

        if (partitions is null || lvd is null)
        {
            if (mainErr is not null) throw mainErr;
            throw new InvalidDataException("UDF Volume Descriptor Sequence is missing a Partition Descriptor or Logical Volume Descriptor.");
        }

        var volume = new UdfVolume(iso, partitions, lvd.Value, cancel);

        // Read File Set Descriptor (Tag 256).
        var fsdBuf = volume.ReadLogicalBlock(lvd.Value.FsdPartRef, lvd.Value.FsdBlock, cancel);
        if (!IsValidUdfDescriptorTag(fsdBuf, expectedTagId: 256, expectedLocation: null, checkCrc: true))
            throw new InvalidDataException("Invalid UDF File Set Descriptor (Tag 256).");

        uint rootBlock = BinaryPrimitives.ReadUInt32LittleEndian(fsdBuf.AsSpan(404, 4));
        ushort rootPartRef = BinaryPrimitives.ReadUInt16LittleEndian(fsdBuf.AsSpan(408, 2));

        var rootEntries = ReadUdfDirectory(volume, rootPartRef, rootBlock, cancel);
        UdfDirEntry? sourcesDir = null;
        foreach (var entry in rootEntries)
        {
            if (entry.IsDirectory && string.Equals(entry.Name, "sources", StringComparison.OrdinalIgnoreCase))
            {
                sourcesDir = entry;
                break;
            }
        }
        if (sourcesDir is null)
            throw new FileNotFoundException(@"Could not find 'sources' directory in the Windows ISO.");

        var sourceEntries = ReadUdfDirectory(volume, sourcesDir.Value.PartRef, sourcesDir.Value.Block, cancel);
        UdfDirEntry? wimEntry = null;
        UdfDirEntry? esdEntry = null;
        foreach (var entry in sourceEntries)
        {
            if (entry.IsDirectory) continue;
            if (wimEntry is null && string.Equals(entry.Name, "install.wim", StringComparison.OrdinalIgnoreCase))
                wimEntry = entry;
            else if (esdEntry is null && string.Equals(entry.Name, "install.esd", StringComparison.OrdinalIgnoreCase))
                esdEntry = entry;
        }

        var target = wimEntry ?? esdEntry;
        if (target is null)
            throw new FileNotFoundException(@"Could not find 'sources\install.wim' or 'sources\install.esd' in the Windows ISO.");

        string canonicalName = wimEntry is not null ? "install.wim" : "install.esd";
        var fe = volume.ReadFileEntry(target.Value.PartRef, target.Value.Block, cancel);
        if (fe.FileType == 4)
            throw new InvalidDataException($"UDF entry 'sources\\{canonicalName}' is unexpectedly a directory.");

        ValidateLocatedFileSize(iso.Length, fe.InfoLength, fe.Extents, fe.InlineData, canonicalName);
        return new LocatedImage(canonicalName, fe.InfoLength, fe.Extents, fe.InlineData);
    }

    static bool TryReadUdfVds(
        Stream iso,
        uint startSector,
        uint lengthBytes,
        CancellationToken cancel,
        out Dictionary<ushort, UdfPartition> partitions,
        out UdfLvd? lvd)
    {
        partitions = [];
        lvd = null;

        if (lengthBytes < SectorSize)
            return false;

        var visitedExtents = new HashSet<(uint Loc, uint Len)>();
        var buf = new byte[SectorSize];
        uint curLoc = startSector;
        uint curLen = lengthBytes;
        int redirects = 0;

        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            if (!visitedExtents.Add((curLoc, curLen)))
                throw new InvalidDataException("Cyclic UDF Volume Descriptor Pointer sequence.");

            long startOffset = (long)curLoc * SectorSize;
            if (startOffset < 0 || startOffset >= iso.Length)
                throw new InvalidDataException($"UDF Volume Descriptor Sequence sector {curLoc} is beyond EOF.");

            long maxAvailable = iso.Length - startOffset;
            long clampedLen = Math.Min(curLen, Math.Min(maxAvailable, (long)MaxVdsSectors * SectorSize));
            int sectorCount = (int)(clampedLen / SectorSize);
            if (sectorCount <= 0)
                throw new InvalidDataException("UDF Volume Descriptor Sequence extends beyond EOF.");

            bool redirected = false;
            for (int s = 0; s < sectorCount; s++)
            {
                cancel.ThrowIfCancellationRequested();
                long offset = startOffset + (long)s * SectorSize;
                if (!TryReadExact(iso, offset, buf))
                    break;

                if (!VerifyTagChecksum(buf))
                    break;

                ushort tagId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0, 2));
                if (tagId == 0 || tagId == 8) // Terminating Descriptor
                    break;

                if (tagId is not (3 or 5 or 6))
                    continue;

                if (!VerifyDescriptorCrc(buf))
                    throw new InvalidDataException($"UDF descriptor (Tag {tagId}) at sector {curLoc + s} failed CRC check.");

                if (tagId == 3) // Volume Descriptor Pointer
                {
                    if (++redirects > MaxVdpRedirects)
                        throw new InvalidDataException("Too many UDF Volume Descriptor Pointer continuations.");
                    uint nextLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(20, 4));
                    uint nextLoc = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(24, 4));
                    if (nextLen < SectorSize)
                        break;
                    curLoc = nextLoc;
                    curLen = nextLen;
                    redirected = true;
                    break;
                }
                else if (tagId == 5) // Partition Descriptor
                {
                    uint vdsn = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4));
                    ushort partNum = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(22, 2));
                    uint partStart = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(188, 4));
                    uint partLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(192, 4));
                    if (partLen == 0)
                        throw new InvalidDataException($"UDF Partition Descriptor {partNum} has zero length.");
                    if ((long)partStart * SectorSize >= iso.Length)
                        throw new InvalidDataException($"UDF Partition Descriptor {partNum} starts at sector {partStart} beyond EOF.");

                    if (!partitions.TryGetValue(partNum, out var existing) || vdsn >= existing.Vdsn)
                        partitions[partNum] = new UdfPartition(partNum, partStart, partLen, vdsn);
                }
                else if (tagId == 6) // Logical Volume Descriptor
                {
                    uint vdsn = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4));
                    uint rawBlockSize = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(212, 4));
                    if (!IsValidBlockSize(rawBlockSize))
                        throw new InvalidDataException($"Invalid UDF logical block size: {rawBlockSize}.");

                    uint fsdLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(248, 4)) & 0x3FFFFFFFu;
                    uint fsdBlock = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(252, 4));
                    ushort fsdPartRef = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(256, 2));
                    uint mapTableLen = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(264, 4));
                    uint numMaps = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(268, 4));
                    var maps = ParsePartitionMaps(buf, mapTableLen, numMaps);

                    if (lvd is null || vdsn >= lvd.Value.Vdsn)
                        lvd = new UdfLvd(vdsn, (int)rawBlockSize, fsdLen, fsdBlock, fsdPartRef, maps);
                }
            }

            if (!redirected) break;
        }

        return partitions.Count > 0 && lvd is not null;
    }

    static List<UdfPartitionMap> ParsePartitionMaps(ReadOnlySpan<byte> lvdSector, uint mapTableLen, uint numMaps)
    {
        var result = new List<UdfPartitionMap>();
        if (numMaps == 0 && mapTableLen == 0)
            return result;
        if (numMaps > 64)
            throw new InvalidDataException($"UDF Logical Volume Descriptor has too many partition maps ({numMaps}).");
        if (440UL + mapTableLen > (ulong)lvdSector.Length)
            throw new InvalidDataException($"UDF Partition Map table length ({mapTableLen}) exceeds LVD sector size.");

        int pos = 440;
        int end = 440 + (int)mapTableLen;
        for (uint i = 0; i < numMaps; i++)
        {
            if (pos + 2 > end)
                throw new InvalidDataException("Truncated UDF partition map entry.");
            byte mapType = lvdSector[pos];
            byte mapLen = lvdSector[pos + 1];
            if (mapLen < 2 || pos + mapLen > end)
                throw new InvalidDataException($"Invalid UDF partition map length ({mapLen}) for type {mapType}.");

            if (mapType == 1)
            {
                if (mapLen < 6)
                    throw new InvalidDataException("Truncated UDF Type 1 partition map.");
                ushort partNum = BinaryPrimitives.ReadUInt16LittleEndian(lvdSector.Slice(pos + 4, 2));
                result.Add(new UdfPartitionMap(UdfPartitionMapKind.Physical, partNum, 0, 0, null));
            }
            else if (mapType == 2)
            {
                if (mapLen < 64)
                    throw new InvalidDataException("Truncated UDF Type 2 partition map.");
                var idSpan = lvdSector.Slice(pos + 5, 23);
                int idEnd = idSpan.IndexOf((byte)0);
                if (idEnd >= 0) idSpan = idSpan[..idEnd];
                string idName = Encoding.ASCII.GetString(idSpan);
                if (idName == "*UDF Metadata Partition")
                {
                    ushort partNum = BinaryPrimitives.ReadUInt16LittleEndian(lvdSector.Slice(pos + 38, 2));
                    uint metaFileLoc = BinaryPrimitives.ReadUInt32LittleEndian(lvdSector.Slice(pos + 40, 4));
                    uint metaMirrorLoc = BinaryPrimitives.ReadUInt32LittleEndian(lvdSector.Slice(pos + 44, 4));
                    result.Add(new UdfPartitionMap(UdfPartitionMapKind.Metadata, partNum, metaFileLoc, metaMirrorLoc, null));
                }
                else
                {
                    result.Add(new UdfPartitionMap(UdfPartitionMapKind.Unsupported, 0, 0, 0, idName));
                }
            }
            else
            {
                throw new InvalidDataException($"Unknown UDF partition map type: {mapType}.");
            }

            pos += mapLen;
        }

        return result;
    }

    sealed class UdfVolume
    {
        readonly record struct MetadataPartitionIndex(List<DataExtent> Extents, long[] CumulativeOffsets);

        readonly Stream _iso;
        readonly Dictionary<ushort, UdfPartition> _partitions;
        readonly UdfLvd _lvd;
        readonly Dictionary<ushort, MetadataPartitionIndex> _metadataPartitions = [];

        public int BlockSize => _lvd.BlockSize;

        public UdfVolume(Stream iso, Dictionary<ushort, UdfPartition> partitions, UdfLvd lvd, CancellationToken cancel)
        {
            _iso = iso;
            _partitions = partitions;
            _lvd = lvd;

            // Resolve any UDF 2.50 Metadata Partitions upfront via their physical PartitionNumber.
            for (int i = 0; i < lvd.PartitionMaps.Count; i++)
            {
                var map = lvd.PartitionMaps[i];
                if (map.Kind != UdfPartitionMapKind.Metadata) continue;
                ushort partRef = (ushort)i;
                if (!TryResolvePhysicalPartition(map.PartitionNumber, out var phys))
                    throw new InvalidDataException($"UDF Metadata Partition {partRef} references missing physical partition {map.PartitionNumber}.");

                UdfFileEntry? metaFe = null;
                try
                {
                    metaFe = ReadPhysicalFileEntry(phys, map.MetadataFileLoc, cancel);
                }
                catch (InvalidDataException) when (map.MetadataMirrorLoc != uint.MaxValue && map.MetadataMirrorLoc != map.MetadataFileLoc)
                {
                    metaFe = ReadPhysicalFileEntry(phys, map.MetadataMirrorLoc, cancel);
                }

                if (metaFe is null || metaFe.InlineData is not null)
                    throw new InvalidDataException("Invalid UDF Metadata File entry.");
                _metadataPartitions[partRef] = BuildMetadataIndex(metaFe.Extents);
            }
        }

        static MetadataPartitionIndex BuildMetadataIndex(List<DataExtent> extents)
        {
            var offsets = new long[extents.Count];
            long cursor = 0;
            for (int i = 0; i < extents.Count; i++)
            {
                offsets[i] = cursor;
                long len = extents[i].Length;
                if (len < 0 || long.MaxValue - cursor < len)
                    throw new InvalidDataException("UDF Metadata Partition extent offsets overflow.");
                cursor += len;
            }
            return new MetadataPartitionIndex(extents, offsets);
        }

        bool TryResolvePhysicalPartition(ushort partNum, out UdfPartition partition) =>
            _partitions.TryGetValue(partNum, out partition);

        UdfPartition ResolvePhysicalForRef(ushort partRef)
        {
            if (_lvd.PartitionMaps.Count == 0)
            {
                if (_partitions.TryGetValue(partRef, out var direct)) return direct;
                throw new InvalidDataException($"UDF partition reference {partRef} does not match any Partition Descriptor.");
            }

            if (partRef >= _lvd.PartitionMaps.Count)
                throw new InvalidDataException($"UDF partition reference {partRef} is out of range (count {_lvd.PartitionMaps.Count}).");

            var map = _lvd.PartitionMaps[partRef];
            if (map.Kind == UdfPartitionMapKind.Unsupported)
                throw new NotSupportedException($"UDF partition map '{map.UnsupportedName}' is not supported.");
            if (map.Kind != UdfPartitionMapKind.Physical)
                throw new InvalidDataException($"UDF partition reference {partRef} is not a physical partition.");

            if (!_partitions.TryGetValue(map.PartitionNumber, out var pd))
                throw new InvalidDataException($"UDF partition map {partRef} references missing physical partition {map.PartitionNumber}.");
            return pd;
        }

        public void AppendResolvedExtents(ushort partRef, uint block, uint byteLength, List<DataExtent> target)
        {
            if (byteLength == 0) return;

            if (_metadataPartitions.TryGetValue(partRef, out var metaIndex))
            {
                var metaExtents = metaIndex.Extents;
                if (metaExtents.Count == 0)
                    throw new InvalidDataException($"UDF metadata block {block} (length {byteLength}) exceeds empty metadata partition.");

                long logicalStart = (long)block * BlockSize;
                long remaining = byteLength;

                int idx = Array.BinarySearch(metaIndex.CumulativeOffsets, logicalStart);
                if (idx < 0) idx = (~idx) - 1;
                if (idx < 0) idx = 0;

                for (int i = idx; i < metaExtents.Count && remaining > 0; i++)
                {
                    var mExt = metaExtents[i];
                    long cursor = metaIndex.CumulativeOffsets[i];
                    long extEnd = cursor + mExt.Length;
                    if (extEnd <= logicalStart) continue;

                    long skip = Math.Max(0, logicalStart - cursor);
                    long take = Math.Min(mExt.Length - skip, remaining);
                    if (target.Count >= MaxExtents)
                        throw new InvalidDataException($"UDF file exceeds maximum extent count ({MaxExtents}).");
                    if (mExt.IsSparse)
                        target.Add(new DataExtent(0, take, IsSparse: true));
                    else
                        target.Add(new DataExtent(mExt.Offset + skip, take, IsSparse: false));
                    remaining -= take;
                    logicalStart += take;
                }

                if (remaining > 0)
                    throw new InvalidDataException($"UDF metadata block {block} (length {byteLength}) exceeds metadata partition extents.");
                return;
            }

            var pd = ResolvePhysicalForRef(partRef);
            long physOffset = ComputePhysicalOffset(pd, block, byteLength);
            if (target.Count >= MaxExtents)
                throw new InvalidDataException($"UDF file exceeds maximum extent count ({MaxExtents}).");
            target.Add(new DataExtent(physOffset, byteLength, IsSparse: false));
        }

        long ComputePhysicalOffset(UdfPartition pd, uint block, long byteLength)
        {
            long partStartBytes = (long)pd.StartSector * SectorSize;
            long partLenBytes = (long)pd.LengthSectors * SectorSize;
            long relOffset = (long)block * BlockSize;

            if (relOffset < 0 || byteLength < 0 || relOffset > partLenBytes || byteLength > partLenBytes - relOffset)
                throw new InvalidDataException($"UDF block {block} (length {byteLength}) exceeds partition {pd.PartitionNumber} bounds.");

            long physOffset = partStartBytes + relOffset;
            if (physOffset < 0 || physOffset > _iso.Length || byteLength > _iso.Length - physOffset)
                throw new InvalidDataException($"UDF block {block} at offset {physOffset} (length {byteLength}) exceeds ISO size ({_iso.Length}).");

            return physOffset;
        }

        public byte[] ReadLogicalBlock(ushort partRef, uint block, CancellationToken cancel) =>
            ReadBytes(partRef, block, BlockSize, cancel);

        public byte[] ReadBytes(ushort partRef, uint block, int length, CancellationToken cancel)
        {
            var extents = new List<DataExtent>(2);
            AppendResolvedExtents(partRef, block, (uint)length, extents);
            return ReadExtents(_iso, extents, length, "UDF block", cancel);
        }

        UdfFileEntry ReadPhysicalFileEntry(UdfPartition pd, uint block, CancellationToken cancel)
        {
            long physOffset = ComputePhysicalOffset(pd, block, BlockSize);
            var buf = new byte[BlockSize];
            if (!TryReadExact(_iso, physOffset, buf))
                throw new InvalidDataException($"Unexpected EOF reading UDF Metadata File Entry at block {block}.");

            // Metadata File's allocation descriptors must be Short ADs referring to its physical partition (UDF 2.50 §2.2.13.1).
            return ParseFileEntryBuffer(buf, defaultPartRef: null, physicalOverride: pd, cancel);
        }

        public UdfFileEntry ReadFileEntry(ushort partRef, uint block, CancellationToken cancel)
        {
            var buf = ReadLogicalBlock(partRef, block, cancel);
            return ParseFileEntryBuffer(buf, defaultPartRef: partRef, physicalOverride: null, cancel);
        }

        UdfFileEntry ParseFileEntryBuffer(byte[] buf, ushort? defaultPartRef, UdfPartition? physicalOverride, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (!VerifyTagChecksum(buf))
                throw new InvalidDataException("UDF File Entry failed tag checksum.");

            ushort tagId = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(0, 2));
            if (tagId != 261 && tagId != 266)
                throw new InvalidDataException($"Expected UDF File Entry (Tag 261 or 266), found Tag {tagId}.");

            if (!VerifyDescriptorCrc(buf))
                throw new InvalidDataException($"UDF File Entry (Tag {tagId}) failed CRC check.");

            byte fileType = buf[27];
            ushort icbFlags = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(34, 2));
            int adType = icbFlags & 0x07;
            ulong infoLength = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(56, 8));

            int baseOff = tagId == 261 ? 176 : 216;
            if (buf.Length < baseOff)
                throw new InvalidDataException($"UDF logical block size ({buf.Length}) is too small for Tag {tagId}.");

            uint lEa = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(baseOff - 8, 4));
            uint lAd = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(baseOff - 4, 4));

            if ((ulong)baseOff + lEa + lAd > (ulong)buf.Length)
                throw new InvalidDataException($"UDF File Entry EA/AD lengths ({lEa} + {lAd}) exceed block size ({buf.Length}).");

            int adStart = baseOff + (int)lEa;
            int adLength = (int)lAd;

            if (physicalOverride.HasValue && adType != 0)
                throw new InvalidDataException($"UDF Metadata File Entry must use Short Allocation Descriptors (type 0), found type {adType}.");

            if (adType == 3) // Inline data
            {
                if (infoLength > (ulong)adLength)
                    throw new InvalidDataException($"UDF inline file length ({infoLength}) exceeds allocation descriptor length ({adLength}).");
                var inline = buf.AsSpan(adStart, (int)infoLength).ToArray();
                return new UdfFileEntry(fileType, infoLength, [], inline);
            }

            if (adType == 2)
                throw new NotSupportedException("UDF Extended Allocation Descriptors (AD type 2) are not supported.");
            if (adType != 0 && adType != 1)
                throw new InvalidDataException($"Invalid UDF allocation descriptor type: {adType}.");

            int step = adType == 0 ? 8 : 16;
            var extents = new List<DataExtent>();
            var visitedAeds = new HashSet<(ushort PartRef, uint Block)>();
            int aedDepth = 0;

            byte[] currentBuf = buf;
            int currentOff = adStart;
            int currentLen = adLength;
            ushort currentPartRef = defaultPartRef ?? 0;
            bool usePhysicalOverride = physicalOverride.HasValue;

            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                if (currentLen % step != 0)
                    throw new InvalidDataException($"UDF allocation descriptors length ({currentLen}) is not a multiple of {step}.");

                bool jumpedToAed = false;
                for (int off = 0; off < currentLen; off += step)
                {
                    cancel.ThrowIfCancellationRequested();
                    var ad = currentBuf.AsSpan(currentOff + off, step);
                    uint rawLen = BinaryPrimitives.ReadUInt32LittleEndian(ad.Slice(0, 4));
                    uint extType = (rawLen >> 30) & 0x03u;
                    uint extLen = rawLen & 0x3FFFFFFFu;
                    uint extBlock = BinaryPrimitives.ReadUInt32LittleEndian(ad.Slice(4, 4));
                    ushort extPartRef = adType == 0 ? currentPartRef : BinaryPrimitives.ReadUInt16LittleEndian(ad.Slice(8, 2));

                    if (extType == 3) // Next extent of Allocation Descriptors (Tag 258)
                    {
                        if (extLen < 24 || extLen > MaxAedExtentBytes)
                            throw new InvalidDataException($"Invalid UDF Allocation Extent Descriptor length ({extLen}).");
                        if (++aedDepth > MaxAedDepth || !visitedAeds.Add((extPartRef, extBlock)))
                            throw new InvalidDataException("Cyclic or overly deep UDF Allocation Extent Descriptor chain.");

                        byte[] aedBuf;
                        if (usePhysicalOverride)
                        {
                            long aedOff = ComputePhysicalOffset(physicalOverride!.Value, extBlock, extLen);
                            aedBuf = new byte[extLen];
                            if (!TryReadExact(_iso, aedOff, aedBuf))
                                throw new InvalidDataException("Unexpected EOF reading UDF Allocation Extent Descriptor.");
                        }
                        else
                        {
                            aedBuf = ReadBytes(extPartRef, extBlock, (int)extLen, cancel);
                        }

                        if (!IsValidUdfDescriptorTag(aedBuf, expectedTagId: 258, expectedLocation: null, checkCrc: true))
                            throw new InvalidDataException("Invalid UDF Allocation Extent Descriptor (Tag 258).");

                        uint nextLAd = BinaryPrimitives.ReadUInt32LittleEndian(aedBuf.AsSpan(20, 4));
                        if (24UL + nextLAd > (ulong)aedBuf.Length)
                            throw new InvalidDataException($"UDF AED allocation descriptor length ({nextLAd}) exceeds AED extent ({aedBuf.Length}).");

                        currentBuf = aedBuf;
                        currentOff = 24;
                        currentLen = (int)nextLAd;
                        currentPartRef = extPartRef;
                        jumpedToAed = true;
                        break;
                    }

                    if (extLen == 0) continue;

                    if (extType == 0)
                    {
                        if (usePhysicalOverride)
                        {
                            long physOff = ComputePhysicalOffset(physicalOverride!.Value, extBlock, extLen);
                            if (extents.Count >= MaxExtents)
                                throw new InvalidDataException($"UDF file exceeds maximum extent count ({MaxExtents}).");
                            extents.Add(new DataExtent(physOff, extLen, IsSparse: false));
                        }
                        else
                        {
                            AppendResolvedExtents(extPartRef, extBlock, extLen, extents);
                        }
                    }
                    else
                    {
                        // Extent type 1 (allocated not recorded) or 2 (not recorded not allocated): sparse zeros.
                        if (extents.Count >= MaxExtents)
                            throw new InvalidDataException($"UDF file exceeds maximum extent count ({MaxExtents}).");
                        extents.Add(new DataExtent(0, extLen, IsSparse: true));
                    }
                }

                if (!jumpedToAed) break;
            }

            return new UdfFileEntry(fileType, infoLength, extents, null);
        }

        public byte[] ReadDirectoryData(UdfFileEntry dirFe, CancellationToken cancel)
        {
            if (dirFe.InfoLength > (ulong)MaxDirectoryBytes)
                throw new InvalidDataException($"UDF directory size ({dirFe.InfoLength} bytes) exceeds limit ({MaxDirectoryBytes} bytes).");

            int size = (int)dirFe.InfoLength;
            if (dirFe.InlineData is not null)
                return dirFe.InlineData;

            return ReadExtents(_iso, dirFe.Extents, size, "UDF directory", cancel);
        }
    }

    static List<UdfDirEntry> ReadUdfDirectory(UdfVolume volume, ushort partRef, uint block, CancellationToken cancel)
    {
        var fe = volume.ReadFileEntry(partRef, block, cancel);
        if (fe.FileType != 4)
            throw new InvalidDataException($"Expected UDF directory File Entry (FileType 4), got FileType {fe.FileType}.");

        var data = volume.ReadDirectoryData(fe, cancel);
        var entries = new List<UdfDirEntry>();
        int pos = 0;

        while (pos < data.Length)
        {
            cancel.ThrowIfCancellationRequested();
            if (data.Length - pos < 38)
                throw new InvalidDataException("Truncated UDF File Identifier Descriptor (Tag 257).");

            var hdr = data.AsSpan(pos);
            if (!VerifyTagChecksum(hdr.Slice(0, 16)))
                throw new InvalidDataException("UDF File Identifier Descriptor failed tag checksum.");
            ushort tagId = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(0, 2));
            if (tagId != 257)
                throw new InvalidDataException($"Expected UDF File Identifier Descriptor (Tag 257), found Tag {tagId}.");

            byte characteristics = hdr[18];
            byte lFi = hdr[19];
            uint icbBlock = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(24, 4));
            ushort icbPartRef = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(28, 2));
            ushort lIu = BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(36, 2));

            int unpaddedLen = 38 + lIu + lFi;
            if (unpaddedLen > data.Length - pos)
                throw new InvalidDataException("UDF File Identifier Descriptor length exceeds directory stream bounds.");

            int paddedLen = (unpaddedLen + 3) & ~3;
            int fidAvailable = Math.Min(paddedLen, data.Length - pos);
            if (!VerifyDescriptorCrc(hdr.Slice(0, fidAvailable)))
                throw new InvalidDataException("UDF File Identifier Descriptor failed CRC check.");

            bool isDeleted = (characteristics & 0x04) != 0;
            bool isParent = (characteristics & 0x08) != 0;
            if (!isDeleted && !isParent)
            {
                string name = DecodeOstaCompressedUnicode(hdr.Slice(38 + lIu, lFi));
                if (name.Length > 0)
                    entries.Add(new UdfDirEntry(name, (characteristics & 0x02) != 0, icbPartRef, icbBlock));
            }

            pos += fidAvailable;
        }

        return entries;
    }

    internal static string DecodeOstaCompressedUnicode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return "";
        byte compId = bytes[0];
        var payload = bytes[1..];
        return compId switch
        {
            8 => Encoding.Latin1.GetString(payload),
            16 => (payload.Length & 1) == 0
                ? Encoding.BigEndianUnicode.GetString(payload)
                : throw new InvalidDataException("Truncated UTF-16BE OSTA Compressed Unicode filename."),
            254 or 255 => "",
            _ => throw new InvalidDataException($"Unsupported OSTA Compressed Unicode compression ID: {compId}.")
        };
    }

    // ------------------------------------------------------------------------
    // ISO9660 + Joliet (ECMA-119) fallback
    // ------------------------------------------------------------------------

    readonly record struct Iso9660Volume(int BlockSize, ulong RootLba, uint RootSize, bool IsJoliet);
    sealed record Iso9660Entry(string Name, bool IsDirectory, bool IsInterleaved, ulong TotalLength, List<DataExtent> Extents);

    static bool TryReadIso9660Volumes(Stream iso, out Iso9660Volume? pvd, out Iso9660Volume? joliet, CancellationToken cancel)
    {
        pvd = null;
        joliet = null;

        var buf = new byte[SectorSize];
        for (int i = 0; i < MaxIsoVolumeDescriptors; i++)
        {
            cancel.ThrowIfCancellationRequested();
            long offset = (16L + i) * SectorSize;
            if (offset + SectorSize > iso.Length) break;
            if (!TryReadExact(iso, offset, buf)) break;

            if (buf[1] != (byte)'C' || buf[2] != (byte)'D' || buf[3] != (byte)'0' || buf[4] != (byte)'0' || buf[5] != (byte)'1')
                break;

            byte type = buf[0];
            if (type == 255) break;

            if (type == 1 && pvd is null)
            {
                pvd = ParseIsoVolumeDescriptor(buf, isJoliet: false);
            }
            else if (type == 2 && joliet is null && IsJolietEscape(buf.AsSpan(88, 32)))
            {
                joliet = ParseIsoVolumeDescriptor(buf, isJoliet: true);
            }
        }

        return pvd is not null || joliet is not null;
    }

    static bool IsJolietEscape(ReadOnlySpan<byte> escape)
    {
        // Joliet UCS-2 Level 1 (%/@), Level 2 (%/C), or Level 3 (%/E)
        return escape.Length >= 3 &&
               escape[0] == 0x25 &&
               escape[1] == 0x2F &&
               (escape[2] == 0x40 || escape[2] == 0x43 || escape[2] == 0x45);
    }

    static Iso9660Volume ParseIsoVolumeDescriptor(ReadOnlySpan<byte> buf, bool isJoliet)
    {
        ushort blockSize = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(128, 2));
        if (!IsValidBlockSize(blockSize))
            throw new InvalidDataException($"Invalid ISO9660 logical block size: {blockSize}.");

        var rootRec = buf.Slice(156, 34);
        if (rootRec[0] < 34)
            throw new InvalidDataException("Invalid ISO9660 root directory record.");
        if (rootRec[26] != 0 || rootRec[27] != 0)
            throw new NotSupportedException("ISO9660 interleaved root directory is not supported.");

        byte earLen = rootRec[1];
        uint lba = BinaryPrimitives.ReadUInt32LittleEndian(rootRec.Slice(2, 4));
        uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(rootRec.Slice(10, 4));
        return new Iso9660Volume(blockSize, (ulong)lba + earLen, dataLen, isJoliet);
    }

    static LocatedImage LocateInIso9660(Stream iso, Iso9660Volume? pvd, Iso9660Volume? joliet, CancellationToken cancel)
    {
        if (joliet is not null)
        {
            var found = TryLocateInIsoVolume(iso, joliet.Value, cancel);
            if (found is not null) return found;
        }
        if (pvd is not null)
        {
            var found = TryLocateInIsoVolume(iso, pvd.Value, cancel);
            if (found is not null) return found;
        }
        throw new FileNotFoundException(@"Could not find 'sources\install.wim' or 'sources\install.esd' in the ISO9660 image.");
    }

    static LocatedImage? TryLocateInIsoVolume(Stream iso, Iso9660Volume vol, CancellationToken cancel)
    {
        var rootExtents = new List<DataExtent>
        {
            MakeCheckedExtent(iso.Length, vol.BlockSize, vol.RootLba, vol.RootSize)
        };
        var rootEntries = ReadIso9660Directory(iso, vol, rootExtents, vol.RootSize, cancel);

        Iso9660Entry? sources = null;
        foreach (var entry in rootEntries)
        {
            if (entry.IsDirectory && string.Equals(entry.Name, "sources", StringComparison.OrdinalIgnoreCase))
            {
                sources = entry;
                break;
            }
        }
        if (sources is null) return null;
        if (sources.IsInterleaved)
            throw new NotSupportedException("ISO9660 interleaved 'sources' directory is not supported.");

        var sourceEntries = ReadIso9660Directory(iso, vol, sources.Extents, sources.TotalLength, cancel);
        Iso9660Entry? wim = null;
        Iso9660Entry? esd = null;
        foreach (var entry in sourceEntries)
        {
            if (entry.IsDirectory) continue;
            if (wim is null && string.Equals(entry.Name, "install.wim", StringComparison.OrdinalIgnoreCase))
                wim = entry;
            else if (esd is null && string.Equals(entry.Name, "install.esd", StringComparison.OrdinalIgnoreCase))
                esd = entry;
        }

        var target = wim ?? esd;
        if (target is null) return null;

        string canonicalName = wim is not null ? "install.wim" : "install.esd";
        if (target.IsInterleaved)
            throw new NotSupportedException($"ISO9660 interleaved file 'sources\\{canonicalName}' is not supported.");

        ValidateLocatedFileSize(iso.Length, target.TotalLength, target.Extents, null, canonicalName);
        return new LocatedImage(canonicalName, target.TotalLength, target.Extents);
    }

    static List<Iso9660Entry> ReadIso9660Directory(
        Stream iso,
        Iso9660Volume vol,
        List<DataExtent> dirExtents,
        ulong dirTotalLen,
        CancellationToken cancel)
    {
        if (dirTotalLen > (ulong)MaxDirectoryBytes)
            throw new InvalidDataException($"ISO9660 directory size ({dirTotalLen} bytes) exceeds limit ({MaxDirectoryBytes} bytes).");

        var data = ReadExtents(iso, dirExtents, (int)dirTotalLen, "ISO9660 directory", cancel);

        var entries = new List<Iso9660Entry>();
        string? pendingName = null;
        bool pendingIsDir = false;
        bool pendingInterleaved = false;
        ulong pendingTotal = 0;
        List<DataExtent>? pendingExtents = null;

        int pos = 0;
        while (pos < data.Length)
        {
            cancel.ThrowIfCancellationRequested();
            byte recLen = data[pos];
            if (recLen == 0)
            {
                pos = ((pos / vol.BlockSize) + 1) * vol.BlockSize;
                continue;
            }
            if (recLen < 34 || pos + recLen > data.Length)
                throw new InvalidDataException("Malformed ISO9660 directory record length.");

            var rec = data.AsSpan(pos, recLen);
            pos += recLen;

            byte earLen = rec[1];
            uint lba = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(2, 4));
            uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(10, 4));
            byte flags = rec[25];
            bool interleaved = rec[26] != 0 || rec[27] != 0;
            byte idLen = rec[32];
            if (33 + idLen > recLen)
                throw new InvalidDataException("ISO9660 directory record identifier exceeds record length.");

            var idBytes = rec.Slice(33, idLen);
            if (idLen == 1 && (idBytes[0] == 0x00 || idBytes[0] == 0x01))
                continue; // '.' and '..'
            if ((flags & 0x04) != 0)
                continue; // Skip Associated File records (matches Windows CDFS)

            string rawName = vol.IsJoliet
                ? ((idBytes.Length & 1) == 0 ? Encoding.BigEndianUnicode.GetString(idBytes) : throw new InvalidDataException("Truncated Joliet UTF-16BE filename."))
                : Encoding.Latin1.GetString(idBytes);
            string name = NormalizeIso9660Name(rawName);
            bool isDir = (flags & 0x02) != 0;
            bool hasMoreExtents = (flags & 0x80) != 0;

            var ext = interleaved ? default : MakeCheckedExtent(iso.Length, vol.BlockSize, (ulong)lba + earLen, dataLen);

            if (pendingExtents is not null)
            {
                if (!string.Equals(pendingName, name, StringComparison.OrdinalIgnoreCase) || pendingIsDir != isDir)
                    throw new InvalidDataException($"Unterminated ISO9660 multi-extent entry '{pendingName}'.");
                if (pendingExtents.Count >= MaxExtents)
                    throw new InvalidDataException($"ISO9660 file '{name}' exceeds maximum extent count ({MaxExtents}).");
                pendingExtents.Add(ext);
                pendingInterleaved |= interleaved;
                if (ulong.MaxValue - pendingTotal < dataLen)
                    throw new InvalidDataException($"ISO9660 file '{name}' total length overflows.");
                pendingTotal += dataLen;

                if (!hasMoreExtents)
                {
                    entries.Add(new Iso9660Entry(pendingName!, pendingIsDir, pendingInterleaved, pendingTotal, pendingExtents));
                    pendingName = null;
                    pendingExtents = null;
                    pendingInterleaved = false;
                    pendingTotal = 0;
                }
            }
            else if (hasMoreExtents)
            {
                pendingName = name;
                pendingIsDir = isDir;
                pendingInterleaved = interleaved;
                pendingTotal = dataLen;
                pendingExtents = [ext];
            }
            else
            {
                entries.Add(new Iso9660Entry(name, isDir, interleaved, dataLen, [ext]));
            }
        }

        if (pendingExtents is not null)
            throw new InvalidDataException($"Unterminated ISO9660 multi-extent entry '{pendingName}'.");

        return entries;
    }

    static string NormalizeIso9660Name(string raw)
    {
        int semi = raw.IndexOf(';');
        if (semi >= 0) raw = raw[..semi];
        if (raw.EndsWith('.')) raw = raw[..^1];
        return raw;
    }

    static DataExtent MakeCheckedExtent(long isoLength, int blockSize, ulong lba, uint dataLen)
    {
        if (lba > (ulong)(long.MaxValue / blockSize))
            throw new InvalidDataException($"ISO9660 LBA {lba} overflows stream offset.");
        long offset = (long)(lba * (ulong)blockSize);
        if (offset < 0 || offset > isoLength || dataLen > isoLength - offset)
            throw new InvalidDataException($"ISO9660 extent at LBA {lba} (length {dataLen}) exceeds ISO size ({isoLength}).");
        return new DataExtent(offset, dataLen, IsSparse: false);
    }

    // ------------------------------------------------------------------------
    // Helpers & Descriptor Tag Verification
    // ------------------------------------------------------------------------

    static void ValidateLocatedFileSize(long isoLength, ulong fileSize, List<DataExtent> extents, byte[]? inlineData, string fileName)
    {
        if (fileSize == 0)
            throw new InvalidDataException($"ISO file 'sources\\{fileName}' is empty.");
        if (fileSize > (ulong)isoLength)
            throw new InvalidDataException($"ISO file 'sources\\{fileName}' declares size {fileSize} bytes, which exceeds ISO size ({isoLength} bytes).");

        if (inlineData is not null)
        {
            if ((ulong)inlineData.Length < fileSize)
                throw new InvalidDataException($"ISO inline file 'sources\\{fileName}' data is shorter than declared size.");
            return;
        }

        ulong covered = 0;
        foreach (var ext in extents)
        {
            if (ext.Length < 0)
                throw new InvalidDataException("Negative extent length.");
            if (!ext.IsSparse && (ext.Offset < 0 || ext.Offset > isoLength || ext.Length > isoLength - ext.Offset))
                throw new InvalidDataException($"ISO extent at offset {ext.Offset} (length {ext.Length}) exceeds ISO size ({isoLength}).");
            ulong extLen = (ulong)ext.Length;
            if (ulong.MaxValue - covered < extLen)
                throw new InvalidDataException($"ISO file 'sources\\{fileName}' total extent size overflows.");
            covered += extLen;
        }

        if (covered < fileSize)
            throw new InvalidDataException($"ISO file 'sources\\{fileName}' extents cover only {covered} bytes of declared {fileSize} bytes.");
    }

    static bool IsValidBlockSize(uint blockSize) =>
        blockSize >= MinBlockSize && blockSize <= MaxBlockSize && (blockSize & (blockSize - 1)) == 0;

    static bool IsValidUdfDescriptorTag(ReadOnlySpan<byte> buf, ushort expectedTagId, uint? expectedLocation, bool checkCrc)
    {
        if (buf.Length < 16) return false;
        ushort tagId = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(0, 2));
        if (tagId != expectedTagId) return false;
        if (!VerifyTagChecksum(buf.Slice(0, 16))) return false;
        if (expectedLocation.HasValue)
        {
            uint loc = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(12, 4));
            if (loc != expectedLocation.Value) return false;
        }
        return !checkCrc || VerifyDescriptorCrc(buf);
    }

    internal static bool VerifyTagChecksum(ReadOnlySpan<byte> tag)
    {
        if (tag.Length < 16) return false;
        int sum = 0;
        for (int i = 0; i < 16; i++)
        {
            if (i == 4) continue;
            sum += tag[i];
        }
        return (byte)(sum & 0xFF) == tag[4];
    }

    internal static bool VerifyDescriptorCrc(ReadOnlySpan<byte> descriptor)
    {
        if (descriptor.Length < 16) return false;
        ushort crcLen = BinaryPrimitives.ReadUInt16LittleEndian(descriptor.Slice(10, 2));
        if (crcLen == 0) return true;
        if (16 + crcLen > descriptor.Length) return false;
        ushort expected = BinaryPrimitives.ReadUInt16LittleEndian(descriptor.Slice(8, 2));
        return ComputeUdfCrc(descriptor.Slice(16, crcLen)) == expected;
    }

    internal static ushort ComputeUdfCrc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        for (int i = 0; i < data.Length; i++)
        {
            crc = (ushort)((crc << 8) ^ UdfCrcTable[((crc >> 8) ^ data[i]) & 0xFF]);
        }
        return crc;
    }

    static ushort[] BuildUdfCrcTable()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            ushort c = (ushort)(i << 8);
            for (int bit = 0; bit < 8; bit++)
                c = (c & 0x8000) != 0 ? (ushort)((c << 1) ^ 0x1021) : (ushort)(c << 1);
            table[i] = c;
        }
        return table;
    }

    static byte[] ReadExtents(Stream iso, List<DataExtent> extents, int size, string label, CancellationToken cancel)
    {
        var data = new byte[size];
        int pos = 0;
        foreach (var ext in extents)
        {
            cancel.ThrowIfCancellationRequested();
            if (pos >= size) break;
            int chunk = (int)Math.Min(ext.Length, size - pos);
            if (ext.IsSparse)
            {
                data.AsSpan(pos, chunk).Clear();
            }
            else
            {
                if (!TryReadExact(iso, ext.Offset, data.AsSpan(pos, chunk)))
                    throw new InvalidDataException($"Unexpected EOF while reading {label}.");
            }
            pos += chunk;
        }

        if (pos < size)
            throw new InvalidDataException($"{label} extents ended {size - pos} bytes short of declared size ({size}).");

        return data;
    }

    static bool TryReadExact(Stream stream, long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > stream.Length || buffer.Length > stream.Length - offset)
            return false;
        stream.Seek(offset, SeekOrigin.Begin);
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer.Slice(total));
            if (n == 0) return false;
            total += n;
        }
        return true;
    }

    internal static string FormatSize(ulong bytes)
    {
        if (bytes >= (1UL << 30)) return $"{bytes / (double)(1UL << 30):F1} GB";
        if (bytes >= (1UL << 20)) return $"{bytes / (double)(1UL << 20):F1} MB";
        if (bytes >= 1024UL) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }
}
