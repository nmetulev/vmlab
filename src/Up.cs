using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vmlab;

// Project-level 'vmlab up' command: discovers and validates vmlab.json, generates an in-memory
// WinGet DSC configuration when 'winget' is listed, and drives existing pipe verbs idempotently.
static partial class Up
{
    public const int MaxConfigBytes = 256 * 1024;
    public const int PostCreateTimeoutSec = 600;
    public const string GeneratedWinGetFileName = "winget.dsc.yaml";
    public const string GeneratedWinGetExtension = ".dsc.yaml";

    const string Usage = "usage: vmlab up [-f|--file <path>] [--recreate] [--json]";
    const string SupportedPropertiesList = "name, image, cpu, memoryGB, staticMemory, offline, noSecureBoot, winget, provision, postCreateCommand";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,127}$")]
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

    internal static string ResolveConfigPath(string? explicitFile, string currentDirectory)
    {
        if (explicitFile is not null)
        {
            var full = Path.GetFullPath(explicitFile, currentDirectory);
            if (Directory.Exists(full))
                throw new ArgumentException($"vmlab config path must be a file, not a directory: {explicitFile}");
            if (!File.Exists(full))
                throw new FileNotFoundException($"vmlab config file not found: {explicitFile}");
            return full;
        }

        var dotPath = Path.GetFullPath(Path.Combine(currentDirectory, ".vmlab", "vmlab.json"));
        var rootPath = Path.GetFullPath(Path.Combine(currentDirectory, "vmlab.json"));
        bool hasDot = File.Exists(dotPath);
        bool hasRoot = File.Exists(rootPath);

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

        return hasDot ? dotPath : rootPath;
    }

    internal static string DeriveVmName(string fullConfigPath)
    {
        var configDir = Path.GetDirectoryName(fullConfigPath);
        if (string.IsNullOrWhiteSpace(configDir))
            throw new ArgumentException("could not determine project folder for vmlab.json. Set \"name\" explicitly in vmlab.json.");

        var trimmedConfigDir = configDir.TrimEnd('\\', '/');
        var projectRoot = Path.GetFileName(trimmedConfigDir).Equals(".vmlab", StringComparison.OrdinalIgnoreCase)
            ? Directory.GetParent(trimmedConfigDir)?.FullName ?? trimmedConfigDir
            : trimmedConfigDir;

        var raw = Path.GetFileName(projectRoot.TrimEnd('\\', '/'));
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

        if (!Config.ValidName(candidate) || candidate.StartsWith("vmlab-standby", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"could not derive a valid VM name from folder '{raw}'. Set \"name\" in vmlab.json (2-40 letters, digits, '.', '_' or '-').");

        Cli.ValidateVmName(candidate);
        return candidate;
    }

    internal static void ValidateWinGetPackageId(string id)
    {
        if (string.IsNullOrEmpty(id) || !WinGetIdRx().IsMatch(id) || id.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"invalid WinGet package ID '{OutputSanitizer.SanitizeSingleLine(id)}'. Package IDs may only contain ASCII letters, digits, '.', '-', '_', and '+' (no spaces, quotes, colons, or newlines).");
    }

    internal static string GenerateWinGetDscYaml(IReadOnlyList<string> packages)
    {
        if (packages.Count == 0)
            throw new ArgumentException("winget package list cannot be empty when generating a WinGet configuration.");

        var sb = new StringBuilder();
        sb.Append("# yaml-language-server: $schema=https://aka.ms/configuration-dsc-schema/0.2\n");
        sb.Append("properties:\n");
        sb.Append("  configurationVersion: 0.2.0\n");
        sb.Append("  resources:\n");
        for (int i = 0; i < packages.Count; i++)
        {
            var id = packages[i];
            ValidateWinGetPackageId(id);
            sb.Append("    - resource: Microsoft.WinGet.DSC/WinGetPackage\n");
            sb.Append($"      id: pkg-{i + 1}\n");
            sb.Append("      directives:\n");
            sb.Append($"        description: \"Install {id}\"\n");
            sb.Append("        allowPrerelease: true\n");
            sb.Append("      settings:\n");
            sb.Append($"        id: \"{id}\"\n");
            sb.Append("        source: winget\n");
        }
        return sb.ToString();
    }

    internal static UpConfig LoadConfig(string fullConfigPath, int maxBytes = MaxConfigBytes)
    {
        using var fs = new FileStream(fullConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > maxBytes)
            throw new ArgumentException($"vmlab.json is too large ({fs.Length / 1024} KB; max {maxBytes / 1024} KB): {fullConfigPath}");
        using var ms = new MemoryStream((int)Math.Min(fs.Length, maxBytes));
        var buf = new byte[16384];
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            if (ms.Length + n > maxBytes)
                throw new ArgumentException($"vmlab.json is too large (max {maxBytes / 1024} KB): {fullConfigPath}");
            ms.Write(buf, 0, n);
        }
        var text = Encoding.UTF8.GetString(ms.ToArray());
        return ParseConfig(text, fullConfigPath);
    }

    internal static UpConfig ParseConfig(string json, string fullConfigPath)
    {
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
                        Cli.ValidateVmName(name);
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
                var configDir = Path.GetDirectoryName(fullConfigPath) ?? Environment.CurrentDirectory;
                resolvedProvision = provision.StartsWith(@"\\", StringComparison.Ordinal) || provision.StartsWith("//", StringComparison.Ordinal)
                    ? provision
                    : Path.GetFullPath(provision, configDir);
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
            ImageBuilder.AttachProvision(req, config.ProvisionPath, readProvision);
        }
        else if (config.Winget.Count > 0)
        {
            var yaml = GenerateWinGetDscYaml(config.Winget);
            var bytes = Encoding.UTF8.GetBytes(yaml);
            if (bytes.Length > ImageBuilder.MaxProvisionBytes)
                throw new ArgumentException($"generated WinGet configuration exceeds the {ImageBuilder.MaxProvisionBytes / 1024} KB provisioning limit.");
            req["provisionName"] = GeneratedWinGetFileName;
            req["provisionExt"] = GeneratedWinGetExtension;
            req["provisionContentBase64"] = Convert.ToBase64String(bytes);
        }

        return req;
    }

    internal static async Task<int> Run(
        string[] a,
        string? currentDirectory = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Func<JsonObject, int, Action<string>?, Task<JsonObject>>? call = null,
        Func<string, ImageBuilder.ProvisionPayload>? readProvision = null)
    {
        var args = ParseArgs(a);
        var cwd = currentDirectory ?? Environment.CurrentDirectory;
        var configPath = ResolveConfigPath(args.File, cwd);
        var config = LoadConfig(configPath);

        var outWriter = stdout ?? Console.Out;
        var errWriter = stderr ?? Console.Error;
        var invoke = call ?? ((req, timeoutSec, progress) => Client.Call(req, timeoutSec, progress));
        Action<string>? progress = args.Json ? null : m => OutputSanitizer.WriteLineSafe(errWriter, m + "...");

        var listRes = Client.Check(await invoke(new JsonObject { ["verb"] = "list" }, Client.DefaultTimeoutSec, null));
        var vms = listRes["vms"]?.AsArray() ?? [];
        var existing = vms
            .Select(n => n?.AsObject())
            .FirstOrDefault(v => v is not null && string.Equals(v["name"]?.GetValue<string>(), config.Name, StringComparison.OrdinalIgnoreCase));

        if (existing is not null && !args.Recreate)
        {
            var vmName = existing["name"]?.GetValue<string>() ?? config.Name;
            var state = existing["state"]?.GetValue<string>() ?? "";
            if (state.Equals("Running", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Json)
                    outWriter.WriteLine(BuildResultJson(vmName, "running", config, existing).ToJsonString());
                else
                    OutputSanitizer.WriteLineSafe(outWriter, $"{vmName} is already running (use 'vmlab up --recreate' to rebuild it)");
                return 0;
            }
            if (state.Equals("Off", StringComparison.OrdinalIgnoreCase) || state.Equals("Saved", StringComparison.OrdinalIgnoreCase))
            {
                Client.Check(await invoke(new JsonObject { ["verb"] = "start", ["name"] = vmName }, Client.DefaultTimeoutSec, progress));
                if (args.Json)
                    outWriter.WriteLine(BuildResultJson(vmName, "started", config, existing).ToJsonString());
                else
                    OutputSanitizer.WriteLineSafe(outWriter, $"{vmName} is ready (started existing VM)");
                return 0;
            }
            throw new InvalidOperationException($"VM '{vmName}' is in state '{OutputSanitizer.SanitizeSingleLine(state)}'. Wait for it to finish, or run 'vmlab up --recreate' to rebuild it.");
        }

        // Build and validate the 'new' request (including reading any local provision file) before removing an existing VM.
        var newReq = BuildNewRequest(config, readProvision);
        string action = existing is not null ? "recreated" : "created";

        if (existing is not null)
        {
            var existingName = existing["name"]?.GetValue<string>() ?? config.Name;
            if (!args.Json)
                OutputSanitizer.WriteLineSafe(errWriter, $"Removing existing VM {existingName}...");
            Client.Check(await invoke(new JsonObject { ["verb"] = "rm", ["name"] = existingName }, Client.DefaultTimeoutSec, progress));
        }

        bool hasProvision = newReq["provisionName"] is not null;
        int newTimeout = hasProvision ? Client.ProvisionNewTimeoutSec : Client.DefaultTimeoutSec;
        var newRes = await invoke(newReq, newTimeout, progress);
        if (!args.Json)
            Cli.WriteProvisionFailureOutput(newRes, errWriter);
        Client.Check(newRes);

        var createdName = newRes["name"]?.GetValue<string>() ?? config.Name;

        if (config.PostCreateCommand is null)
        {
            if (args.Json)
                outWriter.WriteLine(BuildResultJson(createdName, action, config, newRes).ToJsonString());
            else
                OutputSanitizer.WriteLineSafe(outWriter, Cli.NewReadyMessage(newRes));
            return 0;
        }

        if (!args.Json)
            OutputSanitizer.WriteLineSafe(errWriter, $"Running postCreateCommand in {createdName}...");

        var sw = Stopwatch.StartNew();
        JsonObject? execRes = null;
        string? execError = null;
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
            execRes = await invoke(execReq, PostCreateTimeoutSec + 180, execProgress);
        }
        catch (Exception e)
        {
            execError = e.Message;
        }

        var outcome = Outcome.From(createdName, execRes, execError, PostCreateTimeoutSec, sw.Elapsed.TotalSeconds);
        int exitCode = Outcome.ExitCode(outcome);
        var outcomeKind = outcome["outcome"]!.GetValue<string>();
        var postStdout = outcome["stdout"]?.GetValue<string>() ?? "";
        var postStderr = outcome["stderr"]?.GetValue<string>() ?? "";
        var combinedOutput = CombineOutput(postStdout, postStderr);

        if (args.Json)
        {
            var result = BuildResultJson(createdName, action, config, newRes);
            result["postCreateExit"] = outcome["exit"]?.DeepClone();
            result["postCreateOutput"] = combinedOutput;
            if (outcome["error"]?.GetValue<string>() is { Length: > 0 } err)
                result["postCreateError"] = err;
            outWriter.WriteLine(result.ToJsonString());
            return exitCode;
        }

        WriteWithTrailingNewline(outWriter, postStdout);
        WriteWithTrailingNewline(errWriter, postStderr);

        if (outcomeKind == "ok")
        {
            OutputSanitizer.WriteLineSafe(outWriter, Cli.NewReadyMessage(newRes));
            return 0;
        }

        var detail = outcomeKind == "script_failed"
            ? $"postCreateCommand failed with exit code {exitCode}"
            : $"postCreateCommand failed ({OutputSanitizer.SanitizeSingleLine(outcome["error"]?.GetValue<string>() ?? outcomeKind)})";
        OutputSanitizer.WriteLineSafe(
            errWriter,
            $"vmlab: {detail}. VM '{createdName}' was created; inspect it with 'vmlab exec {createdName} -- <command>' or rebuild it with 'vmlab up --recreate'.");
        return exitCode;
    }

    static JsonObject BuildResultJson(string name, string action, UpConfig config, JsonObject vmInfo)
    {
        var obj = new JsonObject
        {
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
