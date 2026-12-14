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
        Running,
        Unknown,
    }

    const int ErrorServiceDoesNotExist = 1060;

    // Lines with a "progress" field arrive while the request runs; the last line is the result.
    // When resetTimeoutOnProgress is true, timeoutSec acts as an inactivity timeout rather than a fixed wall-clock limit.
    public static async Task<JsonObject> Call(JsonObject req, int timeoutSec = 900, Action<string>? progress = null, bool resetTimeoutOnProgress = false)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        try { await pipe.ConnectAsync(3000); }
        catch (TimeoutException) { throw new InvalidOperationException(Errors.ServiceNotRunning(QueryServiceState("vmlab"))); }
        catch (UnauthorizedAccessException) { throw new InvalidOperationException(Errors.AccessDenied(CurrentUserName())); }
        CheckServer(pipe, "vmlab");

        await pipe.WriteAsync(Encoding.UTF8.GetBytes(req.ToJsonString() + "\n"));
        await pipe.FlushAsync();
        var timeout = TimeSpan.FromSeconds(timeoutSec);
        using var cts = new CancellationTokenSource(timeout);
        using var reader = new StreamReader(pipe, Encoding.UTF8);
        return await ReadResponseAsync(reader, timeout, progress, resetTimeoutOnProgress, cts);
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
    internal static void CheckServer(PipeStream pipe, string service)
    {
        var pid = ServerPid(pipe);
        if (pid == 0 || pid != ServicePid(service))
            throw new InvalidOperationException($"something other than the vmlab service (process {pid}) is answering on \\\\.\\pipe\\{PipeName}, so vmlab won't send it anything. Restart the service: sc start vmlab");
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
        1 or 3 or 6 or 7 => ServiceState.Stopped,
        2 or 5 => ServiceState.StartPending,
        4 => ServiceState.Running,
        _ => ServiceState.Unknown,
    };

    internal static ServiceState QueryServiceState(string name)
    {
        var scm = OpenSCManagerW(null, null, 1 /* SC_MANAGER_CONNECT */);
        if (scm == 0) return ServiceState.Unknown;
        try
        {
            var svc = OpenServiceW(scm, name, 4 /* SERVICE_QUERY_STATUS */);
            if (svc == 0)
                return Marshal.GetLastPInvokeError() == ErrorServiceDoesNotExist ? ServiceState.NotInstalled : ServiceState.Unknown;
            try
            {
                return QueryServiceStatusEx(svc, 0, out var s, (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _)
                    ? MapScmState(s.CurrentState)
                    : ServiceState.Unknown;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    static uint ServicePid(string name)
    {
        var scm = OpenSCManagerW(null, null, 1 /* SC_MANAGER_CONNECT */);
        if (scm == 0) return 0;
        try
        {
            var svc = OpenServiceW(scm, name, 4 /* SERVICE_QUERY_STATUS */);
            if (svc == 0) return 0;
            try { return QueryServiceStatusEx(svc, 0, out var s, (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _) && s.CurrentState == 4 /* running */ ? s.ProcessId : 0; }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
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
