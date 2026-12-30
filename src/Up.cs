using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vmlab;

// Project-level 'vmlab up' command: discovers and validates vmlab.json, generates an in-memory
// machine-scoped WinGet provisioning script when 'winget' is listed, and drives existing pipe verbs idempotently.
static partial class Up
{
    public const int MaxConfigBytes = 256 * 1024;
    public const int PostCreateTimeoutSec = 600;
    public const string GeneratedWinGetFileName = "winget.ps1";
    public const string GeneratedWinGetExtension = ".ps1";

    const string Usage = "usage: vmlab up [-f|--file <path>] [--recreate] [--json]";
    const string SupportedPropertiesList = "name, image, cpu, memoryGB, staticMemory, offline, noSecureBoot, winget, provision, postCreateCommand";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,127}\z")]
    private static partial Regex WinGetIdRx();

    internal sealed record UpArgs(string? File, bool Recreate, bool Json);

    internal sealed record UpConfig(
        string ConfigPath,
        string Name,
        string? Image,
        int? Cpu,
        int? MemoryGB,
        bool StaticMemory,
        bool Offline,
        bool NoSecureBoot,
        IReadOnlyList<string> Winget,
        string? ProvisionPath,
        string? PostCreateCommand);

    internal static string FormatUpCommand(string? explicitFile, bool recreate)
    {
        var sb = new StringBuilder("vmlab up");
        if (!string.IsNullOrEmpty(explicitFile))
        {
            var formatted = explicitFile.Any(char.IsWhiteSpace) ? $"\"{explicitFile}\"" : explicitFile;
            sb.Append(" --file ").Append(formatted);
        }
        if (recreate)
            sb.Append(" --recreate");
        return sb.ToString();
    }

    internal static UpArgs ParseArgs(string[] a)
    {
        string? file = null;
        bool recreate = false, json = false;
        for (int i = 1; i < a.Length; i++)
        {
            var tok = a[i];
            if (tok is "-f" or "--file")
            {
                if (file is not null)
                    throw new ArgumentException($"unexpected '{tok}': --file was already specified. {Usage}");
                if (i + 1 >= a.Length || a[i + 1].StartsWith('-') || string.IsNullOrWhiteSpace(a[i + 1]))
                    throw new ArgumentException($"{tok} needs a file path. {Usage}");
                file = a[++i];
                continue;
            }
            if (tok == "--recreate") { recreate = true; continue; }
            if (tok == "--json") { json = true; continue; }
            if (tok.StartsWith('-'))
                throw new ArgumentException($"unknown option '{tok}'. {Usage}");
            throw new ArgumentException($"unexpected argument '{tok}'. {Usage}");
        }
        return new UpArgs(file, recreate, json);
    }

    static bool IsUncOrDevicePath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    static bool FileExistsOrIsLink(string path)
    {
        if (File.Exists(path)) return true;
        try { return new FileInfo(path).LinkTarget is not null; }
        catch { return false; }
    }

    internal static string ResolveConfigPath(string? explicitFile, string currentDirectory)
    {
        if (explicitFile is not null)
        {
            if (IsUncOrDevicePath(explicitFile))
                throw new ArgumentException($"--file must be a local file path (UNC and device paths are not supported): {explicitFile}");
            var candidate = Path.GetFullPath(explicitFile, currentDirectory);
            return ImageBuilder.ValidateLocalFile(candidate, "--file");
        }

        if (IsUncOrDevicePath(currentDirectory))
            throw new ArgumentException($"current directory must be a local path (UNC and device paths are not supported): {currentDirectory}");

        var dotDir = Path.GetFullPath(Path.Combine(currentDirectory, ".vmlab"));
        if (Directory.Exists(dotDir) && new DirectoryInfo(dotDir).LinkTarget is not null)
            throw new ArgumentException("'.vmlab' cannot be a symlink or junction.");

        var dotPath = Path.GetFullPath(Path.Combine(dotDir, "vmlab.json"));
        var rootPath = Path.GetFullPath(Path.Combine(currentDirectory, "vmlab.json"));
        bool hasDot = FileExistsOrIsLink(dotPath);
        bool hasRoot = FileExistsOrIsLink(rootPath);

        if (hasDot && hasRoot)
            throw new ArgumentException("found both '.vmlab\\vmlab.json' and 'vmlab.json' in this folder. Remove one or pass --file <path> to choose which one to use.");
        if (!hasDot && !hasRoot)
            throw new FileNotFoundException(
                "no vmlab.json found in this folder (checked .vmlab\\vmlab.json and vmlab.json).\n" +
                "Create .vmlab\\vmlab.json or pass --file <path>. Minimal example:\n" +
                "{\n" +
                "  \"name\": \"my-project\",\n" +
                "  \"winget\": [\"Microsoft.DotNet.SDK.10\"]\n" +
                "}");

        var selected = hasDot ? dotPath : rootPath;
        return ImageBuilder.ValidateLocalFile(selected, "vmlab config");
    }

    internal static string GetProjectRoot(string fullConfigPath)
    {
        var configDir = Path.GetDirectoryName(fullConfigPath);
        if (string.IsNullOrWhiteSpace(configDir))
            throw new ArgumentException("could not determine project folder for vmlab.json. Set \"name\" explicitly in vmlab.json.");

        var trimmedConfigDir = Path.TrimEndingDirectorySeparator(configDir);
        if (Path.GetFileName(trimmedConfigDir).Equals(".vmlab", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Directory.GetParent(trimmedConfigDir)?.FullName;
            return parent is not null ? Path.TrimEndingDirectorySeparator(parent) : trimmedConfigDir;
        }
        return trimmedConfigDir;
    }

    internal static string DeriveVmName(string fullConfigPath)
    {
        var projectRoot = GetProjectRoot(fullConfigPath);
        var raw = Path.GetFileName(Path.TrimEndingDirectorySeparator(projectRoot));
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("could not derive a valid VM name from this folder. Set \"name\" in vmlab.json (2-40 letters, digits, '.', '_' or '-').");

        var sb = new StringBuilder(raw.Length);
        bool prevDash = false;
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_')
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash)
            {
                sb.Append('-');
                prevDash = true;
            }
        }

        var candidate = sb.ToString();
        int start = 0;
        while (start < candidate.Length && !char.IsAsciiLetterOrDigit(candidate[start]))
            start++;
        candidate = candidate[start..].TrimEnd('-', '.', '_');
        if (candidate.Length > 40)
            candidate = candidate[..40].TrimEnd('-', '.', '_');

        if (!Config.ValidName(candidate) || Config.IsReservedVmName(candidate))
            throw new ArgumentException($"could not derive a valid VM name from folder '{raw}'. Set \"name\" in vmlab.json (2-40 letters, digits, '.', '_' or '-').");

        return candidate;
    }

    internal static void ValidateWinGetPackageId(string id)
    {
        if (string.IsNullOrEmpty(id) || !WinGetIdRx().IsMatch(id) || id.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"invalid WinGet package ID '{OutputSanitizer.SanitizeSingleLine(id)}'. Package IDs may only contain ASCII letters, digits, '.', '-', '_', and '+' (no spaces, quotes, colons, or newlines).");
    }

    internal static string GenerateWinGetProvisionScript(IReadOnlyList<string> packages)
    {
        if (packages.Count == 0)
            throw new ArgumentException("winget package list cannot be empty when generating a WinGet provisioning script.");

        var sb = new StringBuilder();
        sb.Append("""
            $ErrorActionPreference = 'Stop'

            function Resolve-VmlabWingetExe {
              $cmd = Get-Command winget.exe -ErrorAction SilentlyContinue
              if ($cmd) { return $(if ($cmd.Source) { $cmd.Source } else { $cmd.Name }) }
              $alias = if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\winget.exe' } else { $null }
              if ($alias -and (Test-Path -LiteralPath $alias -PathType Leaf)) { return $alias }
              $pkg = $null
              try {
                $pkg = Get-AppxPackage -AllUsers -Name 'Microsoft.DesktopAppInstaller' -ErrorAction SilentlyContinue |
                  Sort-Object { try { [version]$_.Version } catch { [version]'0.0.0.0' } } -Descending |
                  Select-Object -First 1
              } catch { }
              if ($pkg) {
                try {
                  if ($pkg.PackageFamilyName) {
                    Add-AppxPackage -RegisterByFamilyName -MainPackage $pkg.PackageFamilyName -ErrorAction SilentlyContinue
                  } elseif ($pkg.InstallLocation) {
                    $manifest = Join-Path $pkg.InstallLocation 'AppxManifest.xml'
                    if (Test-Path -LiteralPath $manifest -PathType Leaf) {
                      Add-AppxPackage -Register $manifest -DisableDevelopmentMode -ErrorAction SilentlyContinue
                    }
                  }
                } catch { }
                $cmd = Get-Command winget.exe -ErrorAction SilentlyContinue
                if ($cmd) { return $(if ($cmd.Source) { $cmd.Source } else { $cmd.Name }) }
                if ($alias -and (Test-Path -LiteralPath $alias -PathType Leaf)) { return $alias }
                if ($pkg.InstallLocation) {
                  $direct = Join-Path $pkg.InstallLocation 'winget.exe'
                  if (Test-Path -LiteralPath $direct -PathType Leaf) { return $direct }
                }
              }
              return $null
            }

            $winget = Resolve-VmlabWingetExe
            if (-not $winget) {
              [Console]::Error.WriteLine('winget.exe is not installed or not available on this Windows image (for example, Windows LTSC or an image without App Installer). Use a .ps1 provision file or an image with winget installed.')
              exit 1
            }

            $packages = @(
            """);
        sb.Append('\n');
        foreach (var id in packages)
        {
            ValidateWinGetPackageId(id);
            sb.Append("  '").Append(id).Append("'\n");
        }
        sb.Append("""
            )

            foreach ($id in $packages) {
              Write-Output "Installing $id (machine scope)..."
              $global:LASTEXITCODE = 0
              & $winget install --id $id --exact --source winget --scope machine --silent --accept-package-agreements --accept-source-agreements --disable-interactivity
              $code = $global:LASTEXITCODE
              # -1978335189 (0x8A15002B) / -1978335135 (0x8A150061): already installed with no upgrade needed.
              if ($code -ne 0 -and $code -ne -1978335189 -and $code -ne -1978335135) {
                [Console]::Error.WriteLine("WinGet machine-scope install failed for '$id' (exit code $code). If '$id' only supports user scope, install it in 'postCreateCommand' (which runs as desktop user 'vmlab') instead of 'winget'.")
                exit $(if ($code -gt 0) { $code } else { 1 })
              }
            }
            """);
        sb.Append('\n');
        return sb.ToString().Replace("\r\n", "\n");
    }

    internal static UpConfig LoadConfig(string fullConfigPath, int maxBytes = MaxConfigBytes)
    {
        var full = ImageBuilder.ValidateLocalFile(fullConfigPath, "vmlab.json");
        using var handle = ImageBuilder.OpenVerifiedHandle(fullConfigPath, full, "vmlab.json");
        using var fs = new FileStream(handle, FileAccess.Read);
        var bytes = ImageBuilder.ReadBoundedBytes(fs, fullConfigPath, "vmlab.json", maxBytes);
        ReadOnlySpan<byte> span = bytes;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            span = span[3..];
        var text = Encoding.UTF8.GetString(span);
        return ParseConfig(text, full);
    }

    internal static UpConfig ParseConfig(string json, string fullConfigPath)
    {
        if (json.Length > 0 && json[0] == '\uFEFF')
            json = json[1..];

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"invalid JSON in '{fullConfigPath}': {e.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("vmlab.json must contain a JSON object at the root.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? name = null;
            string? image = null;
            int? cpu = null;
            int? memoryGB = null;
            bool staticMemory = false;
            bool offline = false;
            bool noSecureBoot = false;
            var winget = new List<string>();
            var wingetSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? provision = null;
            string? postCreateCommand = null;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!seen.Add(prop.Name))
                    throw new ArgumentException($"duplicate property '{prop.Name}' in vmlab.json.");

                var val = prop.Value;
                switch (prop.Name)
                {
                    case "name":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        name = ReadRequiredString(val, "name");
                        Config.ValidateVmName(name);
                        break;

                    case "image":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        var img = ReadRequiredString(val, "image");
                        if (!Config.ValidName(img))
                            throw new ArgumentException("image names are 2-40 letters, digits, '.', '_' or '-'");
                        image = string.Equals(img, Config.DefaultName, StringComparison.OrdinalIgnoreCase) ? null : img;
                        break;

                    case "cpu":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        cpu = ReadIntRange(val, "cpu", 1, 16);
                        break;

                    case "memoryGB":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        memoryGB = ReadIntRange(val, "memoryGB", 2, 32);
                        break;

                    case "staticMemory":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        staticMemory = ReadBool(val, "staticMemory");
                        break;

                    case "offline":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        offline = ReadBool(val, "offline");
                        break;

                    case "noSecureBoot":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        noSecureBoot = ReadBool(val, "noSecureBoot");
                        break;

                    case "winget":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        if (val.ValueKind != JsonValueKind.Array)
                            throw new ArgumentException("'winget' in vmlab.json must be an array of package ID strings.");
                        foreach (var item in val.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.String)
                                throw new ArgumentException("every item in 'winget' must be a non-empty package ID string.");
                            var pkgId = item.GetString() ?? "";
                            ValidateWinGetPackageId(pkgId);
                            if (wingetSeen.Add(pkgId))
                                winget.Add(pkgId);
                        }
                        break;

                    case "provision":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        provision = ReadRequiredString(val, "provision");
                        break;

                    case "postCreateCommand":
                        if (val.ValueKind == JsonValueKind.Null) break;
                        postCreateCommand = ReadRequiredString(val, "postCreateCommand");
                        break;

                    default:
                        throw new ArgumentException($"unknown property '{OutputSanitizer.SanitizeSingleLine(prop.Name)}' in vmlab.json. Supported properties: {SupportedPropertiesList}.");
                }
            }

            if (winget.Count > 0 && provision is not null)
                throw new ArgumentException("'winget' and 'provision' cannot be used together in vmlab.json. Use either 'winget' for a package list or 'provision' for a custom provisioning file.");

            if (offline && winget.Count > 0)
                throw new ArgumentException("'offline': true cannot be combined with 'winget' because WinGet needs internet access to download packages.");

            string? resolvedProvision = null;
            if (provision is not null)
            {
                if (IsUncOrDevicePath(provision))
                    throw new ArgumentException("'provision' in vmlab.json must be a relative path inside the project folder (UNC and device paths are not allowed).");
                if (Path.IsPathRooted(provision) || (provision.Length >= 2 && provision[1] == ':'))
                    throw new ArgumentException("'provision' in vmlab.json must be a relative path inside the project folder (rooted paths are not allowed).");

                var configDir = Path.GetFullPath(Path.GetDirectoryName(fullConfigPath) ?? Environment.CurrentDirectory);
                var projectRoot = Path.GetFullPath(GetProjectRoot(fullConfigPath));
                var rootPrefix = projectRoot.EndsWith('\\') ? projectRoot : projectRoot + "\\";
                resolvedProvision = Path.GetFullPath(provision, configDir);
                if (!resolvedProvision.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"'provision' path '{OutputSanitizer.SanitizeSingleLine(provision)}' must stay inside the project folder ({projectRoot}).");
            }

            var resolvedName = name ?? DeriveVmName(fullConfigPath);

            return new UpConfig(
                ConfigPath: fullConfigPath,
                Name: resolvedName,
                Image: image,
                Cpu: cpu,
                MemoryGB: memoryGB,
                StaticMemory: staticMemory,
                Offline: offline,
                NoSecureBoot: noSecureBoot,
                Winget: winget,
                ProvisionPath: resolvedProvision,
                PostCreateCommand: postCreateCommand);
        }
    }

    static string ReadRequiredString(JsonElement val, string propName)
    {
        if (val.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"'{propName}' in vmlab.json must be a string.");
        var s = val.GetString();
        if (string.IsNullOrWhiteSpace(s))
            throw new ArgumentException($"'{propName}' in vmlab.json cannot be empty.");
        return s;
    }

    static int ReadIntRange(JsonElement val, string propName, int min, int max)
    {
        if (val.ValueKind != JsonValueKind.Number || !val.TryGetInt32(out var n))
            throw new ArgumentException($"'{propName}' in vmlab.json must be an integer from {min} to {max}.");
        if (n < min || n > max)
            throw new ArgumentException($"'{propName}' in vmlab.json must be from {min} to {max} (got {n}).");
        return n;
    }

    static bool ReadBool(JsonElement val, string propName) => val.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new ArgumentException($"'{propName}' in vmlab.json must be a boolean (true or false)."),
    };

    internal static JsonObject BuildNewRequest(
        UpConfig config,
        Func<string, ImageBuilder.ProvisionPayload>? readProvision = null)
    {
        var req = new JsonObject
        {
            ["verb"] = "new",
            ["name"] = config.Name,
        };
        if (config.Image is not null) req["image"] = config.Image;
        if (config.Cpu is { } cpu) req["cpu"] = cpu;
        if (config.MemoryGB is { } mem) req["memGB"] = mem;
        if (config.StaticMemory) req["staticMemory"] = true;
        if (config.Offline) req["offline"] = true;
        if (config.NoSecureBoot) req["noSecureBoot"] = true;

        if (config.ProvisionPath is not null)
        {
            ImageBuilder.AttachProvision(req, config.ProvisionPath, readProvision, flag: "'provision'");
        }
        else if (config.Winget.Count > 0)
        {
            var script = GenerateWinGetProvisionScript(config.Winget);
            var bytes = Encoding.UTF8.GetBytes(script);
            if (bytes.Length > ImageBuilder.MaxProvisionBytes)
                throw new ArgumentException($"generated WinGet provisioning script exceeds the {ImageBuilder.MaxProvisionBytes / 1024} KB provisioning limit.");
            req["provisionName"] = GeneratedWinGetFileName;
            req["provisionExt"] = GeneratedWinGetExtension;
            req["provisionContentBase64"] = Convert.ToBase64String(bytes);
        }

        return req;
    }

    internal static List<string> DetectConfigDrift(UpConfig config, JsonObject existing, string vmName)
    {
        var warnings = new List<string>();
        if (config.Image is not null
            && existing["image"]?.GetValue<string>() is { Length: > 0 } existingImg
            && !existingImg.Equals(config.Image, StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"existing VM '{vmName}' uses image '{OutputSanitizer.SanitizeSingleLine(existingImg)}' (vmlab.json requests '{config.Image}').");
        }
        if (config.Cpu is { } cfgCpu
            && existing["cpu"] is JsonValue cpuVal && cpuVal.TryGetValue<int>(out var existingCpu)
            && existingCpu != cfgCpu)
        {
            warnings.Add($"existing VM '{vmName}' has {existingCpu} CPU(s) (vmlab.json requests {cfgCpu}).");
        }
        if (config.MemoryGB is { } cfgMem
            && existing["memGB"] is JsonValue memVal && memVal.TryGetValue<int>(out var existingMem)
            && existingMem != cfgMem)
        {
            warnings.Add($"existing VM '{vmName}' has {existingMem} GB memory (vmlab.json requests {cfgMem} GB).");
        }
        if (config.StaticMemory
            && existing["dynamicMemory"] is JsonValue dynVal && dynVal.TryGetValue<bool>(out var isDynamic)
            && isDynamic)
        {
            warnings.Add($"existing VM '{vmName}' uses dynamic memory (vmlab.json requests staticMemory: true).");
        }
        return warnings;
    }

    internal static void ValidateTargetImageExists(JsonObject imagesRes, string? requestedImage, bool? isArm64 = null)
    {
        bool arm64 = isArm64 ?? Help.IsArm64();
        var images = imagesRes["images"]?.AsArray() ?? [];
        if (images.Count == 0)
            throw new InvalidOperationException(Errors.NoBaseImages(arm64));

        JsonObject? target = null;
        if (requestedImage is not null)
        {
            target = images
                .Select(i => i?.AsObject())
                .FirstOrDefault(i => i is not null && string.Equals(i["name"]?.GetValue<string>(), requestedImage, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            target = images
                .Select(i => i?.AsObject())
                .FirstOrDefault(i => i is not null && i["default"]?.GetValue<bool>() == true)
                ?? images
                    .Select(i => i?.AsObject())
                    .FirstOrDefault(i => i is not null && string.Equals(i["name"]?.GetValue<string>(), Config.DefaultName, StringComparison.OrdinalIgnoreCase));
        }

        if (target is null)
        {
            var available = images
                .Select(i => i?["name"]?.GetValue<string>())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!);
            throw new InvalidOperationException(Errors.UnknownImage(requestedImage ?? Config.DefaultName, available, arm64));
        }

        if (target["exists"]?.GetValue<bool>() == false)
        {
            var targetName = target["name"]?.GetValue<string>() ?? requestedImage ?? Config.DefaultName;
            throw new InvalidOperationException($"base image '{targetName}' is missing its disk file. Rebuild it before running --recreate.");
        }
    }

    sealed class UpFileLockLease(FileStream stream) : IDisposable
    {
        public void Dispose() => stream.Dispose();
    }

    // Per-user/per-VM exclusive OS file lock (no thread affinity across async/await, and automatically
    // released by Windows if the CLI process terminates unexpectedly).
    internal static IDisposable? TryAcquireVmLock(string vmName)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(vmName.ToLowerInvariant())))[..16];
        var lockPath = Path.Combine(Path.GetTempPath(), $"vmlab-up-{hash}.lock");
        try
        {
            var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new UpFileLockLease(fs);
        }
        catch (IOException)
        {
            return null;
        }
    }

    internal static async Task<int> Run(
        string[] a,
        string? currentDirectory = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Func<JsonObject, int, Action<string>?, Task<JsonObject>>? call = null,
        Func<string, ImageBuilder.ProvisionPayload>? readProvision = null,
        Func<JsonObject, int, Action<string>?, CancellationToken, Task<JsonObject>>? callCancellable = null,
        Func<string, IDisposable?>? tryAcquireVmLock = null,
        CancellationToken cancel = default)
    {
        var args = ParseArgs(a);
        var cwd = currentDirectory ?? Environment.CurrentDirectory;
        var outWriter = stdout ?? Console.Out;
        var errWriter = stderr ?? Console.Error;
        string? configPath = null;
        UpConfig? config = null;

        try
        {
            configPath = ResolveConfigPath(args.File, cwd);
            config = LoadConfig(configPath);

            using var vmLock = (tryAcquireVmLock ?? TryAcquireVmLock)(config.Name)
                ?? throw new InvalidOperationException($"another 'vmlab up' is already running for VM '{config.Name}'. Wait for it to finish and try again.");

            Func<JsonObject, int, Action<string>?, CancellationToken, Task<JsonObject>> invoke =
                callCancellable
                ?? (call is not null
                    ? (req, timeoutSec, prog, _) => call(req, timeoutSec, prog)
                    : (req, timeoutSec, prog, ct) => Client.Call(req, timeoutSec, prog, cancel: ct));
            Action<string>? progress = args.Json ? null : m => OutputSanitizer.WriteLineSafe(errWriter, m + "...");
            var upCmd = FormatUpCommand(args.File, recreate: false);
            var recreateCmd = FormatUpCommand(args.File, recreate: true);

            var listRes = Client.Check(await invoke(new JsonObject { ["verb"] = "list" }, Client.DefaultTimeoutSec, null, cancel));
            var vms = listRes["vms"]?.AsArray() ?? [];
            var existing = vms
                .Select(n => n?.AsObject())
                .FirstOrDefault(v => v is not null && string.Equals(v["name"]?.GetValue<string>(), config.Name, StringComparison.OrdinalIgnoreCase));

            if (existing is not null && !args.Recreate)
            {
                var vmName = existing["name"]?.GetValue<string>() ?? config.Name;
                var state = existing["state"]?.GetValue<string>() ?? "";
                bool isRunning = state.Equals("Running", StringComparison.OrdinalIgnoreCase);
                bool isStoppedOrSaved = state.Equals("Off", StringComparison.OrdinalIgnoreCase) || state.Equals("Saved", StringComparison.OrdinalIgnoreCase);
                if (!isRunning && !isStoppedOrSaved)
                    throw new InvalidOperationException($"VM '{vmName}' is in state '{OutputSanitizer.SanitizeSingleLine(state)}'. Wait for it to finish, or run '{recreateCmd}' to rebuild it.");

                if (config.Offline)
                {
                    var netRes = Client.Check(await invoke(new JsonObject { ["verb"] = "net", ["name"] = vmName }, Client.DefaultTimeoutSec, null, cancel));
                    if (string.Equals(netRes["state"]?.GetValue<string>(), "on", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"VM '{vmName}' has network access enabled, but vmlab.json sets \"offline\": true. Run '{recreateCmd}' to rebuild it offline, or disconnect it with 'vmlab net {vmName} off'.");
                }

                var warnings = DetectConfigDrift(config, existing, vmName);

                if (isStoppedOrSaved)
                    Client.Check(await invoke(new JsonObject { ["verb"] = "start", ["name"] = vmName }, Client.DefaultTimeoutSec, progress, cancel));

                var reuseAction = isRunning ? "running" : "started";
                if (args.Json)
                {
                    var resJson = BuildResultJson(vmName, reuseAction, config, existing, ok: true);
                    if (warnings.Count > 0)
                        resJson["warnings"] = new JsonArray(warnings.Select(w => (JsonNode)w).ToArray());
                    outWriter.WriteLine(resJson.ToJsonString());
                }
                else
                {
                    foreach (var w in warnings)
                        OutputSanitizer.WriteLineSafe(errWriter, $"vmlab: warning: {w} Run '{recreateCmd}' to apply vmlab.json changes.");
                    OutputSanitizer.WriteLineSafe(
                        outWriter,
                        isRunning
                            ? $"{vmName} is already running (use '{recreateCmd}' to rebuild it)"
                            : $"{vmName} is ready (started existing VM; use '{recreateCmd}' to apply vmlab.json changes)");
                }
                return 0;
            }

            // Build and validate the 'new' request (including reading any local provision file) before removing an existing VM.
            var newReq = BuildNewRequest(config, readProvision);
            string action = existing is not null ? "recreated" : "created";

            if (existing is not null)
            {
                // Verify the target (or default) image exists on disk before deleting the working VM.
                var imagesRes = Client.Check(await invoke(new JsonObject { ["verb"] = "images" }, Client.DefaultTimeoutSec, null, cancel));
                ValidateTargetImageExists(imagesRes, config.Image);

                var existingName = existing["name"]?.GetValue<string>() ?? config.Name;
                if (!args.Json)
                    OutputSanitizer.WriteLineSafe(errWriter, $"Removing existing VM {existingName}...");
                Client.Check(await invoke(new JsonObject { ["verb"] = "rm", ["name"] = existingName }, Client.DefaultTimeoutSec, progress, cancel));
            }

            bool hasProvision = newReq["provisionName"] is not null;
            int newTimeout = hasProvision ? Client.ProvisionNewTimeoutSec : Client.DefaultTimeoutSec;
            var newRes = await invoke(newReq, newTimeout, progress, cancel);
            if (newRes["ok"]?.GetValue<bool>() != true)
            {
                if (args.Json)
                {
                    var errObj = new JsonObject
                    {
                        ["ok"] = false,
                        ["name"] = config.Name,
                        ["action"] = action,
                        ["image"] = config.Image ?? Config.DefaultName,
                        ["config"] = config.ConfigPath,
                        ["error"] = newRes["error"]?.GetValue<string>() ?? "request failed",
                    };
                    if (newRes["provisionOutput"]?.GetValue<string>() is { Length: > 0 } provOut)
                        errObj["provisionOutput"] = provOut;
                    outWriter.WriteLine(errObj.ToJsonString());
                    return 1;
                }
                Cli.WriteProvisionFailureOutput(newRes, errWriter);
                Client.Check(newRes);
            }

            var createdName = newRes["name"]?.GetValue<string>() ?? config.Name;
            var createdVmId = newRes["vmId"]?.GetValue<string>();

            if (config.PostCreateCommand is null)
            {
                if (args.Json)
                    outWriter.WriteLine(BuildResultJson(createdName, action, config, newRes, ok: true).ToJsonString());
                else
                    OutputSanitizer.WriteLineSafe(outWriter, Cli.NewReadyMessage(newRes));
                return 0;
            }

            if (!args.Json)
                OutputSanitizer.WriteLineSafe(errWriter, $"Running postCreateCommand in {createdName}...");

            var sw = Stopwatch.StartNew();
            JsonObject? execRes = null;
            string? execError = null;
            using var execCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            ConsoleCancelEventHandler? cancelHandler = null;
            if (stdout is null)
            {
                cancelHandler = (_, e) =>
                {
                    e.Cancel = true;
                    try { execCts.Cancel(); } catch { }
                };
                Console.CancelKeyPress += cancelHandler;
            }
            try
            {
                var execReq = new JsonObject
                {
                    ["verb"] = "exec",
                    ["name"] = createdName,
                    ["script"] = config.PostCreateCommand,
                    ["timeout"] = PostCreateTimeoutSec,
                };
                Action<string>? execProgress = args.Json ? null : m => OutputSanitizer.WriteLineSafe(errWriter, m);
                execRes = await invoke(execReq, PostCreateTimeoutSec + 180, execProgress, execCts.Token);
            }
            catch (OperationCanceledException) when (execCts.IsCancellationRequested)
            {
                execError = "cancelled";
            }
            catch (Exception e)
            {
                execError = execCts.IsCancellationRequested ? "cancelled" : e.Message;
            }
            finally
            {
                if (cancelHandler is not null)
                    Console.CancelKeyPress -= cancelHandler;
            }

            var outcome = Outcome.From(createdName, execRes, execError, PostCreateTimeoutSec, sw.Elapsed.TotalSeconds);
            int exitCode = Outcome.ExitCode(outcome);
            var outcomeKind = outcome["outcome"]!.GetValue<string>();
            var postStdout = outcome["stdout"]?.GetValue<string>() ?? "";
            var postStderr = outcome["stderr"]?.GetValue<string>() ?? "";
            var combinedOutput = CombineOutput(postStdout, postStderr);

            if (outcomeKind == "ok")
            {
                if (args.Json)
                {
                    var okResult = BuildResultJson(createdName, action, config, newRes, ok: true);
                    okResult["postCreateExit"] = outcome["exit"]?.DeepClone();
                    okResult["postCreateOutput"] = combinedOutput;
                    outWriter.WriteLine(okResult.ToJsonString());
                }
                else
                {
                    WriteWithTrailingNewline(outWriter, postStdout);
                    WriteWithTrailingNewline(errWriter, postStderr);
                    OutputSanitizer.WriteLineSafe(outWriter, Cli.NewReadyMessage(newRes));
                }
                return 0;
            }

            // Atomic cleanup on postCreateCommand failure or cancellation (matching 'vmlab new --provision')
            // using the created VM GUID when available so rollback never touches a replacement VM.
            string? cleanupError = null;
            try
            {
                var rmReq = new JsonObject { ["verb"] = "rm", ["name"] = createdName };
                if (!string.IsNullOrWhiteSpace(createdVmId))
                    rmReq["vmId"] = createdVmId;
                var rmRes = await invoke(rmReq, Client.DefaultTimeoutSec, null, CancellationToken.None);
                if (rmRes["ok"]?.GetValue<bool>() != true)
                    cleanupError = rmRes["error"]?.GetValue<string>() ?? "failed to remove VM";
            }
            catch (Exception e)
            {
                cleanupError = e.Message;
            }

            if (args.Json)
            {
                var failResult = BuildResultJson(createdName, action, config, newRes, ok: false);
                failResult["postCreateExit"] = outcome["exit"]?.DeepClone();
                failResult["postCreateOutput"] = combinedOutput;
                failResult["removed"] = cleanupError is null;
                if (outcome["error"]?.GetValue<string>() is { Length: > 0 } err)
                    failResult["postCreateError"] = err;
                if (cleanupError is not null)
                    failResult["cleanupError"] = cleanupError;
                outWriter.WriteLine(failResult.ToJsonString());
                return exitCode;
            }

            WriteWithTrailingNewline(outWriter, postStdout);
            WriteWithTrailingNewline(errWriter, postStderr);

            var detail = outcomeKind switch
            {
                "script_failed" => $"postCreateCommand failed with exit code {exitCode}",
                "cancelled" => "postCreateCommand was cancelled",
                _ => $"postCreateCommand failed ({OutputSanitizer.SanitizeSingleLine(outcome["error"]?.GetValue<string>() ?? outcomeKind)})",
            };
            if (cleanupError is null)
            {
                OutputSanitizer.WriteLineSafe(
                    errWriter,
                    $"vmlab: {detail}. Removed half-initialized VM '{createdName}'. Fix postCreateCommand and run '{upCmd}' again.");
            }
            else
            {
                OutputSanitizer.WriteLineSafe(
                    errWriter,
                    $"vmlab: {detail}. Could not remove VM '{createdName}' ({OutputSanitizer.SanitizeSingleLine(cleanupError)}); delete it with 'vmlab rm {createdName}' or rebuild with '{recreateCmd}'.");
            }
            return exitCode;
        }
        catch (Exception e) when (args.Json)
        {
            var errObj = new JsonObject
            {
                ["ok"] = false,
                ["error"] = e.Message,
            };
            if (config is not null)
            {
                errObj["name"] = config.Name;
                errObj["config"] = config.ConfigPath;
            }
            else if (configPath is not null)
            {
                errObj["config"] = configPath;
            }
            outWriter.WriteLine(errObj.ToJsonString());
            return 1;
        }
    }

    static JsonObject BuildResultJson(string name, string action, UpConfig config, JsonObject vmInfo, bool ok)
    {
        var obj = new JsonObject
        {
            ["ok"] = ok,
            ["name"] = name,
            ["action"] = action,
            ["image"] = vmInfo["image"]?.GetValue<string>() ?? config.Image ?? Config.DefaultName,
        };
        if (vmInfo["windows"]?.GetValue<string>() is { Length: > 0 } windows)
            obj["windows"] = windows;
        if (vmInfo["cpu"] is JsonValue cpuVal && cpuVal.TryGetValue<int>(out var cpu))
            obj["cpu"] = cpu;
        else if (config.Cpu is { } cfgCpu)
            obj["cpu"] = cfgCpu;
        if (vmInfo["memGB"] is JsonValue memVal && memVal.TryGetValue<int>(out var mem))
            obj["memoryGB"] = mem;
        else if (config.MemoryGB is { } cfgMem)
            obj["memoryGB"] = cfgMem;
        if (vmInfo["provision"]?.GetValue<string>() is { Length: > 0 } provision)
            obj["provision"] = provision;
        obj["config"] = config.ConfigPath;
        return obj;
    }

    static string CombineOutput(string stdout, string stderr)
    {
        if (stdout.Length == 0) return stderr;
        if (stderr.Length == 0) return stdout;
        return stdout.EndsWith('\n') ? stdout + stderr : stdout + "\n" + stderr;
    }

    static void WriteWithTrailingNewline(TextWriter writer, string text)
    {
        var sanitized = OutputSanitizer.Sanitize(text);
        if (sanitized.Length == 0) return;
        OutputSanitizer.WriteSafe(writer, sanitized);
        if (!sanitized.EndsWith('\n'))
            writer.WriteLine();
    }
}
