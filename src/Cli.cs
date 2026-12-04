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
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "new", ["name"] = a.Length > 1 ? a[1] : null }));
                    Console.WriteLine(r["name"]);
                    return 0;
                }
            case "exec":
                {
                    if (a.Length < 3) throw new ArgumentException("usage: vmlab exec <vm> [--admin] [--timeout <sec>] -- <command>   or   --file <script.ps1>");
                    bool admin = false; int timeout = 600; string? script = null;
                    for (int i = 2; i < a.Length; i++)
                    {
                        if (a[i] == "--admin") admin = true;
                        else if (a[i] == "--timeout" && i + 1 < a.Length) timeout = int.Parse(a[++i]);
                        else if (a[i] == "--file" && i + 1 < a.Length) script = File.ReadAllText(a[++i]);
                        else if (a[i] == "--") { script = string.Join(" ", a[(i + 1)..]); break; }
                        else { script = string.Join(" ", a[i..]); break; }
                    }
                    if (string.IsNullOrWhiteSpace(script)) throw new ArgumentException("nothing to run");
                    var r = await Client.Call(new JsonObject { ["verb"] = admin ? "exec-admin" : "exec", ["name"] = a[1], ["script"] = script, ["timeout"] = timeout }, timeout + 180);
                    Client.Check(r);
                    Console.Write(r["stdout"]?.GetValue<string>());
                    Console.Error.Write(r["stderr"]?.GetValue<string>());
                    return int.TryParse(r["exit"]?.GetValue<string>(), out var code) ? code : 1;
                }
            case "cp":
                {
                    if (a.Length != 3) throw new ArgumentException("usage: vmlab cp <src> <dst>  (one side is <vm>:<path>)");
                    var (srcVm, srcPath) = SplitVm(a[1]); var (dstVm, dstPath) = SplitVm(a[2]);
                    if ((srcVm is null) == (dstVm is null)) throw new ArgumentException("exactly one side must be <vm>:<path>, e.g. vm1:C:\\app");
                    var req = srcVm is null
                        ? new JsonObject { ["verb"] = "cp-in", ["name"] = dstVm, ["src"] = Path.GetFullPath(srcPath), ["dst"] = dstPath }
                        : new JsonObject { ["verb"] = "cp-out", ["name"] = srcVm, ["src"] = srcPath, ["dst"] = Path.GetFullPath(dstPath) };
                    Client.Check(await Client.Call(req));
                    return 0;
                }
            case "shot":
                if (a.Length != 3) throw new ArgumentException("usage: vmlab shot <vm> <file.png>");
                Client.Check(await Client.Call(new JsonObject { ["verb"] = "shot", ["name"] = a[1], ["dst"] = Path.GetFullPath(a[2]) }));
                return 0;
            case "rm":
                if (a.Length < 2) throw new ArgumentException("usage: vmlab rm <vm> [<vm>...]");
                foreach (var vm in a[1..]) Client.Check(await Client.Call(new JsonObject { ["verb"] = "rm", ["name"] = vm }));
                return 0;
            case "list":
                {
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "list" }));
                    var vms = r["vms"]!.AsArray();
                    if (vms.Count == 0) { Console.WriteLine("no VMs"); return 0; }
                    foreach (var v in vms) Console.WriteLine($"{v!["name"],-24} {v["state"],-10} {v["uptime"]} min");
                    return 0;
                }
            case "status":
                {
                    var r = Client.Check(await Client.Call(new JsonObject { ["verb"] = "ping" }, 10));
                    Console.WriteLine($"vmlab service {r["version"]} is running. Base image: {r["image"]}");
                    return 0;
                }
            default:
                throw new ArgumentException($"unknown command '{a[0]}'. Run 'vmlab help'.");
        }
    }

    // "vm1:C:\x" -> ("vm1", "C:\x"); "C:\x" or ".\x" -> (null, path). Single letters followed by ':' are drives.
    static (string? vm, string path) SplitVm(string s)
    {
        var m = Regex.Match(s, @"^([A-Za-z0-9][A-Za-z0-9_.-]{1,39}):(.+)$");
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Value) : (null, s);
    }
}
