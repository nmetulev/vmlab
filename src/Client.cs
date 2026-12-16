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
    static VerifiedService? _verifiedService;

    internal static void ResetVersionCache() => Volatile.Write(ref _verifiedService, null);

    // Lines with a "progress" field arrive while the request runs; the last line is the result.
    // When resetTimeoutOnProgress is true, timeoutSec acts as an inactivity timeout rather than a fixed wall-clock limit.
    public static Task<JsonObject> Call(
        JsonObject req,
        int timeoutSec = 900,
        Action<string>? progress = null,
        bool resetTimeoutOnProgress = false,
        bool checkVersion = true) =>
        CallAsync(
            req,
            timeoutSec,
            progress,
            resetTimeoutOnProgress,
            checkVersion,
            Program.Version,
            () => ServicePid("vmlab"),
            SendOnceAsync);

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
        Func<JsonObject, int, Action<string>?, bool, Task<(JsonObject Response, uint ServerPid)>> send,
        string? processPath = null)
    {
        if (ShouldCheckVersion(req, checkVersion))
            await EnsureServiceVersionAsync(cliVersion, getServicePid, send, processPath);

        var (res, _) = await send(req, timeoutSec, progress, resetTimeoutOnProgress);
        return res;
    }

    internal static async Task EnsureServiceVersionAsync(
        string cliVersion,
        Func<uint> getServicePid,
        Func<JsonObject, int, Action<string>?, bool, Task<(JsonObject Response, uint ServerPid)>> send,
        string? processPath = null)
    {
        var currentPid = getServicePid();
        var cached = Volatile.Read(ref _verifiedService);
        if (cached is not null && currentPid != 0 && cached.Pid == currentPid && string.Equals(cached.Version, cliVersion, StringComparison.Ordinal))
            return;

        var (pingRes, serverPid) = await send(new JsonObject { ["verb"] = "ping" }, 10, null, false);
        Check(pingRes);
        var rawVersion = pingRes["version"]?.GetValue<string>();
        var serviceVersion = string.IsNullOrWhiteSpace(rawVersion) ? "unknown" : rawVersion;
        if (!string.Equals(serviceVersion, cliVersion, StringComparison.Ordinal))
        {
            Volatile.Write(ref _verifiedService, null);
            throw new InvalidOperationException(Errors.ServiceVersionMismatch(serviceVersion, cliVersion, processPath));
        }

        if (serverPid != 0)
            Volatile.Write(ref _verifiedService, new VerifiedService(serverPid, serviceVersion));
    }

    static async Task<(JsonObject Response, uint ServerPid)> SendOnceAsync(
        JsonObject req,
        int timeoutSec,
        Action<string>? progress,
        bool resetTimeoutOnProgress)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        try { await pipe.ConnectAsync(3000); }
        catch (TimeoutException) { throw new InvalidOperationException(Errors.ServiceNotRunning(QueryServiceState("vmlab"))); }
        catch (UnauthorizedAccessException) { throw new InvalidOperationException(Errors.AccessDenied(CurrentUserName())); }
        var serverPid = CheckAndGetServerPid(pipe, "vmlab");

        await pipe.WriteAsync(Encoding.UTF8.GetBytes(req.ToJsonString() + "\n"));
        await pipe.FlushAsync();
        var timeout = TimeSpan.FromSeconds(timeoutSec);
        using var cts = new CancellationTokenSource(timeout);
        using var reader = new StreamReader(pipe, Encoding.UTF8);
        var res = await ReadResponseAsync(reader, timeout, progress, resetTimeoutOnProgress, cts);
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
            var msg = JsonNode.Parse(line)!.AsObject();
            if (msg["progress"]?.GetValue<string>() is { } p)
            {
                if (resetTimeoutOnProgress) activeCts.CancelAfter(timeout);
                progress?.Invoke(p);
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

    internal static uint ServicePid(string name) => QueryService(name).Pid;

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
