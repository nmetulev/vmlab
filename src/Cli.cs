using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace Vmlab;

static partial class Cli
{
    public static async Task<int> Run(string[] a)
    {
        switch (a[0].ToLowerInvariant())
        {
            case "new":
                {
                    var req = ParseNewArgs(a);
                    bool hasProvision = req["provisionName"] is not null;
                    // Progress goes to stderr so scripts can keep using the name printed on stdout.
                    var r = await Client.Call(
                        req,
                        timeoutSec: hasProvision ? Client.ProvisionNewTimeoutSec : Client.DefaultTimeoutSec,
                        progress: m => OutputSanitizer.WriteLineSafe(Console.Error, m + "..."));
                    WriteProvisionFailureOutput(r, Console.Error);
                    Client.Check(r);
                    OutputSanitizer.WriteLineSafe(Console.Error, NewReadyMessage(r));
                    Console.WriteLine(r["name"]);
                    return 0;
                }
            case "up":
                return await Up.Run(a);
            case "stop":
                {
                    var vm = ParseSingleVmArgs(a, "usage: vmlab stop <vm>");
                    Client.Check(await Client.Call(new JsonObject { ["verb"] = "stop", ["name"] = vm }, progress: m => OutputSanitizer.WriteLineSafe(Console.Error, m + "...")));
                    Console.WriteLine($"{vm} is off; its disk is kept. Start it again with: vmlab start {vm}");
                    return 0;
                }
            case "sleep":
                {
                    var vm = ParseSingleVmArgs(a, "usage: vmlab sleep <vm>");
                    var sleepRes = Client.Check(await Client.Call(new JsonObject { ["verb"] = "sleep", ["name"] = vm }, progress: m => OutputSanitizer.WriteLineSafe(Console.Error, m + "...")));
                    Console.WriteLine(SleepMessage(vm, sleepRes));
                    return 0;
                }
            case "images":
                return await ListImagesAsync(ParseImagesArgs(a));
            case "image":
                {
                    var p = ParseImageArgs(a);
                    if (p.Verb == "images")
                        return await ListImagesAsync(p.Json);
                    if (p.Verb == "image-add")
                    {
                        var req = BuildImageAddRequest(p);
                        JsonObject r;
                        using (var progress = new ImageAddProgress(Console.Error, Console.IsErrorRedirected ? null : () => Console.WindowWidth))
                            r = Client.Check(await Client.Call(req, timeoutSec: 7200, progress: progress.Report, resetTimeoutOnProgress: true));
                        Console.WriteLine(FormatImageAddSuccess(r));
                    }
                    else if (p.Verb == "image-rm")
                    {
                        Client.Check(await Client.Call(new JsonObject { ["verb"] = p.Verb, ["image"] = p.Target }, progress: m => OutputSanitizer.WriteLineSafe(Console.Error, m + "...")));
                        Console.WriteLine($"removed image {p.Target}");
                    }
                    else if (p.Verb == "image-default")
                    {
                        Client.Check(await Client.Call(new JsonObject { ["verb"] = p.Verb, ["image"] = p.Target }));
                        Console.WriteLine($"'{p.Target}' is now the default image for vmlab new");
                    }
                    else
                    {
                        var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = p.Verb, ["name"] = p.Target, ["newImage"] = p.NewImage }, 3900, m => OutputSanitizer.WriteLineSafe(Console.Error, m + "...")));
                        Console.WriteLine($"Saved {p.Target} as image '{p.NewImage}' ({r["sizeGB"]} GB, based on '{r["source"]}'). Use it with: vmlab new --image {p.NewImage}");
                    }
                    return 0;
                }
            case "open":
                return await RunOpen(a);
            case "exec":
                return await RunExec(a);
            case "cp":
                {
                    var p = ParseCpArgs(a);
                    return await Job(p.Vm, () => p.Req, null, p.Json);
                }
            case "ui":
                {
                    var p = ParseUiArgs(a);
                    if (p.Help) return Program.Print(Help.ForCommand("ui")!);
                    return await Job(p.Vm, () => new JsonObject { ["verb"] = "ui", ["name"] = p.Vm, ["args"] = new JsonArray(p.Args.Select(x => (JsonNode)x).ToArray()), ["timeout"] = p.Timeout }, p.Timeout, p.Json);
                }
            case "record":
                {
                    var p = ParseRecordArgs(a);
                    if (p.StopDst is not null)
                    {
                        Console.Error.WriteLine($"Stopping the recording of {p.Vm}...");
                        var r = Client.Check(await Client.Call(p.Req, progress: m => OutputSanitizer.WriteLineSafe(Console.Error, m + "...")));
                        if (r["warning"]?.GetValue<string>() is { Length: > 0 } w) OutputSanitizer.WriteLineSafe(Console.Error, $"vmlab: warning: {OutputSanitizer.SanitizeSingleLine(w)}");
                        OutputSanitizer.WriteLineSafe(Console.Out, RecordSummary(r, p.StopDst));
                        return 0;
                    }
                    Client.Check(await Client.Call(p.Req, progress: m => OutputSanitizer.WriteLineSafe(Console.Error, m + "...")));
                    var auto = p.Req["durationSec"]?.GetValue<int>() is > 0 and var d ? $"; it stops by itself after {d} s" : "";
                    Console.WriteLine($"Recording {p.Vm}'s screen{auto}. Save it with: vmlab record {p.Vm} --stop <file.mp4>");
                    return 0;
                }
            case "start":
                {
                    var vm = ParseSingleVmArgs(a, "usage: vmlab start <vm>");
                    Client.Check(await Client.Call(new JsonObject { ["verb"] = "start", ["name"] = vm }, progress: m => OutputSanitizer.WriteLineSafe(Console.Error, m + "...")));
                    Console.Error.WriteLine($"{vm} is ready");
                    return 0;
                }
            case "reset":
                {
                    var vm = ParseSingleVmArgs(a, "usage: vmlab reset <vm>");
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "reset", ["name"] = vm }, progress: m => OutputSanitizer.WriteLineSafe(Console.Error, m + "...")));
                    Console.Error.WriteLine($"{vm} is reset ({r["sec"]} s)");
                    return 0;
                }
            case "net":
                {
                    var req = ParseNetArgs(a);
                    var r = Client.Check(await Client.Call(req, progress: m => OutputSanitizer.WriteLineSafe(Console.Error, m + "...")));
                    Console.WriteLine(FormatNetState(r["name"]?.GetValue<string>() ?? req["name"]!.GetValue<string>(), r["state"]?.GetValue<string>()));
                    return 0;
                }
            case "screenshot":
                {
                    var (vm, dst) = ParseScreenshotArgs(a);
                    Client.Check(await Client.Call(new JsonObject { ["verb"] = "screenshot", ["name"] = vm, ["dst"] = dst }));
                    return 0;
                }
            case "rm":
                {
                    var (all, requested) = ParseRmArgs(a);
                    var names = all
                        ? Client.Check(await Client.Call(new JsonObject { ["verb"] = "list" }))["vms"]!.AsArray().Select(v => v!["name"]!.GetValue<string>()).ToArray()
                        : requested;
                    if (names.Length == 0) Console.WriteLine("no VMs");
                    int failed = 0;
                    foreach (var vm in names)
                    {
                        var r = await Client.Call(new JsonObject { ["verb"] = "rm", ["name"] = vm });
                        if (r["ok"]?.GetValue<bool>() == true) Console.WriteLine($"removed {vm}");
                        else { OutputSanitizer.WriteLineSafe(Console.Error, $"vmlab: {r["error"]?.GetValue<string>() ?? "request failed"}"); failed++; }
                    }
                    return failed == 0 ? 0 : 1;
                }
            case "list":
                {
                    bool json = ParseListArgs(a);
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "list" }));
                    var vms = r["vms"]!.AsArray();
                    if (json) { Console.WriteLine(vms.ToJsonString()); return 0; }
                    OutputSanitizer.WriteLineSafe(Console.Out, FormatListTable(vms));
                    return 0;
                }
            case "status":
                return await RunStatus(a);
            case "standby":
                return await RunStandby(a);
            case "doctor":
            case "--doctor":
                return await RunDoctor(a);
            default:
                throw new ArgumentException(Help.UnknownCommandMessage(a[0]));
        }
    }

    internal sealed record OpenArgs(string Vm, bool Enhanced);

    internal static OpenArgs ParseOpenArgs(string[] a)
    {
        const string usage = "usage: vmlab open <vm> [--enhanced]";
        string? vm = null;
        bool enhanced = false;
        for (int i = 1; i < a.Length; i++)
        {
            var tok = a[i];
            if (tok == "--enhanced") { enhanced = true; continue; }
            if (tok.StartsWith('-')) throw new ArgumentException($"unknown option '{tok}'. {usage}");
            if (vm is not null) throw new ArgumentException($"unexpected argument '{tok}'. {usage}");
            vm = tok;
        }
        if (vm is null) throw new ArgumentException(usage);
        return new OpenArgs(vm, enhanced);
    }

    internal static string VmConnectConfigPath(Guid vmId, string? appDataDir = null) =>
        Path.Combine(
            appDataDir ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Hyper-V", "Client", "1.0",
            $"vmconnect.rdp.{vmId:D}.config");

    internal static string UpdateVmConnectAudioConfigXml(string? existingXml)
    {
        XDocument doc;
        if (string.IsNullOrWhiteSpace(existingXml))
        {
            doc = new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement("configuration"));
        }
        else
        {
            using var reader = XmlReader.Create(new StringReader(existingXml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            doc = XDocument.Load(reader);
            doc.Declaration ??= new XDeclaration("1.0", "utf-8", null);
            if (doc.Root is null || doc.Root.Name.LocalName != "configuration")
                doc = new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement("configuration"));
        }

        const string groupName = "Microsoft.Virtualization.Client.RdpOptions";
        var group = doc.Root!.Element(groupName);
        if (group is null)
        {
            group = new XElement(groupName);
            doc.Root.Add(group);
        }

        UpsertRdpSetting(group, "AudioPlaybackRedirectionMode", "Microsoft.Virtualization.Client.RdpOptions+AudioPlaybackRedirectionType", "AUDIO_MODE_REDIRECT");
        UpsertRdpSetting(group, "AudioCaptureRedirectionMode", "System.Boolean", "True");

        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) }))
            doc.Save(writer);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    static void UpsertRdpSetting(XElement group, string name, string typeName, string value)
    {
        var matches = group.Elements("setting")
            .Where(e => string.Equals((string?)e.Attribute("name"), name, StringComparison.Ordinal))
            .ToList();
        if (matches.Count == 0)
        {
            group.Add(new XElement("setting",
                new XAttribute("name", name),
                new XAttribute("type", typeName),
                new XElement("value", value)));
            return;
        }
        var setting = matches[0];
        for (int i = 1; i < matches.Count; i++) matches[i].Remove();
        setting.SetAttributeValue("type", typeName);
        var valEl = setting.Element("value");
        if (valEl is null) setting.Add(new XElement("value", value));
        else valEl.Value = value;
    }

    static void AssertNoReparsePointUnder(string rootDir, string[] segments)
    {
        var cur = rootDir;
        foreach (var seg in segments)
        {
            cur = Path.Combine(cur, seg);
            // Check LinkTarget rather than raw FileAttributes.ReparsePoint so OneDrive and CompactOS files work while
            // symlinks and NTFS directory junctions are rejected.
            FileSystemInfo? info = Directory.Exists(cur)
                ? new DirectoryInfo(cur)
                : File.Exists(cur) ? new FileInfo(cur) : null;
            if (info is null) break;
            if (info.LinkTarget is not null)
                throw new IOException($"refusing to follow link at {cur}");
        }
    }

    internal static void EnsureVmConnectEnhancedAudioConfig(Guid vmId, string? appDataDir = null)
    {
        var root = appDataDir ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("ApplicationData folder is not set");
        string[] dirSegments = ["Microsoft", "Windows", "Hyper-V", "Client", "1.0"];
        AssertNoReparsePointUnder(root, dirSegments);
        var cfgPath = VmConnectConfigPath(vmId, root);
        var cfgDir = Path.GetDirectoryName(cfgPath)!;
        Directory.CreateDirectory(cfgDir);
        AssertNoReparsePointUnder(root, [.. dirSegments, Path.GetFileName(cfgPath)]);

        // Let transient read/lock errors propagate rather than overwriting existing user display or consent settings.
        string? existing = File.Exists(cfgPath) ? File.ReadAllText(cfgPath, Encoding.UTF8) : null;
        string updated;
        try { updated = UpdateVmConnectAudioConfigXml(existing); }
        catch (XmlException) { updated = UpdateVmConnectAudioConfigXml(null); }

        var tmp = Path.Combine(cfgDir, $".{Path.GetFileName(cfgPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, updated, new UTF8Encoding(false));
            File.Move(tmp, cfgPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    internal static string FormatOpenOutput(string vm, bool enhanced, JsonObject? res, bool audioConfigured = true)
    {
        if (!enhanced)
            return $"Opened {vm}'s window. It is signed in as 'vmlab'; closing the window leaves the VM running.";

        var user = res?["user"]?.GetValue<string>() is { Length: > 0 } u ? OutputSanitizer.SanitizeSingleLine(u) : "vmlab";
        var password = res?["password"]?.GetValue<string>();
        var heading = audioConfigured
            ? $"Opened {vm} in Enhanced Session Mode (audio and microphone enabled)."
            : $"Opened {vm} in Enhanced Session Mode.";
        var lines = new List<string> { heading };
        if (!string.IsNullOrEmpty(password))
        {
            lines.Add($"  User:     {user}");
            lines.Add($"  Password: {OutputSanitizer.SanitizeSingleLine(password)}");
            lines.Add($"Click Connect in Virtual Machine Connection, then sign in as '{user}'.");
        }
        else
        {
            lines.Add($"This VM uses a legacy single-account image. Sign in as '{user}' with the image password from C:\\ProgramData\\vmlab\\config.json (from an Administrator terminal), or rebuild the image to get per-VM session passwords.");
        }
        lines.Add($"Run 'vmlab open {vm}' later to return to Basic Session for headless UI automation.");
        return string.Join(Environment.NewLine, lines);
    }

    internal static async Task<int> RunOpen(
        string[] a,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Func<bool>? isHyperVAuthorized = null,
        Func<JsonObject, Action<string>?, Task<JsonObject>>? call = null,
        Action<Guid>? configureVmConnect = null,
        Action<string>? launchVmConnect = null,
        Func<string, bool>? vmConnectExists = null)
    {
        var p = ParseOpenArgs(a);
        // vmconnect talks to Hyper-V directly, so it needs Hyper-V rights that vmlab itself doesn't.
        bool authorized = isHyperVAuthorized is not null
            ? isHyperVAuthorized()
            : CheckCurrentUserHyperVAccess();
        if (!authorized)
            throw new InvalidOperationException("opening a VM's window needs Hyper-V access. An admin can add you: net localgroup \"Hyper-V Administrators\" %USERNAME% /add (then sign out and in)");

        var vmConnectPath = Path.Combine(Environment.SystemDirectory, "vmconnect.exe");
        if (launchVmConnect is null && !(vmConnectExists ?? File.Exists)(vmConnectPath))
            throw new InvalidOperationException("Virtual Machine Connection (vmconnect.exe) is not installed on this PC. Install the Hyper-V management tools from an Administrator terminal and try again:\n  dism /online /enable-feature /featurename:Microsoft-Hyper-V-Management-Clients /all");

        var outWriter = stdout ?? Console.Out;
        var errWriter = stderr ?? Console.Error;
        var req = new JsonObject { ["verb"] = "console", ["name"] = p.Vm };
        if (p.Enhanced) req["enhanced"] = true;
        var invoke = call ?? ((r, prog) => Client.Call(r, progress: prog));
        var res = Client.Check(await invoke(req, m => OutputSanitizer.WriteLineSafe(errWriter, m + "...")));

        bool audioConfigured = false;
        if (p.Enhanced && res["vmId"]?.GetValue<string>() is { Length: > 0 } rawId && Guid.TryParse(rawId, out var vmGuid) && vmGuid != Guid.Empty)
        {
            try
            {
                (configureVmConnect ?? (id => EnsureVmConnectEnhancedAudioConfig(id)))(vmGuid);
                audioConfigured = true;
            }
            catch (Exception e)
            {
                OutputSanitizer.WriteLineSafe(errWriter, $"vmlab: warning: could not pre-configure vmconnect audio settings ({e.Message}). Enable microphone in Show Options > Local Resources > Remote audio > Settings...");
            }
        }

        if (launchVmConnect is not null)
            launchVmConnect(p.Vm);
        else
            Process.Start(new ProcessStartInfo(vmConnectPath, ["localhost", p.Vm]) { UseShellExecute = false });

        OutputSanitizer.WriteLineSafe(outWriter, FormatOpenOutput(p.Vm, p.Enhanced, res, audioConfigured));
        return 0;
    }

    static bool CheckCurrentUserHyperVAccess()
    {
        var me = new WindowsPrincipal(WindowsIdentity.GetCurrent());
        return me.IsInRole(new SecurityIdentifier("S-1-5-32-578")) || me.IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static (string? State, bool Json) ParseStandbyArgs(string[] a)
    {
        const string usage = "usage: vmlab standby [on|off] [--json]";
        string? state = null;
        bool json = false;
        for (int i = 1; i < a.Length; i++)
        {
            if (a[i] == "--json") { json = true; continue; }
            if (a[i].StartsWith('-')) throw new ArgumentException($"unknown option '{a[i]}'. {usage}");
            if (state is not null) throw new ArgumentException($"unexpected argument '{a[i]}'. {usage}");
            var v = a[i].ToLowerInvariant();
            if (v is not ("on" or "off"))
                throw new ArgumentException($"invalid state '{a[i]}'. {usage}");
            state = v;
        }
        return (state, json);
    }

    internal static string FormatStandbyOutput(JsonObject r)
    {
        bool enabled = r["enabled"]?.GetValue<bool>() == true;
        if (!enabled)
            return "standby: off";
        var state = r["state"]?.GetValue<string>() ?? "idle";
        var defaultImage = r["defaultImage"]?.GetValue<string>();
        bool hasImages = r["hasImages"]?.GetValue<bool>() ?? true;
        var detail = state is "ready" or "preparing" or "paused-low-ram" or "idle"
            ? StandbyDetail(state, defaultImage, hasImages)
            : OutputSanitizer.SanitizeSingleLine(state);
        return detail.StartsWith("on (", StringComparison.Ordinal)
            ? $"standby: {detail}"
            : $"standby: on ({detail})";
    }

    internal static async Task<int> RunStandby(
        string[] a,
        TextWriter? stdout = null,
        Func<JsonObject, int, Task<JsonObject>>? call = null)
    {
        var (state, json) = ParseStandbyArgs(a);
        var req = new JsonObject { ["verb"] = "standby" };
        if (state is not null) req["state"] = state;
        var invoke = call ?? ((r, t) => Client.Call(r, t));
        var res = Client.Check(await invoke(req, 120));
        var writer = stdout ?? Console.Out;
        if (json)
            writer.WriteLine(res.ToJsonString());
        else
            OutputSanitizer.WriteLineSafe(writer, FormatStandbyOutput(res));
        return 0;
    }

    internal static async Task<int> RunStatus(
        string[] a,
        TextWriter? stdout = null,
        Func<JsonObject, int, bool, Task<JsonObject>>? call = null,
        string? cliVersion = null)
    {
        if (a.Length != 1) throw new ArgumentException("usage: vmlab status");
        var invoke = call ?? ((req, timeoutSec, checkVersion) => Client.Call(req, timeoutSec, checkVersion: checkVersion));
        var r = Client.Check(await invoke(new JsonObject { ["verb"] = "ping" }, 10, true));
        var list = Client.Check(await invoke(new JsonObject { ["verb"] = "list" }, 900, false));
        (stdout ?? Console.Out).WriteLine(FormatStatus(r, list, cliVersion ?? Program.Version));
        return 0;
    }

    internal enum PipeProbeStatus
    {
        Ok,
        VersionMismatch,
        AccessDenied,
        NotReachable,
        Error,
    }

    internal sealed record PipeProbeResult(
        PipeProbeStatus Status,
        string? ServiceVersion = null,
        string? DefaultImage = null,
        int ImageCount = 0,
        bool? StandbyEnabled = null,
        string? Detail = null);

    internal enum LogReadStatus
    {
        Ok,
        NotFound,
        NotReadable,
    }

    internal sealed record DoctorReport(
        string CliVersion,
        string? ProcessPath,
        string? PathResolvedExe,
        string? UserName,
        string? UserSid,
        bool IsAdmin,
        bool IsHyperVAdmin,
        Client.ServiceState VmmsState,
        Client.ServiceState ServiceState,
        uint ServicePid,
        string InstalledExePath,
        bool InstalledExeExists,
        PipeProbeResult Pipe,
        string LogPath,
        LogReadStatus LogStatus,
        IReadOnlyList<string> RecentLogLines);

    internal static async Task<int> RunDoctor(
        string[] a,
        TextWriter? stdout = null,
        Func<Task<DoctorReport>>? collect = null,
        Architecture? osArch = null)
    {
        if (a.Length != 1) throw new ArgumentException("usage: vmlab doctor");
        var report = await (collect ?? CollectDoctorReportAsync)();
        OutputSanitizer.WriteLineSafe(stdout ?? Console.Out, FormatDoctor(report, osArch));
        return 0;
    }

    static async Task<DoctorReport> CollectDoctorReportAsync()
    {
        var processPath = Environment.ProcessPath;
        var pathExe = FindExecutableOnPath(Environment.GetEnvironmentVariable("PATH"));

        string? userName = null, userSid = null;
        bool isAdmin = false, isHyperVAdmin = false;
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            userName = id.Name;
            userSid = id.User?.Value;
            var principal = new WindowsPrincipal(id);
            isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
            isHyperVAdmin = principal.IsInRole(new SecurityIdentifier("S-1-5-32-578"));
        }
        catch { }

        var vmmsState = Client.QueryServiceState("vmms");
        var (svcState, svcPid) = Client.QueryServiceStatus("vmlab");
        bool exeExists = false;
        try { exeExists = File.Exists(Paths.Exe); } catch { }

        var pipe = await ProbePipeAsync(Program.Version, svcState == Client.ServiceState.Running ? 2000 : 250);
        var logPath = Path.Combine(Paths.Data, "logs", "service.log");
        var (logStatus, logLines) = ReadRecentLogLines(logPath);

        return new DoctorReport(
            CliVersion: Program.Version,
            ProcessPath: processPath,
            PathResolvedExe: pathExe,
            UserName: userName,
            UserSid: userSid,
            IsAdmin: isAdmin,
            IsHyperVAdmin: isHyperVAdmin,
            VmmsState: vmmsState,
            ServiceState: svcState,
            ServicePid: svcPid,
            InstalledExePath: Paths.Exe,
            InstalledExeExists: exeExists,
            Pipe: pipe,
            LogPath: logPath,
            LogStatus: logStatus,
            RecentLogLines: logLines);
    }

    internal static async Task<PipeProbeResult> ProbePipeAsync(string cliVersion, int connectTimeoutMs)
    {
        var (kind, res, err) = await Client.TryPingAsync(connectTimeoutMs);
        return ParsePingProbe(kind, res, err, cliVersion);
    }

    internal static PipeProbeResult ParsePingProbe(Client.PipePingKind kind, JsonObject? res, string? err, string cliVersion)
    {
        if (kind == Client.PipePingKind.Ok)
        {
            if (res is null)
                return new PipeProbeResult(PipeProbeStatus.Error, Detail: "empty ping response");

            string svcVersion = "unknown";
            if (res.TryGetPropertyValue("version", out var verNode) && verNode is not null)
            {
                if (verNode is not JsonValue vv || !vv.TryGetValue<string>(out var rawVer))
                    return new PipeProbeResult(PipeProbeStatus.Error, Detail: "unexpected ping payload: 'version' is not a string");
                if (!string.IsNullOrWhiteSpace(rawVer))
                    svcVersion = rawVer;
            }

            string? defaultImage = null;
            if (res.TryGetPropertyValue("defaultImage", out var defNode) && defNode is not null)
            {
                if (defNode is not JsonValue dv || !dv.TryGetValue<string>(out defaultImage))
                    return new PipeProbeResult(PipeProbeStatus.Error, Detail: "unexpected ping payload: 'defaultImage' is not a string");
            }

            int imageCount = 0;
            if (res.TryGetPropertyValue("images", out var imgNode) && imgNode is not null)
            {
                if (imgNode is not JsonArray arr)
                    return new PipeProbeResult(PipeProbeStatus.Error, Detail: "unexpected ping payload: 'images' is not an array");
                imageCount = arr.Count;
            }

            bool? standby = null;
            if (res.TryGetPropertyValue("standbyEnabled", out var sbNode) && sbNode is not null)
            {
                if (sbNode is not JsonValue sv || !sv.TryGetValue<bool>(out var sbVal))
                    return new PipeProbeResult(PipeProbeStatus.Error, Detail: "unexpected ping payload: 'standbyEnabled' is not a boolean");
                standby = sbVal;
            }

            var status = string.Equals(svcVersion, cliVersion, StringComparison.Ordinal)
                ? PipeProbeStatus.Ok
                : PipeProbeStatus.VersionMismatch;
            return new PipeProbeResult(status, svcVersion, defaultImage, imageCount, standby);
        }

        return kind switch
        {
            Client.PipePingKind.AccessDenied => new PipeProbeResult(PipeProbeStatus.AccessDenied),
            Client.PipePingKind.NotReachable => new PipeProbeResult(PipeProbeStatus.NotReachable, Detail: err),
            _ => new PipeProbeResult(PipeProbeStatus.Error, Detail: err),
        };
    }

    internal static string? FindExecutableOnPath(string? pathEnv, string exeName = "vmlab.exe", Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        var exists = fileExists ?? File.Exists;
        foreach (var raw in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = raw.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var candidate = Path.Combine(Environment.ExpandEnvironmentVariables(dir), exeName);
                if (exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch { }
        }
        return null;
    }

    internal static bool IsDifferentPathBinary(string? processPath, string? pathResolvedExe)
    {
        if (string.IsNullOrWhiteSpace(processPath) || string.IsNullOrWhiteSpace(pathResolvedExe))
            return false;
        try
        {
            var current = Path.GetFullPath(processPath);
            var resolved = Path.GetFullPath(pathResolvedExe);
            return !string.Equals(current, resolved, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return !string.Equals(processPath, pathResolvedExe, StringComparison.OrdinalIgnoreCase);
        }
    }

    const uint LogGenericRead = 0x80000000;
    const uint LogFileShareAll = 0x00000007;
    const uint LogOpenExisting = 3;
    const uint LogFileFlagOpenReparsePoint = 0x00200000;
    const uint LogFileAttributeDirectory = 0x00000010;
    const uint LogFileAttributeReparsePoint = 0x00000400;
    const uint LogInvalidFileAttributes = 0xFFFFFFFF;
    const uint LogFileTypeDisk = 1;
    const uint LogVolumeNameDos = 0;
    const int LogSeFileObject = 1;
    const uint LogOwnerSecurityInformation = 0x00000001;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct LogHandleFileInfo
    {
        public uint FileAttributes;
        public ulong CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    static bool IsTrustedLogOwner(string? ownerSid) =>
        ownerSid is "S-1-5-18" or "S-1-5-32-544" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    static string? GetHandleOwnerSid(SafeFileHandle handle)
    {
        if (GetSecurityInfo(handle, LogSeFileObject, LogOwnerSecurityInformation, out var ownerSidPtr, out _, out _, out _, out var sdPtr) != 0)
            return null;
        try
        {
            return ownerSidPtr != 0 ? new SecurityIdentifier(ownerSidPtr).Value : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (sdPtr != 0) LocalFree(sdPtr);
        }
    }

    static string? GetLogFinalPath(SafeFileHandle handle)
    {
        var buf = new char[512];
        uint n = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, LogVolumeNameDos);
        if (n >= buf.Length)
        {
            buf = new char[n + 1];
            n = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, LogVolumeNameDos);
        }
        if (n == 0 || n >= buf.Length) return null;
        var s = new string(buf, 0, (int)n);
        return s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s[4..] : s;
    }

    static string GetLogLongPath(string path)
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

    internal static (LogReadStatus Status, string[] Lines) ReadRecentLogLines(
        string logPath,
        int maxLines = 10,
        bool requireTrustedOwner = true)
    {
        try
        {
            var fullLogPath = Path.GetFullPath(logPath);
            var logsDir = Path.GetDirectoryName(fullLogPath);
            if (string.IsNullOrWhiteSpace(logsDir))
                return (LogReadStatus.NotReadable, []);

            // Check parent data directory for reparse points when its attributes are readable (non-admin callers
            // lack READ_CONTROL on C:\ProgramData\vmlab, so skip only if attributes cannot be read).
            var dataDir = Path.GetDirectoryName(logsDir);
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                var dataAttrs = GetFileAttributesW(dataDir);
                if (dataAttrs == LogInvalidFileAttributes)
                {
                    int dataErr = Marshal.GetLastWin32Error();
                    if (dataErr is 2 or 3)
                        return (LogReadStatus.NotFound, []);
                }
                else if ((dataAttrs & LogFileAttributeReparsePoint) != 0)
                {
                    return (LogReadStatus.NotReadable, []);
                }
            }

            var logsAttrs = GetFileAttributesW(logsDir);
            if (logsAttrs == LogInvalidFileAttributes)
            {
                int logsErr = Marshal.GetLastWin32Error();
                return (logsErr is 2 or 3 ? LogReadStatus.NotFound : LogReadStatus.NotReadable, []);
            }
            if ((logsAttrs & LogFileAttributeReparsePoint) != 0 || (logsAttrs & LogFileAttributeDirectory) == 0)
                return (LogReadStatus.NotReadable, []);

            if (requireTrustedOwner)
            {
                var dirOwner = new DirectoryInfo(logsDir)
                    .GetAccessControl(AccessControlSections.Owner)
                    .GetOwner(typeof(SecurityIdentifier))?.Value;
                if (!IsTrustedLogOwner(dirOwner))
                    return (LogReadStatus.NotReadable, []);
            }

            var handle = CreateFileW(
                fullLogPath,
                LogGenericRead,
                LogFileShareAll,
                0,
                LogOpenExisting,
                LogFileFlagOpenReparsePoint,
                0);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                handle.Dispose();
                return (err is 2 or 3 ? LogReadStatus.NotFound : LogReadStatus.NotReadable, []);
            }

            FileStream? fs = null;
            try
            {
                if (GetFileType(handle) != LogFileTypeDisk)
                    return (LogReadStatus.NotReadable, []);
                if (!GetFileInformationByHandle(handle, out var info)
                    || (info.FileAttributes & (LogFileAttributeDirectory | LogFileAttributeReparsePoint)) != 0)
                    return (LogReadStatus.NotReadable, []);

                var finalPath = GetLogFinalPath(handle);
                var expectedDir = GetLogLongPath(logsDir).TrimEnd('\\');
                var finalDir = finalPath is not null ? Path.GetDirectoryName(finalPath)?.TrimEnd('\\') : null;
                if (finalPath is null
                    || !string.Equals(finalDir, expectedDir, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetFileName(finalPath), Path.GetFileName(fullLogPath), StringComparison.OrdinalIgnoreCase))
                    return (LogReadStatus.NotReadable, []);

                if (requireTrustedOwner && !IsTrustedLogOwner(GetHandleOwnerSid(handle)))
                    return (LogReadStatus.NotReadable, []);

                fs = new FileStream(handle, FileAccess.Read);
                const int tailBytes = 65536;
                bool skippedPartial = false;
                if (fs.Length > tailBytes)
                {
                    fs.Seek(-tailBytes, SeekOrigin.End);
                    skippedPartial = true;
                }
                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                if (skippedPartial)
                    _ = sr.ReadLine();
                var queue = new Queue<string>(maxLines + 1);
                while (sr.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (queue.Count == maxLines) queue.Dequeue();
                    queue.Enqueue(OutputSanitizer.SanitizeSingleLine(line));
                }
                return (LogReadStatus.Ok, queue.ToArray());
            }
            finally
            {
                if (fs is not null) fs.Dispose();
                else handle.Dispose();
            }
        }
        catch (UnauthorizedAccessException)
        {
            return (LogReadStatus.NotReadable, []);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return (LogReadStatus.NotFound, []);
        }
        catch
        {
            return (LogReadStatus.NotReadable, []);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributesW(string lpFileName);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFileType(SafeFileHandle hFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle hFile, out LogHandleFileInfo lpFileInformation);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetLongPathNameW(string lpszShortPath, [Out] char[] lpszLongPath, uint cchBuffer);

    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityInfo(
        SafeFileHandle handle, int objectType, uint securityInfo,
        out nint ppsidOwner, out nint ppsidGroup, out nint ppDacl, out nint ppSacl, out nint ppSecurityDescriptor);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint hMem);

    internal static string FormatDoctor(DoctorReport report, Architecture? osArch = null)
    {
        static string FormatState(Client.ServiceState state) => state switch
        {
            Client.ServiceState.Running => "running",
            Client.ServiceState.Stopped => "stopped",
            Client.ServiceState.StartPending => "starting",
            Client.ServiceState.StopPending => "stopping",
            Client.ServiceState.NotInstalled => "not installed",
            _ => "unknown",
        };

        var cliPath = string.IsNullOrWhiteSpace(report.ProcessPath)
            ? "(unknown)"
            : OutputSanitizer.SanitizeSingleLine(report.ProcessPath);
        bool pathShadowed = IsDifferentPathBinary(report.ProcessPath, report.PathResolvedExe);

        var user = string.IsNullOrWhiteSpace(report.UserName)
            ? "(unknown)"
            : OutputSanitizer.SanitizeSingleLine(report.UserName);
        var sid = string.IsNullOrWhiteSpace(report.UserSid)
            ? "(unknown)"
            : OutputSanitizer.SanitizeSingleLine(report.UserSid);
        var role = report.IsAdmin ? "Administrator" : "standard user";
        var hvAdmin = report.IsHyperVAdmin
            ? "yes"
            : report.IsAdmin ? "no" : "no (needed for 'vmlab open')";

        var svcState = report.ServiceState == Client.ServiceState.Running && report.ServicePid > 0
            ? $"running (PID {report.ServicePid})"
            : FormatState(report.ServiceState);
        var binState = report.InstalledExeExists ? "present" : "missing";
        var installedExe = OutputSanitizer.SanitizeSingleLine(report.InstalledExePath);

        string pipeSummary = report.Pipe.Status switch
        {
            PipeProbeStatus.Ok =>
                $"ok ({Errors.FormatVersion(report.Pipe.ServiceVersion)}, default image: {(report.Pipe.ImageCount > 0 && !string.IsNullOrWhiteSpace(report.Pipe.DefaultImage) ? OutputSanitizer.SanitizeSingleLine(report.Pipe.DefaultImage) : "none")}, standby: {(report.Pipe.StandbyEnabled == true ? "on" : "off")})",
            PipeProbeStatus.VersionMismatch =>
                $"version mismatch (service {Errors.FormatVersion(report.Pipe.ServiceVersion)}, CLI {Errors.FormatVersion(report.CliVersion)})",
            PipeProbeStatus.AccessDenied => "access denied",
            PipeProbeStatus.NotReachable => "not reachable",
            _ => $"error ({OutputSanitizer.SanitizeSingleLine(report.Pipe.Detail ?? "unknown error")})",
        };

        var lines = new List<string>
        {
            $"CLI:      {Errors.FormatVersion(report.CliVersion)} ({cliPath})",
        };
        if (pathShadowed)
            lines.Add($"  Warning: 'vmlab' on PATH points to {OutputSanitizer.SanitizeSingleLine(report.PathResolvedExe!)}");
        else if (string.IsNullOrWhiteSpace(report.PathResolvedExe) && report.Pipe.Status == PipeProbeStatus.Ok)
            lines.Add("  Note: 'vmlab' was not found on PATH in this terminal. Open a new terminal or add its folder to PATH.");
        lines.Add($"Account:  {user} ({sid}), {role}, Hyper-V Administrators: {hvAdmin}");
        lines.Add($"Hyper-V:  {FormatState(report.VmmsState)}");
        lines.Add($"Service:  {svcState}, binary: {installedExe} ({binState})");
        lines.Add($"Pipe:     {pipeSummary}");

        lines.Add("");
        switch (report.LogStatus)
        {
            case LogReadStatus.NotFound:
                lines.Add("Recent log: (no log file yet)");
                break;
            case LogReadStatus.NotReadable:
                lines.Add("Recent log: (not readable)");
                break;
            case LogReadStatus.Ok when report.RecentLogLines.Count == 0:
                lines.Add("Recent log: (empty)");
                break;
            default:
                lines.Add($"Recent log: {OutputSanitizer.SanitizeSingleLine(report.LogPath)} (last {report.RecentLogLines.Count} {(report.RecentLogLines.Count == 1 ? "line" : "lines")})");
                foreach (var l in report.RecentLogLines)
                    lines.Add($"  {OutputSanitizer.SanitizeSingleLine(l)}");
                break;
        }

        if (DoctorNextStep(report, pathShadowed, osArch) is { } nextStep)
        {
            lines.Add("");
            lines.Add($"Next step: {nextStep}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    static string? DoctorNextStep(DoctorReport report, bool pathShadowed, Architecture? osArch)
    {
        var installerHint = Help.InstallerName(report.ProcessPath, osArch);
        if (report.VmmsState == Client.ServiceState.NotInstalled)
            return $"Hyper-V is not installed. Run the vmlab MSI installer ({installerHint} or install.ps1) to enable Hyper-V and install vmlab.";
        if (report.VmmsState == Client.ServiceState.Stopped)
            return "Hyper-V (vmms) is stopped. Start it as administrator ('net start vmms').";
        if (report.VmmsState is Client.ServiceState.StartPending or Client.ServiceState.StopPending)
            return "Wait a few seconds for Hyper-V (vmms) to finish changing state, then run 'vmlab doctor' again.";
        if (report.ServiceState == Client.ServiceState.NotInstalled)
            return $"Install the vmlab service by running {installerHint} or install.ps1.";
        if (report.ServiceState == Client.ServiceState.Stopped)
            return $"Start the vmlab service as administrator ('net start vmlab') or reinstall with {installerHint}.";
        if (report.ServiceState is Client.ServiceState.StartPending or Client.ServiceState.StopPending)
            return "Wait a few seconds for the vmlab service to finish changing state, then run 'vmlab doctor' again.";

        switch (report.Pipe.Status)
        {
            case PipeProbeStatus.AccessDenied:
                var userArg = Errors.FormatSafeUser(report.UserName);
                return userArg is not null
                    ? $"Grant non-admin access for {userArg} by running: msiexec /i {installerHint} VMLAB_USER={userArg}"
                    : $"Grant non-admin access by running: msiexec /i {installerHint} VMLAB_USER=<DOMAIN\\name>";
            case PipeProbeStatus.VersionMismatch:
                var cmp = Errors.CompareVersions(report.CliVersion, report.Pipe.ServiceVersion);
                if (cmp > 0)
                    return $"Upgrade the vmlab service by running the newer MSI installer ({installerHint} or install.ps1).";
                if (cmp < 0)
                    return "Open a new terminal or run the newer vmlab installation (the running service is newer than this CLI).";
                return $"Reinstall vmlab using {installerHint} or install.ps1 to align CLI and service versions.";
            case PipeProbeStatus.NotReachable:
            case PipeProbeStatus.Error:
                return "Restart the vmlab service as administrator ('net stop vmlab' then 'net start vmlab').";
            case PipeProbeStatus.Ok:
                if (pathShadowed)
                {
                    var shadowExe = OutputSanitizer.SanitizeSingleLine(report.PathResolvedExe!);
                    return $"'vmlab' on PATH points to {shadowExe}. Open a new terminal or remove the stale binary so {Paths.Exe} is used.";
                }
                if (report.Pipe.ImageCount == 0)
                    return Help.IsArm64(report.ProcessPath, osArch)
                        ? "Create your first base image in an Administrator terminal: vmlab image add --source <windows-arm64.iso>"
                        : "Create your first base image: vmlab image add --eval";
                return null;
            default:
                return null;
        }
    }

    internal static async Task<int> RunExec(
        string[] a,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Func<string, string>? readFile = null,
        Func<JsonObject, int, Action<string>?, Task<JsonObject>>? call = null)
    {
        var p = ParseExecArgs(a);
        if (p.Help)
        {
            (stdout ?? Console.Out).WriteLine(Help.ForCommand("exec")!);
            return 0;
        }
        return await Job(p.Vm, () =>
        {
            var script = p.ScriptFile is not null ? (readFile ?? File.ReadAllText)(p.ScriptFile) : p.Script;
            if (string.IsNullOrWhiteSpace(script)) throw new ArgumentException("nothing to run");
            return new JsonObject { ["verb"] = p.Admin ? "exec-admin" : "exec", ["name"] = p.Vm, ["script"] = script, ["timeout"] = p.Timeout };
        }, p.Timeout, p.Json, stdout, stderr, call);
    }

    // Runs exec/ui/cp and prints the result: as usual, or with json as one Outcome object (stdout and stderr inside it).
    static async Task<int> Job(
        string vm,
        Func<JsonObject> buildReq,
        int? timeoutSec,
        bool json,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Func<JsonObject, int, Action<string>?, Task<JsonObject>>? call = null)
    {
        var outWriter = stdout ?? Console.Out;
        var errWriter = stderr ?? Console.Error;
        var sw = Stopwatch.StartNew();
        if (json && stdout is null)
            Console.CancelKeyPress += (_, _) => { outWriter.WriteLine(Outcome.From(vm, null, "cancelled", timeoutSec, sw.Elapsed.TotalSeconds).ToJsonString()); Environment.Exit(130); };
        JsonObject? r = null; string? error = null;
        try
        {
            var req = buildReq();
            Action<string>? progress = json ? null : m => OutputSanitizer.WriteLineSafe(errWriter, m);
            r = call is not null
                ? await call(req, (timeoutSec ?? 720) + 180, progress)
                : await Client.Call(req, (timeoutSec ?? 720) + 180, progress);
        }
        catch (Exception e) when (json) { error = e.Message; }
        var o = Outcome.From(vm, r, error, timeoutSec, sw.Elapsed.TotalSeconds);
        return WriteJobResult(o, json, outWriter, errWriter);
    }

    internal static int WriteJobResult(JsonObject o, bool json, TextWriter stdout, TextWriter stderr)
    {
        if (json)
        {
            stdout.WriteLine(o.ToJsonString());
            stdout.Flush();
            return Outcome.ExitCode(o);
        }
        OutputSanitizer.WriteSafe(stdout, o["stdout"]?.GetValue<string>() ?? "");
        OutputSanitizer.WriteSafe(stderr, o["stderr"]?.GetValue<string>() ?? "");
        var outcome = o["outcome"]!.GetValue<string>();
        if (outcome is "vm_error" or "cancelled") throw new InvalidOperationException(OutputSanitizer.Sanitize(o["error"]!.GetValue<string>()));
        if (outcome == "timeout")
            OutputSanitizer.WriteLineSafe(stderr, $"vmlab: {o["error"]?.GetValue<string>() ?? ""} (use --timeout <sec> to allow longer)");
        return Outcome.ExitCode(o);
    }

    // "default *  Windows 11 Enterprise Evaluation, 26100.1742   18.3 GB  2 VMs  evaluation until 2027-03-05"
    internal static string ImageLine(JsonObject i) =>
        $"{i["name"],-20} {(i["default"]?.GetValue<bool>() == true ? "*" : " ")} {(i["windows"]?.GetValue<string>() is { } w ? OutputSanitizer.SanitizeSingleLine(w) : "(Windows version shows after its first VM)"),-48} {i["sizeGB"],5} GB  {i["vms"]} VM{(i["vms"]?.GetValue<int>() == 1 ? "" : "s")}" +
        (i["evalExpires"]?.GetValue<string>() is { } e ? $"  evaluation until {e}" : "") +
        (string.Equals(i["adminUser"]?.GetValue<string>(), ImageInfo.LegacyAdminUser, StringComparison.OrdinalIgnoreCase) ? "  (legacy admin desktop)" : "") +
        (i["exists"]?.GetValue<bool>() == false ? "  (file missing)" : "");

    internal static string NewReadyMessage(JsonObject r) =>
        $"{r["name"]} is ready ({r["sec"]} s): image '{r["image"]}' ({OutputSanitizer.SanitizeSingleLine(r["windows"]?.GetValue<string>() ?? "")}), {Cores(r["cpu"])}, {r["memGB"]} GB" +
        (r["dynamicMemory"]?.GetValue<bool>() == false ? " (static)" : "") +
        (r["secureBoot"]?.GetValue<bool>() == false ? ", no secure boot" : "") +
        (r["provision"]?.GetValue<string>() is { Length: > 0 } p ? $", provisioned with '{OutputSanitizer.SanitizeSingleLine(p)}'" : "");

    internal static void WriteProvisionFailureOutput(JsonObject r, TextWriter stderr)
    {
        if (r["ok"]?.GetValue<bool>() != true
            && r["provisionOutput"]?.GetValue<string>() is { Length: > 0 } rawProvOut
            && OutputSanitizer.Sanitize(rawProvOut).TrimEnd() is { Length: > 0 } provOut)
        {
            OutputSanitizer.WriteLineSafe(stderr, provOut);
        }
    }

    internal static void ValidateVmName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !Config.ValidName(name))
            throw new ArgumentException("VM names are 2-40 letters, digits, '.', '_' or '-'");
        if (name.StartsWith("vmlab-standby", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("VM names starting with 'vmlab-standby' are reserved for internal standby VMs");
    }

    internal static JsonObject ParseNewArgs(string[] a, Func<string, ImageBuilder.ProvisionPayload>? readProvision = null)
    {
        const string usage = "usage: vmlab new [name] [--image <image>] [--cpu <n>] [--memory <GB>] [--static-memory] [--offline] [--no-secure-boot] [--provision <file>]";
        var req = new JsonObject { ["verb"] = "new" };
        string? provision = null;
        for (int i = 1; i < a.Length; i++)
        {
            var flag = a[i];
            if (flag == "--offline") { req["offline"] = true; continue; }
            if (flag == "--static-memory") { req["staticMemory"] = true; continue; }
            if (flag == "--no-secure-boot") { req["noSecureBoot"] = true; continue; }
            if (flag == "--provision")
            {
                if (provision is not null) throw new ArgumentException($"unexpected '--provision' after --provision <file>. {usage}");
                if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"--provision needs a file path. {usage}");
                provision = a[++i];
                continue;
            }
            if (flag is "--image" or "--cpu" or "--memory")
            {
                if (i + 1 >= a.Length) throw new ArgumentException($"{flag} needs a value. {usage}");
                var v = a[++i];
                if (flag == "--image") req["image"] = v;
                else req[flag == "--cpu" ? "cpu" : "memGB"] = int.TryParse(v, out var n) ? n : throw new ArgumentException($"{flag} needs a number, not '{v}'");
                continue;
            }
            if (flag.StartsWith('-') || req["name"] is not null) throw new ArgumentException($"unexpected '{flag}'. {usage}");
            req["name"] = flag;
        }
        if (provision is not null)
            ImageBuilder.AttachProvision(req, provision, readProvision);
        return req;
    }

    internal sealed record ExecArgs(string Vm, bool Admin, bool Json, int Timeout, string? Script, string? ScriptFile = null, bool Help = false);

    internal static ExecArgs ParseExecArgs(string[] a)
    {
        const string usage = "usage: vmlab exec <vm> [--admin] [--timeout <sec>] [--json] -- <command>   or   --file <script.ps1>";
        string? vm = null, scriptFile = null, script = null;
        bool admin = false, json = false;
        int timeout = 600;
        // vmlab's own options may appear before or after <vm>; the command starts at '--' or at the first other word after <vm>.
        for (int i = 1; i < a.Length; i++)
        {
            var tok = a[i];
            if (Program.IsHelpFlag(tok)) return new ExecArgs("", false, false, 600, null, Help: true);
            if (tok == "--admin") admin = true;
            else if (tok == "--json") json = true;
            else if (tok == "--timeout")
            {
                if (i + 1 >= a.Length || !int.TryParse(a[++i], out timeout) || timeout is < 10 or > 3600)
                    throw new ArgumentException("--timeout needs a number of seconds from 10 to 3600");
            }
            else if (tok == "--file")
            {
                if (scriptFile is not null) throw new ArgumentException("unexpected '--file' after --file <script>");
                if (i + 1 >= a.Length) throw new ArgumentException("--file needs the path of a .ps1 script");
                scriptFile = a[++i];
            }
            else if (tok == "--")
            {
                if (vm is null) throw new ArgumentException($"missing VM name before '--'. {usage}");
                if (scriptFile is not null) throw new ArgumentException("unexpected '--' after --file <script>");
                script = string.Join(" ", a[(i + 1)..]);
                break;
            }
            else if (vm is null)
            {
                if (tok.StartsWith('-')) throw new ArgumentException($"unknown option '{tok}' (expected a VM name). {usage}");
                vm = tok;
            }
            else if (scriptFile is not null)
            {
                throw new ArgumentException($"unexpected '{tok}' after --file <script>");
            }
            else if (tok.StartsWith('-'))
            {
                throw new ArgumentException($"unknown option '{tok}' (use '--' before a command starting with '-'). {usage}");
            }
            else
            {
                script = string.Join(" ", a[i..]);
                break;
            }
        }
        if (vm is null || a.Length < 3) throw new ArgumentException(usage);
        if (scriptFile is null && string.IsNullOrWhiteSpace(script)) throw new ArgumentException("nothing to run");
        return new ExecArgs(vm, admin, json, timeout, script, scriptFile);
    }

    internal sealed record UiArgsResult(string Vm, string[] Args, bool Json, int Timeout, bool Help = false);

    internal static UiArgsResult ParseUiArgs(string[] a)
    {
        const string usage = "usage: vmlab ui <vm> <command> ... [--json]   (vmlab ui <vm> --help lists the commands)";
        // Everything after the VM name goes to vmlab-ui in the VM as is: 'vmlab ui vm1 invoke Save -a notepad'.
        // --json anywhere (including before <vm>, unless after an explicit '--' right after <vm>) is vmlab's.
        bool json = false;
        var rest = new List<string>(Math.Max(0, a.Length - 1));
        for (int i = 1; i < a.Length; i++)
        {
            var tok = a[i];
            if (rest.Count == 0 && Program.IsHelpFlag(tok))
                return new UiArgsResult("", [], false, 60, Help: true);
            if (tok == "--" && rest.Count == 1 && !rest[0].StartsWith('-'))
            {
                rest.AddRange(a[(i + 1)..]);
                break;
            }
            if (tok == "--json") json = true;
            else rest.Add(tok);
        }
        if (rest.Count == 0) throw new ArgumentException(usage);
        if (rest[0].StartsWith('-')) throw new ArgumentException($"unknown option '{rest[0]}' (expected a VM name). {usage}");
        if (rest.Count < 2) throw new ArgumentException(usage);
        var uiArgs = rest.Skip(1).ToArray();
        return new UiArgsResult(rest[0], uiArgs, json, UiTimeout(uiArgs));
    }

    internal sealed record CpArgs(string Vm, JsonObject Req, bool Json);

    internal static CpArgs ParseCpArgs(string[] a)
    {
        const string usage = "usage: vmlab cp <src> <dst> [--json]  (one side is <vm>:<path>)";
        bool json = false, afterSep = false;
        var pos = new List<string>(2);
        for (int i = 1; i < a.Length; i++)
        {
            var tok = a[i];
            if (!afterSep && tok == "--") { afterSep = true; continue; }
            if (!afterSep && tok == "--json") { json = true; continue; }
            if (!afterSep && tok.StartsWith('-')) throw new ArgumentException($"unknown option '{tok}'. {usage}");
            pos.Add(tok);
        }
        if (pos.Count != 2) throw new ArgumentException(usage);
        var (srcVm, srcPath) = SplitVm(pos[0]); var (dstVm, dstPath) = SplitVm(pos[1]);
        if ((srcVm is null) == (dstVm is null)) throw new ArgumentException("exactly one side must be <vm>:<path>, e.g. vm1:C:\\app");
        var req = srcVm is null
            ? new JsonObject { ["verb"] = "cp-in", ["name"] = dstVm, ["src"] = Path.GetFullPath(srcPath), ["dst"] = dstPath }
            : new JsonObject { ["verb"] = "cp-out", ["name"] = srcVm, ["src"] = srcPath, ["dst"] = Path.GetFullPath(dstPath) };
        return new CpArgs((srcVm ?? dstVm)!, req, json);
    }

    internal static bool ParseListArgs(string[] a)
    {
        const string usage = "usage: vmlab list [--json]";
        bool json = false;
        for (int i = 1; i < a.Length; i++)
        {
            if (a[i] == "--json") json = true;
            else if (a[i].StartsWith('-')) throw new ArgumentException($"unknown option '{a[i]}'. {usage}");
            else throw new ArgumentException(usage);
        }
        return json;
    }

    static string[] ParsePositional(string[] a, int start, int count, string firstExpected, string usage, int? maxCount = null)
    {
        if (a.Length > start && a[start].StartsWith('-'))
            throw new ArgumentException($"unknown option '{a[start]}' (expected {firstExpected}). {usage}");
        for (int i = start + 1; i < a.Length; i++)
            if (a[i].StartsWith('-'))
                throw new ArgumentException($"unknown option '{a[i]}'. {usage}");
        var n = a.Length - start;
        var max = maxCount ?? count;
        if (n < count || n > max)
            throw new ArgumentException(usage);
        return a[start..];
    }

    internal static string ParseSingleVmArgs(string[] a, string usage) =>
        ParsePositional(a, 1, 1, "a VM name", usage)[0];

    internal static JsonObject ParseNetArgs(string[] a)
    {
        const string usage = "usage: vmlab net <vm> [on|off]";
        var p = ParsePositional(a, 1, 1, "a VM name", usage, maxCount: 2);
        var req = new JsonObject { ["verb"] = "net", ["name"] = p[0] };
        if (p.Length == 2)
        {
            var state = p[1].ToLowerInvariant();
            if (state is not ("on" or "off"))
                throw new ArgumentException($"invalid state '{p[1]}'. {usage}");
            req["state"] = state;
        }
        return req;
    }

    internal static string FormatNetState(string vm, string? state) => state switch
    {
        "on" => $"{vm} network is on (internet only)",
        "off" => $"{vm} network is off",
        _ => $"{vm} network is {state ?? "unknown"}",
    };

    internal static (string Vm, string Dst) ParseScreenshotArgs(string[] a)
    {
        var p = ParsePositional(a, 1, 2, "a VM name", "usage: vmlab screenshot <vm> <file.png>");
        return (p[0], Path.GetFullPath(p[1]));
    }

    internal sealed record RecordArgs(string Vm, JsonObject Req, string? StopDst);

    internal static RecordArgs ParseRecordArgs(string[] a)
    {
        const string usage = "usage: vmlab record <vm> --start [--fps <n>] [--max-edge <px>] [--cursor] [--duration-sec <n>]   or   vmlab record <vm> --stop <file.mp4>";
        if (a.Length > 1 && a[1].StartsWith('-'))
            throw new ArgumentException(a[1] is "--start" or "--stop" or "--fps" or "--max-edge" or "--cursor" or "--duration-sec"
                ? $"unexpected option '{a[1]}' before <vm> (put the VM name first). {usage}"
                : $"unknown option '{a[1]}' (expected a VM name). {usage}");
        if (a.Length < 3) throw new ArgumentException(usage);
        var vm = a[1];
        if (a[2] == "--stop")
        {
            if (a.Length != 4) throw new ArgumentException(usage);
            if (a[3].StartsWith('-')) throw new ArgumentException($"unexpected '{a[3]}'. {usage}");
            var dst = Path.GetFullPath(a[3]);
            return new RecordArgs(vm, new JsonObject { ["verb"] = "record-stop", ["name"] = vm, ["dst"] = dst }, dst);
        }
        if (a[2] != "--start") throw new ArgumentException(usage);
        var req = new JsonObject { ["verb"] = "record-start", ["name"] = vm };
        for (int i = 3; i < a.Length; i++)
        {
            if (a[i] == "--cursor") { req["cursor"] = true; continue; }
            var flag = a[i];
            var key = flag switch { "--fps" => "fps", "--max-edge" => "maxEdge", "--duration-sec" => "durationSec", _ => throw new ArgumentException($"unexpected '{flag}'. {usage}") };
            if (i + 1 >= a.Length || !int.TryParse(a[++i], out var n)) throw new ArgumentException($"{flag} needs a number");
            req[key] = n;
        }
        return new RecordArgs(vm, req, null);
    }

    internal static (bool All, string[] Names) ParseRmArgs(string[] a)
    {
        const string usage = "usage: vmlab rm <vm> [<vm>...]   or   vmlab rm --all";
        if (a.Length < 2) throw new ArgumentException(usage);
        if (a[1] == "--all")
        {
            if (a.Length != 2) throw new ArgumentException(usage);
            return (true, []);
        }
        foreach (var arg in a[1..])
        {
            if (arg == "--all") throw new ArgumentException(usage);
            if (arg.StartsWith('-')) throw new ArgumentException($"unknown option '{arg}' (expected a VM name). {usage}");
        }
        return (false, a[1..]);
    }

    internal static bool ParseImagesArgs(string[] a)
    {
        const string usage = "usage: vmlab images [--json]";
        bool json = false;
        for (int i = 1; i < a.Length; i++)
        {
            if (a[i] == "--json") json = true;
            else if (a[i].StartsWith('-')) throw new ArgumentException($"unknown option '{a[i]}'. {usage}");
            else throw new ArgumentException(usage);
        }
        return json;
    }

    internal static async Task<int> ListImagesAsync(
        bool json = false,
        TextWriter? stdout = null,
        Func<JsonObject, Task<JsonObject>>? call = null,
        bool? isArm64 = null)
    {
        var invoke = call ?? (req => Client.Call(req));
        var images = Client.Check(await invoke(new JsonObject { ["verb"] = "images" }))["images"]!.AsArray();
        var writer = stdout ?? Console.Out;
        if (json) writer.WriteLine(images.ToJsonString());
        else OutputSanitizer.WriteLineSafe(writer, FormatImageList(images, isArm64 ?? Help.IsArm64()));
        return 0;
    }

    internal static string FormatImageList(JsonArray images, bool isArm64)
    {
        if (images.Count == 0)
            return Errors.NoBaseImages(isArm64);
        return string.Join(Environment.NewLine, images.Select(i => ImageLine(i!.AsObject())));
    }

    internal sealed record ImageArgs(
        string Verb,
        string? Target = null,
        string? NewImage = null,
        bool Eval = false,
        string? Source = null,
        string? Provision = null,
        bool Force = false,
        bool Json = false);

    internal static ImageArgs ParseImageArgs(string[] a)
    {
        const string usage = "usage: vmlab image add (--eval | --source <iso|vhdx>) [--name <image>] [--provision <file>] [--force]  |  vmlab image list [--json]  |  vmlab image save <vm> --name <image>  |  vmlab image default <image>  |  vmlab image rm <image>";
        const string addUsage = "usage: vmlab image add (--eval | --source <windows.iso | windows.vhdx>) [--name <image>] [--provision <file>] [--force]";
        if (a.Length < 2) throw new ArgumentException(usage);
        if (a[1] == "list")
        {
            const string listUsage = "usage: vmlab image list [--json]";
            bool json = false;
            for (int i = 2; i < a.Length; i++)
            {
                if (a[i] == "--json") json = true;
                else if (a[i].StartsWith('-')) throw new ArgumentException($"unknown option '{a[i]}'. {listUsage}");
                else throw new ArgumentException(listUsage);
            }
            return new ImageArgs("images", Json: json);
        }
        if (a[1] == "add")
        {
            bool eval = false, force = false;
            string? source = null, name = null, provision = null;
            for (int i = 2; i < a.Length; i++)
            {
                switch (a[i])
                {
                    case "--eval": eval = true; break;
                    case "--force": force = true; break;
                    case "--source":
                        if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"--source needs a file path. {addUsage}");
                        source = a[++i]; break;
                    case "--name":
                        if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"--name needs an image name. {addUsage}");
                        name = a[++i]; break;
                    case "--provision":
                        if (i + 1 >= a.Length || a[i + 1].StartsWith('-')) throw new ArgumentException($"--provision needs a file path. {addUsage}");
                        provision = a[++i]; break;
                    case "--image":
                        throw new ArgumentException($"unknown option '--image' (use '--source <file>' for the ISO or VHDX, and '--name <image>' to name it). {addUsage}");
                    default:
                        throw new ArgumentException(a[i].StartsWith('-') ? $"unknown option '{a[i]}'. {addUsage}" : $"unexpected '{a[i]}'. {addUsage}");
                }
            }
            if (eval && source is not null) throw new ArgumentException("use either --eval or --source, not both");
            if (!eval && source is null) throw new ArgumentException($"specify --eval or --source <windows.iso | windows.vhdx>. {addUsage}");
            var imageName = name ?? Config.DefaultName;
            if (!Config.ValidName(imageName)) throw new ArgumentException("image names are 2-40 letters, digits, '.', '_' or '-'");
            return new ImageArgs("image-add", Target: imageName, Eval: eval, Source: source, Provision: provision, Force: force);
        }
        if (a[1] == "rm")
            return new ImageArgs("image-rm", Target: ParsePositional(a, 2, 1, "an image name", usage)[0]);
        if (a[1] == "default")
            return new ImageArgs("image-default", Target: ParsePositional(a, 2, 1, "an image name", usage)[0]);
        if (a[1] == "save")
        {
            if (a.Length > 2 && a[2].StartsWith('-'))
                throw new ArgumentException(a[2] == "--name"
                    ? $"unexpected option '--name' before <vm> (put the VM name first). {usage}"
                    : $"unknown option '{a[2]}' (expected a VM name). {usage}");
            if (a.Length != 5 || a[3] != "--name")
            {
                if (a.Skip(2).FirstOrDefault(x => x.StartsWith('-') && x != "--name") is { } flag)
                    throw new ArgumentException($"unknown option '{flag}'. {usage}");
                throw new ArgumentException(usage);
            }
            if (a[4].StartsWith('-'))
                throw new ArgumentException($"unknown option '{a[4]}' (expected an image name after --name). {usage}");
            return new ImageArgs("image-save", Target: a[2], NewImage: a[4]);
        }
        if (a[1].StartsWith('-')) throw new ArgumentException($"unknown option '{a[1]}'. {usage}");
        throw new ArgumentException(usage);
    }

    internal static JsonObject BuildImageAddRequest(
        ImageArgs p,
        Architecture? osArch = null,
        Func<string, ImageBuilder.ProvisionPayload>? readProvision = null,
        Func<string, string>? validateSource = null,
        bool? isAdmin = null)
    {
        if (p.Eval && (osArch ?? RuntimeInformation.OSArchitecture) != Architecture.X64)
            throw new ArgumentException("Microsoft's evaluation of Windows 11 Enterprise is only for x64 PCs. On an Arm PC, use an Arm64 ISO with --source; see 'Where to get a Windows image' in docs/setup.md.");
        if (p.Source is not null && !(isAdmin ?? Setup.IsAdmin()))
            throw new UnauthorizedAccessException("building an image from a local --source file requires an elevated administrator terminal. Open an Administrator terminal and run the command again, or use --eval (x64, no admin needed).");
        var req = new JsonObject
        {
            ["verb"] = "image-add",
            ["image"] = p.Target ?? Config.DefaultName,
            ["eval"] = p.Eval,
            ["force"] = p.Force,
        };
        if (p.Source is not null)
            req["source"] = (validateSource ?? ImageBuilder.ValidateLocalSourcePath)(p.Source);
        if (p.Provision is not null)
            ImageBuilder.AttachProvision(req, p.Provision, readProvision);
        return req;
    }

    internal static string FormatImageAddSuccess(JsonObject r)
    {
        var name = r["image"]!.GetValue<string>();
        bool isDefault = r["default"]?.GetValue<bool>() == true;
        var lines = new List<string>
        {
            isDefault ? $"Image '{name}' is ready (the default)." : $"Image '{name}' is ready.",
        };
        if (r["evalExpires"]?.GetValue<string>() is { Length: > 0 } expires)
        {
            lines.Add($"It is Microsoft's Windows 11 Enterprise evaluation, which expires on {expires} ({Eval.Days} days from now).");
            lines.Add($"After that, Windows in its VMs shuts down every hour. To start a new 90 days: vmlab image add --eval{(name == Config.DefaultName ? "" : $" --name {name}")} --force (this deletes its VMs)");
        }
        lines.Add(isDefault ? "Try: vmlab new" : $"Try: vmlab new --image {name}");
        return string.Join(Environment.NewLine, lines);
    }

    internal static string Memory(JsonObject v)
    {
        var mem = v["memGB"]?.GetValue<int>() ?? 0;
        var dyn = v["dynamicMemory"]?.GetValue<bool>();
        var assignedMb = v["memAssignedMB"]?.GetValue<int>() ?? 0;
        if (dyn == true && assignedMb > 0)
            return string.Create(CultureInfo.InvariantCulture, $"{assignedMb / 1024.0:F1}/{mem} GB");
        if (dyn == false)
            return $"{mem} GB (static)";
        return $"{mem} GB";
    }

    internal static string FormatListTable(JsonArray vms)
    {
        if (vms.Count == 0) return "no VMs";
        var rows = vms.Select(node =>
        {
            var v = node!.AsObject();
            var image = $"{v["image"]}{(v["windows"]?.GetValue<string>() is { } w ? $" ({OutputSanitizer.SanitizeSingleLine(w)})" : "")}";
            return (
                Name: v["name"]?.GetValue<string>() ?? "",
                State: v["state"]?.GetValue<string>() ?? "",
                Uptime: $"{v["uptime"]} min",
                Cpu: Cores(v["cpu"]),
                Mem: Memory(v),
                Image: image);
        }).ToList();

        int wName = Math.Max("NAME".Length, rows.Max(r => r.Name.Length));
        int wState = Math.Max("STATE".Length, rows.Max(r => r.State.Length));
        int wUptime = Math.Max("UPTIME".Length, rows.Max(r => r.Uptime.Length));
        int wCpu = Math.Max("CPU".Length, rows.Max(r => r.Cpu.Length));
        int wMem = Math.Max("MEMORY".Length, rows.Max(r => r.Mem.Length));

        var lines = new List<string>(rows.Count + 1)
        {
            $"{"NAME".PadRight(wName)}  {"STATE".PadRight(wState)}  {"UPTIME".PadRight(wUptime)}  {"CPU".PadRight(wCpu)}  {"MEMORY".PadRight(wMem)}  IMAGE",
        };
        foreach (var r in rows)
            lines.Add($"{r.Name.PadRight(wName)}  {r.State.PadRight(wState)}  {r.Uptime.PadRight(wUptime)}  {r.Cpu.PadRight(wCpu)}  {r.Mem.PadRight(wMem)}  {r.Image}");
        return string.Join(Environment.NewLine, lines);
    }

    static string RunningMemSummary(List<JsonNode?> vms)
    {
        var totalMax = vms.Sum(v => v!["memGB"]?.GetValue<int>() ?? 0);
        if (vms.Any(v => v!["dynamicMemory"]?.GetValue<bool>() == true && (v["memAssignedMB"]?.GetValue<int>() ?? 0) > 0))
        {
            var totalAssigned = vms.Sum(v => v!["memAssignedMB"]?.GetValue<int>() is > 0 and var mb ? mb / 1024.0 : (v["memGB"]?.GetValue<int>() ?? 0));
            return string.Create(CultureInfo.InvariantCulture, $"{totalAssigned:F1}/{totalMax} GB");
        }
        return $"{totalMax} GB";
    }

    internal static string Cores(JsonNode? n) => n?.GetValue<int>() == 1 ? "1 core" : $"{n} cores";

    internal static string SleepMessage(string vm, JsonObject r) =>
        r["alreadySaved"]?.GetValue<bool>() == true
            ? $"{vm} is already sleeping (0 MB RAM). Wake it with: vmlab start {vm}"
            : $"{vm} is sleeping (0 MB RAM; desktop state kept). Wake it with: vmlab start {vm}";

    internal static string StatusLoad(JsonArray allVms)
    {
        var vms = allVms.Where(v => v!["state"]?.GetValue<string>() == "Running").ToList();
        var sleeping = allVms.Count(v => v!["state"]?.GetValue<string>() == "Saved");
        var sleepNote = sleeping == 0 ? "" : $" ({sleeping} sleeping)";
        return vms.Count == 0
            ? $"No VMs running{sleepNote}."
            : $"{vms.Count} VM{(vms.Count == 1 ? "" : "s")} running ({vms.Sum(v => v!["cpu"]?.GetValue<int>() ?? 0)} cores, {RunningMemSummary(vms)}){sleepNote}.";
    }

    internal static string StandbyDetail(string sbState, string? defaultImage, bool hasImages = true) => sbState switch
    {
        "ready" => !string.IsNullOrWhiteSpace(defaultImage) ? $"ready ({OutputSanitizer.SanitizeSingleLine(defaultImage)})" : "ready",
        "preparing" => !string.IsNullOrWhiteSpace(defaultImage) ? $"preparing ({OutputSanitizer.SanitizeSingleLine(defaultImage)})" : "preparing",
        "paused-low-ram" => "paused (<=16 GB RAM; resumes when no VMs are running)",
        "idle" => hasImages ? "on (prepares when idle)" : "on (waiting for first image)",
        _ => "off",
    };

    internal static string FormatStatus(JsonObject ping, JsonObject list, string cliVersion, DateTime? today = null, string? processPath = null, Architecture? osArch = null)
    {
        var now = (today ?? DateTime.Today).Date;
        var serviceVersion = ping["version"]?.GetValue<string>() ?? "unknown";
        var defaultImage = ping["defaultImage"]?.GetValue<string>();
        var images = ping["images"]?.AsArray() ?? [];
        var sbState = list["standby"]?.GetValue<string>() ?? (ping["standbyEnabled"]?.GetValue<bool>() == true ? "idle" : "off");
        var load = StatusLoad(list["vms"]!.AsArray()).TrimEnd('.');
        bool isArm64 = Help.IsArm64(processPath, osArch);
        var imageSummary = images.Count == 0
            ? (isArm64
                ? "0 installed (run 'vmlab image add --source <windows-arm64.iso>' as admin)"
                : "0 installed (run 'vmlab image add --eval' or 'vmlab image add --source <file>')")
            : $"{images.Count} installed (default: {defaultImage}; see 'vmlab images')";

        var lines = new List<string>
        {
            $"Service:  running (v{serviceVersion})",
            $"VMs:      {load}",
            $"Standby:  {StandbyDetail(sbState, defaultImage, hasImages: images.Count > 0)}",
            $"Images:   {imageSummary}",
        };

        var notes = new List<string>();
        foreach (var i in images)
        {
            if (DateTime.TryParse(i!["evalExpires"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires))
            {
                var name = i["name"]!.GetValue<string>();
                const string guidance = "Build a new image under another name and reapply any customizations; replacing an image deletes its VMs.";
                notes.Add((expires.Date - now).Days is var left and > 0
                    ? $"Note: Image '{name}' uses Windows 11 Enterprise evaluation: {left} {(left == 1 ? "day" : "days")} left (until {expires:yyyy-MM-dd}). {guidance}"
                    : $"Note: Image '{name}' uses Windows 11 Enterprise evaluation: expired on {expires:yyyy-MM-dd} (VMs shut down every hour). {guidance}");
            }
        }
        if (serviceVersion != cliVersion)
            notes.Add($"Note: CLI and service versions differ (this CLI is {cliVersion}, service is {serviceVersion}). Run the newer vmlab MSI installer.");

        if (notes.Count > 0)
        {
            lines.Add("");
            lines.AddRange(notes);
        }
        return string.Join(Environment.NewLine, lines);
    }

    internal static string FormatFiniteDouble(JsonNode? node) =>
        TryReadFiniteDouble(node, out var d) ? d.ToString(CultureInfo.InvariantCulture) : "?";

    internal static string FormatLong(JsonNode? node) =>
        TryReadLong(node, out var n) ? n.ToString(CultureInfo.InvariantCulture) : "?";

    static bool TryReadFiniteDouble(JsonNode? node, out double value)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) { value = d; return true; }
            if (v.TryGetValue<long>(out var l)) { value = l; return true; }
            if (v.TryGetValue<int>(out var i)) { value = i; return true; }
            if (v.TryGetValue<decimal>(out var m)) { value = (double)m; return double.IsFinite(value); }
        }
        value = 0;
        return false;
    }

    static bool TryReadLong(JsonNode? node, out long value)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) { value = l; return true; }
            if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        }
        value = 0;
        return false;
    }

    internal static string RecordSummary(JsonObject r, string file)
    {
        var bytes = TryReadLong(r["bytes"], out var b) && b >= 0 ? b : 0L;
        var mb = string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024:F1}");
        var reason = r["stopReason"] is JsonValue sv && sv.TryGetValue<string>(out var why) && why is not ("cancelled" or "duration_elapsed")
            ? $" (ended early: {OutputSanitizer.SanitizeSingleLine(why)})"
            : "";
        return $"Saved {file}: {FormatFiniteDouble(r["seconds"])} s, {FormatLong(r["frames"])} frames ({FormatFiniteDouble(r["fps"])} fps), {FormatLong(r["width"])}x{FormatLong(r["height"])}, {mb} MB{reason}";
    }

    // Seconds a 'vmlab ui' job may take: a minute, plus any wait-for time (-t is in milliseconds, as in winapp).
    internal static int UiTimeout(IReadOnlyList<string> args)
    {
        int wait = 0;
        for (int i = 0; i + 1 < args.Count; i++) if (args[i] is "-t" or "--timeout" && int.TryParse(args[i + 1], out var ms)) wait = ms / 1000;
        return Math.Clamp(wait + 60, 60, 3600);
    }

    // "vm1:C:\x" -> ("vm1", "C:\x"); "C:\x" or ".\x" -> (null, path). Single letters followed by ':' are drives.
    static (string? vm, string path) SplitVm(string s)
    {
        var m = Regex.Match(s, @"^([A-Za-z0-9][A-Za-z0-9_.-]{1,39}):(.+)$");
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Value) : (null, s);
    }
}
