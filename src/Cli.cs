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
                {
                    var vm = ParseSingleVmArgs(a, "usage: vmlab stop <vm>");
                    Client.Check(await Client.Call(new JsonObject { ["verb"] = "stop", ["name"] = vm }, progress: m => Console.Error.WriteLine(m + "...")));
                    Console.WriteLine($"{vm} is off; its disk is kept. Start it again with: vmlab start {vm}");
                    return 0;
                }
            case "sleep":
                {
                    var vm = ParseSingleVmArgs(a, "usage: vmlab sleep <vm>");
                    var sleepRes = Client.Check(await Client.Call(new JsonObject { ["verb"] = "sleep", ["name"] = vm }, progress: m => Console.Error.WriteLine(m + "...")));
                    Console.WriteLine(SleepMessage(vm, sleepRes));
                    return 0;
                }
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
                    var (verb, target, newImage) = ParseImageArgs(a);
                    if (verb == "image-rm")
                    {
                        Client.Check(await Client.Call(new JsonObject { ["verb"] = verb, ["image"] = target }));
                        Console.WriteLine($"removed image {target}");
                    }
                    else if (verb == "image-default")
                    {
                        Client.Check(await Client.Call(new JsonObject { ["verb"] = verb, ["image"] = target }));
                        Console.WriteLine($"'{target}' is now the default image for vmlab new");
                    }
                    else
                    {
                        var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = verb, ["name"] = target, ["newImage"] = newImage }, 3900, m => Console.Error.WriteLine(m + "...")));
                        Console.WriteLine($"Saved {target} as image '{newImage}' ({r["sizeGB"]} GB, based on '{r["source"]}'). Use it with: vmlab new --image {newImage}");
                    }
                    return 0;
                }
            case "open":
                {
                    var vm = ParseSingleVmArgs(a, "usage: vmlab open <vm>");
                    // vmconnect talks to Hyper-V directly, so it needs Hyper-V rights that vmlab itself doesn't.
                    var me = new WindowsPrincipal(WindowsIdentity.GetCurrent());
                    if (!me.IsInRole(new SecurityIdentifier("S-1-5-32-578")) && !me.IsInRole(WindowsBuiltInRole.Administrator))
                        throw new InvalidOperationException("opening a VM's window needs Hyper-V access. An admin can add you: net localgroup \"Hyper-V Administrators\" %USERNAME% /add (then sign out and in)");
                    Client.Check(await Client.Call(new JsonObject { ["verb"] = "console", ["name"] = vm }));
                    Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "vmconnect.exe"), ["localhost", vm]) { UseShellExecute = false });
                    Console.WriteLine($"Opened {vm}'s window. It is signed in as 'vmlab'; closing the window leaves the VM running.");
                    return 0;
                }
            case "exec":
                {
                    var p = ParseExecArgs(a);
                    if (p.Help) return Program.Print(Help.ForCommand("exec")!);
                    return await Job(p.Vm, new JsonObject { ["verb"] = p.Admin ? "exec-admin" : "exec", ["name"] = p.Vm, ["script"] = p.Script, ["timeout"] = p.Timeout }, p.Timeout, p.Json);
                }
            case "cp":
                {
                    var p = ParseCpArgs(a);
                    return await Job(p.Vm, p.Req, null, p.Json);
                }
            case "ui":
                {
                    var p = ParseUiArgs(a);
                    if (p.Help) return Program.Print(Help.ForCommand("ui")!);
                    return await Job(p.Vm, new JsonObject { ["verb"] = "ui", ["name"] = p.Vm, ["args"] = new JsonArray(p.Args.Select(x => (JsonNode)x).ToArray()), ["timeout"] = p.Timeout }, p.Timeout, p.Json);
                }
            case "record":
                {
                    var p = ParseRecordArgs(a);
                    if (p.StopDst is not null)
                    {
                        Console.Error.WriteLine($"Stopping the recording of {p.Vm}...");
                        var r = Client.Check(await Client.Call(p.Req, progress: m => Console.Error.WriteLine(m + "...")));
                        Console.WriteLine(RecordSummary(r, p.StopDst));
                        return 0;
                    }
                    Client.Check(await Client.Call(p.Req, progress: m => Console.Error.WriteLine(m + "...")));
                    var auto = p.Req["durationSec"]?.GetValue<int>() is > 0 and var d ? $"; it stops by itself after {d} s" : "";
                    Console.WriteLine($"Recording {p.Vm}'s screen{auto}. Save it with: vmlab record {p.Vm} --stop <file.mp4>");
                    return 0;
                }
            case "start":
                {
                    var vm = ParseSingleVmArgs(a, "usage: vmlab start <vm>");
                    Client.Check(await Client.Call(new JsonObject { ["verb"] = "start", ["name"] = vm }, progress: m => Console.Error.WriteLine(m + "...")));
                    Console.Error.WriteLine($"{vm} is ready");
                    return 0;
                }
            case "reset":
                {
                    var vm = ParseSingleVmArgs(a, "usage: vmlab reset <vm>");
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "reset", ["name"] = vm }, progress: m => Console.Error.WriteLine(m + "...")));
                    Console.Error.WriteLine($"{vm} is reset ({r["sec"]} s)");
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
                        else { Console.Error.WriteLine($"vmlab: {r["error"]}"); failed++; }
                    }
                    return failed == 0 ? 0 : 1;
                }
            case "list":
                {
                    bool json = ParseListArgs(a);
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "list" }));
                    var vms = r["vms"]!.AsArray();
                    if (json) { Console.WriteLine(vms.ToJsonString()); return 0; }
                    Console.WriteLine(FormatListTable(vms));
                    return 0;
                }
            case "status":
                {
                    if (a.Length != 1) throw new ArgumentException("usage: vmlab status");
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "ping" }, 10));
                    var list = Client.Check(await Client.Call(new JsonObject { ["verb"] = "list" }));
                    Console.WriteLine(FormatStatus(r, list, Program.Version));
                    return 0;
                }
            default:
                throw new ArgumentException(Help.UnknownCommandMessage(a[0]));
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

    internal sealed record ExecArgs(string Vm, bool Admin, bool Json, int Timeout, string Script, bool Help = false);

    internal static ExecArgs ParseExecArgs(string[] a, Func<string, string>? readFile = null)
    {
        const string usage = "usage: vmlab exec <vm> [--admin] [--timeout <sec>] [--json] -- <command>   or   --file <script.ps1>";
        readFile ??= File.ReadAllText;
        string? vm = null, scriptFile = null, script = null;
        bool admin = false, json = false;
        int timeout = 600;
        // vmlab's own options may appear before or after <vm>; the command starts at '--' or at the first other word after <vm>.
        for (int i = 1; i < a.Length; i++)
        {
            var tok = a[i];
            if (Program.IsHelpFlag(tok)) return new ExecArgs("", false, false, 600, "", Help: true);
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
        if (scriptFile is not null) script = readFile(scriptFile);
        if (string.IsNullOrWhiteSpace(script)) throw new ArgumentException("nothing to run");
        return new ExecArgs(vm, admin, json, timeout, script);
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

    static string[] ParsePositional(string[] a, int start, int count, string firstExpected, string usage)
    {
        if (a.Length > start && a[start].StartsWith('-'))
            throw new ArgumentException($"unknown option '{a[start]}' (expected {firstExpected}). {usage}");
        for (int i = start + 1; i < a.Length; i++)
            if (a[i].StartsWith('-'))
                throw new ArgumentException($"unknown option '{a[i]}'. {usage}");
        if (a.Length - start != count)
            throw new ArgumentException(usage);
        return a[start..];
    }

    internal static string ParseSingleVmArgs(string[] a, string usage) =>
        ParsePositional(a, 1, 1, "a VM name", usage)[0];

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

    internal static (string Verb, string Target, string? NewImage) ParseImageArgs(string[] a)
    {
        const string usage = "usage: vmlab image rm <image>  |  vmlab image default <image>  |  vmlab image save <vm> --name <image>";
        if (a.Length < 2) throw new ArgumentException(usage);
        if (a[1] == "rm")
            return ("image-rm", ParsePositional(a, 2, 1, "an image name", usage)[0], null);
        if (a[1] == "default")
            return ("image-default", ParsePositional(a, 2, 1, "an image name", usage)[0], null);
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
            return ("image-save", a[2], a[4]);
        }
        if (a[1].StartsWith('-')) throw new ArgumentException($"unknown option '{a[1]}'. {usage}");
        throw new ArgumentException(usage);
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

    internal static string FormatListTable(JsonArray vms)
    {
        if (vms.Count == 0) return "no VMs";
        var rows = vms.Select(node =>
        {
            var v = node!.AsObject();
            var image = $"{v["image"]}{(v["windows"] is { } w ? $" ({w})" : "")}";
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

    static string StandbyDetail(string sbState, string? defaultImage) => sbState switch
    {
        "ready" => $"ready ({defaultImage})",
        "preparing" => $"preparing ({defaultImage})",
        "paused-low-ram" => "paused (<=16 GB RAM; resumes when no VMs are running)",
        "idle" => "on (prepares when idle)",
        _ => "off",
    };

    internal static string FormatStandbyStatus(string sbState, string? defaultImage) =>
        $" Standby: {StandbyDetail(sbState, defaultImage)}.";

    internal static string FormatStatus(JsonObject ping, JsonObject list, string cliVersion, DateTime? today = null)
    {
        var now = (today ?? DateTime.Today).Date;
        var serviceVersion = ping["version"]?.GetValue<string>() ?? "unknown";
        var defaultImage = ping["defaultImage"]?.GetValue<string>();
        var images = ping["images"]?.AsArray() ?? [];
        var sbState = list["standby"]?.GetValue<string>() ?? (ping["standbyEnabled"]?.GetValue<bool>() == true ? "idle" : "off");
        var load = StatusLoad(list["vms"]!.AsArray()).TrimEnd('.');
        var imageSummary = images.Count == 0
            ? "0 installed (run 'vmlab setup --eval' or 'vmlab setup --image <file>')"
            : $"{images.Count} installed (default: {defaultImage}; see 'vmlab images')";

        var lines = new List<string>
        {
            $"Service:  running (v{serviceVersion})",
            $"VMs:      {load}",
            $"Standby:  {StandbyDetail(sbState, defaultImage)}",
            $"Images:   {imageSummary}",
        };

        var notes = new List<string>();
        foreach (var i in images)
        {
            if (DateTime.TryParse(i!["evalExpires"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires))
            {
                var name = i["name"]!.GetValue<string>();
                var renew = $"vmlab setup --eval{(name == Config.DefaultName ? "" : $" --name {name}")} --force";
                notes.Add((expires.Date - now).Days is var left and > 0
                    ? $"Note: Image '{name}' eval has {left} {(left == 1 ? "day" : "days")} left (until {expires:yyyy-MM-dd})."
                    : $"Note: Image '{name}' eval expired on {expires:yyyy-MM-dd} (VMs shut down every hour).");
                notes.Add($"      Renew: {renew}");
            }
        }
        if (serviceVersion != cliVersion)
            notes.Add($"Note: CLI is {cliVersion} but service is {serviceVersion}. Update with: vmlab setup");

        if (notes.Count > 0)
        {
            lines.Add("");
            lines.AddRange(notes);
        }
        return string.Join(Environment.NewLine, lines);
    }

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
