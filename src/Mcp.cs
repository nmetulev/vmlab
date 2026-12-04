using System.Text.Json.Nodes;

namespace Vmlab;

// vmlab mcp: a stdio MCP server so agents can create, use and delete VMs. Code runs only inside VMs.
static class Mcp
{
    static readonly Dictionary<string, Task<JsonObject>> Jobs = [];
    static int _jobSeq;

    static JsonObject Tool(string name, string desc, JsonObject props, params string[] required) => new()
    {
        ["name"] = name, ["description"] = desc,
        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()) },
    };
    static JsonObject S(string d) => new() { ["type"] = "string", ["description"] = d };
    static JsonObject N(string d) => new() { ["type"] = "number", ["description"] = d };

    static JsonArray Tools() =>
    [
        Tool("vm_new", "Create a fresh throwaway Windows VM (signed in, unlocked desktop, internet only). Takes about a minute. Returns its name.", new() { ["name"] = S("optional name") }),
        Tool("vm_exec", "Run a PowerShell script in the VM's signed-in desktop session (UI automation and screen recording work). Returns stdout, stderr and exit code. If it returns running:true, poll vm_exec_status with the job id.", new() { ["vm"] = S("VM name"), ["script"] = S("PowerShell script"), ["timeout_sec"] = N("default 600") }, "vm", "script"),
        Tool("vm_exec_status", "Wait for a vm_exec job that was still running (up to ~45 s per call).", new() { ["job"] = S("job id from vm_exec") }, "job"),
        Tool("vm_exec_admin", "Run a PowerShell script as Administrator inside the VM (no desktop/UI). Use for installs, certificates, MSIX.", new() { ["vm"] = S("VM name"), ["script"] = S("PowerShell script") }, "vm", "script"),
        Tool("vm_copy_in", "Copy a file or folder from this PC into the VM.", new() { ["vm"] = S("VM name"), ["host_path"] = S("full path on this PC"), ["vm_path"] = S("path in the VM, e.g. C:\\app") }, "vm", "host_path", "vm_path"),
        Tool("vm_copy_out", "Copy a file or folder from the VM to this PC.", new() { ["vm"] = S("VM name"), ["vm_path"] = S("path in the VM"), ["host_path"] = S("full path on this PC") }, "vm", "vm_path", "host_path"),
        Tool("vm_screenshot", "Save a PNG of the VM's screen to this PC.", new() { ["vm"] = S("VM name"), ["host_path"] = S("full path of the .png on this PC") }, "vm", "host_path"),
        Tool("vm_rm", "Delete the VM and everything in it.", new() { ["vm"] = S("VM name") }, "vm"),
        Tool("vm_list", "List VMs.", new()),
    ];

    static async Task<JsonObject> Call(string tool, JsonObject a)
    {
        string Arg(string k) => a[k]?.GetValue<string>() ?? throw new ArgumentException($"missing {k}");
        switch (tool)
        {
            case "vm_new": return await Client.Call(new() { ["verb"] = "new", ["name"] = a["name"]?.GetValue<string>() });
            case "vm_exec":
                {
                    var timeout = (int)(a["timeout_sec"]?.GetValue<double>() ?? 600);
                    var id = $"job{++_jobSeq}";
                    Jobs[id] = Client.Call(new() { ["verb"] = "exec", ["name"] = Arg("vm"), ["script"] = Arg("script"), ["timeout"] = timeout }, timeout + 180);
                    return await Wait(id);
                }
            case "vm_exec_status": return await Wait(Arg("job"));
            case "vm_exec_admin": return await Client.Call(new() { ["verb"] = "exec-admin", ["name"] = Arg("vm"), ["script"] = Arg("script") });
            case "vm_copy_in": return await Client.Call(new() { ["verb"] = "cp-in", ["name"] = Arg("vm"), ["src"] = Path.GetFullPath(Arg("host_path")), ["dst"] = Arg("vm_path") });
            case "vm_copy_out": return await Client.Call(new() { ["verb"] = "cp-out", ["name"] = Arg("vm"), ["src"] = Arg("vm_path"), ["dst"] = Path.GetFullPath(Arg("host_path")) });
            case "vm_screenshot": return await Client.Call(new() { ["verb"] = "shot", ["name"] = Arg("vm"), ["dst"] = Path.GetFullPath(Arg("host_path")) });
            case "vm_rm": return await Client.Call(new() { ["verb"] = "rm", ["name"] = Arg("vm") });
            case "vm_list": return await Client.Call(new() { ["verb"] = "list" });
            default: throw new ArgumentException($"unknown tool {tool}");
        }
    }

    // Long VM jobs keep running in the background; each tool call returns within ~45 s so MCP clients don't time out.
    static async Task<JsonObject> Wait(string id)
    {
        if (!Jobs.TryGetValue(id, out var t)) return new() { ["ok"] = false, ["error"] = $"unknown job {id}" };
        if (await Task.WhenAny(t, Task.Delay(45_000)) != t) return new() { ["ok"] = true, ["running"] = true, ["job"] = id };
        Jobs.Remove(id);
        try { return await t; } catch (Exception e) { return new() { ["ok"] = false, ["error"] = e.Message }; }
    }

    public static async Task<int> Run()
    {
        var stdout = Console.OpenStandardOutput();
        var write = new SemaphoreSlim(1, 1);
        async Task Send(JsonObject m)
        {
            var b = System.Text.Encoding.UTF8.GetBytes(m.ToJsonString() + "\n");
            await write.WaitAsync(); try { await stdout.WriteAsync(b); await stdout.FlushAsync(); } finally { write.Release(); }
        }
        using var stdin = new StreamReader(Console.OpenStandardInput());
        var pending = new List<Task>();
        while (await stdin.ReadLineAsync() is { } line)
        {
            if (line.Length == 0) continue;
            JsonObject msg; try { msg = JsonNode.Parse(line)!.AsObject(); } catch { continue; }
            var id = msg["id"]?.DeepClone(); var method = msg["method"]?.GetValue<string>();
            if (id is null) continue;
            pending.Add(Task.Run(async () =>
            {
                JsonObject reply = new() { ["jsonrpc"] = "2.0", ["id"] = id };
                try
                {
                    switch (method)
                    {
                        case "initialize":
                            reply["result"] = new JsonObject
                            {
                                ["protocolVersion"] = msg["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18",
                                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                                ["serverInfo"] = new JsonObject { ["name"] = "vmlab", ["version"] = Program.Version },
                                ["instructions"] = "vmlab gives you throwaway Windows VMs. Create one with vm_new, run commands in its desktop with vm_exec, copy results out with vm_copy_out, and delete it with vm_rm when done. Run untrusted code only inside a VM.",
                            };
                            break;
                        case "ping": reply["result"] = new JsonObject(); break;
                        case "tools/list": reply["result"] = new JsonObject { ["tools"] = Tools() }; break;
                        case "tools/call":
                            {
                                var p = msg["params"]!;
                                JsonObject r;
                                try { r = await Call(p["name"]!.GetValue<string>(), p["arguments"]?.AsObject() ?? new()); }
                                catch (Exception e) { r = new() { ["ok"] = false, ["error"] = e.Message }; }
                                bool isError = r["ok"]?.GetValue<bool>() != true || (r["exit"]?.GetValue<string>() is { } x && x != "0");
                                reply["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = r.ToJsonString(new() { WriteIndented = true }) }), ["isError"] = isError };
                                break;
                            }
                        default: reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"method not found: {method}" }; break;
                    }
                }
                catch (Exception e) { reply["error"] = new JsonObject { ["code"] = -32603, ["message"] = e.Message }; }
                await Send(reply);
            }));
        }
        await Task.WhenAll(pending);
        return 0;
    }
}
