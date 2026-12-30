using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.Json.Nodes;

namespace Vmlab;

// Talks to the vmlab service over the local named pipe. The service runs file copies as the calling user (impersonation),
// so the client asks for impersonation-level access, and first checks that the pipe really belongs to the service.
static partial class Client
{
    public const string PipeName = "vmlab";
    public const int DefaultTimeoutSec = 900;
    // Exceeds the service's provisioned 'new' worker cap + cleanup rm ceiling with 5 min headroom so the service always
    // finishes timeout cleanup and returns a structured error before the client pipe cancels.
    public const int ProvisionNewTimeoutSec = PipeServer.ProvisionNewWorkerTimeoutSec + PipeServer.ProvisionNewCleanupTimeoutSec + 300;

    internal enum ServiceState
    {
        NotInstalled,
        Stopped,
        StartPending,
        StopPending,
        Running,
        Unknown,
    }

    const int ErrorServiceDoesNotExist = 1060;

    internal sealed record VerifiedService(uint Pid, string Version);

    internal sealed class VersionCache
    {
        VerifiedService? _verified;
        public VerifiedService? Current => Volatile.Read(ref _verified);
        public void Set(VerifiedService? value) => Volatile.Write(ref _verified, value);
        public void Clear() => Volatile.Write(ref _verified, null);
    }

    static readonly VersionCache DefaultVersionCache = new();

    internal static void ResetVersionCache() => DefaultVersionCache.Clear();

    // Lines with a "progress" field arrive while the request runs; the last line is the result.
    // When resetTimeoutOnProgress is true, timeoutSec acts as an inactivity timeout rather than a fixed wall-clock limit.
    public static Task<JsonObject> Call(
        JsonObject req,
        int timeoutSec = DefaultTimeoutSec,
        Action<string>? progress = null,
        bool resetTimeoutOnProgress = false,
        bool checkVersion = true,
        CancellationToken cancel = default) =>
        CallAsync(
            req,
            timeoutSec,
            progress,
            resetTimeoutOnProgress,
            checkVersion,
            Program.Version,
            () => ServicePid("vmlab"),
            (r, t, p, reset, expectedPid) => SendOnceAsync(r, t, p, reset, expectedPid, cancel));

    internal static bool ShouldCheckVersion(JsonObject req, bool checkVersion) =>
        checkVersion && !string.Equals(req["verb"]?.GetValue<string>(), "ping", StringComparison.Ordinal);

    internal static async Task<JsonObject> CallAsync(
        JsonObject req,
        int timeoutSec,
        Action<string>? progress,
        bool resetTimeoutOnProgress,
        bool checkVersion,
        string cliVersion,
        Func<uint> getServicePid,
        Func<JsonObject, int, Action<string>?, bool, uint?, Task<(JsonObject? Response, uint ServerPid)>> send,
        string? processPath = null,
        VersionCache? cache = null)
    {
        if (!ShouldCheckVersion(req, checkVersion))
        {
            var (directRes, _) = await send(req, timeoutSec, progress, resetTimeoutOnProgress, null);
            return directRes ?? throw new InvalidOperationException("the vmlab service closed the connection");
        }

        var activeCache = cache ?? DefaultVersionCache;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var verifiedPid = await EnsureServiceVersionAsync(cliVersion, getServicePid, send, processPath, activeCache);
            var (res, serverPid) = await send(req, timeoutSec, progress, resetTimeoutOnProgress, verifiedPid != 0 ? verifiedPid : null);
            if (res is not null)
                return res;

            activeCache.Clear();
            if (attempt == 1)
                throw new InvalidOperationException($"the vmlab service restarted while connecting (expected process {verifiedPid}, connected to {serverPid}). Try the command again.");
        }
        throw new InvalidOperationException("the vmlab service restarted while connecting. Try the command again.");
    }

    internal static async Task<uint> EnsureServiceVersionAsync(
        string cliVersion,
        Func<uint> getServicePid,
        Func<JsonObject, int, Action<string>?, bool, uint?, Task<(JsonObject? Response, uint ServerPid)>> send,
        string? processPath = null,
        VersionCache? cache = null)
    {
        var activeCache = cache ?? DefaultVersionCache;
        var currentPid = getServicePid();
        var cached = activeCache.Current;
        if (cached is not null && currentPid != 0 && cached.Pid == currentPid && string.Equals(cached.Version, cliVersion, StringComparison.Ordinal))
            return cached.Pid;

        activeCache.Clear();

        var (pingRes, serverPid) = await send(new JsonObject { ["verb"] = "ping" }, 10, null, false, null);
        Check(pingRes ?? throw new InvalidOperationException("the vmlab service closed the connection"));
        var rawVersion = pingRes["version"]?.GetValue<string>();
        var serviceVersion = string.IsNullOrWhiteSpace(rawVersion) ? "unknown" : rawVersion;
        if (!string.Equals(serviceVersion, cliVersion, StringComparison.Ordinal))
            throw new InvalidOperationException(Errors.ServiceVersionMismatch(serviceVersion, cliVersion, processPath));

        if (serverPid != 0 && getServicePid() == serverPid)
            activeCache.Set(new VerifiedService(serverPid, serviceVersion));
        return serverPid;
    }

    static async Task<JsonObject> SendAndReadAsync(
        PipeStream pipe,
        string jsonLine,
        int timeoutSec,
        Action<string>? progress,
        bool resetTimeoutOnProgress,
        CancellationToken cancel = default)
    {
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(jsonLine + "\n"), cancel);
        await pipe.FlushAsync(cancel);
        var timeout = TimeSpan.FromSeconds(timeoutSec);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(timeout);
        using var reader = new StreamReader(pipe, Encoding.UTF8);
        return await ReadResponseAsync(reader, timeout, progress, resetTimeoutOnProgress, cts);
    }

    static async Task<(JsonObject? Response, uint ServerPid)> SendOnceAsync(
        JsonObject req,
        int timeoutSec,
        Action<string>? progress,
        bool resetTimeoutOnProgress,
        uint? expectedServerPid,
        CancellationToken cancel = default)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        try { await pipe.ConnectAsync(3000, cancel); }
        catch (TimeoutException) { throw new InvalidOperationException(Errors.ServiceNotRunning(QueryServiceState("vmlab"))); }
        catch (UnauthorizedAccessException) { throw new InvalidOperationException(Errors.AccessDenied(CurrentUserName())); }
        var serverPid = CheckAndGetServerPid(pipe, "vmlab");
        if (expectedServerPid is { } expected && expected != 0 && serverPid != expected)
            return (null, serverPid);

        var res = await SendAndReadAsync(pipe, req.ToJsonString(), timeoutSec, progress, resetTimeoutOnProgress, cancel);
        return (res, serverPid);
    }

    internal static async Task<JsonObject> ReadResponseAsync(
        TextReader reader,
        TimeSpan timeout,
        Action<string>? progress,
        bool resetTimeoutOnProgress,
        CancellationTokenSource? cts = null)
    {
        using var ownedCts = cts is null ? new CancellationTokenSource(timeout) : null;
        var activeCts = cts ?? ownedCts!;
        while (true)
        {
            var line = await reader.ReadLineAsync(activeCts.Token) ?? throw new InvalidOperationException("the vmlab service closed the connection");
            var msg = JsonNode.Parse(line)?.AsObject() ?? throw new InvalidOperationException("invalid response from vmlab service");
            if (msg["progress"]?.GetValue<string>() is { } p)
            {
                if (resetTimeoutOnProgress) activeCts.CancelAfter(timeout);
                progress?.Invoke(OutputSanitizer.Sanitize(p));
                continue;
            }
            return msg;
        }
    }

    // While the service is stopped, another program could create a pipe with the same name to read requests or act as
    // the caller. So nothing is sent unless the process on the other end is the one Windows runs as the service.
    internal static void CheckServer(PipeStream pipe, string service) => _ = CheckAndGetServerPid(pipe, service);

    static uint CheckAndGetServerPid(PipeStream pipe, string service)
    {
        var pid = ServerPid(pipe);
        if (pid == 0 || pid != ServicePid(service))
            throw new InvalidOperationException($"something other than the vmlab service (process {pid}) is answering on \\\\.\\pipe\\{PipeName}, so vmlab won't send it anything. Restart the service: net start vmlab");
        return pid;
    }

    internal static uint ServerPid(PipeStream pipe) => GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) ? pid : 0;

    internal static string? CurrentUserName()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.Name;
        }
        catch
        {
            return null;
        }
    }

    internal static ServiceState MapScmState(uint currentState) => currentState switch
    {
        1 => ServiceState.Stopped,
        2 or 5 => ServiceState.StartPending,
        3 => ServiceState.StopPending,
        4 => ServiceState.Running,
        _ => ServiceState.Unknown,
    };

    static (ServiceState State, uint Pid) QueryService(string name)
    {
        var scm = OpenSCManagerW(null, null, 1 /* SC_MANAGER_CONNECT */);
        if (scm == 0) return (ServiceState.Unknown, 0);
        try
        {
            var svc = OpenServiceW(scm, name, 4 /* SERVICE_QUERY_STATUS */);
            if (svc == 0)
                return (Marshal.GetLastPInvokeError() == ErrorServiceDoesNotExist ? ServiceState.NotInstalled : ServiceState.Unknown, 0);
            try
            {
                if (!QueryServiceStatusEx(svc, 0, out var s, (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _))
                    return (ServiceState.Unknown, 0);
                var state = MapScmState(s.CurrentState);
                return (state, state == ServiceState.Running ? s.ProcessId : 0);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static ServiceState QueryServiceState(string name) => QueryService(name).State;

    internal static (ServiceState State, uint Pid) QueryServiceStatus(string name) => QueryService(name);

    internal static uint ServicePid(string name) => QueryService(name).Pid;

    internal enum PipePingKind
    {
        Ok,
        AccessDenied,
        NotReachable,
        Error,
    }

    internal static Task<(PipePingKind Kind, JsonObject? Response, string? Error)> TryPingAsync(
        int connectTimeoutMs = 2000,
        int readTimeoutSec = 5) =>
        TryPingAsync(PipeName, pipe => CheckAndGetServerPid(pipe, "vmlab"), connectTimeoutMs, readTimeoutSec);

    internal static async Task<(PipePingKind Kind, JsonObject? Response, string? Error)> TryPingAsync(
        string pipeName,
        Action<PipeStream> verifyServer,
        int connectTimeoutMs = 2000,
        int readTimeoutSec = 5)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(connectTimeoutMs); }
        catch (UnauthorizedAccessException) { return (PipePingKind.AccessDenied, null, null); }
        catch (TimeoutException) { return (PipePingKind.NotReachable, null, null); }
        catch (IOException e) { return (PipePingKind.NotReachable, null, e.Message); }
        catch (Exception e) { return (PipePingKind.Error, null, e.Message); }

        try
        {
            verifyServer(pipe);
            var res = await SendAndReadAsync(pipe, "{\"verb\":\"ping\"}", readTimeoutSec, null, false);
            if (res["ok"] is not JsonValue okVal || !okVal.TryGetValue<bool>(out var ok) || !ok)
            {
                var err = res["error"] is JsonValue ev && ev.TryGetValue<string>(out var em) ? em : "ping failed";
                return (PipePingKind.Error, res, err);
            }
            return (PipePingKind.Ok, res, null);
        }
        catch (OperationCanceledException)
        {
            return (PipePingKind.NotReachable, null, "timed out waiting for ping response");
        }
        catch (Exception e)
        {
            return (PipePingKind.Error, null, e.Message);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatusProcess { public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint, ProcessId, ServiceFlags; }

    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint OpenSCManagerW(string? machine, string? db, uint access);
    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint OpenServiceW(nint scm, string name, uint access);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool QueryServiceStatusEx(nint svc, int level, out ServiceStatusProcess status, uint size, out uint needed);
    [LibraryImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseServiceHandle(nint h);

    public static JsonObject Check(JsonObject r)
    {
        if (r["ok"]?.GetValue<bool>() != true) throw new InvalidOperationException(r["error"]?.GetValue<string>() ?? "request failed");
        return r;
    }
}
