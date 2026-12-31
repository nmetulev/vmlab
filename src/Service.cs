using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Enumeration;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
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
    internal static readonly HashSet<string> Verbs = ["new", "start", "sleep", "reset", "net", "exec", "exec-admin", "ui", "record-start", "record-stop", "cp-in", "cp-out", "screenshot", "rm", "list", "ping", "images", "image-add", "image-rm", "image-default", "image-save", "stop", "console", "standby", "standby-reconcile", "refresh-access"];
    internal const long LowRamThresholdBytes = 16L << 30;
    internal static bool IsLowRamHost(long totalMemoryBytes) => totalMemoryBytes > 0 && totalMemoryBytes <= LowRamThresholdBytes;
    internal static bool ShouldCancelStandbyForVerb(string verb, long totalMemoryBytes) =>
        IsLowRamHost(totalMemoryBytes) && verb is "new" or "start" or "reset" or "image-add";
    internal static bool ShouldBumpVmGen(string verb) => verb is "new" or "start" or "sleep" or "reset" or "stop" or "rm";
    internal static int RecordCreatedVmGen(ConcurrentDictionary<string, int> vmGen, string? requestedName, string? createdName) =>
        requestedName is null && !string.IsNullOrEmpty(createdName)
            ? vmGen.AddOrUpdate(createdName, 1, (_, v) => v + 1)
            : 0;
    internal static bool ShouldScheduleStandbyReplenish(string verb) => verb is "new" or "rm" or "stop" or "sleep" or "image-rm" or "image-add";
    internal static bool ShouldAcquireVmLock(string verb, string? vmName) =>
        vmName is not null && verb is not ("rm" or "screenshot");
    internal static bool ShouldIgnoreCallerDisconnect(string verb) => verb is "reset" or "net";
    internal static string? ValidateNetState(JsonObject req)
    {
        if (req["state"] is null) return null;
        if (req["state"] is not JsonValue v || !v.TryGetValue<string>(out var state) || state is not ("on" or "off"))
            throw new ArgumentException("state must be 'on' or 'off'");
        return state;
    }

    internal static void AppendRmArgs(JsonObject req, List<string> args)
    {
        if (!req.TryGetPropertyValue("vmId", out var vmIdNode) || vmIdNode is null)
            return;
        if (vmIdNode is not JsonValue rmIdVal || !rmIdVal.TryGetValue<string>(out var rawRmId) || string.IsNullOrWhiteSpace(rawRmId))
            throw new ArgumentException("vmId must be a non-empty GUID string");
        if (!Guid.TryParse(rawRmId, out var parsedRmId) || parsedRmId == Guid.Empty)
            throw new ArgumentException($"invalid vmId '{rawRmId}'");
        args.AddRange(["-VmId", parsedRmId.ToString("D")]);
    }
    internal static bool ValidateConsoleEnhanced(JsonObject req)
    {
        if (req["enhanced"] is null) return false;
        if (req["enhanced"] is not JsonValue v || !v.TryGetValue<bool>(out var enhanced))
            throw new ArgumentException("enhanced must be a boolean");
        return enhanced;
    }
    internal static void AppendConsoleArgs(JsonObject req, List<string> args)
    {
        if (ValidateConsoleEnhanced(req))
            args.AddRange(["-Enhanced", "true"]);
    }
    internal static string? WorkerAffinityVm(string verb, string? vmName) => verb == "screenshot" ? null : vmName;
    internal static bool ShouldDropWorkerAffinity(string verb) => verb is "sleep" or "stop" or "rm";
    internal static void UpdateWorkerAffinity(HashSet<string> knownVms, string? vmName, bool dropAffinity)
    {
        if (vmName is null || vmName.StartsWith("vmlab-standby-", StringComparison.OrdinalIgnoreCase)) return;
        if (dropAffinity) knownVms.Remove(vmName);
        else knownVms.Add(vmName);
    }
    internal static readonly TimeSpan ImageBuildTimeout = TimeSpan.FromHours(2);
    internal static readonly TimeSpan PreFlightVmLookupTimeout = TimeSpan.FromSeconds(10);
    internal const int ProvisionNewWorkerTimeoutSec = 3600;
    internal const int ProvisionNewCleanupTimeoutSec = 120;
    internal static bool NeedsSwapGate(string verb) => verb is "new" or "reset" or "images" or "image-save" or "image-rm" or "image-default";
    internal SwapGate ImageSwapGate => _swapGate;
    readonly ConcurrentDictionary<string, SemaphoreSlim> _vmLocks = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, int> _vmGen = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim _standbyGate = new(1, 1);
    readonly SemaphoreSlim _standbyToggleLock = new(1, 1);
    readonly SemaphoreSlim _standbyClaimLock = new(1, 1);
    int _standbyReplenishPending;
    int _standbyPendingIdleDelayMs = int.MaxValue;
    readonly SemaphoreSlim _imageBuildLock = new(1, 1);
    readonly SemaphoreSlim _preFlightVmLookupLock = new(1, 1);
    readonly SwapGate _swapGate = new();
    readonly StandbyPrepareTracker _standbyPrep = new();
    TaskCompletionSource? _activeImageBuildTcs;
    int _activeRequests;
    long _lastActivityTicks = Environment.TickCount64;
    readonly string _tmp = Path.Combine(Paths.Data, "tmp");
    // Warm vmlab-core.ps1 workers with VM affinity so cached PSSession/CIM handles stay hot per VM.
    readonly Lock _idleLock = new();
    readonly List<Worker> _idle = [];
    static volatile bool _preferPwsh = true;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // Hold the admin-ACL Global\vmlab-standby-claim mutex open for the service lifetime so a non-admin user
        // cannot squat the kernel object between worker calls and block 'vmlab new'.
        using var standbyLockAnchor = TryCreateAdminMutex(@"Global\vmlab-standby-claim");
        Directory.CreateDirectory(_tmp);
        // Staging left over from a crash (setup's own folders belong to a setup that may be running).
        foreach (var d in Directory.GetDirectories(_tmp).Where(d => !Path.GetFileName(d).StartsWith("setup-"))) try { Directory.Delete(d, true); } catch { }
        foreach (var f in Directory.GetFiles(_tmp)) try { File.Delete(f); } catch { }
        // Clean up orphaned .*.tmp.vhdx staging files and setup-<guid> temp folders left by aborted setup (skips if setup is active).
        Setup.SweepOrphanImageTemps();
        Setup.SweepOrphanSetupTemps();
        Log($"vmlab {Program.Version} started (shell: {Worker.ResolveShell(_preferPwsh)})");
        Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);
        _ = Task.Run(async () =>
        {
            try { var w = await Worker.StartAsync(stop); ReturnWorker(w, null); }
            catch (Exception e) { Log($"warmup worker failed: {e.Message}"); }
            try { await RunCoreAsync(["-Verb", "standby-prune", "-BuildingOnly", "true"], 120, null, stop); }
            catch (Exception e) { Log($"startup orphan sweep failed: {e.Message}"); }
            ScheduleStandbyReplenish(stop, startupDelayMs: 60_000, idleDelayMs: 60_000);
        }, stop);
        // The first instance fails if another program already holds the pipe name, instead of sharing it.
        var first = PipeOptions.FirstPipeInstance;
        while (!stop.IsCancellationRequested)
        {
            var pipe = CreateListener(Client.PipeName, first, Security(Config.Load().AllowedSids));
            first = 0;
            try { await pipe.WaitForConnectionAsync(stop); }
            catch (OperationCanceledException) { pipe.Dispose(); break; }
            _ = Task.Run(() => HandleAsync(pipe, stop), stop);
        }
        // Allow an active image build to finish CleanupBuildArtifacts before service exit.
        await WaitForActiveImageBuildAsync(TimeSpan.FromSeconds(30));
    }

    internal async Task WaitForActiveImageBuildAsync(TimeSpan timeout)
    {
        if (Volatile.Read(ref _activeImageBuildTcs) is { } activeTcs)
        {
            try { await activeTcs.Task.WaitAsync(timeout); } catch { }
        }
    }

    static Mutex? TryCreateAdminMutex(string name)
    {
        try { return Config.CreateAdminMutex(name); }
        catch (Exception e) { Log($"failed to reserve mutex {name}: {e.Message}"); return null; }
    }

    // Only the service handle needs permission to update the live pipe's access list.
    internal static NamedPipeServerStream CreateListener(string name, PipeOptions first, PipeSecurity security) =>
        NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | first, 0, 0, security,
            HandleInheritability.None, PipeAccessRights.ChangePermissions);

    static PipeSecurity Security(IEnumerable<string> allowedSids)
    {
        var ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        foreach (var sid in allowedSids)
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return ps;
    }

    internal static void RefreshAccess(NamedPipeServerStream pipe, bool admin, string? expectedSid, string configFile)
    {
        if (!admin) throw new UnauthorizedAccessException("only an administrator can refresh service access");
        // The request identifies the entry to confirm. Only the protected configuration grants access.
        var allowed = Config.Load(configFile).AllowedSids;
        if (expectedSid is null || !allowed.Contains(expectedSid, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("the service could not confirm the configured user; run setup again");

        // Overlapping listeners share the first instance's security descriptor. Creating another
        // listener with the updated rules does not replace it while any handle is still open.
        var desired = Security(allowed);
        pipe.SetAccessControl(desired);
        if (pipe.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access) !=
            desired.GetSecurityDescriptorSddlForm(AccessControlSections.Access))
            throw new InvalidOperationException("the service could not verify the updated pipe permissions; run setup again");
    }

    async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        string caller = "?"; var sw = Stopwatch.StartNew(); JsonObject res;
        var write = new SemaphoreSlim(1, 1);
        async Task Send(JsonObject m, CancellationToken writeCancel)
        {
            await write.WaitAsync(writeCancel);
            try { await pipe.WriteAsync(Encoding.UTF8.GetBytes(m.ToJsonString() + "\n"), writeCancel); await pipe.FlushAsync(writeCancel); }
            finally { write.Release(); }
        }
        // The client sends nothing after its request, so a read that ends means it went away (Ctrl+C, closed terminal).
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            var line = await ReadLineAsync(pipe, stop);
            // Windows only says who the caller is once it has sent something.
            try { caller = pipe.GetImpersonationUserName(); } catch { }
            var req = JsonNode.Parse(line)!.AsObject();
            _ = Task.Run(async () => { try { var b = new byte[1]; while (await pipe.ReadAsync(b, stop) > 0) { } } catch { } try { gone.Cancel(); } catch { } }, stop);
            res = await ProcessAsync(pipe, req, async m =>
            {
                if (gone.IsCancellationRequested) return;
                using var pw = CancellationTokenSource.CreateLinkedTokenSource(stop, gone.Token);
                pw.CancelAfter(5_000);
                try { await Send(new JsonObject { ["progress"] = m }, pw.Token); } catch { }
            }, gone.Token, stop);
            Log(FormatRequestLog(caller, req, res, sw.Elapsed.TotalSeconds, gone.IsCancellationRequested));
        }
        catch (Exception e)
        {
            res = new JsonObject { ["ok"] = false, ["error"] = e.Message };
            Log($"{caller} error: {e.Message}");
        }
        try { await Send(res, stop); pipe.WaitForPipeDrain(); }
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
        {
            var cfg = Config.Load();
            return new JsonObject
            {
                ["ok"] = true, ["version"] = Program.Version, ["defaultImage"] = cfg.DefaultImage,
                ["standbyEnabled"] = cfg.EffectiveStandby,
                ["images"] = new JsonArray(cfg.Images.Select(i => (JsonNode)new JsonObject { ["name"] = i.Key, ["evalExpires"] = i.Value.EvalExpires }).ToArray()),
            };
        }

        var name = req["name"]?.GetValue<string>();
        if (name is not null) Config.ValidateVmName(name);
        if (name is null && verb is not ("new" or "list" or "images" or "image-add" or "image-rm" or "image-default" or "standby" or "standby-reconcile" or "refresh-access")) throw new ArgumentException("missing VM name");
        var image = req["image"]?.GetValue<string>();
        if (image is not null && !Config.ValidName(image)) throw new ArgumentException("image names are 2-40 letters, digits, '.', '_' or '-'");

        var args = new List<string> { "-Verb", verb };
        if (name is not null) args.AddRange(["-Name", name]);
        // Who is asking: VMs belong to the user who created them (elevated administrators can use any).
        string owner = ""; bool admin = false;
        pipe.RunAsClient(() => { using var id = WindowsIdentity.GetCurrent(); owner = id.User!.Value; admin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); });
        if (verb == "refresh-access")
        {
            RefreshAccess(pipe, admin, req["expectedSid"]?.GetValue<string>(), Paths.ConfigFile);
            return new JsonObject { ["ok"] = true };
        }
        args.AddRange(["-Owner", owner, "-Admin", admin ? "true" : "false"]);
        if (verb == "image-add")
            return await HandleImageAddAsync(pipe, req, image ?? Config.DefaultName, owner, admin, progress, gone, stop);
        if (verb == "standby")
            return await HandleStandbyAsync(req, owner, admin, gone, stop);
        if (verb == "standby-reconcile")
        {
            if (!admin) throw new UnauthorizedAccessException("only an administrator can reconcile standby");
            var cfg = Config.Load();
            if (!cfg.EffectiveStandby)
            {
                await _standbyPrep.CancelAndWaitAsync(stop);
                _ = Task.Run(async () => { try { await RunCoreAsync(["-Verb", "standby-prune"], 120, null, stop); } catch { } }, stop);
            }
            else
            {
                ScheduleStandbyReplenish(stop, startupDelayMs: 5_000, idleDelayMs: 60_000);
            }
            return new JsonObject { ["ok"] = true, ["standbyEnabled"] = cfg.EffectiveStandby };
        }
        if (verb == "image-default")
        {
            // The image 'vmlab new' uses when none is named, for every user of this PC.
            await ExecuteImageDefaultAsync(image, owner, admin, gone);
            _ = Task.Run(async () =>
            {
                try { await RunCoreAsync(["-Verb", "standby-prune"], 120, null, stop); } catch { }
                ScheduleStandbyReplenish(stop, startupDelayMs: 60_000, idleDelayMs: 60_000);
            }, stop);
            return new JsonObject { ["ok"] = true };
        }
        if (verb == "image-rm")
        {
            Interlocked.Increment(ref _activeRequests);
            Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);
            try
            {
                int rmTimeout = Math.Clamp(req["timeout"]?.GetValue<int>() ?? 600, 10, 3600);
                var r = await ExecuteImageRemoveAsync(image, owner, admin, gone, expectMissing =>
                {
                    args.AddRange(["-Image", image!]);
                    if (expectMissing) args.AddRange(["-ExpectMissing", "true"]);
                    return RunCoreAsync(args, rmTimeout + 300, progress, gone);
                }, progress: progress);
                if (r["ok"]?.GetValue<bool>() == true && ShouldScheduleStandbyReplenish(verb))
                    ScheduleStandbyReplenish(stop, startupDelayMs: 60_000, idleDelayMs: 60_000);
                return r;
            }
            finally
            {
                Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);
                Interlocked.Decrement(ref _activeRequests);
            }
        }
        using var imageOpLease = NeedsSwapGate(verb) ? await _swapGate.EnterRequestAsync(gone) : null;
        int timeout = Math.Clamp(req["timeout"]?.GetValue<int>() ?? 600, 10, 3600);
        var stage = Path.Combine(_tmp, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        string? exportFrom = null, exportTo = null, exportLeaf = null;
        string? stagedProvision = null, vmNameFile = null;
        bool tracked = verb is not ("list" or "ping" or "images");
        if (tracked)
        {
            Interlocked.Increment(ref _activeRequests);
            Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);
        }
        try
        {
            // On <= 16 GB hosts, cancel and prune any in-flight standby build before activating a user VM so both never hold RAM together.
            if (ShouldCancelStandbyForVerb(verb, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes))
                await _standbyPrep.CancelAndWaitAsync(gone);
            switch (verb)
            {
                case "new":
                    {
                        int cpu = req["cpu"]?.GetValue<int>() ?? 4, mem = req["memGB"]?.GetValue<int>() ?? 4;
                        if (cpu is < 1 or > 16) throw new ArgumentException("--cpu must be 1 to 16");
                        if (mem is < 2 or > 32) throw new ArgumentException("--memory must be 2 to 32 (GB)");
                        args.AddRange(["-Cpu", cpu.ToString(), "-MemGB", mem.ToString()]);
                        if (req["offline"]?.GetValue<bool>() == true) args.AddRange(["-Offline", "true"]);
                        if (req["staticMemory"]?.GetValue<bool>() == true) args.AddRange(["-StaticMemory", "true"]);
                        if (req["noSecureBoot"]?.GetValue<bool>() == true) args.AddRange(["-NoSecureBoot", "true"]);
                        if (image is not null) args.AddRange(["-Image", image]);
                        stagedProvision = StageNewProvision(req, stage, args);
                        if (stagedProvision is not null)
                        {
                            vmNameFile = Path.Combine(stage, "vm-name.txt");
                            args.AddRange(["-VmNameFile", vmNameFile]);
                        }
                        break;
                    }
                case "image-save":
                    var newImage = req["newImage"]?.GetValue<string>() ?? throw new ArgumentException("missing --name");
                    if (!Config.ValidName(newImage)) throw new ArgumentException("image names are 2-40 letters, digits, '.', '_' or '-'");
                    args.AddRange(["-NewImage", newImage, "-Timeout", "3600"]);
                    timeout = 3600;
                    break;
                case "exec" or "exec-admin":
                    var script = Path.Combine(stage, "script.ps1");
                    File.WriteAllText(script, req["script"]?.GetValue<string>() ?? throw new ArgumentException("missing script"), new UTF8Encoding(true));
                    args.AddRange(["-Script", script, "-Timeout", timeout.ToString()]);
                    break;
                case "ui":
                    // vmlab-ui's own arguments, passed on as a JSON array of strings.
                    var uiArgs = req["args"] as JsonArray ?? throw new ArgumentException("missing args");
                    if (uiArgs.Count is 0 or > 64 || uiArgs.Any(x => x is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Length > 8192 || s.Contains('\0')))
                        throw new ArgumentException("args must be 1-64 strings");
                    args.AddRange(["-UiArgs", uiArgs.ToJsonString(), "-Timeout", timeout.ToString()]);
                    break;
                case "record-start":
                    {
                        // Starting only takes a few seconds; the recording itself runs in the VM without holding this VM's lock.
                        int fps = req["fps"]?.GetValue<int>() ?? 15, maxEdge = req["maxEdge"]?.GetValue<int>() ?? 0, duration = req["durationSec"]?.GetValue<int>() ?? 0;
                        if (fps is < 1 or > 60) throw new ArgumentException("--fps must be 1 to 60");
                        if (maxEdge != 0 && maxEdge is < 64 or > 7680) throw new ArgumentException("--max-edge must be 0 (full size) or 64 to 7680");
                        if (duration is < 0 or > 86400) throw new ArgumentException("--duration-sec must be 0 (until --stop) to 86400");
                        args.AddRange(["-Fps", fps.ToString(), "-MaxEdge", maxEdge.ToString(), "-Cursor", req["cursor"]?.GetValue<bool>() == true ? "true" : "false", "-Duration", duration.ToString(), "-Timeout", "60"]);
                        break;
                    }
                case "record-stop":
                    exportFrom = Path.Combine(stage, "recording.mp4"); exportTo = Req(req, "dst"); exportLeaf = "recording.mp4";
                    args.AddRange(["-Dst", exportFrom]);
                    break;
                case "cp-in":
                    args.AddRange(["-Src", UserFiles.Import(pipe, Req(req, "src"), stage, gone), "-Dst", VmPath(name!, Req(req, "dst"))]);
                    break;
                case "cp-out":
                    var vmSrc = VmPath(name!, Req(req, "src"));
                    exportLeaf = Path.GetFileName(vmSrc.TrimEnd('\\', '/'));
                    if (exportLeaf.Length == 0 || exportLeaf.EndsWith(':')) throw new ArgumentException("can't copy a whole drive out of the VM; copy a folder");
                    exportFrom = Path.Combine(stage, "out.bin");
                    exportTo = Req(req, "dst");
                    args.AddRange(["-Src", vmSrc, "-Dst", exportFrom]);
                    break;
                case "screenshot":
                    exportFrom = Path.Combine(stage, "screenshot.png"); exportTo = Req(req, "dst");
                    args.AddRange(["-Dst", exportFrom]);
                    break;
                case "net":
                    if (ValidateNetState(req) is { } netState)
                        args.AddRange(["-NetState", netState]);
                    break;
                case "console":
                    AppendConsoleArgs(req, args);
                    break;
                case "rm":
                    AppendRmArgs(req, args);
                    break;
            }
            string? jobId = verb is "exec" or "exec-admin" or "ui" ? "job-" + Guid.NewGuid().ToString("N")[..8] : null;
            if (jobId is not null) args.AddRange(["-JobId", jobId]);
            // Validate image presence and compute standby eligibility before acquiring per-VM lock so config errors never leak _vmLocks.
            bool standbyEligible = false;
            if (verb == "new")
            {
                var cfg = Config.Load();
                ValidateNewImage(cfg, image);
                standbyEligible = IsStandbyEligible(req, cfg.DefaultImage);
            }
            // Commands for one VM run one at a time, except rm (deleting a stuck VM shouldn't wait) and screenshot
            // (host-side Hyper-V WMI only; never touches PowerShell Direct or the guest helper).
            bool exported = false;
            JsonObject r = await RunWithVmLockAsync(verb, name, progress, gone, async () =>
            {
                bool claimedStandbySlot = false;
                try
                {
                    if (verb == "new")
                    {
                        // Only acquire the standby claim slot for standby-eligible default 'new' requests so cold --offline or
                        // custom-sized 'new' requests never starve a concurrent default 'new' from claiming the ready standby.
                        claimedStandbySlot = standbyEligible && _standbyClaimLock.Wait(0);
                        args.AddRange(["-AllowStandby", claimedStandbySlot ? "true" : "false"]);
                    }
                    int gen = 0;
                    if (name is not null)
                    {
                        gen = ShouldBumpVmGen(verb) ? _vmGen.AddOrUpdate(name, 1, (_, v) => v + 1) : _vmGen.GetOrAdd(name, 1);
                        args.AddRange(["-VmGen", gen.ToString()]);
                    }
                    // Do not kill the worker on caller disconnect during 'reset' or 'net' so snapshot restore or ACL transitions cannot be torn.
                    var runCancel = ShouldIgnoreCallerDisconnect(verb) ? stop : gone;
                    int coreTimeout = verb == "new" && stagedProvision is not null ? ProvisionNewWorkerTimeoutSec : timeout + 300;
                    var res = await RunCoreAsync(args, coreTimeout, progress, runCancel, WorkerAffinityVm(verb, name),
                        dropAffinity: ShouldDropWorkerAffinity(verb));
                    // The caller left before the command finished: stop ONLY this job in the VM so recordings keep running.
                    if (gone.IsCancellationRequested && !stop.IsCancellationRequested && verb is "exec" or "exec-admin" or "ui")
                    {
                        var cancelArgs = new List<string> { "-Verb", "cancel", "-Name", name!, "-Owner", owner, "-Admin", admin ? "true" : "false", "-JobKind", verb == "exec-admin" ? "admin" : "desktop" };
                        if (jobId is not null) cancelArgs.AddRange(["-JobId", jobId]);
                        await RunCoreAsync(cancelArgs, 120, null, stop, name);
                    }
                    // If a provisioned 'new' failed, timed out, or the caller left, remove the exact VM GUID created/claimed for this request.
                    if (verb == "new" && stagedProvision is not null)
                    {
                        res = await CleanupProvisionedNewAsync(
                            res,
                            vmNameFile,
                            owner,
                            gone.IsCancellationRequested,
                            stop.IsCancellationRequested,
                            (rmArgs, rmTimeout, vmKey) => RunCoreAsync(rmArgs, rmTimeout, null, stop, vmKey, dropAffinity: true),
                            Log);
                    }
                    if (verb == "record-stop")
                    {
                        // Export atomically and acknowledge/clear the exact guest recording while still holding the VM lock.
                        res = await CompleteRecordStopAsync(
                            name!,
                            res,
                            () => UserFiles.Export(pipe, exportFrom!, exportTo!, exportLeaf),
                            async recordingId =>
                            {
                                var ackArgs = new List<string>
                                {
                                    "-Verb", "record-ack",
                                    "-Name", name!,
                                    "-Owner", owner,
                                    "-Admin", admin ? "true" : "false",
                                    "-RecordingId", recordingId,
                                    "-VmGen", gen.ToString(),
                                };
                                var ackRes = await RunCoreAsync(ackArgs, 60, null, stop, name);
                                if (ackRes["ok"]?.GetValue<bool>() != true)
                                    throw new InvalidOperationException(ackRes["error"]?.GetValue<string>() ?? "record-ack failed");
                                if (ackRes["cleared"]?.GetValue<bool>() != true)
                                    throw new InvalidOperationException("guest recording files were not cleared");
                            },
                            Log);
                        exported = true;
                    }
                    return res;
                }
                finally
                {
                    if (claimedStandbySlot) _standbyClaimLock.Release();
                }
            });
            if (r["ok"]?.GetValue<bool>() == true)
            {
                if (verb == "new")
                    RecordCreatedVmGen(_vmGen, name, r["name"]?.GetValue<string>());
                UpdateImages(verb, req, r, image, owner);
            }
            if (ShouldReplenishStandbyAfterRequest(verb, r, stagedProvision is not null, standbyEligible, stop.IsCancellationRequested))
                ScheduleStandbyReplenish(stop, startupDelayMs: 60_000, idleDelayMs: 60_000);
            if (!exported && r["ok"]?.GetValue<bool>() == true && exportFrom is not null)
            {
                if (r["dir"]?.GetValue<bool>() == true) UserFiles.ExportZip(pipe, exportFrom, exportTo!, gone);
                else UserFiles.Export(pipe, exportFrom, exportTo!, exportLeaf);
            }
            return r;
        }
        finally
        {
            if (tracked)
            {
                Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);
                Interlocked.Decrement(ref _activeRequests);
            }
            try { Directory.Delete(stage, true); } catch { }
        }
    }

    internal static void AssertCanToggleStandby(Config cfg, string owner, bool admin)
    {
        if (!admin && !ImageBuilder.IsSingleUserForCaller(cfg, owner))
            throw new UnauthorizedAccessException("on a shared PC, changing the standby pool requires an Administrator terminal.");
    }

    internal static Config ApplyStandbySetting(string configFile, bool enable, string owner, bool admin, string? mutexName = @"Global\vmlab-config") =>
        Config.Update(configFile, c =>
        {
            AssertCanToggleStandby(c, owner, admin);
            c.Standby = enable;
        }, mutexName);

    internal sealed record StandbyOps(
        SemaphoreSlim ToggleLock,
        Func<Config> LoadConfig,
        Func<bool, string, bool, Config> ApplySetting,
        Func<string, bool, CancellationToken, Task<string?>> QueryLiveStateAsync,
        Func<CancellationToken, Task> CancelStandbyPrepAsync,
        Func<CancellationToken, Task> PruneStandbyAsync,
        Action<CancellationToken, int, int> ScheduleReplenish,
        Action<string> Log);

    internal static async Task<JsonObject> ExecuteStandbyAsync(
        JsonObject req,
        string owner,
        bool admin,
        CancellationToken gone,
        CancellationToken stop,
        StandbyOps ops)
    {
        var requested = ValidateNetState(req);
        if (requested is null)
        {
            var cfg = ops.LoadConfig();
            string status = cfg.EffectiveStandby ? "idle" : "off";
            if (cfg.EffectiveStandby)
            {
                try
                {
                    if (await ops.QueryLiveStateAsync(owner, admin, gone) is { Length: > 0 } liveState)
                        status = liveState;
                }
                catch { }
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["enabled"] = cfg.EffectiveStandby,
                ["state"] = status,
                ["defaultImage"] = cfg.DefaultImage,
                ["hasImages"] = cfg.Images.Count > 0,
            };
        }

        await ops.ToggleLock.WaitAsync(gone);
        try
        {
            bool enable = requested == "on";
            var updated = ops.ApplySetting(enable, owner, admin);
            if (!enable)
            {
                // Once Standby=false is persisted, bind cancellation to service stop (not caller gone)
                // so a client disconnect cannot skip pruning warm or in-progress standby VMs.
                await ops.CancelStandbyPrepAsync(stop);
                try { await ops.PruneStandbyAsync(stop); }
                catch (Exception e) { ops.Log($"standby prune warning: {e.Message}"); }
                return new JsonObject
                {
                    ["ok"] = true,
                    ["enabled"] = false,
                    ["state"] = "off",
                    ["defaultImage"] = updated.DefaultImage,
                    ["hasImages"] = updated.Images.Count > 0,
                };
            }

            ops.ScheduleReplenish(stop, 0, 0);
            string liveStatus = "idle";
            if (updated.Images.Count > 0)
            {
                try
                {
                    if (await ops.QueryLiveStateAsync(owner, admin, gone) is { Length: > 0 } queried)
                        liveStatus = queried;
                }
                catch { }
            }
            return new JsonObject
            {
                ["ok"] = true,
                ["enabled"] = updated.EffectiveStandby,
                ["state"] = liveStatus,
                ["defaultImage"] = updated.DefaultImage,
                ["hasImages"] = updated.Images.Count > 0,
            };
        }
        finally
        {
            ops.ToggleLock.Release();
        }
    }

    Task<JsonObject> HandleStandbyAsync(JsonObject req, string owner, bool admin, CancellationToken gone, CancellationToken stop) =>
        ExecuteStandbyAsync(
            req, owner, admin, gone, stop,
            new StandbyOps(
                ToggleLock: _standbyToggleLock,
                LoadConfig: () => Config.Load(),
                ApplySetting: (enable, callerOwner, isAdmin) => ApplyStandbySetting(Paths.ConfigFile, enable, callerOwner, isAdmin),
                QueryLiveStateAsync: async (callerOwner, isAdmin, ct) =>
                {
                    var listRes = await RunCoreAsync(["-Verb", "list", "-Owner", callerOwner, "-Admin", isAdmin ? "true" : "false"], 60, null, ct);
                    return listRes["standby"]?.GetValue<string>();
                },
                CancelStandbyPrepAsync: ct => _standbyPrep.CancelAndWaitAsync(ct),
                PruneStandbyAsync: ct => RunCoreAsync(["-Verb", "standby-prune"], 120, null, ct),
                ScheduleReplenish: (ct, startupMs, idleMs) => ScheduleStandbyReplenish(ct, startupMs, idleMs),
                Log: Log));

    static void RecordMinIdleDelay(ref int target, int candidate)
    {
        while (true)
        {
            int cur = Volatile.Read(ref target);
            if (cur <= candidate) return;
            if (Interlocked.CompareExchange(ref target, candidate, cur) == cur) return;
        }
    }

    void ScheduleStandbyReplenish(CancellationToken stop, int startupDelayMs, int idleDelayMs)
    {
        if (stop.IsCancellationRequested) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (startupDelayMs > 0)
                    await Task.Delay(startupDelayMs, stop);
                RecordMinIdleDelay(ref _standbyPendingIdleDelayMs, idleDelayMs);
                Interlocked.Exchange(ref _standbyReplenishPending, 1);

                while (!stop.IsCancellationRequested)
                {
                    if (!await _standbyGate.WaitAsync(0, stop)) return;
                    try
                    {
                        while (!stop.IsCancellationRequested && Interlocked.Exchange(ref _standbyReplenishPending, 0) == 1)
                        {
                            int delayMs = Interlocked.Exchange(ref _standbyPendingIdleDelayMs, int.MaxValue);
                            if (delayMs == int.MaxValue) delayMs = idleDelayMs;

                            // Wait for real idleness (>= 60 s since last mutating/VM command, and zero active commands) so
                            // background standby building never competes with foreground work or benchmarks.
                            while (!stop.IsCancellationRequested)
                            {
                                var idleMs = Environment.TickCount64 - Interlocked.Read(ref _lastActivityTicks);
                                if (Volatile.Read(ref _activeRequests) == 0 && idleMs >= delayMs) break;
                                await Task.Delay(1000, stop);
                            }
                            if (stop.IsCancellationRequested) return;
                            var cfg = Config.Load();
                            if (!cfg.EffectiveStandby)
                            {
                                await RunCoreAsync(["-Verb", "standby-prune"], 120, null, stop);
                                continue;
                            }
                            if (cfg.Images.Count == 0) continue;
                            var prepCts = _standbyPrep.TryBegin(stop, () => Volatile.Read(ref _activeRequests) > 0);
                            if (prepCts is null) continue;
                            try
                            {
                                var r = await RunCoreAsync(["-Verb", "standby-prepare"], 600, null, prepCts.Token);
                                if (r["created"]?.GetValue<bool>() == true)
                                    Log($"standby ready: {r["name"]} ({r["sec"]}s)");
                                else if (r["skipped"]?.GetValue<string>() is { } sk)
                                    Log($"standby skipped: {sk}");
                                else if (r["ok"]?.GetValue<bool>() != true && !prepCts.IsCancellationRequested)
                                    Log($"standby failed: {r["error"]}");
                            }
                            finally
                            {
                                if (prepCts.IsCancellationRequested && !stop.IsCancellationRequested)
                                {
                                    Log("standby prepare cancelled for foreground VM; pruning in-progress standby");
                                    try { await RunCoreAsync(["-Verb", "standby-prune", "-BuildingOnly", "true"], 120, null, stop); }
                                    catch (Exception e) { Log($"standby prune after cancel failed: {e.Message}"); }
                                }
                                _standbyPrep.Complete(prepCts);
                            }
                        }
                    }
                    finally { _standbyGate.Release(); }

                    if (Volatile.Read(ref _standbyReplenishPending) == 0)
                        return;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log($"standby error: {e.Message}"); }
        }, stop);
    }

    // Image changes the core made are recorded in config.json (only the service writes it while it runs).
    static void UpdateImages(string verb, JsonObject req, JsonObject r, string? image, string owner)
    {
        switch (verb)
        {
            case "new" when r["windows"]?.GetValue<string>() is { Length: > 0 } windows && r["image"]?.GetValue<string>() is { } made:
                Config.Update(c => { if (c.Images.TryGetValue(made, out var i) && i.Windows is null) i.Windows = windows; });
                break;
            case "image-save":
                CommitImageSaveResult(req, r, owner);
                break;
            case "list":
                {
                    var c = Config.Load();
                    foreach (var v in r["vms"]!.AsArray())
                        if (v!["image"]?.GetValue<string>() is { Length: > 0 } i && c.Images.TryGetValue(i, out var info)) v["windows"] = info.Windows;
                    break;
                }
            case "images":
                EnrichImagesResponse(r["images"]!.AsArray(), Config.Load());
                break;
        }
    }

    internal static void EnrichImagesResponse(JsonArray images, Config c, string? imagesDir = null)
    {
        for (int idx = images.Count - 1; idx >= 0; idx--)
        {
            var i = images[idx]!.AsObject();
            var name = i["name"]!.GetValue<string>();
            if (!c.Images.TryGetValue(name, out var info))
            {
                images.RemoveAt(idx);
                continue;
            }
            var (id, created) = ImageInfo.ResolveMetadata(info, imagesDir);
            i["id"] = id;
            i["created"] = created;
            i["default"] = string.Equals(name, c.DefaultImage, StringComparison.OrdinalIgnoreCase);
            i["windows"] = info.Windows;
            i["evalExpires"] = info.EvalExpires;
            i["adminUser"] = info.AdminUser;
        }
    }

    internal static bool IsStandbyEligible(JsonObject req, string defaultImage)
    {
        var image = req["image"]?.GetValue<string>();
        return req["offline"]?.GetValue<bool>() != true
            && req["staticMemory"]?.GetValue<bool>() != true
            && req["noSecureBoot"]?.GetValue<bool>() != true
            && (req["cpu"]?.GetValue<int>() ?? 4) == 4
            && (req["memGB"]?.GetValue<int>() ?? 4) == 4
            && (image is null || string.Equals(image, defaultImage, StringComparison.OrdinalIgnoreCase));
    }

    internal static void CommitImageSaveResult(
        JsonObject req,
        JsonObject r,
        string owner,
        string? imagesDir = null,
        Func<Action<Config>, Config>? updateConfig = null)
    {
        var stagedLeaf = r["stagedFile"]?.GetValue<string>() ?? throw new InvalidOperationException("image-save did not return a staged file");
        if (!Setup.IsSafeStagedVhdxLeaf(stagedLeaf))
            throw new InvalidOperationException($"invalid staged image file '{stagedLeaf}'");
        var dir = imagesDir ?? Paths.Images;
        var stagedPath = Path.Combine(dir, stagedLeaf);
        string sourceName, newName;
        try
        {
            sourceName = r["source"]?.GetValue<string>() is { Length: > 0 } s ? s : throw new InvalidOperationException("image-save did not return a source image");
            newName = req["newImage"]?.GetValue<string>() is { Length: > 0 } n ? n : throw new ArgumentException("missing --name");
        }
        catch
        {
            Setup.TryDelete(stagedPath);
            throw;
        }
        var (_, file) = ImageBuilder.CommitSavedImage(sourceName, newName, stagedPath, owner, dir, updateConfig);
        r["file"] = file;
        r.Remove("stagedFile");
    }

    internal static void RecordSavedImage(Config c, string sourceName, string newName, string file, string owner)
    {
        var src = c.Image(sourceName);
        c.Images[newName] = new ImageInfo
        {
            File = file, Password = src.Password, AdminUser = src.AdminUser,
            EvalExpires = src.EvalExpires, Windows = src.Windows, Owner = owner,
            Id = ImageInfo.NewId(), Created = ImageInfo.UtcNowIso(),
        };
    }

    static string Req(JsonObject r, string k) => r[k]?.GetValue<string>() is { Length: > 0 } v ? v : throw new ArgumentException($"missing {k}");

    static string VmPath(string vm, string p) =>
        p.Length > 400 || p.IndexOfAny(['\n', '\r', '\0', '"']) >= 0 ? throw new ArgumentException("bad VM path")
        : !AbsPathRx().IsMatch(p) ? throw new ArgumentException($"VM paths must be absolute, e.g. {vm}:C:\\{p.TrimStart('.', '\\', '/')}")
        : p;

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")] private static partial Regex AbsPathRx();

    Worker? TakeIdleWorker(string? vmName)
    {
        lock (_idleLock)
        {
            for (int i = _idle.Count - 1; i >= 0; i--)
                if (_idle[i].P.HasExited) { _idle[i].Stop(); _idle.RemoveAt(i); }
            if (_idle.Count == 0) return null;
            int pick = -1;
            if (vmName is not null)
                pick = _idle.FindIndex(x => x.KnownVms.Contains(vmName));
            if (pick < 0)
            {
                // Prefer the worker with the fewest active VM sessions so hot VM-affinity workers stay warm.
                pick = 0;
                for (int i = 1; i < _idle.Count; i++)
                    if (_idle[i].KnownVms.Count < _idle[pick].KnownVms.Count) pick = i;
            }
            var w = _idle[pick];
            _idle.RemoveAt(pick);
            return w;
        }
    }

    internal async Task<T> RunWithVmLockAsync<T>(string verb, string? vmName, Func<string, Task> progress, CancellationToken cancel, Func<Task<T>> action)
    {
        var lk = ShouldAcquireVmLock(verb, vmName) ? _vmLocks.GetOrAdd(vmName!, _ => new SemaphoreSlim(1, 1)) : null;
        if (lk is not null && !lk.Wait(0))
        {
            var hint = verb == "record-start" ? " (call 'record --start' before 'exec' so recording runs in the background)" : "";
            await progress($"{vmName} is busy with another command; waiting for it to finish{hint}");
            await lk.WaitAsync(cancel);
        }
        try
        {
            return await action();
        }
        finally
        {
            lk?.Release();
        }
    }

    internal static void ValidateNewImage(Config cfg, string? requestedImage, Func<string, bool>? fileExists = null, bool? isArm64 = null)
    {
        bool arm64 = isArm64 ?? Help.IsArm64();
        var exists = fileExists ?? File.Exists;
        var targetName = requestedImage ?? cfg.DefaultImage;
        var info = cfg.Image(targetName, arm64);
        if (!exists(info.Path))
        {
            var others = cfg.Images
                .Where(kv => !kv.Key.Equals(targetName, StringComparison.OrdinalIgnoreCase) && exists(kv.Value.Path))
                .Select(kv => kv.Key)
                .ToArray();
            bool isDefault = string.Equals(targetName, cfg.DefaultImage, StringComparison.OrdinalIgnoreCase);
            bool hasOtherEntries = cfg.Images.Keys.Any(k => !k.Equals(targetName, StringComparison.OrdinalIgnoreCase));
            throw new InvalidOperationException(Errors.MissingImageFile(targetName, info.Path, others, arm64, isDefault: isDefault, hasOtherEntries: hasOtherEntries));
        }
    }

    // Returns true when removing the sole default image only because its disk file is missing, so vmlab-core.ps1
    // refuses to delete the file if it reappeared on disk before removal.
    internal static bool ValidateImageRemove(Config cfg, string? image, string owner, bool admin, Func<string, bool>? fileExists = null, bool? isArm64 = null)
    {
        bool arm64 = isArm64 ?? Help.IsArm64();
        var name = image ?? throw new ArgumentException("missing image");
        var info = cfg.Image(name, arm64);
        var exists = fileExists ?? File.Exists;
        bool isDefault = string.Equals(name, cfg.DefaultImage, StringComparison.OrdinalIgnoreCase);
        bool canRemoveBrokenOnlyDefault = isDefault && cfg.Images.Count == 1 && !exists(info.Path);
        if (isDefault && !canRemoveBrokenOnlyDefault)
        {
            var validOthers = cfg.Images
                .Where(kv => !kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase) && exists(kv.Value.Path))
                .Select(kv => kv.Key)
                .ToArray();
            var others = validOthers.Length > 0
                ? validOthers
                : cfg.Images.Keys.Where(k => !k.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            throw new ArgumentException(Errors.DefaultImageCannotBeRemoved(name, others, arm64));
        }
        if (canRemoveBrokenOnlyDefault && !admin && !ImageBuilder.IsSingleUserForCaller(cfg, owner))
            throw new UnauthorizedAccessException("on a shared multi-user PC, removing the machine-wide default image requires an elevated administrator terminal");
        if (!ImageBuilder.CanModifyImage(cfg, info, owner, admin))
            throw new UnauthorizedAccessException($"image '{name}' was made by another user; only they or an administrator (elevated) can delete it");
        return canRemoveBrokenOnlyDefault;
    }

    internal static string RecordKeptError(string vmName, string reason)
    {
        var prefix = string.IsNullOrWhiteSpace(reason) ? "Failed to save recording" : reason.Trim().TrimEnd('.');
        return $"{prefix}. Recording kept in VM. Retry 'vmlab record {vmName} --stop <other-path>'.";
    }

    internal static async Task<JsonObject> CompleteRecordStopAsync(
        string vmName,
        JsonObject stopResult,
        Action exportAction,
        Func<string, Task> ackAction,
        Action<string>? log = null)
    {
        if (stopResult["ok"]?.GetValue<bool>() != true)
            return stopResult;

        try
        {
            exportAction();
        }
        catch (Exception e)
        {
            return new JsonObject { ["ok"] = false, ["error"] = RecordKeptError(vmName, e.Message) };
        }

        // Export succeeded and is committed on disk. Best-effort clear the exact recording ID in the VM.
        var recordingId = stopResult["recordingId"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(recordingId))
        {
            try
            {
                await ackAction(recordingId);
            }
            catch (Exception e)
            {
                log?.Invoke($"record-ack for {vmName} ({recordingId}) failed after export: {e.Message}");
                stopResult["warning"] = $"Recording saved, but guest cleanup in {vmName} did not finish ({e.Message}).";
            }
        }
        return stopResult;
    }

    internal async Task ExecuteImageDefaultAsync(
        string? image,
        string owner,
        bool admin,
        CancellationToken cancel,
        Func<Action<Config>, Config>? updateConfig = null,
        Action? onBeforeUpdate = null)
    {
        using var lease = await _swapGate.EnterRequestAsync(cancel);
        onBeforeUpdate?.Invoke();
        (updateConfig ?? Config.Update)(c => ApplyImageDefault(c, image, owner, admin));
    }

    internal async Task<JsonObject> ExecuteImageRemoveAsync(
        string? image,
        string owner,
        bool admin,
        CancellationToken cancel,
        Func<bool, Task<JsonObject>> removeFromDisk,
        Func<Config>? loadConfig = null,
        Func<Action<Config>, Config>? updateConfig = null,
        Func<string, bool>? fileExists = null,
        Action? onAfterValidate = null,
        Func<string, Task>? progress = null)
    {
        var load = loadConfig ?? Config.Load;
        // Fast-fail unauthorized or invalid requests before entering the exclusive swap gate so a non-admin
        // cannot starve other users' image operations on a shared PC, then re-validate atomically under the gate.
        _ = ValidateImageRemove(load(), image, owner, admin, fileExists: fileExists);
        IDisposable lease;
        if (_swapGate.TryEnterExclusive() is { } immediate)
        {
            lease = immediate;
        }
        else
        {
            if (progress is not null) await progress("Waiting for active image operations to finish");
            lease = await _swapGate.EnterExclusiveAsync(cancel);
        }
        using (lease)
        {
            bool expectMissing = ValidateImageRemove(load(), image, owner, admin, fileExists: fileExists);
            onAfterValidate?.Invoke();
            var r = await removeFromDisk(expectMissing);
            if (r["ok"]?.GetValue<bool>() == true)
                (updateConfig ?? Config.Update)(c => c.Images.Remove(image!));
            return r;
        }
    }

    internal static void ApplyImageDefault(Config c, string? image, string owner, bool admin)
    {
        if (!admin && !ImageBuilder.IsSingleUserForCaller(c, owner))
            throw new UnauthorizedAccessException("on a shared multi-user PC, changing the machine-wide default image requires an elevated administrator terminal");
        c.Image(image ?? throw new ArgumentException("missing image"));
        c.DefaultImage = image;
    }

    internal static ImageBuilder.ProvisionPayload? ParseProvisionFromRequest(JsonObject req)
    {
        var name = req["provisionName"]?.GetValue<string>();
        var ext = req["provisionExt"]?.GetValue<string>();
        var b64 = req["provisionContentBase64"]?.GetValue<string>();
        if (name is null && ext is null && b64 is null) return null;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(ext) || b64 is null)
            throw new ArgumentException("incomplete --provision payload");
        return new ImageBuilder.ProvisionPayload(name, ext, b64);
    }

    internal static string? StageNewProvision(JsonObject req, string stageDir, List<string> args)
    {
        var provision = ParseProvisionFromRequest(req);
        if (provision is null) return null;
        var staged = ImageBuilder.StageProvisionPayload(provision.FileName, provision.Extension, provision.ContentBase64, stageDir);
        args.AddRange(["-Provision", staged, "-ProvisionName", provision.FileName]);
        return staged;
    }

    internal sealed record CreatedVmRef(string Name, Guid VmId);

    internal static CreatedVmRef? TryReadCreatedVmRef(string? vmNameFile)
    {
        if (string.IsNullOrEmpty(vmNameFile) || !File.Exists(vmNameFile)) return null;
        try
        {
            var text = File.ReadAllText(vmNameFile).Trim();
            var parts = text.Split(';');
            if (parts.Length != 2) return null;
            var vmName = parts[0].Trim();
            if (!Config.ValidName(vmName) || Config.IsReservedVmName(vmName))
                return null;
            if (!Guid.TryParse(parts[1].Trim(), out var vmId) || vmId == Guid.Empty)
                return null;
            return new CreatedVmRef(vmName, vmId);
        }
        catch { return null; }
    }

    internal static async Task<JsonObject> CleanupProvisionedNewAsync(
        JsonObject res,
        string? vmNameFile,
        string owner,
        bool goneRequested,
        bool stopRequested,
        Func<List<string>, int, string, Task<JsonObject>> runCleanupRm,
        Action<string> log)
    {
        bool failed = res["ok"]?.GetValue<bool>() != true;
        if (stopRequested || (!goneRequested && !failed))
            return res;
        var created = TryReadCreatedVmRef(vmNameFile);
        if (created is null)
            return res;

        var rmArgs = new List<string>
        {
            "-Verb", "rm",
            "-Name", created.Name,
            "-VmId", created.VmId.ToString("D"),
            "-Owner", owner,
            "-Admin", "false",
        };
        try
        {
            var rmRes = await runCleanupRm(rmArgs, ProvisionNewCleanupTimeoutSec, created.Name);
            if (rmRes["ok"]?.GetValue<bool>() != true)
                log($"cleanup of provisioned VM {created.Name} ({created.VmId:D}) failed: {rmRes["error"]?.GetValue<string>() ?? "unknown error"}");
        }
        catch (Exception e)
        {
            log($"cleanup of provisioned VM {created.Name} ({created.VmId:D}) failed: {e.Message}");
        }

        if (goneRequested && !failed)
            return new JsonObject { ["ok"] = false, ["error"] = "cancelled" };
        return res;
    }

    internal static bool ShouldReplenishStandbyAfterRequest(string verb, JsonObject res, bool hasProvision, bool standbyEligible, bool stopRequested)
    {
        if (stopRequested) return false;
        if (res["ok"]?.GetValue<bool>() == true) return ShouldScheduleStandbyReplenish(verb);
        return verb == "new" && hasProvision && standbyEligible;
    }

    internal static bool HasPendingResetJournals(string? dataDir = null)
    {
        var dir = dataDir ?? Paths.Data;
        try { return Directory.Exists(dir) && Directory.GetFiles(dir, "reset-*.notes").Length > 0; }
        catch { return true; }
    }

    internal Task<JsonObject> HandleImageAddAsync(
        NamedPipeServerStream? pipe,
        JsonObject req,
        string imageName,
        string owner,
        bool admin,
        Func<string, Task> progress,
        CancellationToken gone,
        CancellationToken stop,
        Func<Action<string>, CancellationToken, ImageBuilder.ImageAddResult>? runner = null,
        TimeSpan? timeoutOverride = null,
        Func<Config>? loadConfig = null,
        Func<string, CancellationToken, ImageBuilder.VmOwnerInfo[]?>? getDependentVms = null,
        Func<string, bool>? fileExists = null,
        string? dataDir = null,
        TimeSpan? preFlightLookupTimeout = null)
    {
        bool eval = req["eval"]?.GetValue<bool>() == true;
        string? source = req["source"]?.GetValue<string>();
        bool force = req["force"]?.GetValue<bool>() == true;
        var provision = ParseProvisionFromRequest(req);

        ImageBuilder.AuthorizeImageAdd(
            (loadConfig ?? Config.Load)(), eval, source is not null, imageName, force, owner, admin,
            hasProvision: provision is not null,
            fileExists: fileExists,
            getDependentVms: file => LookupDependentVmsForPreFlight(
                file, imageName, gone, stop, getDependentVms, dataDir, preFlightLookupTimeout ?? PreFlightVmLookupTimeout));

        if (!_imageBuildLock.Wait(0))
            throw new InvalidOperationException("another image build is already running");

        var buildDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _activeImageBuildTcs, buildDone);
        return RunImageAddLockedAsync(pipe, eval, source, imageName, provision, force, owner, admin, progress, gone, stop, runner, timeoutOverride, buildDone);
    }

    ImageBuilder.VmOwnerInfo[]? LookupDependentVmsForPreFlight(
        string imageFile,
        string imageName,
        CancellationToken gone,
        CancellationToken stop,
        Func<string, CancellationToken, ImageBuilder.VmOwnerInfo[]?>? getDependentVms,
        string? dataDir,
        TimeSpan timeout)
    {
        if (HasPendingResetJournals(dataDir))
            return null;
        if (!_preFlightVmLookupLock.Wait(0))
            return null;
        Interlocked.Increment(ref _activeRequests);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(gone, stop);
            cts.CancelAfter(timeout);
            var vms = getDependentVms is not null
                ? getDependentVms(imageFile, cts.Token)
                : ImageBuilder.VmlabVmsWithOwners(imageFile, displayName: imageName, cancel: cts.Token);
            return HasPendingResetJournals(dataDir) ? null : vms;
        }
        catch (OperationCanceledException) when (gone.IsCancellationRequested || stop.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _activeRequests);
            _preFlightVmLookupLock.Release();
        }
    }

    async Task<JsonObject> RunImageAddLockedAsync(
        NamedPipeServerStream? pipe,
        bool eval,
        string? source,
        string imageName,
        ImageBuilder.ProvisionPayload? provision,
        bool force,
        string owner,
        bool admin,
        Func<string, Task> progress,
        CancellationToken gone,
        CancellationToken stop,
        Func<Action<string>, CancellationToken, ImageBuilder.ImageAddResult>? runner,
        TimeSpan? timeoutOverride,
        TaskCompletionSource buildDone)
    {
        Interlocked.Increment(ref _activeRequests);
        Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);
        var limit = timeoutOverride ?? ImageBuildTimeout;
        using var buildCts = CancellationTokenSource.CreateLinkedTokenSource(gone, stop);
        buildCts.CancelAfter(limit);
        // Bounded channel keeps the build thread completely decoupled from slow or stalled pipe readers.
        var progressChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        var drainTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var msg in progressChannel.Reader.ReadAllAsync(buildCts.Token))
                    await progress(msg);
            }
            catch { }
        }, CancellationToken.None);
        try
        {
            if (ShouldCancelStandbyForVerb("image-add", GC.GetGCMemoryInfo().TotalAvailableMemoryBytes))
                await _standbyPrep.CancelAndWaitAsync(buildCts.Token);

            ImageBuilder.ImageAddResult res;
            try
            {
                res = await Task.Factory.StartNew(
                    () => runner is not null
                        ? runner(m => progressChannel.Writer.TryWrite(m), buildCts.Token)
                        : ImageBuilder.AddImage(
                            pipe!, eval, source, imageName, provision, force, owner, admin,
                            progress: m => progressChannel.Writer.TryWrite(m),
                            runSwapExclusive: (swapAction, cancel) =>
                            {
                                using var ex = _swapGate.EnterExclusive(cancel);
                                _standbyPrep.CancelAndWaitAsync(cancel).GetAwaiter().GetResult();
                                StopIdleWorkers();
                                swapAction();
                            },
                            cancel: buildCts.Token,
                            runSwapShared: (addAction, cancel) =>
                            {
                                using var reqLease = _swapGate.EnterRequestAsync(cancel).GetAwaiter().GetResult();
                                addAction();
                            }),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (buildCts.IsCancellationRequested && !gone.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                throw new TimeoutException($"image build timed out after {Math.Max(1, (int)Math.Round(limit.TotalMinutes))} minutes");
            }

            if (runner is null && ShouldScheduleStandbyReplenish("image-add"))
                ScheduleStandbyReplenish(stop, startupDelayMs: 60_000, idleDelayMs: 60_000);

            return new JsonObject
            {
                ["ok"] = true,
                ["image"] = res.ImageName,
                ["default"] = res.IsDefault,
                ["evalExpires"] = res.EvalExpires,
                ["replaced"] = res.Replaced,
            };
        }
        finally
        {
            progressChannel.Writer.TryComplete();
            try { await drainTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);
            Interlocked.Decrement(ref _activeRequests);
            Interlocked.CompareExchange(ref _activeImageBuildTcs, null, buildDone);
            buildDone.TrySetResult();
            _imageBuildLock.Release();
        }
    }

    // Coordinates image-using requests (new/reset/image-save/image-default) against exclusive image operations
    // (image-add --force swap and image-rm) so in-flight operations drain and concurrent mutations cannot race.
    internal sealed class SwapGate
    {
        readonly object _lock = new();
        int _activeRequests;
        int _exclusivePending;
        bool _exclusiveActive;
        readonly List<TaskCompletionSource> _requestWaiters = [];
        readonly List<TaskCompletionSource> _exclusiveWaiters = [];

        internal bool HasExclusivePending { get { lock (_lock) return _exclusivePending > 0; } }

        public async Task<IDisposable> EnterRequestAsync(CancellationToken cancel)
        {
            while (true)
            {
                TaskCompletionSource? wait = null;
                lock (_lock)
                {
                    if (_exclusivePending == 0 && !_exclusiveActive)
                    {
                        _activeRequests++;
                        return new Lease(this, exclusive: false);
                    }
                    wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _requestWaiters.Add(wait);
                }
                try
                {
                    await wait.Task.WaitAsync(cancel);
                }
                catch
                {
                    lock (_lock) _requestWaiters.Remove(wait);
                    throw;
                }
            }
        }

        public IDisposable? TryEnterExclusive()
        {
            lock (_lock)
            {
                if (_activeRequests == 0 && !_exclusiveActive && _exclusivePending == 0)
                {
                    _exclusiveActive = true;
                    return new Lease(this, exclusive: true);
                }
                return null;
            }
        }

        public async Task<IDisposable> EnterExclusiveAsync(CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            lock (_lock) _exclusivePending++;
            bool acquired = false;
            try
            {
                while (true)
                {
                    TaskCompletionSource? wait = null;
                    lock (_lock)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (_activeRequests == 0 && !_exclusiveActive)
                        {
                            _exclusiveActive = true;
                            acquired = true;
                            return new Lease(this, exclusive: true);
                        }
                        wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _exclusiveWaiters.Add(wait);
                    }
                    try
                    {
                        await wait.Task.WaitAsync(cancel);
                    }
                    catch
                    {
                        lock (_lock) _exclusiveWaiters.Remove(wait);
                        cancel.ThrowIfCancellationRequested();
                        throw;
                    }
                }
            }
            finally
            {
                lock (_lock)
                {
                    _exclusivePending--;
                    if (!acquired && !_exclusiveActive && _exclusivePending == 0)
                        WakeRequestsLocked();
                }
            }
        }

        public IDisposable EnterExclusive(CancellationToken cancel) =>
            EnterExclusiveAsync(cancel).GetAwaiter().GetResult();

        void Release(bool exclusive)
        {
            lock (_lock)
            {
                if (exclusive)
                {
                    _exclusiveActive = false;
                    WakeExclusiveLocked();
                    if (_exclusivePending == 0) WakeRequestsLocked();
                }
                else
                {
                    _activeRequests--;
                    if (_activeRequests == 0)
                        WakeExclusiveLocked();
                }
            }
        }

        void WakeRequestsLocked()
        {
            foreach (var w in _requestWaiters) w.TrySetResult();
            _requestWaiters.Clear();
        }

        void WakeExclusiveLocked()
        {
            foreach (var w in _exclusiveWaiters) w.TrySetResult();
            _exclusiveWaiters.Clear();
        }

        sealed class Lease(SwapGate gate, bool exclusive) : IDisposable
        {
            SwapGate? _gate = gate;
            public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release(exclusive);
        }
    }

    void StopIdleWorkers()
    {
        List<Worker> toStop;
        lock (_idleLock)
        {
            toStop = [.. _idle];
            _idle.Clear();
        }
        foreach (var w in toStop) w.Stop();
    }

    void ReturnWorker(Worker w, string? vmName, bool dropAffinity = false)
    {
        UpdateWorkerAffinity(w.KnownVms, vmName, dropAffinity);
        lock (_idleLock)
        {
            if (!w.P.HasExited && _idle.Count < 4) { _idle.Add(w); return; }
        }
        w.Stop();
    }

    // Runs one request on a warm vmlab-core.ps1 worker and passes its '@progress ' lines to the caller. Ends early if the
    // caller leaves or the time is up; that worker is then stopped, since it may still be busy.
    async Task<JsonObject> RunCoreAsync(List<string> args, int timeoutSec, Func<string, Task>? progress, CancellationToken cancel, string? vmName = null, bool dropAffinity = false)
    {
        var result = Path.Combine(_tmp, $"result-{Guid.NewGuid():N}.json");
        var req = new JsonObject { ["Result"] = result };
        for (int i = 0; i + 1 < args.Count; i += 2) req[args[i].TrimStart('-')] = args[i + 1];
        var reqJson = req.ToJsonString();

        Worker? w = null;
        bool done = false;
        JsonObject? parsed = null;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var pooled = attempt == 0 ? TakeIdleWorker(vmName) : null;
                w = pooled ?? await Worker.StartAsync(cancel);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel); cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                bool wrote = false;
                try
                {
                    await w.P.StandardInput.WriteLineAsync(reqJson); await w.P.StandardInput.FlushAsync();
                    wrote = true;
                    while (await w.P.StandardOutput.ReadLineAsync(cts.Token) is { } l)
                    {
                        if (l == "@done") { done = true; break; }
                        if (progress is not null && l.StartsWith("@progress ")) await progress(l["@progress ".Length..]);
                    }
                    break;
                }
                catch (OperationCanceledException)
                {
                    w.Stop();
                    return new JsonObject { ["ok"] = false, ["error"] = cancel.IsCancellationRequested ? "cancelled" : $"timed out after {timeoutSec}s" };
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                    w.Stop();
                    // If an idle pooled worker died before accepting input, transparently start a fresh worker once.
                    if (pooled is not null && !wrote && attempt == 0) continue;
                    return new JsonObject { ["ok"] = false, ["error"] = "vmlab-core failed: " + (w.Errors() is { Length: > 0 } errs ? errs : e.Message) };
                }
            }
            if (File.Exists(result)) parsed = JsonNode.Parse(File.ReadAllText(result).TrimStart('\uFEFF'))!.AsObject();
        }
        finally
        {
            if (!done) w?.Stop();
            try { File.Delete(result); } catch { }
        }
        var affinityVm = vmName ?? parsed?["name"]?.GetValue<string>();
        if (done && w is not null) ReturnWorker(w, affinityVm, dropAffinity);
        if (parsed is not null) return parsed;
        return new JsonObject { ["ok"] = false, ["error"] = "vmlab-core failed: " + (w?.Errors() ?? "worker exited") };
    }

    internal sealed class StandbyPrepareTracker
    {
        readonly Lock _lock = new();
        CancellationTokenSource? _cts;
        TaskCompletionSource? _done;

        public CancellationTokenSource? TryBegin(CancellationToken stop, Func<bool> hasActiveRequests)
        {
            lock (_lock)
            {
                if (stop.IsCancellationRequested || hasActiveRequests()) return null;
                _cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
                _done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _cts;
            }
        }

        public void Complete(CancellationTokenSource cts)
        {
            TaskCompletionSource? done = null;
            lock (_lock)
            {
                if (ReferenceEquals(_cts, cts))
                {
                    done = _done;
                    _cts = null;
                    _done = null;
                }
            }
            try { cts.Dispose(); } catch { }
            done?.TrySetResult();
        }

        public async Task CancelAndWaitAsync(CancellationToken callerCancel)
        {
            CancellationTokenSource? cts;
            Task? done;
            lock (_lock)
            {
                cts = _cts;
                done = _done?.Task;
            }
            if (cts is null || done is null) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            await done.WaitAsync(callerCancel);
        }
    }

    internal sealed class Worker
    {
        public required Process P;
        public HashSet<string> KnownVms { get; } = new(StringComparer.OrdinalIgnoreCase);
        readonly System.Collections.Concurrent.ConcurrentQueue<string> _err = new();

        internal static string ResolveShell(bool preferPwsh, string? programFiles = null)
        {
            if (preferPwsh)
            {
                var pf = programFiles ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                var pwsh = Path.Combine(pf, "PowerShell", "7", "pwsh.exe");
                if (File.Exists(pwsh)) return pwsh;
            }
            return "powershell.exe";
        }

        public static async Task<Worker> StartAsync(CancellationToken cancel)
        {
            var shell = ResolveShell(_preferPwsh);
            try { return await StartShellAsync(shell, cancel); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
            catch when (!shell.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase))
            {
                _preferPwsh = false;
                Log("pwsh worker failed to start; falling back to powershell.exe");
                return await StartShellAsync("powershell.exe", cancel);
            }
        }

        internal static ProcessStartInfo CreateStartInfo(string shell)
        {
            var psi = Setup.SanitizePowerShellEnv(new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true });
            foreach (var x in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(Paths.Scripts, "vmlab-core.ps1") }) psi.ArgumentList.Add(x);
            return psi;
        }

        static async Task<Worker> StartShellAsync(string shell, CancellationToken cancel)
        {
            var w = new Worker { P = Process.Start(CreateStartInfo(shell))! };
            w.P.ErrorDataReceived += (s, e) => { if (e.Data is { } d) { w._err.Enqueue(d); while (w._err.Count > 50) w._err.TryDequeue(out _); } };
            w.P.BeginErrorReadLine();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                while (await w.P.StandardOutput.ReadLineAsync(cts.Token) is { } line)
                    if (line == "@ready") return w;
                throw new InvalidOperationException("worker exited before ready: " + w.Errors());
            }
            catch
            {
                w.Stop();
                throw;
            }
        }

        public string Errors() => string.Join("\n", _err);
        public void Stop() { try { P.Kill(true); } catch { } P.Dispose(); }
    }

    internal static string FormatRequestLog(string caller, JsonObject req, JsonObject res, double elapsedSeconds, bool callerLeft)
    {
        // Only log high-level request metadata and error status; never log response payload fields such as session passwords.
        var verb = req["verb"]?.GetValue<string>();
        var isEnhanced = verb == "console" && req["enhanced"] is JsonValue ev && ev.TryGetValue<bool>(out var enh) && enh;
        var mode = isEnhanced ? " --enhanced" : "";
        var target = req["name"] ?? req["image"];
        return $"{caller} {verb}{mode} {target} ok={res["ok"]} {elapsedSeconds:F1}s{(callerLeft ? " (caller left)" : "")}{(res["error"] is { } err ? $" error: {err}" : "")}";
    }

    internal static string FormatLogLine(DateTime timestamp, string m) =>
        $"{timestamp:O} {OutputSanitizer.SanitizeSingleLine(m)}\r\n";

    static readonly Lock LogLock = new();
    // logs\service.log, with the previous 10 MB kept as service.log.1.
    static void Log(string m)
    {
        var log = Path.Combine(Paths.Data, "logs", "service.log");
        lock (LogLock)
        {
            try
            {
                if (File.Exists(log) && new FileInfo(log).Length > 10 << 20) File.Move(log, log + ".1", true);
                File.AppendAllText(log, FormatLogLine(DateTime.Now, m));
            }
            catch { }
        }
    }
}

// Host file access on behalf of the caller. Files are opened while impersonating the caller (so only files they can
// open themselves), and the bytes are copied to/from a staging folder only SYSTEM and Administrators can write to.
static partial class UserFiles
{
    public static string Import(NamedPipeServerStream pipe, string src, string stage, CancellationToken cancel)
    {
        bool isDir = false, isFile = false; List<string> dirs = [], files = []; long size = 0;
        pipe.RunAsClient(() =>
        {
            isDir = Directory.Exists(src); isFile = File.Exists(src);
            if (isFile) size = new FileInfo(src).Length;
            if (!isDir) return;
            // Hidden files and files that are links (OneDrive placeholders, for example) are copied. Linked folders
            // (junctions, folder symlinks) are created empty: following them could leave the folder or loop forever.
            var all = new FileSystemEnumerable<(string Path, bool Dir, long Size)>(src, (ref FileSystemEntry e) => (e.ToFullPath(), e.IsDirectory, e.Length),
                new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
            { ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0 };
            foreach (var (p, dir, len) in all) if (dir) dirs.Add(p); else { files.Add(p); size += len; }
        });
        if (!isDir && !isFile) throw new FileNotFoundException($"not found: {src}");
        // A folder is staged, then zipped next to it.
        if (size * (isDir ? 2 : 1) > new DriveInfo(stage).AvailableFreeSpace - (5L << 30))
            throw new IOException($"not enough free disk space on this PC to copy {src} ({size >> 20} MB)");
        var target = Path.Combine(stage, "in", Path.GetFileName(src.TrimEnd('\\')));
        if (isFile) { Directory.CreateDirectory(Path.GetDirectoryName(target)!); CopyFrom(pipe, src, target); return target; }
        Directory.CreateDirectory(target);
        foreach (var d in dirs) Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(src, d)));
        foreach (var f in files) { cancel.ThrowIfCancellationRequested(); CopyFrom(pipe, f, Path.Combine(target, Path.GetRelativePath(src, f))); }
        return target;
    }

    // A file from the VM (or a screenshot) to dst. Copying a file onto an existing folder puts it inside, as leaf.
    public static void Export(NamedPipeServerStream pipe, string from, string dst, string? leaf, Func<string, long>? getBudget = null)
    {
        if (leaf is not null) pipe.RunAsClient(() => { if (Directory.Exists(dst)) dst = Path.Combine(dst, leaf); });
        CopyTo(pipe, from, dst, getBudget);
    }

    // A folder from the VM, zipped by the VM: its contents go into dst. The VM chose the names in the zip, so each one
    // must be a plain relative path that stays inside dst.
    public static void ExportZip(NamedPipeServerStream pipe, string zip, string dst, CancellationToken cancel)
    {
        using var a = ZipFile.OpenRead(zip);
        var root = Path.GetFullPath(dst);
        pipe.RunAsClient(() => Directory.CreateDirectory(root));
        // The VM made the zip, so it may unpack to far more than was sent: stop before the disk gets full.
        long budget = Budget(root);
        foreach (var e in a.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            var rel = SafeEntryPath(e.FullName) ?? throw new InvalidDataException($"the VM sent an unsafe file name: {e.FullName}");
            var t = Path.GetFullPath(Path.Combine(root, rel));
            if (!t.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"the VM sent an unsafe file name: {e.FullName}");
            if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) { pipe.RunAsClient(() => Directory.CreateDirectory(t)); continue; }
            FileStream? f = null;
            pipe.RunAsClient(() => { Directory.CreateDirectory(Path.GetDirectoryName(t)!); f = new FileStream(t, FileMode.Create, FileAccess.Write, FileShare.None); });
            using (f) using (var s = e.Open())
            {
                var buf = new byte[1 << 20]; int n;
                while ((n = s.Read(buf)) > 0)
                {
                    if ((budget -= n) < 0) throw new IOException("not enough free disk space on this PC for what the VM sent");
                    f!.Write(buf, 0, n);
                }
            }
        }
    }

    // Bytes that may still be written to the drive of path, keeping 5 GB free.
    static long Budget(string path) => new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace - (5L << 30);

    // A zip entry name as a relative path ("a\b.txt"), or null if it is empty, rooted, has a drive, '..', '.',
    // characters Windows doesn't allow, a trailing dot or space (Windows drops those), or a device name like NUL.
    internal static string? SafeEntryPath(string name)
    {
        var parts = name.Replace('/', '\\').TrimEnd('\\').Split('\\');
        foreach (var p in parts)
            if (p.Length == 0 || p is "." or ".." || p.IndexOfAny(BadChars) >= 0 || p.EndsWith('.') || p.EndsWith(' ') || DeviceRx().IsMatch(p)) return null;
        return string.Join('\\', parts);
    }

    static readonly char[] BadChars = Path.GetInvalidFileNameChars();
    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\..*)?$", RegexOptions.IgnoreCase)] private static partial Regex DeviceRx();

    static void CopyFrom(NamedPipeServerStream pipe, string userFile, string systemFile)
    {
        FileStream? src = null;
        pipe.RunAsClient(() => src = new FileStream(userFile, FileMode.Open, FileAccess.Read, FileShare.Read));
        using (src) using (var dst = File.Create(systemFile)) src!.CopyTo(dst);
    }

    static void CopyTo(NamedPipeServerStream pipe, string systemFile, string userFile, Func<string, long>? getBudget = null)
    {
        var fullDst = Path.GetFullPath(userFile);
        var dir = Path.GetDirectoryName(fullDst) ?? throw new ArgumentException($"bad destination path: {userFile}");
        if (string.IsNullOrEmpty(Path.GetFileName(fullDst))) throw new ArgumentException($"bad destination path: {userFile}");
        if (new FileInfo(systemFile).Length > (getBudget ?? Budget)(fullDst)) throw new IOException("not enough free disk space on this PC");

        var tmpFile = Path.Combine(dir, $".vmlab-{Guid.NewGuid():N}.tmp");
        bool tmpCreated = false;
        try
        {
            FileStream? dst = null;
            pipe.RunAsClient(() =>
            {
                Directory.CreateDirectory(dir);
                dst = new FileStream(tmpFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                tmpCreated = true;
            });
            using (var outStream = dst!)
            using (var src = File.OpenRead(systemFile))
            {
                src.CopyTo(outStream);
                outStream.Flush(flushToDisk: true);
            }
            pipe.RunAsClient(() =>
            {
                if (File.Exists(fullDst) && (File.GetAttributes(fullDst) & FileAttributes.ReparsePoint) == 0)
                {
                    try { File.Replace(tmpFile, fullDst, destinationBackupFileName: null, ignoreMetadataErrors: true); return; }
                    catch (FileNotFoundException) when (!File.Exists(fullDst)) { }
                }
                File.Move(tmpFile, fullDst, overwrite: true);
            });
            tmpCreated = false;
        }
        catch
        {
            if (tmpCreated)
            {
                try { pipe.RunAsClient(() => { if (File.Exists(tmpFile)) File.Delete(tmpFile); }); }
                catch { }
            }
            throw;
        }
    }
}
