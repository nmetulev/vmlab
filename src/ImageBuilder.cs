using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Vmlab;

// Builds and atomically commits base images inside the vmlab service (vmlab image add).
// Enforces the security boundary between callers and LocalSystem:
// - --eval downloads Microsoft's HTTPS ISO and checks Microsoft's published SHA-256 (allowed for non-admin on single-user PCs).
// - --source requires an elevated administrator on all PCs, opens the file under caller impersonation with handle
//   verification against links/TOCTOU, and stages it into admin-only storage before build-image.ps1 touches it.
// - --provision is read and validated under the caller's token in the CLI (<= 1 MB) and sent over the pipe; on shared
//   multi-user PCs, --provision and creating/assigning the default image require an elevated administrator.
// - Replacing an existing image requires --force, owner/admin authorization, and never lets a non-admin delete another
//   user's VMs.
static partial class ImageBuilder
{
    public const int MaxProvisionBytes = 1 * 1024 * 1024; // 1 MB

    static readonly string[] ProvisionExtensions = [".dsc.yaml", ".ps1", ".winget", ".yaml"];
    static readonly string[] SourceExtensions = [".iso", ".vhdx"];

    internal sealed record ValidatedProvision(string FullPath, string Extension);
    internal sealed record ProvisionPayload(string FileName, string Extension, string ContentBase64);
    internal sealed record VmOwnerInfo(Guid Id, string Name, string? OwnerSid);
    internal sealed record ImageAddResult(string ImageName, bool IsDefault, string? EvalExpires, bool Replaced);

    static string MatchExtension(string path, string flag, string[] allowed, string expectedHint)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException($"{flag} needs a file path");
        var fileName = Path.GetFileName(path.TrimEnd('\\', '/'));
        if (fileName.Contains(':'))
            throw new ArgumentException($"invalid {flag} file name '{fileName}'");
        foreach (var ext in allowed)
        {
            if (fileName.Length > ext.Length && fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return ext;
        }
        throw new ArgumentException($"unsupported {flag} file type '{(fileName.Length > 0 ? fileName : path)}': {expectedHint}");
    }

    internal static string ProvisionExtension(string path, string flag = "--provision") =>
        MatchExtension(path, flag, ProvisionExtensions, "use .ps1, .dsc.yaml, .winget, or .yaml");

    internal static string SourceExtension(string path) =>
        MatchExtension(path, "--source", SourceExtensions, "use a .iso or .vhdx file");

    internal static ValidatedProvision ValidateProvisionFile(string path, string flag = "--provision")
    {
        var ext = ProvisionExtension(path, flag);
        var full = ValidateLocalFile(path, flag);
        return new ValidatedProvision(full, ext);
    }

    internal static string ValidateLocalSourceSyntax(string path)
    {
        _ = SourceExtension(path);
        return ValidateLocalPathSyntax(path, "--source");
    }

    internal static string ValidateLocalSourcePath(string path)
    {
        _ = SourceExtension(path);
        return ValidateLocalFile(path, "--source");
    }

    static string ValidateLocalPathSyntax(string path, string flag)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException($"{flag} needs a file path");
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException($"{flag} must be a local file path (UNC and device paths are not supported): {path}");
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) { throw new ArgumentException($"invalid {flag} path '{path}': {e.Message}", e); }
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\')
            throw new ArgumentException($"{flag} must be a local file path: {path}");
        if (full.IndexOf(':', 2) >= 0)
            throw new ArgumentException($"invalid {flag} path '{path}'");
        if (full.TrimEnd('\\', '/').Length != full.Length)
            throw new ArgumentException($"{flag} must be a file, not a directory: {path}");
        return full;
    }

    internal static string ValidateLocalFile(string path, string flag)
    {
        var full = ValidateLocalPathSyntax(path, flag);
        FileAttributes attr;
        try { attr = File.GetAttributes(full); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new FileNotFoundException($"{flag} file not found: {path}");
        }
        // Check LinkTarget rather than raw FileAttributes.ReparsePoint so OneDrive and CompactOS files work while
        // symlinks and directory junctions are rejected.
        FileSystemInfo leafInfo = attr.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(full) : new FileInfo(full);
        if (leafInfo.LinkTarget is not null)
            throw new ArgumentException($"{flag} cannot use a link: {path}");
        if (attr.HasFlag(FileAttributes.Directory))
            throw new ArgumentException($"{flag} must be a file, not a directory: {path}");
        var root = Path.GetPathRoot(full)?.TrimEnd('\\', '/') ?? "";
        for (var cur = Path.GetDirectoryName(full)?.TrimEnd('\\', '/');
             !string.IsNullOrEmpty(cur) && cur.Length > root.Length;
             cur = Path.GetDirectoryName(cur)?.TrimEnd('\\', '/'))
        {
            var di = new DirectoryInfo(cur);
            if (di.LinkTarget is not null)
                throw new ArgumentException($"{flag} path cannot go through a link ({cur})");
        }
        return full;
    }

    internal static SafeFileHandle OpenVerifiedHandle(string path, string full, string flag)
    {
        var handle = CreateFileW(full, GENERIC_READ, FILE_SHARE_READ, 0, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, 0);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (err is 2 or 3) throw new FileNotFoundException($"{flag} file not found: {path}");
            if (err == 5) throw new UnauthorizedAccessException($"you don't have permission to read {flag} file: {path}");
            throw new IOException($"could not open {flag} file '{path}' (error {err})");
        }
        try
        {
            if (GetFileType(handle) != FILE_TYPE_DISK)
                throw new ArgumentException($"{flag} must be a regular local disk file: {path}");
            if (!GetFileInformationByHandle(handle, out var info))
                throw new IOException($"could not inspect {flag} file '{path}' (error {Marshal.GetLastWin32Error()})");
            if ((info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                throw new ArgumentException($"{flag} must be a file, not a directory: {path}");
            // Verify the open handle's resolved final path matches the validated long path so swapped symlinks/junctions
            // cannot redirect reads (TOCTOU) while still allowing OneDrive/CompactOS files and 8.3 short paths.
            var finalPath = GetFinalPath(handle, flag);
            var expectedLong = GetLongPath(full);
            if (!string.Equals(finalPath, expectedLong, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"{flag} cannot use a link or redirected path: {path}");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static byte[] ReadBoundedBytes(Stream src, string path, string label, int maxBytes)
    {
        if (src.CanSeek && src.Length > maxBytes)
            throw new ArgumentException($"{label} is too large ({src.Length / 1024} KB; max {maxBytes / 1024} KB): {path}");
        using var ms = new MemoryStream(src.CanSeek ? (int)Math.Min(src.Length, maxBytes) : 4096);
        var buf = new byte[16384];
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            if (ms.Length + n > maxBytes)
                throw new ArgumentException($"{label} is too large (max {maxBytes / 1024} KB): {path}");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    // Runs in the CLI under the user's own token: validates, opens handle-verified, enforces size cap, and encodes
    // bytes so LocalSystem never opens a user-supplied --provision path.
    internal static ProvisionPayload ReadProvisionFile(string path, int maxBytes = MaxProvisionBytes, string flag = "--provision")
    {
        var validated = ValidateProvisionFile(path, flag);
        using var handle = OpenVerifiedHandle(path, validated.FullPath, flag);
        using var src = new FileStream(handle, FileAccess.Read);
        var bytes = ReadBoundedBytes(src, path, $"{flag} file", maxBytes);
        return new ProvisionPayload(Path.GetFileName(validated.FullPath), validated.Extension, Convert.ToBase64String(bytes));
    }

    internal static void AttachProvision(JsonObject req, string path, Func<string, ProvisionPayload>? readProvision = null, string flag = "--provision")
    {
        var payload = (readProvision ?? (p => ReadProvisionFile(p, flag: flag)))(path);
        req["provisionName"] = payload.FileName;
        req["provisionExt"] = payload.Extension;
        req["provisionContentBase64"] = payload.ContentBase64;
    }

    // Runs in the service (LocalSystem): re-validates extension, leaf name, and size cap before writing into admin-only workDir.
    internal static string StageProvisionPayload(string fileName, string extension, string contentBase64, string workDir, int maxBytes = MaxProvisionBytes)
    {
        if (string.IsNullOrWhiteSpace(extension))
            throw new ArgumentException("missing --provision extension");
        var normalizedExt = ProvisionExtensions.FirstOrDefault(e => e.Equals(extension, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"unsupported --provision file type '{extension}': use .ps1, .dsc.yaml, .winget, or .yaml");
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName != Path.GetFileName(fileName)
            || fileName.IndexOfAny(['\\', '/', ':', '\0', '\r', '\n']) >= 0
            || fileName.Contains("..")
            || !fileName.EndsWith(normalizedExt, StringComparison.OrdinalIgnoreCase)
            || fileName.Length <= normalizedExt.Length)
            throw new ArgumentException($"invalid --provision file name '{fileName}'");
        if (contentBase64 is null)
            throw new ArgumentException("missing --provision content");
        if (contentBase64.Length > ((maxBytes + 2) / 3) * 4 + 4)
            throw new ArgumentException($"--provision file is too large (max {maxBytes / 1024} KB)");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(contentBase64); }
        catch (FormatException) { throw new ArgumentException("invalid --provision content encoding"); }
        if (bytes.Length > maxBytes)
            throw new ArgumentException($"--provision file is too large (max {maxBytes / 1024} KB)");

        Directory.CreateDirectory(workDir);
        var staged = Path.Combine(workDir, "provision" + normalizedExt);
        File.WriteAllBytes(staged, bytes);
        return staged;
    }

    internal static (FileStream Stream, string FileName, string Extension) OpenVerifiedSourceStream(string path)
    {
        var ext = SourceExtension(path);
        var full = ValidateLocalFile(path, "--source");
        var handle = OpenVerifiedHandle(path, full, "--source");
        return (new FileStream(handle, FileAccess.Read), Path.GetFileName(full), ext);
    }

    internal static string CopySourceStream(
        Stream src,
        long totalBytes,
        string dstPath,
        string label,
        bool isIso,
        Action<string>? progress,
        CancellationToken cancel,
        long? freeSpaceOverride = null)
    {
        var dir = Path.GetDirectoryName(dstPath)!;
        Directory.CreateDirectory(dir);
        // ISO: staged ISO + ~45 GB for applying Windows and building. VHDX: staged directly to build target + 25 GB headroom.
        long needed = totalBytes + (isIso ? 45L << 30 : 25L << 30);
        long free = freeSpaceOverride ?? new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace;
        if (free < needed)
            throw new IOException($"building from {label} ({totalBytes / (double)(1L << 30):N1} GB) needs about {needed / (double)(1L << 30):N0} GB free on {Path.GetPathRoot(Path.GetFullPath(dir))}");

        progress?.Invoke($"Staging {label} ({totalBytes / (double)(1L << 30):N1} GB)");
        try
        {
            using var dst = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var buf = new byte[1 << 20];
            long done = 0;
            int n, shown = 0;
            var sw = Stopwatch.StartNew();
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                dst.Write(buf, 0, n);
                done += n;
                if (totalBytes >= (100L << 20) && done * 10 / totalBytes > shown)
                    progress?.Invoke($"  {++shown * 10}% ({done / Math.Max(1, sw.Elapsed.TotalSeconds) / (1 << 20):N0} MB/s)");
            }
            return dstPath;
        }
        catch
        {
            Setup.TryDelete(dstPath);
            throw;
        }
    }

    internal static string StageSourceAsClient(
        NamedPipeServerStream pipe,
        string sourcePath,
        string isoStageDir,
        string vhdxDirectTarget,
        Action<string>? progress,
        CancellationToken cancel,
        long? freeSpaceOverride = null)
    {
        _ = ValidateLocalSourceSyntax(sourcePath);
        FileStream? src = null;
        string fileName = "", ext = "";
        pipe.RunAsClient(() =>
        {
            var opened = OpenVerifiedSourceStream(sourcePath);
            src = opened.Stream;
            fileName = opened.FileName;
            ext = opened.Extension;
        });
        using (src!)
        {
            bool isIso = ext.Equals(".iso", StringComparison.OrdinalIgnoreCase);
            var staged = isIso ? Path.Combine(isoStageDir, "source.iso") : vhdxDirectTarget;
            return CopySourceStream(src!, src!.Length, staged, fileName, isIso, progress, cancel, freeSpaceOverride);
        }
    }

    // True only when config has a single allowlisted SID and it is this exact user (never a Windows group SID).
    internal static bool IsSingleUserForCaller(Config cfg, string callerSid) =>
        !string.IsNullOrEmpty(callerSid)
        && cfg.AllowedSids.Count == 1
        && string.Equals(cfg.AllowedSids[0], callerSid, StringComparison.OrdinalIgnoreCase);

    internal static void AuthorizeImageAdd(
        Config cfg,
        bool eval,
        bool hasSource,
        string imageName,
        bool force,
        string callerSid,
        bool isAdmin,
        bool hasProvision = false,
        Architecture? osArch = null,
        Func<string, bool>? fileExists = null,
        Func<string, VmOwnerInfo[]?>? getDependentVms = null)
    {
        if (!Config.ValidName(imageName))
            throw new ArgumentException("image names are 2-40 letters, digits, '.', '_' or '-'");
        if (eval && hasSource)
            throw new ArgumentException("use either --eval or --source, not both");
        if (!eval && !hasSource)
            throw new ArgumentException("specify --eval or --source <windows.iso | windows.vhdx>");
        if (eval && (osArch ?? RuntimeInformation.OSArchitecture) != Architecture.X64)
            throw new ArgumentException("Microsoft's evaluation of Windows 11 Enterprise is only for x64 PCs. On an Arm PC, use an Arm64 ISO with --source; see 'Where to get a Windows image' in docs/setup.md.");
        if (hasSource && !isAdmin)
            throw new UnauthorizedAccessException("building an image from a local --source file requires an elevated administrator terminal. Open an Administrator terminal and run the command again, or use --eval (x64, no admin needed).");
        if (!isAdmin && !IsSingleUserForCaller(cfg, callerSid))
        {
            if (hasProvision)
                throw new UnauthorizedAccessException("on a shared multi-user PC, building an image with --provision requires an elevated administrator terminal.");
            if (cfg.Images.Count == 0)
                throw new UnauthorizedAccessException("on a shared multi-user PC, creating the first (default) base image requires an elevated administrator terminal.");
            if (string.Equals(imageName, cfg.DefaultImage, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("on a shared multi-user PC, creating or replacing the machine-wide default image requires an elevated administrator terminal. Specify a custom --name or run from an Administrator terminal.");
        }
        if (cfg.Images.TryGetValue(imageName, out var existing))
        {
            if (!CanModifyImage(cfg, existing, callerSid, isAdmin))
                throw new UnauthorizedAccessException($"image '{imageName}' belongs to another user; only its owner or an elevated administrator can replace it");
            bool diskFileExists = (fileExists ?? File.Exists)(existing.Path);
            if (!force && diskFileExists)
            {
                VmOwnerInfo[]? dependentVms = null;
                if (getDependentVms is not null)
                {
                    try { dependentVms = getDependentVms(existing.File); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { dependentVms = null; }
                }
                throw new InvalidOperationException(
                    dependentVms is not null
                        ? FormatImageAlreadyExistsError(imageName, dependentVms, callerSid, isAdmin)
                        : $"image '{imageName}' already exists. Pass --force to replace it (this deletes any VMs made from it).");
            }
        }
    }

    internal static bool IsCallerOwnedVm(VmOwnerInfo vm, string callerSid, bool isAdmin) =>
        isAdmin
        || (!string.IsNullOrEmpty(vm.OwnerSid) && string.Equals(vm.OwnerSid, callerSid, StringComparison.OrdinalIgnoreCase));

    internal static string FormatImageAlreadyExistsError(string imageName, VmOwnerInfo[] dependentVms, string callerSid, bool isAdmin)
    {
        if (dependentVms.Length == 0)
            return $"image '{imageName}' already exists (no VMs use it). Pass --force to replace it.";

        var visible = dependentVms
            .Where(v => IsCallerOwnedVm(v, callerSid, isAdmin))
            .Select(v => v.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        int otherCount = dependentVms.Length - visible.Length;
        if (otherCount == 0)
        {
            return visible.Length == 1
                ? $"image '{imageName}' already exists. Pass --force to replace it (this deletes 1 VM made from it: {visible[0]})."
                : $"image '{imageName}' already exists. Pass --force to replace it (this deletes {visible.Length} VMs made from it: {string.Join(", ", visible)}).";
        }

        var otherLabel = otherCount == 1 ? "1 VM owned by another user" : $"{otherCount} VMs owned by other users";
        var askClause = otherCount == 1 ? "Ask them to delete their VM" : "Ask them to delete their VMs";
        if (visible.Length == 0)
            return $"image '{imageName}' already exists and is used by {otherLabel}. {askClause}, or run as an elevated administrator with --force to delete {(otherCount == 1 ? "it" : "them")} and replace the image.";

        var visibleLabel = visible.Length == 1 ? $"your VM ({visible[0]})" : $"your {visible.Length} VMs ({string.Join(", ", visible)})";
        return $"image '{imageName}' already exists and is used by {visibleLabel} plus {otherLabel}. {askClause}, or run as an elevated administrator with --force to delete them and replace the image.";
    }

    internal static bool CanModifyImage(Config cfg, ImageInfo existing, string callerSid, bool isAdmin) =>
        isAdmin
        || string.Equals(existing.Owner, callerSid, StringComparison.OrdinalIgnoreCase)
        || (string.IsNullOrEmpty(existing.Owner) && IsSingleUserForCaller(cfg, callerSid));

    internal static void AuthorizeVmDeletionForReplace(string imageName, VmOwnerInfo[] vms, bool force, string callerSid, bool isAdmin, bool existingFileMissing = false)
    {
        if (vms.Length == 0 && (force || existingFileMissing)) return;
        if (!isAdmin)
        {
            int otherUsers = vms.Count(v => !IsCallerOwnedVm(v, callerSid, isAdmin: false));
            if (otherUsers > 0)
                throw new UnauthorizedAccessException($"cannot replace image '{imageName}': it is used by {otherUsers} VM(s) belonging to another user. Ask them to delete their VMs or run as an elevated administrator with --force.");
        }
        if (!force)
        {
            if (existingFileMissing)
            {
                var vmList = string.Join(", ", vms.Select(v => v.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                throw new InvalidOperationException(
                    $"image '{imageName}' is missing its disk file, but {vms.Length} VM(s) still reference it ({vmList}). Delete them first (vmlab rm), or run again with --force to delete those VMs and rebuild the image.");
            }
            throw new InvalidOperationException(FormatImageAlreadyExistsError(imageName, vms, callerSid, isAdmin));
        }
    }

    internal static string ResolveBuildImageInput(
        string image,
        string workDir,
        Action<string> log,
        CancellationToken cancel = default,
        long reserveFreeBytes = 0)
    {
        if (!image.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            return image;
        try
        {
            return IsoReader.ExtractInstallImage(image, workDir, log, cancel, reserveFreeBytes);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidDataException)
        {
            log($"Couldn't read the ISO directly ({e.Message}); falling back to Windows ISO mount");
            return image;
        }
    }

    internal static string BuildImageArgs(
        string scriptPath,
        string imagePath,
        string outPath,
        string passwordFile,
        string? provisionPath = null,
        string? provisionName = null,
        string? buildVmName = null,
        string? hiveSuffix = null,
        bool allowImageBcdboot = false,
        bool deleteExtractedSource = false)
    {
        List<string> args = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath,
            "-Image", Path.GetFullPath(imagePath), "-Out", outPath, "-PasswordFile", passwordFile];
        if (provisionPath is not null)
        {
            args.Add("-Provision");
            args.Add(provisionPath);
            if (!string.IsNullOrWhiteSpace(provisionName))
            {
                args.Add("-ProvisionName");
                args.Add(provisionName);
            }
        }
        if (!string.IsNullOrWhiteSpace(buildVmName))
        {
            args.Add("-BuildVmName");
            args.Add(buildVmName);
        }
        if (!string.IsNullOrWhiteSpace(hiveSuffix))
        {
            args.Add("-HiveSuffix");
            args.Add(hiveSuffix);
        }
        if (allowImageBcdboot)
            args.Add("-AllowImageBcdboot");
        if (deleteExtractedSource)
            args.Add("-DeleteExtractedSource");
        return string.Join(" ", args.Select(Setup.Quote));
    }

    internal static VmOwnerInfo[] ParseVmOwnerLines(IEnumerable<string> lines)
    {
        var list = new List<VmOwnerInfo>();
        foreach (var line in lines)
        {
            int first = line.IndexOf('|');
            if (first <= 0 || !Guid.TryParse(line[..first], out var id)) continue;
            int second = line.IndexOf('|', first + 1);
            string name = second > first ? line[(first + 1)..second] : line[(first + 1)..];
            string notes = second > first ? line[(second + 1)..] : "";
            string? ownerSid = null;
            if (notes.StartsWith("vmlab;", StringComparison.OrdinalIgnoreCase) && notes.Length > 6)
                ownerSid = notes[6..].Trim();
            else if (notes.StartsWith("vmlab-provisioning;", StringComparison.OrdinalIgnoreCase) && notes.Length > 19)
                ownerSid = notes[19..].Trim();
            if (string.IsNullOrEmpty(ownerSid)) ownerSid = null;
            list.Add(new VmOwnerInfo(id, name, ownerSid));
        }
        return list.ToArray();
    }

    internal const string VmlabVmsWithOwnersScript =
        "$t=$env:VMLAB_TARGET; $imgDir=$env:VMLAB_IMGDIR; Get-VM | ? { ((" + Setup.UserVmFilter + ") -or ((" + Setup.ProvisioningVmFilter + ") -and -not (" + Setup.StrandedClaimPred + "))) } | % { " +
        "$c=(@(Get-VMHardDiskDrive -VM $_)[0]).Path; $m=$false; $r=$false; " +
        "for ($i=0; $i -lt 64 -and $c; $i++) { $p=(Get-VHD -Path $c -EA SilentlyContinue).ParentPath; if (-not $p) { break }; $pf=[IO.Path]::GetFullPath($p); if ($pf -ieq $t) { $m=$true; $r=$true; break }; if ($pf.StartsWith($imgDir,'OrdinalIgnoreCase')) { $r=$true; break }; $c=$p }; " +
        "if ($m) { \"M:$($_.Id)|$($_.Name)|$($_.Notes)\" } elseif (-not $r) { \"U:$($_.Name)\" } }";

    internal static VmOwnerInfo[] VmlabVmsWithOwners(
        string imageFile,
        string? imagesDir = null,
        Func<string, Dictionary<string, string>, string>? runPs = null,
        string? displayName = null,
        CancellationToken cancel = default)
    {
        var dir = imagesDir ?? Paths.Images;
        var env = new Dictionary<string, string>
        {
            ["VMLAB_TARGET"] = Path.GetFullPath(Path.Combine(dir, imageFile)),
            ["VMLAB_IMGDIR"] = Path.GetFullPath(dir).TrimEnd('\\') + "\\",
        };
        var raw = runPs is not null ? runPs(VmlabVmsWithOwnersScript, env) : Setup.RunPsWithEnv(VmlabVmsWithOwnersScript, env, cancel);
        var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var unknown = lines.Where(l => l.StartsWith("U:")).Select(l => l[2..]).ToArray();
        if (unknown.Length > 0)
            throw new InvalidOperationException($"can't tell which image VM(s) use ({string.Join(", ", unknown)}); delete or fix them before replacing '{displayName ?? imageFile}'");
        return ParseVmOwnerLines(lines.Where(l => l.StartsWith("M:")).Select(l => l[2..]));
    }

    internal const string CleanupBuildScript =
        "$vm=$env:VMLAB_BUILD_VM; $vhd=$env:VMLAB_TMP_VHD; $iso=$env:VMLAB_STAGED_ISO; $hs=$env:VMLAB_HIVE_SUFFIX; " +
        "if (-not (Test-Path Function:\\Invoke-VmlabRegUnload)) { function Invoke-VmlabRegUnload([string]$k) { & (Join-Path $env:SystemRoot 'System32\\reg.exe') unload $k 2>$null | Out-Null; $LASTEXITCODE } }; " +
        "if ($vm -and $vm -like 'vmlab-image-build-*') { " +
        "  $v = Get-VM -Name $vm -EA SilentlyContinue | Select-Object -First 1; " +
        "  if ($v -and [string]::IsNullOrEmpty($v.Notes)) { " +
        "    $disks = @(Get-VMHardDiskDrive -VM $v -EA SilentlyContinue | % Path | ? { $_ }); " +
        "    $diskOk = (-not $vhd) -or ($disks.Count -eq 0) -or ($disks | ? { [IO.Path]::GetFullPath($_) -ieq [IO.Path]::GetFullPath($vhd) }); " +
        "    if ($diskOk) { " +
        "      $t=[Diagnostics.Stopwatch]::StartNew(); " +
        "      while ($t.Elapsed.TotalSeconds -lt 15 -and $v -and $v.State.ToString() -in 'Stopping','Saving','Pausing','Reset','Starting','Resuming','FastSaving','ForceShutdown','ForceReboot') { Start-Sleep -Milliseconds 200; $v=Get-VM -Name $vm -EA SilentlyContinue | Select-Object -First 1 }; " +
        "      if ($v) { if ($v.State -ne 'Off') { Stop-VM -VM $v -TurnOff -Force -EA SilentlyContinue }; Remove-VM -VM $v -Force -EA SilentlyContinue } " +
        "    } " +
        "  } " +
        "}; " +
        "if ($hs -and $hs -match '^[0-9a-fA-F]{8}$') { " +
        "  foreach ($k in \"HKLM\\VMLAB_IMG_$hs\", \"HKU\\VMLAB_DEF_$hs\") { " +
        "    for ($i=0; $i -lt 5; $i++) { if ((Invoke-VmlabRegUnload $k) -eq 0) { break }; [gc]::Collect(); [gc]::WaitForPendingFinalizers(); Start-Sleep -Milliseconds 300 } " +
        "  } " +
        "}; " +
        "if ($vhd -and (Test-Path -LiteralPath $vhd)) { try { Dismount-VHD -Path $vhd -EA SilentlyContinue } catch { } }; " +
        "if ($iso -and (Test-Path -LiteralPath $iso)) { try { Dismount-DiskImage -ImagePath $iso -EA SilentlyContinue | Out-Null } catch { } }";

    internal static void CleanupBuildArtifacts(string? buildVmName, string? newImagePath, string? stagedIsoPath, string? hiveSuffix = null, Func<string, Dictionary<string, string>, string>? runPs = null)
    {
        if (!string.IsNullOrWhiteSpace(buildVmName) || !string.IsNullOrWhiteSpace(newImagePath) || !string.IsNullOrWhiteSpace(stagedIsoPath) || !string.IsNullOrWhiteSpace(hiveSuffix))
        {
            try
            {
                (runPs ?? Setup.RunPsWithEnv)(CleanupBuildScript, new()
                {
                    ["VMLAB_BUILD_VM"] = buildVmName ?? "",
                    ["VMLAB_TMP_VHD"] = newImagePath ?? "",
                    ["VMLAB_STAGED_ISO"] = stagedIsoPath ?? "",
                    ["VMLAB_HIVE_SUFFIX"] = hiveSuffix ?? "",
                });
            }
            catch { }
        }
        if (newImagePath is not null) Setup.TryDelete(newImagePath);
    }

    // Runs inside the live vmlab service on a dedicated thread so Global\vmlab-setup is held and released on the same thread.
    internal static ImageAddResult AddImage(
        NamedPipeServerStream pipe,
        bool eval,
        string? sourcePath,
        string imageName,
        ProvisionPayload? provision,
        bool force,
        string callerSid,
        bool isAdmin,
        Action<string>? progress,
        Action<Action, CancellationToken>? runSwapExclusive,
        CancellationToken cancel,
        Action<Action, CancellationToken>? runSwapShared = null)
    {
        using var one = Setup.OneAtATime();
        Setup.AssertDataDirTrusted();
        Setup.RepairInterruptedResets();

        var initialCfg = Config.Load();
        AuthorizeImageAdd(
            initialCfg, eval, sourcePath is not null, imageName, force, callerSid, isAdmin,
            hasProvision: provision is not null,
            getDependentVms: f => VmlabVmsWithOwners(f, displayName: imageName, cancel: cancel));

        var oldFile = initialCfg.Images.TryGetValue(imageName, out var existing) ? existing.File : null;
        bool hadImageBeforeBuild = oldFile is not null;
        bool repairingMissingFile = hadImageBeforeBuild && !File.Exists(existing!.Path);
        if (!hadImageBeforeBuild)
        {
            var plainFile = $"{imageName}.vhdx";
            var targetPath = Path.Combine(Paths.Images, plainFile);
            bool claimedByOther = initialCfg.Images.Values.Any(i => string.Equals(i.File, plainFile, StringComparison.OrdinalIgnoreCase));
            if (!claimedByOther && File.Exists(targetPath))
                throw new InvalidOperationException($"unregistered file already exists at {targetPath}. Delete or move it first, then try again.");
        }
        else
        {
            var existingVms = VmlabVmsWithOwners(oldFile!, displayName: imageName);
            AuthorizeVmDeletionForReplace(imageName, existingVms, force, callerSid, isAdmin, existingFileMissing: repairingMissingFile);
            if (repairingMissingFile && !force)
                progress?.Invoke($"Replacing broken image entry '{imageName}' (its previous disk file was missing)");
        }

        var scriptPath = Path.Combine(Paths.Scripts, "build-image.ps1");
        if (!File.Exists(scriptPath))
            throw new InvalidOperationException($"build-image.ps1 is missing from {Paths.Scripts}. Reinstall vmlab using the MSI installer or install.ps1 to repair the installation.");

        var work = Path.Combine(Paths.Data, "tmp", "imgbuild-" + Guid.NewGuid().ToString("N"));
        string? stagedProvision = null, stagedSource = null, buildInput = null, newImage = null, buildVmName = null, hiveSuffix = null;
        bool committed = false;
        try
        {
            Setup.SweepOrphanSetupTemps(setupMutexName: "");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(Paths.Images);
            // Leading '.' is disallowed by Config.ValidName, so this staging file can never collide with a registered image.
            newImage = Path.Combine(Paths.Images, $".{imageName}.{Guid.NewGuid():N}.tmp.vhdx");

            if (provision is not null)
                stagedProvision = StageProvisionPayload(provision.FileName, provision.Extension, provision.ContentBase64, work);

            cancel.ThrowIfCancellationRequested();
            if (eval)
            {
                stagedSource = Eval.Download(Eval.CacheDir, progress, cancel);
            }
            else
            {
                stagedSource = StageSourceAsClient(pipe, sourcePath!, work, newImage, progress, cancel);
            }

            cancel.ThrowIfCancellationRequested();
            var sourceLabel = eval ? "Windows 11 Enterprise evaluation ISO" : Path.GetFileName(sourcePath!);
            progress?.Invoke($"Building base image '{imageName}' from {sourceLabel}" + (provision is not null ? $" (provision: {provision.FileName})" : ""));

            try
            {
                buildInput = ResolveBuildImageInput(stagedSource, work, m => progress?.Invoke(m), cancel, reserveFreeBytes: 5L << 30);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e) when (e is FileNotFoundException or IOException or InvalidOperationException)
            {
                var hint = eval ? $" The verified ISO was kept in {Eval.CacheDir} for the next --eval retry (delete it to free space)." : "";
                throw new InvalidOperationException($"couldn't extract the Windows install image from {sourceLabel}: {e.Message} Nothing was changed.{hint}", e);
            }
            bool deleteExtractedSource = !string.Equals(buildInput, stagedSource, StringComparison.OrdinalIgnoreCase);
            // Once install.wim/esd is extracted from a staged local --source ISO, delete work\source.iso to reclaim ~6-7 GB before Expand-WindowsImage.
            if (deleteExtractedSource && !eval && stagedSource.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                Setup.TryDelete(stagedSource);

            var password = "Vm!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            var pwFile = Path.Combine(work, "password.txt");
            File.WriteAllText(pwFile, password);
            buildVmName = "vmlab-image-build-" + Guid.NewGuid().ToString("N")[..6];
            hiveSuffix = Guid.NewGuid().ToString("N")[..8];

            bool allowImageBcdboot = !eval && isAdmin && stagedSource.EndsWith(".iso", StringComparison.OrdinalIgnoreCase);
            int code = RunBuildScript(scriptPath, buildInput, newImage, pwFile, stagedProvision, provision?.FileName, buildVmName, hiveSuffix, allowImageBcdboot, deleteExtractedSource, progress, cancel);
            if (code != 0)
            {
                var hint = eval ? $" The verified ISO was kept in {Eval.CacheDir} for the next --eval retry (delete it to free space)." : "";
                throw new InvalidOperationException($"building the base image failed (see above). Nothing was changed.{hint}");
            }

            cancel.ThrowIfCancellationRequested();

            var info = new ImageInfo
            {
                File = $"{imageName}.vhdx",
                Password = password,
                AdminUser = ImageInfo.CurrentAdminUser,
                EvalExpires = eval ? DateTime.Today.AddDays(Eval.Days).ToString("yyyy-MM-dd") : null,
                Owner = callerSid,
                Id = ImageInfo.NewId(),
                Created = ImageInfo.UtcNowIso(),
            };

            Config finalCfg = null!;
            if (hadImageBeforeBuild)
            {
                void DoReplace()
                {
                    cancel.ThrowIfCancellationRequested();
                    // Hold the standby lock across reset recovery, VM/standby removal, and file swap so standby prepare cannot race.
                    using var sbLock = Config.CreateAdminMutex(@"Global\vmlab-standby-claim");
                    bool gotSb = false;
                    try
                    {
                        int signaled = WaitHandle.WaitAny([sbLock, cancel.WaitHandle], 30_000);
                        if (signaled == 1) cancel.ThrowIfCancellationRequested();
                        gotSb = signaled == 0;
                    }
                    catch (AbandonedMutexException) { gotSb = true; }
                    if (!gotSb) throw new TimeoutException("timed out waiting for standby lock");
                    try
                    {
                        cancel.ThrowIfCancellationRequested();
                        Setup.RepairInterruptedResets(alreadyLocked: true);
                        finalCfg = SwapImage(imageName, newImage, info, force, allowReplace: true, callerSid: callerSid, isAdmin: isAdmin, cancel: cancel);
                    }
                    finally
                    {
                        if (gotSb) { try { sbLock.ReleaseMutex(); } catch { } }
                    }
                }

                if (runSwapExclusive is not null) runSwapExclusive(DoReplace, cancel);
                else DoReplace();
            }
            else
            {
                void DoAdd()
                {
                    cancel.ThrowIfCancellationRequested();
                    finalCfg = SwapImage(imageName, newImage, info, force: false, allowReplace: false, callerSid: callerSid, isAdmin: isAdmin, cancel: cancel);
                }

                if (runSwapShared is not null) runSwapShared(DoAdd, cancel);
                else DoAdd();
            }

            committed = true;
            if (eval) Eval.ClearCache();
            bool isDefault = string.Equals(finalCfg.DefaultImage, imageName, StringComparison.OrdinalIgnoreCase);
            return new ImageAddResult(imageName, isDefault, info.EvalExpires, hadImageBeforeBuild);
        }
        finally
        {
            if (!committed)
            {
                var mountedIso = buildInput is not null && buildInput.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ? buildInput : null;
                CleanupBuildArtifacts(buildVmName, newImage, mountedIso, hiveSuffix);
            }
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
    }

    static int RunBuildScript(
        string scriptPath,
        string imagePath,
        string outPath,
        string passwordFile,
        string? provisionPath,
        string? provisionName,
        string buildVmName,
        string hiveSuffix,
        bool allowImageBcdboot,
        bool deleteExtractedSource,
        Action<string>? progress,
        CancellationToken cancel)
    {
        using var p = Process.Start(Setup.CreateStartInfo(Setup.PowerShellExe,
            BuildImageArgs(scriptPath, imagePath, outPath, passwordFile, provisionPath, provisionName, buildVmName, hiveSuffix, allowImageBcdboot, deleteExtractedSource)))!;
        using var reg = cancel.Register(() => { try { p.Kill(true); } catch { } });
        p.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line && !cancel.IsCancellationRequested) progress?.Invoke(line); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line && !cancel.IsCancellationRequested) progress?.Invoke(line); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        p.WaitForExit();
        cancel.ThrowIfCancellationRequested();
        return p.ExitCode;
    }

    internal static void SetReadOnly(string path)
    {
        var attrs = File.GetAttributes(path);
        if (!attrs.HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(path, attrs | FileAttributes.ReadOnly);
    }

    internal static string ChooseImageFileName(
        string name,
        string imagesDir,
        string? existingFile,
        bool allowReusePlainName,
        IReadOnlySet<string>? registeredFiles = null)
    {
        bool IsTaken(string candidate) =>
            string.Equals(existingFile, candidate, StringComparison.OrdinalIgnoreCase)
            || (registeredFiles is not null && registeredFiles.Contains(candidate))
            || File.Exists(Path.Combine(imagesDir, candidate));

        var plain = $"{name}.vhdx";
        if (allowReusePlainName && !IsTaken(plain))
            return plain;
        while (true)
        {
            var candidate = $"{name}-{Guid.NewGuid().ToString("N")[..8]}.vhdx";
            if (!IsTaken(candidate))
                return candidate;
        }
    }

    static HashSet<string> RegisteredFiles(Config c) =>
        new(c.Images.Values.Select(i => i.File), StringComparer.OrdinalIgnoreCase);

    static string WritePendingCommitMarker(string imagesDir, string finalFile, string? oldFile)
    {
        var marker = Path.Combine(imagesDir, $".commit.{Guid.NewGuid():N}.pending");
        var lines = oldFile is not null && !string.Equals(oldFile, finalFile, StringComparison.OrdinalIgnoreCase)
            ? new[] { finalFile, oldFile }
            : new[] { finalFile };
        File.WriteAllLines(marker, lines);
        return marker;
    }

    // Single crash-safe service-side image commit path used by both image-add and image-save:
    // 1. Inside updateConfig (holding Global\vmlab-config), validates invariants, ensures chosenFile is not
    //    referenced by any registered image or present on disk, writes a .commit.<guid>.pending marker, moves
    //    stagedPath -> finalPath, marks finalPath IsReadOnly = true, and updates Config.
    // 2. Config.Update flushes config.json.<guid>.tmp to disk and atomically renames it over config.json.
    // 3. Only AFTER config.json commits, deletes the previous unreferenced VHDX and the pending marker.
    // A crash at any point leaves config.json pointing to an intact, read-only VHDX (either old or new).
    internal static Config CommitStagedImage(
        string stagedPath,
        string imagesDir,
        Func<Action<Config>, Config> updateConfig,
        Func<Config, (string FinalFile, string? OldFile, Action<Config, string> Apply)> prepareCommit)
    {
        string? finalFile = null, oldFile = null, finalPath = null, pendingMarker = null;
        bool moved = false;
        try
        {
            if (!File.Exists(stagedPath))
                throw new FileNotFoundException($"staged image file not found: {stagedPath}");

            var updated = updateConfig(c =>
            {
                var (chosenFile, previousFile, apply) = prepareCommit(c);
                if (c.Images.Values.Any(i => string.Equals(i.File, chosenFile, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"backing file '{chosenFile}' is already registered to another image.");
                var chosenPath = Path.Combine(imagesDir, chosenFile);
                if (File.Exists(chosenPath))
                    throw new InvalidOperationException($"unregistered file already exists at {chosenPath}. Delete or move it first, then try again.");

                finalFile = chosenFile;
                oldFile = previousFile;
                finalPath = chosenPath;
                pendingMarker = WritePendingCommitMarker(imagesDir, chosenFile, previousFile);
                File.Move(stagedPath, chosenPath);
                moved = true;
                SetReadOnly(chosenPath);
                apply(c, chosenFile);
            });

            string? oldPath = null;
            bool oldStillReferenced = false;
            if (oldFile is not null && !string.Equals(oldFile, finalFile, StringComparison.OrdinalIgnoreCase))
            {
                oldStillReferenced = updated.Images.Values.Any(i => string.Equals(i.File, oldFile, StringComparison.OrdinalIgnoreCase));
                if (!oldStillReferenced)
                {
                    oldPath = Path.Combine(imagesDir, oldFile);
                    Setup.TryDelete(oldPath);
                }
            }
            if (pendingMarker is not null && (oldPath is null || oldStillReferenced || !File.Exists(oldPath)))
                Setup.TryDelete(pendingMarker);

            return updated;
        }
        catch
        {
            if (moved && finalPath is not null) Setup.TryDelete(finalPath);
            Setup.TryDelete(stagedPath);
            if (pendingMarker is not null && (!moved || finalPath is null || !File.Exists(finalPath)))
                Setup.TryDelete(pendingMarker);
            throw;
        }
    }

    internal static (Config Config, string File) CommitSavedImage(
        string sourceName,
        string newName,
        string stagedPath,
        string owner,
        string? imagesDir = null,
        Func<Action<Config>, Config>? updateConfig = null)
    {
        if (!Config.ValidName(newName))
        {
            Setup.TryDelete(stagedPath);
            throw new ArgumentException("image names are 2-40 letters, digits, '.', '_' or '-'");
        }
        var dir = imagesDir ?? Paths.Images;
        string committedFile = "";
        var updated = CommitStagedImage(
            stagedPath,
            dir,
            updateConfig ?? Config.Update,
            c =>
            {
                if (c.Images.ContainsKey(newName))
                    throw new InvalidOperationException($"an image named '{newName}' already exists");
                _ = c.Image(sourceName);
                var registered = RegisteredFiles(c);
                var plainFile = $"{newName}.vhdx";
                // If another image already claims plainFile (e.g. legacy default -> master.vhdx), pick a unique name;
                // otherwise keep plainFile so CommitStagedImage rejects any unregistered file on disk.
                var chosenFile = registered.Contains(plainFile)
                    ? ChooseImageFileName(newName, dir, existingFile: null, allowReusePlainName: false, registeredFiles: registered)
                    : plainFile;
                committedFile = chosenFile;
                return (chosenFile, null, (cfg, file) => PipeServer.RecordSavedImage(cfg, sourceName, newName, file, owner));
            });
        return (updated, committedFile);
    }

    // Atomically commits a newly built image into Paths.Images and config.json.
    // When allowReplace is false (adding a new name), everything runs under Config.Update without touching existing VMs.
    // When allowReplace is true (replacing with --force or repairing a missing disk), verifies owner/admin rules and
    // cancellation, removes standbys and matching user VMs, publishes the new VHDX under a unique permanent filename
    // marked IsReadOnly = true, commits config.json atomically, and only then removes the previous unreferenced VHDX.
    internal static Config SwapImage(
        string name,
        string newImage,
        ImageInfo info,
        bool force,
        bool allowReplace,
        string callerSid = "",
        bool isAdmin = true,
        string? imagesDir = null,
        Func<Config>? loadConfig = null,
        Func<Action<Config>, Config>? updateConfig = null,
        Func<string, VmOwnerInfo[]>? getVmlabVms = null,
        Func<string, (Guid Id, string Name)[]>? getStandbyVms = null,
        Action<Guid, bool>? removeVm = null,
        CancellationToken cancel = default,
        Func<string, bool>? fileExists = null,
        Func<string, (Guid Id, string Name)[]>? getCreatingVms = null)
    {
        loadConfig ??= Config.Load;
        updateConfig ??= Config.Update;
        getVmlabVms ??= f => VmlabVmsWithOwners(f, displayName: name);
        getCreatingVms ??= getStandbyVms is null ? Setup.CreatingVms : _ => [];
        getStandbyVms ??= Setup.StandbyVms;
        removeVm ??= (id, sb) => Setup.RemoveVmById(id, sb, alreadyHoldsStandbyLock: sb);
        var exists = fileExists ?? File.Exists;
        var dir = imagesDir ?? Paths.Images;
        string PathOf(ImageInfo i) => Path.Combine(dir, i.File);

        if (!allowReplace)
        {
            cancel.ThrowIfCancellationRequested();
            var requestedFile = string.IsNullOrWhiteSpace(info.File) ? $"{name}.vhdx" : info.File;
            return CommitStagedImage(
                newImage,
                dir,
                updateConfig,
                c =>
                {
                    if (!isAdmin && !IsSingleUserForCaller(c, callerSid) && (c.Images.Count == 0 || string.Equals(name, c.DefaultImage, StringComparison.OrdinalIgnoreCase)))
                        throw new UnauthorizedAccessException("on a shared multi-user PC, creating the machine-wide default image requires an elevated administrator terminal.");
                    if (c.Images.ContainsKey(name))
                        throw new InvalidOperationException($"image '{name}' was created while the build was running. Nothing was changed; pass --force to replace it.");
                    var registered = RegisteredFiles(c);
                    var chosenFile = registered.Contains(requestedFile)
                        ? ChooseImageFileName(name, dir, existingFile: null, allowReusePlainName: false, registeredFiles: registered)
                        : requestedFile;
                    return (chosenFile, null, (cfg, file) =>
                    {
                        cfg.Images[name] = info with
                        {
                            File = file,
                            Id = string.IsNullOrWhiteSpace(info.Id) ? ImageInfo.NewId() : info.Id.Trim(),
                            Created = string.IsNullOrWhiteSpace(info.Created) ? ImageInfo.UtcNowIso() : info.Created.Trim(),
                        };
                        if (!cfg.Images.ContainsKey(cfg.DefaultImage) && (isAdmin || IsSingleUserForCaller(cfg, callerSid))) cfg.DefaultImage = name;
                    });
                });
        }

        cancel.ThrowIfCancellationRequested();
        var cfgBefore = loadConfig();
        cfgBefore.Images.TryGetValue(name, out var before);
        if (before is not null)
        {
            if (!isAdmin && !IsSingleUserForCaller(cfgBefore, callerSid) && string.Equals(name, cfgBefore.DefaultImage, StringComparison.OrdinalIgnoreCase))
            {
                Setup.TryDelete(newImage);
                throw new UnauthorizedAccessException("on a shared multi-user PC, replacing the machine-wide default image requires an elevated administrator terminal.");
            }
            if (!CanModifyImage(cfgBefore, before, callerSid, isAdmin))
            {
                Setup.TryDelete(newImage);
                throw new UnauthorizedAccessException($"image '{name}' belongs to another user; only its owner or an elevated administrator can replace it");
            }
            bool beforeFileMissing = !exists(PathOf(before));
            var vms = getVmlabVms(before.File);
            try { AuthorizeVmDeletionForReplace(name, vms, force, callerSid, isAdmin, existingFileMissing: beforeFileMissing); }
            catch { Setup.TryDelete(newImage); throw; }

            cancel.ThrowIfCancellationRequested();

            // Remove standby and abandoned creating VMs first so a stuck internal VM fails before touching user VMs.
            foreach (var vm in getStandbyVms(before.File)) removeVm(vm.Id, true);
            foreach (var vm in getCreatingVms(before.File)) removeVm(vm.Id, false);
            var leftStandby = getStandbyVms(before.File).Select(v => v.Name)
                .Concat(getCreatingVms(before.File).Select(v => v.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (leftStandby.Length > 0)
            {
                Setup.TryDelete(newImage);
                throw new InvalidOperationException($"couldn't delete {string.Join(", ", leftStandby)}; the old image is still in place.");
            }
            cancel.ThrowIfCancellationRequested();
            foreach (var vm in vms) removeVm(vm.Id, false);
            var left = getVmlabVms(before.File).Select(v => v.Name)
                .Concat(getStandbyVms(before.File).Select(v => v.Name))
                .Concat(getCreatingVms(before.File).Select(v => v.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (left.Length > 0)
            {
                Setup.TryDelete(newImage);
                throw new InvalidOperationException($"couldn't delete {string.Join(", ", left)}; the old image is still in place.");
            }
        }
        else
        {
            var plainTarget = Path.Combine(dir, string.IsNullOrWhiteSpace(info.File) ? $"{name}.vhdx" : info.File);
            if (File.Exists(plainTarget))
            {
                Setup.TryDelete(newImage);
                throw new InvalidOperationException($"unregistered file already exists at {plainTarget}. Delete or move it first, then try again.");
            }
        }

        return CommitStagedImage(
            newImage,
            dir,
            updateConfig,
            c =>
            {
                if (!isAdmin && !IsSingleUserForCaller(c, callerSid) && string.Equals(name, c.DefaultImage, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("on a shared multi-user PC, replacing the machine-wide default image requires an elevated administrator terminal.");
                c.Images.TryGetValue(name, out var nowBefore);
                if (!string.Equals(nowBefore?.File, before?.File, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"image '{name}' changed while the build was running. Nothing was changed; try again.");

                var registered = RegisteredFiles(c);
                bool oldExistsOnDisk = before is not null && exists(PathOf(before));
                string chosenFile;
                if (before is null)
                {
                    var requestedFile = string.IsNullOrWhiteSpace(info.File) ? $"{name}.vhdx" : info.File;
                    chosenFile = registered.Contains(requestedFile)
                        ? ChooseImageFileName(name, dir, existingFile: null, allowReusePlainName: false, registeredFiles: registered)
                        : requestedFile;
                }
                else if (!oldExistsOnDisk)
                {
                    // Pass before.File as existingFile so missing-disk repair never overwrites the currently
                    // referenced filename before Config.Save commits (while still allowing master.vhdx -> default.vhdx).
                    chosenFile = ChooseImageFileName(name, dir, existingFile: before.File, allowReusePlainName: true, registeredFiles: registered);
                }
                else
                {
                    chosenFile = ChooseImageFileName(name, dir, existingFile: before.File, allowReusePlainName: false, registeredFiles: registered);
                }

                return (chosenFile, before?.File, (cfg, file) =>
                {
                    bool reusedOldId = !string.IsNullOrWhiteSpace(info.Id)
                        && string.Equals(info.Id.Trim(), before?.Id?.Trim(), StringComparison.OrdinalIgnoreCase);
                    cfg.Images[name] = info with
                    {
                        File = file,
                        Id = string.IsNullOrWhiteSpace(info.Id) || reusedOldId ? ImageInfo.NewId() : info.Id.Trim(),
                        Created = string.IsNullOrWhiteSpace(info.Created) || reusedOldId ? ImageInfo.UtcNowIso() : info.Created.Trim(),
                    };
                    if (!cfg.Images.ContainsKey(cfg.DefaultImage) && (isAdmin || IsSingleUserForCaller(cfg, callerSid))) cfg.DefaultImage = name;
                });
            });
    }

    const uint GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_READ = 0x00000001;
    const uint OPEN_EXISTING = 3;
    const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    const uint FILE_TYPE_DISK = 1;
    const uint VOLUME_NAME_DOS = 0x0;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public ulong CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    static string GetFinalPath(SafeFileHandle h, string flag)
    {
        var buf = new char[512];
        uint n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, VOLUME_NAME_DOS);
        if (n >= buf.Length)
        {
            buf = new char[n + 1];
            n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, VOLUME_NAME_DOS);
        }
        if (n == 0 || n >= buf.Length)
            throw new IOException($"could not verify {flag} file path (error {Marshal.GetLastWin32Error()})");
        var s = new string(buf, 0, (int)n);
        return s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s[4..] : s;
    }

    static string GetLongPath(string path)
    {
        var buf = new char[512];
        uint n = GetLongPathNameW(path, buf, (uint)buf.Length);
        if (n >= buf.Length)
        {
            buf = new char[n + 1];
            n = GetLongPathNameW(path, buf, (uint)buf.Length);
        }
        return n > 0 && n < buf.Length ? new string(buf, 0, (int)n) : path;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFileType(SafeFileHandle hFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetLongPathNameW(string lpszShortPath, [Out] char[] lpszLongPath, uint cchBuffer);
}
