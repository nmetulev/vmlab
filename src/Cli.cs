using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vmlab;

static class Cli
{
    public static async Task<int> Run(string[] a)
    {
        switch (a[0].ToLowerInvariant())
        {
            case "new":
                {
                    var req = ParseNewArgs(a);
                    // Progress goes to stderr so scripts can keep using the name printed on stdout.
                    var r = Client.Check(await Client.Call(req, progress: m => Console.Error.WriteLine(m + "...")));
                    Console.Error.WriteLine($"{r["name"]} is ready ({r["sec"]} s): image '{r["image"]}' ({r["windows"]}), {Cores(r["cpu"])}, {r["memGB"]} GB{(r["dynamicMemory"]?.GetValue<bool>() == false ? " (static)" : "")}");
                    Console.WriteLine(r["name"]);
                    return 0;
                }
            case "stop":
                if (a.Length != 2) throw new ArgumentException("usage: vmlab stop <vm>");
                Client.Check(await Client.Call(new JsonObject { ["verb"] = "stop", ["name"] = a[1] }, progress: m => Console.Error.WriteLine(m + "...")));
                Console.WriteLine($"{a[1]} is off; its disk is kept. Start it again with: vmlab start {a[1]}");
                return 0;
            case "sleep":
                if (a.Length != 2) throw new ArgumentException("usage: vmlab sleep <vm>");
                var sleepRes = Client.Check(await Client.Call(new JsonObject { ["verb"] = "sleep", ["name"] = a[1] }, progress: m => Console.Error.WriteLine(m + "...")));
                Console.WriteLine(SleepMessage(a[1], sleepRes));
                return 0;
            case "images":
                {
                    if (a.Length != 1) throw new ArgumentException("usage: vmlab images");
                    var images = Client.Check(await Client.Call(new JsonObject { ["verb"] = "images" }))["images"]!.AsArray();
                    if (images.Count == 0) { Console.WriteLine("no images. Make one (as admin): vmlab setup --image <file> or vmlab setup --eval"); return 0; }
                    foreach (var i in images) Console.WriteLine(ImageLine(i!.AsObject()));
                    return 0;
                }
            case "image":
                {
                    const string usage = "usage: vmlab image rm <image>  |  vmlab image default <image>  |  vmlab image save <vm> --name <image>";
                    if (a.Length >= 3 && a[1] == "rm" && a.Length == 3)
                    {
                        Client.Check(await Client.Call(new JsonObject { ["verb"] = "image-rm", ["image"] = a[2] }));
                        Console.WriteLine($"removed image {a[2]}");
                    }
                    else if (a.Length == 3 && a[1] == "default")
                    {
                        Client.Check(await Client.Call(new JsonObject { ["verb"] = "image-default", ["image"] = a[2] }));
                        Console.WriteLine($"'{a[2]}' is now the default image for vmlab new");
                    }
                    else if (a.Length == 5 && a[1] == "save" && a[3] == "--name")
                    {
                        var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "image-save", ["name"] = a[2], ["newImage"] = a[4] }, 3900, m => Console.Error.WriteLine(m + "...")));
                        Console.WriteLine($"Saved {a[2]} as image '{a[4]}' ({r["sizeGB"]} GB, based on '{r["source"]}'). Use it with: vmlab new --image {a[4]}");
                    }
                    else throw new ArgumentException(usage);
                    return 0;
                }
            case "open":
                {
                    if (a.Length != 2) throw new ArgumentException("usage: vmlab open <vm>");
                    // vmconnect talks to Hyper-V directly, so it needs Hyper-V rights that vmlab itself doesn't.
                    var me = new WindowsPrincipal(WindowsIdentity.GetCurrent());
                    if (!me.IsInRole(new SecurityIdentifier("S-1-5-32-578")) && !me.IsInRole(WindowsBuiltInRole.Administrator))
                        throw new InvalidOperationException("opening a VM's window needs Hyper-V access. An admin can add you: net localgroup \"Hyper-V Administrators\" %USERNAME% /add (then sign out and in)");
                    Client.Check(await Client.Call(new JsonObject { ["verb"] = "console", ["name"] = a[1] }));
                    Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "vmconnect.exe"), ["localhost", a[1]]) { UseShellExecute = false });
                    Console.WriteLine($"Opened {a[1]}'s window. It is signed in as 'vmlab'; closing the window leaves the VM running.");
                    return 0;
                }
            case "exec":
                {
                    if (a.Length < 3) throw new ArgumentException("usage: vmlab exec <vm> [--admin] [--timeout <sec>] [--json] -- <command>   or   --file <script.ps1>");
                    bool admin = false, json = false; int timeout = 600; string? script = null;
                    // vmlab's own options come first; the command starts at '--' or at the first other word.
                    for (int i = 2; i < a.Length; i++)
                    {
                        if (a[i] is "-h" or "--help" or "/?") return Program.Usage();
                        if (a[i] == "--admin") admin = true;
                        else if (a[i] == "--json") json = true;
                        else if (a[i] == "--timeout")
                        {
                            if (i + 1 >= a.Length || !int.TryParse(a[++i], out timeout) || timeout is < 10 or > 3600) throw new ArgumentException("--timeout needs a number of seconds from 10 to 3600");
                        }
                        else if (a[i] == "--file")
                        {
                            if (i + 1 >= a.Length) throw new ArgumentException("--file needs the path of a .ps1 script");
                            script = File.ReadAllText(a[++i]);
                        }
                        else if (script is not null) throw new ArgumentException($"unexpected '{a[i]}' after --file <script>");
                        else if (a[i] == "--") { script = string.Join(" ", a[(i + 1)..]); break; }
                        else { script = string.Join(" ", a[i..]); break; }
                    }
                    if (string.IsNullOrWhiteSpace(script)) throw new ArgumentException("nothing to run");
                    return await Job(a[1], new JsonObject { ["verb"] = admin ? "exec-admin" : "exec", ["name"] = a[1], ["script"] = script, ["timeout"] = timeout }, timeout, json);
                }
            case "cp":
                {
                    // --json may go anywhere: neither side of a copy starts with '--'.
                    bool json = a.Contains("--json"); a = a.Where(x => x != "--json").ToArray();
                    if (a.Length != 3) throw new ArgumentException("usage: vmlab cp <src> <dst> [--json]  (one side is <vm>:<path>)");
                    var (srcVm, srcPath) = SplitVm(a[1]); var (dstVm, dstPath) = SplitVm(a[2]);
                    if ((srcVm is null) == (dstVm is null)) throw new ArgumentException("exactly one side must be <vm>:<path>, e.g. vm1:C:\\app");
                    var req = srcVm is null
                        ? new JsonObject { ["verb"] = "cp-in", ["name"] = dstVm, ["src"] = Path.GetFullPath(srcPath), ["dst"] = dstPath }
                        : new JsonObject { ["verb"] = "cp-out", ["name"] = srcVm, ["src"] = srcPath, ["dst"] = Path.GetFullPath(dstPath) };
                    return await Job((srcVm ?? dstVm)!, req, null, json);
                }
            case "ui":
                {
                    // Everything after the VM name goes to vmlab-ui in the VM as is: 'vmlab ui vm1 invoke Save -a notepad'.
                    // --json (anywhere, as with winapp ui) is vmlab's: the result as one JSON object.
                    bool json = a.Skip(2).Contains("--json"); a = [.. a.Take(2), .. a.Skip(2).Where(x => x != "--json")];
                    if (a.Length < 3) throw new ArgumentException("usage: vmlab ui <vm> <command> ... [--json]   (vmlab ui <vm> --help lists the commands)");
                    int timeout = UiTimeout(a[2..]);
                    return await Job(a[1], new JsonObject { ["verb"] = "ui", ["name"] = a[1], ["args"] = new JsonArray(a[2..].Select(x => (JsonNode)x).ToArray()), ["timeout"] = timeout }, timeout, json);
                }
            case "record":
                {
                    const string usage = "usage: vmlab record <vm> --start [--fps <n>] [--max-edge <px>] [--cursor] [--duration-sec <n>]   or   vmlab record <vm> --stop <file.mp4>";
                    if (a.Length < 3) throw new ArgumentException(usage);
                    if (a[2] == "--stop")
                    {
                        if (a.Length != 4) throw new ArgumentException(usage);
                        Console.Error.WriteLine($"Stopping the recording of {a[1]}...");
                        var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "record-stop", ["name"] = a[1], ["dst"] = Path.GetFullPath(a[3]) }));
                        Console.WriteLine(RecordSummary(r, Path.GetFullPath(a[3])));
                        return 0;
                    }
                    if (a[2] != "--start") throw new ArgumentException(usage);
                    var req = new JsonObject { ["verb"] = "record-start", ["name"] = a[1] };
                    for (int i = 3; i < a.Length; i++)
                    {
                        if (a[i] == "--cursor") { req["cursor"] = true; continue; }
                        var flag = a[i];
                        var key = flag switch { "--fps" => "fps", "--max-edge" => "maxEdge", "--duration-sec" => "durationSec", _ => throw new ArgumentException($"unexpected '{flag}'. {usage}") };
                        if (i + 1 >= a.Length || !int.TryParse(a[++i], out var n)) throw new ArgumentException($"{flag} needs a number");
                        req[key] = n;
                    }
                    Client.Check(await Client.Call(req));
                    var auto = req["durationSec"]?.GetValue<int>() is > 0 and var d ? $"; it stops by itself after {d} s" : "";
                    Console.WriteLine($"Recording {a[1]}'s screen{auto}. Save it with: vmlab record {a[1]} --stop <file.mp4>");
                    return 0;
                }
            case "start":
                if (a.Length != 2) throw new ArgumentException("usage: vmlab start <vm>");
                Client.Check(await Client.Call(new JsonObject { ["verb"] = "start", ["name"] = a[1] }, progress: m => Console.Error.WriteLine(m + "...")));
                Console.Error.WriteLine($"{a[1]} is ready");
                return 0;
            case "reset":
                {
                    if (a.Length != 2) throw new ArgumentException("usage: vmlab reset <vm>");
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "reset", ["name"] = a[1] }, progress: m => Console.Error.WriteLine(m + "...")));
                    Console.Error.WriteLine($"{a[1]} is reset ({r["sec"]} s)");
                    return 0;
                }
            case "screenshot":
                if (a.Length != 3) throw new ArgumentException("usage: vmlab screenshot <vm> <file.png>");
                Client.Check(await Client.Call(new JsonObject { ["verb"] = "screenshot", ["name"] = a[1], ["dst"] = Path.GetFullPath(a[2]) }));
                return 0;
            case "rm":
                {
                    if (a.Length < 2) throw new ArgumentException("usage: vmlab rm <vm> [<vm>...]   or   vmlab rm --all");
                    var names = a[1] == "--all"
                        ? Client.Check(await Client.Call(new JsonObject { ["verb"] = "list" }))["vms"]!.AsArray().Select(v => v!["name"]!.GetValue<string>()).ToArray()
                        : a[1..];
                    if (names.Length == 0) Console.WriteLine("no VMs");
                    int failed = 0;
                    foreach (var vm in names)
                    {
                        var r = await Client.Call(new JsonObject { ["verb"] = "rm", ["name"] = vm });
                        if (r["ok"]?.GetValue<bool>() == true) Console.WriteLine($"removed {vm}");
                        else { Console.Error.WriteLine($"vmlab: {r["error"]}"); failed++; }
                    }
                    return failed == 0 ? 0 : 1;
                }
            case "list":
                {
                    bool json = a.Length == 2 && a[1] == "--json";
                    if (a.Length > 2 || (a.Length == 2 && !json)) throw new ArgumentException("usage: vmlab list [--json]");
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "list" }));
                    var vms = r["vms"]!.AsArray();
                    if (json) { Console.WriteLine(vms.ToJsonString()); return 0; }
                    if (vms.Count == 0) { Console.WriteLine("no VMs"); return 0; }
                    foreach (var v in vms) Console.WriteLine(ListLine(v!.AsObject()));
                    return 0;
                }
            case "status":
                {
                    if (a.Length != 1) throw new ArgumentException("usage: vmlab status");
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "ping" }, 10));
                    var list = Client.Check(await Client.Call(new JsonObject { ["verb"] = "list" }));
                    var load = StatusLoad(list["vms"]!.AsArray());
                    var images = r["images"]?.AsArray() ?? [];
                    var sbState = list["standby"]?.GetValue<string>() ?? (r["standbyEnabled"]?.GetValue<bool>() == true ? "idle" : "off");
                    var sbText = FormatStandbyStatus(sbState, r["defaultImage"]?.GetValue<string>());
                    Console.WriteLine($"vmlab service {r["version"]} is running. {load}{sbText} {images.Count} image{(images.Count == 1 ? "" : "s")} (default: {r["defaultImage"]}; see vmlab images).");
                    foreach (var i in images)
                        if (DateTime.TryParse(i!["evalExpires"]?.GetValue<string>(), out var expires))
                        {
                            var renew = $"vmlab setup --eval{(i["name"]!.GetValue<string>() == Config.DefaultName ? "" : $" --name {i["name"]}")} --force";
                            Console.WriteLine((expires - DateTime.Today).Days is var left and > 0
                                ? $"Image '{i["name"]}' is the Windows 11 Enterprise evaluation: {left} days left (until {expires:yyyy-MM-dd}). Renew: {renew}"
                                : $"Image '{i["name"]}', the Windows 11 Enterprise evaluation, expired on {expires:yyyy-MM-dd}; Windows in its VMs shuts down every hour. Renew: {renew}");
                        }
                    if (r["version"]?.GetValue<string>() != Program.Version)
                        Console.WriteLine($"Note: this vmlab.exe is {Program.Version} but the service is {r["version"]}. To use {Program.Version} everywhere: vmlab setup");
                    return 0;
                }
            default:
                throw new ArgumentException($"unknown command '{a[0]}'. Run 'vmlab help'.");
        }
    }

    // Runs exec/ui/cp and prints the result: as usual, or with json as one Outcome object (stdout and stderr inside it).
    static async Task<int> Job(string vm, JsonObject req, int? timeoutSec, bool json)
    {
        var sw = Stopwatch.StartNew();
        if (json)
            Console.CancelKeyPress += (_, _) => { Console.WriteLine(Outcome.From(vm, null, "cancelled", timeoutSec, sw.Elapsed.TotalSeconds).ToJsonString()); Environment.Exit(130); };
        JsonObject? r = null; string? error = null;
        try { r = await Client.Call(req, (timeoutSec ?? 720) + 180, json ? null : Console.Error.WriteLine); }
        catch (Exception e) when (json) { error = e.Message; }
        var o = Outcome.From(vm, r, error, timeoutSec, sw.Elapsed.TotalSeconds);
        return WriteJobResult(o, json, Console.Out, Console.Error);
    }

    internal static int WriteJobResult(JsonObject o, bool json, TextWriter stdout, TextWriter stderr)
    {
        if (json)
        {
            stdout.WriteLine(o.ToJsonString());
            stdout.Flush();
            return Outcome.ExitCode(o);
        }
        var outText = o["stdout"]?.GetValue<string>() ?? "";
        var errText = o["stderr"]?.GetValue<string>() ?? "";
        if (outText.Length > 0) { stdout.Write(outText); stdout.Flush(); }
        if (errText.Length > 0) { stderr.Write(errText); stderr.Flush(); }
        var outcome = o["outcome"]!.GetValue<string>();
        if (outcome is "vm_error" or "cancelled") throw new InvalidOperationException(o["error"]!.GetValue<string>());
        if (outcome == "timeout")
        {
            stderr.WriteLine($"vmlab: {o["error"]} (use --timeout <sec> to allow longer)");
            stderr.Flush();
        }
        return Outcome.ExitCode(o);
    }

    // "default *  Windows 11 Enterprise Evaluation, 26100.1742   18.3 GB  2 VMs  evaluation until 2027-03-05"
    internal static string ImageLine(JsonObject i) =>
        $"{i["name"],-20} {(i["default"]?.GetValue<bool>() == true ? "*" : " ")} {i["windows"]?.GetValue<string>() ?? "(Windows version shows after its first VM)",-48} {i["sizeGB"],5} GB  {i["vms"]} VM{(i["vms"]?.GetValue<int>() == 1 ? "" : "s")}" +
        (i["evalExpires"]?.GetValue<string>() is { } e ? $"  evaluation until {e}" : "") +
        (string.Equals(i["adminUser"]?.GetValue<string>(), ImageInfo.LegacyAdminUser, StringComparison.OrdinalIgnoreCase) ? "  (legacy admin desktop)" : "") +
        (i["exists"]?.GetValue<bool>() == false ? "  (file missing)" : "");

    internal static JsonObject ParseNewArgs(string[] a)
    {
        const string usage = "usage: vmlab new [name] [--image <image>] [--cpu <n>] [--memory <GB>] [--static-memory] [--offline]";
        var req = new JsonObject { ["verb"] = "new" };
        for (int i = 1; i < a.Length; i++)
        {
            var flag = a[i];
            if (flag == "--offline") { req["offline"] = true; continue; }
            if (flag == "--static-memory") { req["staticMemory"] = true; continue; }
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
        return req;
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

    internal static string ListLine(JsonObject v) =>
        $"{v["name"],-24} {v["state"],-8} {v["uptime"],4} min  {Cores(v["cpu"]),-8} {Memory(v),-14}  {v["image"]}{(v["windows"] is { } w ? $" ({w})" : "")}";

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

    internal static string FormatStandbyStatus(string sbState, string? defaultImage) => sbState switch
    {
        "ready" => $" Standby: ready ({defaultImage}).",
        "preparing" => $" Standby: preparing ({defaultImage}).",
        "paused-low-ram" => " Standby: paused (<=16 GB RAM; resumes when no VMs are running).",
        "idle" => " Standby: on (prepares when idle).",
        _ => " Standby: off.",
    };

    internal static string RecordSummary(JsonObject r, string file) =>
        $"Saved {file}: {r["seconds"]} s, {r["frames"]} frames ({r["fps"]} fps), {r["width"]}x{r["height"]}, {(r["bytes"]?.GetValue<long>() ?? 0) / 1024.0 / 1024:F1} MB" +
        (r["stopReason"]?.GetValue<string>() is { } why && why is not ("cancelled" or "duration_elapsed") ? $" (ended early: {why})" : "");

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
