using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Vmlab;

// The vmlab Windows service (LocalSystem). Listens on \\.\pipe\vmlab, which only SYSTEM, Administrators and the users
// added by setup can open. It accepts a fixed set of VM verbs and only runs its own scripts from Program Files.
// Code sent by callers runs inside VMs only. Host files are read and written *as the caller* (impersonation),
// so callers can never reach files they couldn't already open themselves.
static class ServiceHost
{
    public static int Run(string[] args)
    {
        var b = Host.CreateApplicationBuilder(args);
        b.Services.AddWindowsService(o => o.ServiceName = "vmlab");
        b.Services.AddHostedService<PipeServer>();
        b.Build().Run();
        return 0;
    }
}

sealed partial class PipeServer : BackgroundService
{
    static readonly HashSet<string> Verbs = ["new", "exec", "exec-admin", "cp-in", "cp-out", "screenshot", "rm", "list", "ping"];
    readonly ConcurrentDictionary<string, SemaphoreSlim> _vmLocks = new(StringComparer.OrdinalIgnoreCase);
    readonly string _tmp = Path.Combine(Paths.Data, "tmp");
    // Warm vmlab-core.ps1 workers. Requests for different VMs run in parallel, each on its own worker.
    readonly ConcurrentBag<Worker> _idle = new();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{1,39}$")] private static partial Regex NameRx();

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        Directory.CreateDirectory(_tmp);
        Log($"vmlab {Program.Version} started");
        _idle.Add(Worker.Start());
        while (!stop.IsCancellationRequested)
        {
            var pipe = NamedPipeServerStreamAcl.Create(Client.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, Security());
            try { await pipe.WaitForConnectionAsync(stop); }
            catch (OperationCanceledException) { pipe.Dispose(); break; }
            _ = Task.Run(() => HandleAsync(pipe, stop), stop);
        }
    }

    static PipeSecurity Security()
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        foreach (var sid in Config.Load().AllowedSids)
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return ps;
    }

    async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        string caller = "?"; var sw = Stopwatch.StartNew(); JsonObject res;
        var write = new SemaphoreSlim(1, 1);
        async Task Send(JsonObject m)
        {
            await write.WaitAsync(stop);
            try { await pipe.WriteAsync(Encoding.UTF8.GetBytes(m.ToJsonString() + "\n"), stop); await pipe.FlushAsync(stop); }
            finally { write.Release(); }
        }
        // The client sends nothing after its request, so a read that ends means it went away (Ctrl+C, closed terminal).
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            try { caller = pipe.GetImpersonationUserName(); } catch { }
            var line = await ReadLineAsync(pipe, stop);
            var req = JsonNode.Parse(line)!.AsObject();
            _ = Task.Run(async () => { try { var b = new byte[1]; while (await pipe.ReadAsync(b, stop) > 0) { } } catch { } try { gone.Cancel(); } catch { } }, stop);
            res = await ProcessAsync(pipe, req, async m => { try { await Send(new JsonObject { ["progress"] = m }); } catch { } }, gone.Token, stop);
            Log($"{caller} {req["verb"]} {req["name"]} ok={res["ok"]} {sw.Elapsed.TotalSeconds:F1}s{(gone.IsCancellationRequested ? " (caller left)" : "")}");
        }
        catch (Exception e)
        {
            res = new JsonObject { ["ok"] = false, ["error"] = e.Message };
            Log($"{caller} error: {e.Message}");
        }
        try { await Send(res); pipe.WaitForPipeDrain(); }
        catch { }
        finally { pipe.Dispose(); }
    }

    static async Task<string> ReadLineAsync(Stream s, CancellationToken stop)
    {
        var buf = new MemoryStream(); var chunk = new byte[8192];
        while (true)
        {
            int n = await s.ReadAsync(chunk, stop);
            if (n == 0) break;
            int nl = Array.IndexOf(chunk, (byte)'\n', 0, n);
            buf.Write(chunk, 0, nl >= 0 ? nl : n);
            if (nl >= 0) break;
            if (buf.Length > 4 * 1024 * 1024) throw new InvalidOperationException("request too large");
        }
        return Encoding.UTF8.GetString(buf.ToArray());
    }

    async Task<JsonObject> ProcessAsync(NamedPipeServerStream pipe, JsonObject req, Func<string, Task> progress, CancellationToken gone, CancellationToken stop)
    {
        var verb = req["verb"]?.GetValue<string>() ?? throw new ArgumentException("missing verb");
        if (!Verbs.Contains(verb)) throw new ArgumentException($"not allowed: {verb}");
        if (verb == "ping")
            return new JsonObject { ["ok"] = true, ["version"] = Program.Version, ["image"] = File.Exists(Paths.Image) ? Paths.Image : "missing" };

        var name = req["name"]?.GetValue<string>();
        if (name is not null && !NameRx().IsMatch(name)) throw new ArgumentException("VM names are 2-40 letters, digits, '.', '_' or '-'");
        if (name is null && verb is not ("new" or "list")) throw new ArgumentException("missing VM name");

        var args = new List<string> { "-Verb", verb };
        if (name is not null) args.AddRange(["-Name", name]);
        int timeout = Math.Clamp(req["timeout"]?.GetValue<int>() ?? 600, 10, 3600);
        var stage = Path.Combine(_tmp, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        string? exportFrom = null, exportTo = null;
        try
        {
            switch (verb)
            {
                case "new":
                    args.AddRange(["-Cpu", Math.Clamp(req["cpu"]?.GetValue<int>() ?? 4, 1, 16).ToString(), "-MemGB", Math.Clamp(req["memGB"]?.GetValue<int>() ?? 4, 2, 32).ToString()]);
                    break;
                case "exec" or "exec-admin":
                    var script = Path.Combine(stage, "script.ps1");
                    File.WriteAllText(script, req["script"]?.GetValue<string>() ?? throw new ArgumentException("missing script"), new UTF8Encoding(true));
                    args.AddRange(["-Script", script, "-Timeout", timeout.ToString()]);
                    break;
                case "cp-in":
                    args.AddRange(["-Src", UserFiles.Import(pipe, Req(req, "src"), stage), "-Dst", VmPath(name!, Req(req, "dst"))]);
                    break;
                case "cp-out":
                    var vmSrc = VmPath(name!, Req(req, "src"));
                    exportFrom = Path.Combine(stage, "out", Path.GetFileName(vmSrc.TrimEnd('\\', '/')));
                    exportTo = Req(req, "dst");
                    args.AddRange(["-Src", vmSrc, "-Dst", exportFrom]);
                    break;
                case "screenshot":
                    exportFrom = Path.Combine(stage, "screenshot.png"); exportTo = Req(req, "dst");
                    args.AddRange(["-Dst", exportFrom]);
                    break;
            }
            var lk = name is null ? null : _vmLocks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
            if (lk is not null && !lk.Wait(0))
            {
                await progress($"{name} is busy with another command; waiting for it to finish");
                await lk.WaitAsync(gone);
            }
            JsonObject r;
            try
            {
                r = await RunCoreAsync(args, timeout + 300, progress, gone);
                // The caller left before the command finished: stop its job in the VM too, so the next command can run.
                if (gone.IsCancellationRequested && !stop.IsCancellationRequested && verb is "exec" or "exec-admin")
                    await RunCoreAsync(["-Verb", "cancel", "-Name", name!], 120, null, stop);
            }
            finally { lk?.Release(); }
            if (r["ok"]?.GetValue<bool>() == true && exportFrom is not null) UserFiles.Export(pipe, exportFrom, exportTo!);
            return r;
        }
        finally { try { Directory.Delete(stage, true); } catch { } }
    }

    static string Req(JsonObject r, string k) => r[k]?.GetValue<string>() is { Length: > 0 } v ? v : throw new ArgumentException($"missing {k}");

    static string VmPath(string vm, string p) =>
        p.Length > 400 || p.IndexOfAny(['\n', '\r', '\0', '"']) >= 0 ? throw new ArgumentException("bad VM path")
        : !AbsPathRx().IsMatch(p) ? throw new ArgumentException($"VM paths must be absolute, e.g. {vm}:C:\\{p.TrimStart('.', '\\', '/')}")
        : p;

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")] private static partial Regex AbsPathRx();

    // Runs one request on a warm vmlab-core.ps1 worker and passes its '@progress ' lines to the caller. Ends early if the
    // caller leaves or the time is up; that worker is then stopped, since it may still be busy.
    async Task<JsonObject> RunCoreAsync(List<string> args, int timeoutSec, Func<string, Task>? progress, CancellationToken cancel)
    {
        var result = Path.Combine(_tmp, $"result-{Guid.NewGuid():N}.json");
        var req = new JsonObject { ["Result"] = result };
        for (int i = 0; i + 1 < args.Count; i += 2) req[args[i].TrimStart('-')] = args[i + 1];
        Worker? w = null;
        while (_idle.TryTake(out var idle)) { if (!idle.P.HasExited) { w = idle; break; } idle.Stop(); }
        w ??= Worker.Start();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel); cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        bool done = false;
        try
        {
            await w.P.StandardInput.WriteLineAsync(req.ToJsonString()); await w.P.StandardInput.FlushAsync();
            while (await w.P.StandardOutput.ReadLineAsync(cts.Token) is { } l)
            {
                if (l == "@done") { done = true; break; }
                if (progress is not null && l.StartsWith("@progress ")) await progress(l["@progress ".Length..]);
            }
        }
        catch (OperationCanceledException)
        {
            w.Stop();
            return new JsonObject { ["ok"] = false, ["error"] = cancel.IsCancellationRequested ? "cancelled" : $"timed out after {timeoutSec}s" };
        }
        if (done && _idle.Count < 4) _idle.Add(w); else w.Stop();
        try
        {
            if (File.Exists(result)) return JsonNode.Parse(File.ReadAllText(result).TrimStart('\uFEFF'))!.AsObject();
            return new JsonObject { ["ok"] = false, ["error"] = "vmlab-core failed: " + w.Errors() };
        }
        finally { try { File.Delete(result); } catch { } }
    }

    sealed class Worker
    {
        public required Process P;
        readonly System.Collections.Concurrent.ConcurrentQueue<string> _err = new();

        public static Worker Start()
        {
            var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var x in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(Paths.Scripts, "vmlab-core.ps1") }) psi.ArgumentList.Add(x);
            var w = new Worker { P = Process.Start(psi)! };
            w.P.ErrorDataReceived += (s, e) => { if (e.Data is { } d) { w._err.Enqueue(d); while (w._err.Count > 50) w._err.TryDequeue(out _); } };
            w.P.BeginErrorReadLine();
            return w;
        }

        public string Errors() => string.Join("\n", _err);
        public void Stop() { try { P.Kill(true); } catch { } P.Dispose(); }
    }

    static void Log(string m)
    {
        try { File.AppendAllText(Path.Combine(Paths.Data, "logs", "service.log"), $"{DateTime.Now:O} {m}\r\n"); } catch { }
    }
}

// Host file access on behalf of the caller. Files are opened while impersonating the caller (so only files they can
// open themselves), and the bytes are copied to/from a staging folder only SYSTEM and Administrators can write to.
static class UserFiles
{
    public static string Import(NamedPipeServerStream pipe, string src, string stage)
    {
        bool isDir = false, isFile = false; List<string> dirs = [], files = [];
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        pipe.RunAsClient(() =>
        {
            isDir = Directory.Exists(src); isFile = File.Exists(src);
            if (isDir) { dirs = Directory.EnumerateDirectories(src, "*", opts).ToList(); files = Directory.EnumerateFiles(src, "*", opts).ToList(); }
        });
        if (!isDir && !isFile) throw new FileNotFoundException($"not found: {src}");
        var target = Path.Combine(stage, "in", Path.GetFileName(src.TrimEnd('\\')));
        if (isFile) { Directory.CreateDirectory(Path.GetDirectoryName(target)!); CopyFrom(pipe, src, target); return target; }
        Directory.CreateDirectory(target);
        foreach (var d in dirs) Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(src, d)));
        foreach (var f in files) CopyFrom(pipe, f, Path.Combine(target, Path.GetRelativePath(src, f)));
        return target;
    }

    public static void Export(NamedPipeServerStream pipe, string from, string dst)
    {
        if (File.Exists(from)) { CopyTo(pipe, from, dst); return; }
        if (!Directory.Exists(from)) throw new FileNotFoundException("nothing was copied out of the VM");
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        pipe.RunAsClient(() => Directory.CreateDirectory(dst));
        foreach (var d in Directory.EnumerateDirectories(from, "*", opts)) { var t = Path.Combine(dst, Path.GetRelativePath(from, d)); pipe.RunAsClient(() => Directory.CreateDirectory(t)); }
        foreach (var f in Directory.EnumerateFiles(from, "*", opts)) CopyTo(pipe, f, Path.Combine(dst, Path.GetRelativePath(from, f)));
    }

    static void CopyFrom(NamedPipeServerStream pipe, string userFile, string systemFile)
    {
        FileStream? src = null;
        pipe.RunAsClient(() => src = new FileStream(userFile, FileMode.Open, FileAccess.Read, FileShare.Read));
        using (src) using (var dst = File.Create(systemFile)) src!.CopyTo(dst);
    }

    static void CopyTo(NamedPipeServerStream pipe, string systemFile, string userFile)
    {
        FileStream? dst = null;
        pipe.RunAsClient(() => { Directory.CreateDirectory(Path.GetDirectoryName(userFile)!); dst = new FileStream(userFile, FileMode.Create, FileAccess.Write, FileShare.None); });
        using (dst) using (var src = File.OpenRead(systemFile)) src.CopyTo(dst!);
    }
}
