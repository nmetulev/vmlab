using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class McpMessages
{
    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", null)]
    [InlineData("""{"jsonrpc":"2.0","id":"a","method":"tools/call","params":{"name":"vm_list"}}""", null)]
    [InlineData("""{"jsonrpc":"2.0","id":4,"method":42}""", "method must be a string")]
    [InlineData("""{"jsonrpc":"2.0","id":4}""", "method must be a string")]
    [InlineData("""{"jsonrpc":"2.0","id":[1],"method":"ping"}""", "id must be a string or a number")]
    [InlineData("""{"jsonrpc":"2.0","id":5,"method":"ping","params":[1]}""", "params must be an object")]
    [InlineData("""{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":7}}""", "params.name must be a string")]
    [InlineData("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"vm_rm","arguments":"x"}}""", "params.arguments must be an object")]
    public void BadRequestsAreNamed(string json, string? error) => Assert.Equal(error, Mcp.Invalid(JsonNode.Parse(json)!.AsObject()));

    [Fact]
    public void ToolsIncludeVmReset()
    {
        var reset = Mcp.Tools().Select(t => t!.AsObject()).FirstOrDefault(t => t["name"]?.GetValue<string>() == "vm_reset");
        Assert.NotNull(reset);
        Assert.Equal(true, reset!["annotations"]?["destructiveHint"]?.GetValue<bool>());
        Assert.Equal(false, reset["annotations"]?["readOnlyHint"]?.GetValue<bool>());
        Assert.Contains("vm", reset["inputSchema"]?["required"]?.AsArray().Select(x => x!.GetValue<string>()) ?? []);
    }

    [Fact]
    public void ToolsIncludeVmSleepAndServiceSupportsSleepLifecycle()
    {
        var sleep = Mcp.Tools().Select(t => t!.AsObject()).FirstOrDefault(t => t["name"]?.GetValue<string>() == "vm_sleep");
        Assert.NotNull(sleep);
        Assert.Equal(false, sleep!["annotations"]?["destructiveHint"]?.GetValue<bool>());
        Assert.Equal(false, sleep["annotations"]?["readOnlyHint"]?.GetValue<bool>());
        Assert.Contains("vm", sleep["inputSchema"]?["required"]?.AsArray().Select(x => x!.GetValue<string>()) ?? []);

        var (savedText, savedErr) = Mcp.Format("vm_sleep", new JsonObject { ["vm"] = "demo" }, new JsonObject { ["ok"] = true, ["alreadySaved"] = false });
        Assert.False(savedErr);
        Assert.Contains("0 MB RAM", savedText);
        Assert.Contains("vm_start", savedText);

        var (alreadyText, alreadyErr) = Mcp.Format("vm_sleep", new JsonObject { ["vm"] = "demo" }, new JsonObject { ["ok"] = true, ["alreadySaved"] = true });
        Assert.False(alreadyErr);
        Assert.Contains("already sleeping", alreadyText);

        Assert.Contains("0 MB RAM", Cli.SleepMessage("demo", new JsonObject { ["alreadySaved"] = false }));
        Assert.Contains("already sleeping", Cli.SleepMessage("demo", new JsonObject { ["alreadySaved"] = true }));

        Assert.Contains("sleep", PipeServer.Verbs);
        Assert.True(PipeServer.ShouldBumpVmGen("sleep"));
        Assert.False(PipeServer.ShouldBumpVmGen("exec"));
        Assert.True(PipeServer.ShouldDropWorkerAffinity("sleep"));
        Assert.False(PipeServer.ShouldDropWorkerAffinity("exec"));
        Assert.False(PipeServer.ShouldDropWorkerAffinity("start"));
        Assert.True(PipeServer.ShouldScheduleStandbyReplenish("sleep"));
        Assert.True(PipeServer.ShouldScheduleStandbyReplenish("stop"));
        Assert.False(PipeServer.ShouldScheduleStandbyReplenish("exec"));

        // M6: Behavioral worker-affinity tracking and eviction.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        PipeServer.UpdateWorkerAffinity(known, "demo", dropAffinity: false);
        PipeServer.UpdateWorkerAffinity(known, "vmlab-standby-abc123", dropAffinity: false);
        Assert.Single(known);
        Assert.Contains("demo", known);
        PipeServer.UpdateWorkerAffinity(known, "demo", dropAffinity: true);
        Assert.Empty(known);

        // L1: MCP error formatting maps CLI verbs to MCP tool names.
        var (errText, isErr) = Mcp.Format("vm_exec", new JsonObject { ["vm"] = "demo" }, new JsonObject
        {
            ["ok"] = false,
            ["error"] = "VM 'demo' is sleeping; run 'vmlab start demo' to wake it",
        });
        Assert.True(isErr);
        Assert.Contains("vm_start demo", errText);
        Assert.DoesNotContain("vmlab start", errText);
        Assert.Equal("run 'vm_start demo', then 'vm_stop demo'", Mcp.FormatError("run 'vmlab start demo', then 'vmlab stop demo'"));
        Assert.Equal(
            "Run 'vm_list' or 'vm_new demo' or 'vm_images'; CLI-only: vmlab image add --eval, vmlab image default win10, vmlab image rm old, vmlab setup",
            Mcp.FormatError("Run 'vmlab list' or 'vmlab new demo' or 'vmlab image list'; CLI-only: vmlab image add --eval, vmlab image default win10, vmlab image rm old, vmlab setup"));

        // M1: MCP error formatting rewrites vmlab record hints to vm_record, and surfaces non-fatal ack warnings.
        var recRetry = Mcp.FormatError("File is locked. Recording kept in VM. Retry 'vmlab record demo --stop <other-path>'.");
        Assert.DoesNotContain("vmlab record", recRetry);
        Assert.Contains("vm_record (vm: 'demo', action: 'stop', host_path: <other-path>)", recRetry);
        Assert.Contains("vm_record (vm: 'demo', action: 'start')", Mcp.FormatError("demo isn't being recorded. Start a recording first: vmlab record demo --start"));

        var (recWarnText, recWarnErr) = Mcp.Format(
            "vm_record",
            new JsonObject { ["vm"] = "demo", ["action"] = "stop", ["host_path"] = "out.mp4" },
            new JsonObject { ["ok"] = true, ["seconds"] = 1.0, ["frames"] = 15, ["fps"] = 15.0, ["width"] = 1920, ["height"] = 1080, ["bytes"] = 1024L, ["stopReason"] = "cancelled", ["warning"] = "Recording saved, but guest cleanup in demo did not finish." });
        Assert.False(recWarnErr);
        Assert.Contains("Warning: Recording saved, but guest cleanup in demo did not finish.", recWarnText);

        // M3 + L3: Status load and standby formatting (including sleeping Dynamic Memory VMs and <=16 GB paused state).
        Assert.Equal("No VMs running.", Cli.StatusLoad([]));
        Assert.Equal("No VMs running (2 sleeping).", Cli.StatusLoad(new JsonArray(
            new JsonObject { ["state"] = "Saved", ["cpu"] = 4, ["memGB"] = 4, ["memAssignedMB"] = 0, ["dynamicMemory"] = true },
            new JsonObject { ["state"] = "Saved", ["cpu"] = 4, ["memGB"] = 4, ["memAssignedMB"] = 0, ["dynamicMemory"] = true })));
        Assert.Equal("1 VM running (4 cores, 2.5/4 GB) (1 sleeping).", Cli.StatusLoad(new JsonArray(
            new JsonObject { ["state"] = "Running", ["cpu"] = 4, ["memGB"] = 4, ["memAssignedMB"] = 2560, ["dynamicMemory"] = true },
            new JsonObject { ["state"] = "Saved", ["cpu"] = 4, ["memGB"] = 4, ["memAssignedMB"] = 0, ["dynamicMemory"] = true })));
        Assert.Contains("paused (<=16 GB RAM", Cli.StandbyDetail("paused-low-ram", "default"));
    }

    [Fact]
    public async Task LowRamStandbyPrepareTrackerCancelsInFlightPrepareAndWaitsForCleanup()
    {
        Assert.True(PipeServer.ShouldCancelStandbyForVerb("start", 16L << 30));
        Assert.True(PipeServer.ShouldCancelStandbyForVerb("new", 15L << 30));
        Assert.True(PipeServer.ShouldCancelStandbyForVerb("reset", 16L << 30));
        Assert.False(PipeServer.ShouldCancelStandbyForVerb("exec", 16L << 30));
        Assert.False(PipeServer.ShouldCancelStandbyForVerb("start", 32L << 30));

        var tracker = new PipeServer.StandbyPrepareTracker();
        // Refuses to begin when foreground requests are already active.
        Assert.Null(tracker.TryBegin(CancellationToken.None, () => true));

        // Cancels an in-flight standby prepare and waits until its cleanup calls Complete().
        var prepCts = tracker.TryBegin(CancellationToken.None, () => false);
        Assert.NotNull(prepCts);
        bool cleanupFinished = false;
        var cancelTask = tracker.CancelAndWaitAsync(CancellationToken.None);
        Assert.True(prepCts!.IsCancellationRequested);
        Assert.False(cancelTask.IsCompleted);

        cleanupFinished = true;
        tracker.Complete(prepCts);
        await cancelTask;
        Assert.True(cleanupFinished);

        // Once completed, subsequent CancelAndWaitAsync returns immediately.
        await tracker.CancelAndWaitAsync(CancellationToken.None);
    }

    [Fact]
    public void ExecToolsDirectPerUserMsixToVmExecAndMachineWideWorkToVmExecAdmin()
    {
        var tools = Mcp.Tools().Select(t => t!.AsObject()).ToDictionary(t => t["name"]!.GetValue<string>());
        var execDesc = tools["vm_exec"]["description"]!.GetValue<string>();
        var adminDesc = tools["vm_exec_admin"]["description"]!.GetValue<string>();
        Assert.Contains("Add-AppxPackage", execDesc);
        Assert.Contains("Standard User", execDesc);
        Assert.Contains("vmlab-admin", adminDesc);
        Assert.Contains("use vm_exec for per-user installs such as MSIX", adminDesc);
    }

    [Fact]
    public async Task ScreenshotBypassesPerVmLockAndPreservesWorkerAffinity()
    {
        Assert.False(PipeServer.ShouldAcquireVmLock("screenshot", "vm1"));
        Assert.False(PipeServer.ShouldAcquireVmLock("rm", "vm1"));
        Assert.False(PipeServer.ShouldAcquireVmLock("list", null));
        foreach (var verb in new[] { "exec", "exec-admin", "ui", "record-start", "record-stop", "cp-in", "cp-out", "start", "stop", "sleep", "reset", "new" })
            Assert.True(PipeServer.ShouldAcquireVmLock(verb, "vm1"), $"expected lock for {verb}");

        Assert.Null(PipeServer.WorkerAffinityVm("screenshot", "vm1"));
        Assert.Equal("vm1", PipeServer.WorkerAffinityVm("exec", "vm1"));
        Assert.Equal("vm1", PipeServer.WorkerAffinityVm("record-start", "vm1"));

        // Passing null vmName (screenshot's WorkerAffinityVm) never adds affinity to a worker.
        var coldWorker = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        PipeServer.UpdateWorkerAffinity(coldWorker, PipeServer.WorkerAffinityVm("screenshot", "vm1"), dropAffinity: false);
        Assert.Empty(coldWorker);

        var server = new PipeServer();
        var execEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExec = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var execTask = server.RunWithVmLockAsync("exec", "vm1", _ => Task.CompletedTask, CancellationToken.None, async () =>
        {
            execEntered.TrySetResult();
            await releaseExec.Task;
            return "exec-done";
        });
        await execEntered.Task;

        // Concurrent screenshot runs immediately without waiting on exec or emitting a busy progress message.
        var shotProgress = new List<string>();
        var shotResult = await server.RunWithVmLockAsync("screenshot", "vm1", m => { shotProgress.Add(m); return Task.CompletedTask; }, CancellationToken.None, () => Task.FromResult("shot-ok"));
        Assert.Equal("shot-ok", shotResult);
        Assert.Empty(shotProgress);
        Assert.False(execTask.IsCompleted);

        // record-start stays serialized behind exec and emits the guidance hint.
        var recBusy = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recTask = server.RunWithVmLockAsync("record-start", "vm1", m => { recBusy.TrySetResult(m); return Task.CompletedTask; }, CancellationToken.None, () => Task.FromResult("rec-ok"));
        var busyMsg = await recBusy.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("record --start", busyMsg);
        Assert.False(recTask.IsCompleted);

        // Non-record-start waiter omits the recording hint, and cancellation does not corrupt or over-release the semaphore.
        using var cts = new CancellationTokenSource();
        var cancelBusy = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledWaiter = server.RunWithVmLockAsync("ui", "vm1", m => { cancelBusy.TrySetResult(m); return Task.CompletedTask; }, cts.Token, () => Task.FromResult("never"));
        var uiBusyMsg = await cancelBusy.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("vm1 is busy with another command", uiBusyMsg);
        Assert.DoesNotContain("record --start", uiBusyMsg);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);

        releaseExec.TrySetResult();
        Assert.Equal("exec-done", await execTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("rec-ok", await recTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // A faulted action still releases the per-VM lock so subsequent calls proceed.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.RunWithVmLockAsync<string>("exec", "vm1", _ => Task.CompletedTask, CancellationToken.None, () => throw new InvalidOperationException("boom")));

        // Subsequent serialized call still acquires and releases cleanly.
        Assert.Equal("next-ok", await server.RunWithVmLockAsync("exec", "vm1", _ => Task.CompletedTask, CancellationToken.None, () => Task.FromResult("next-ok")));

        // MCP vm_record description tells callers to start recording before vm_exec/vm_ui.
        var vmRecord = Mcp.Tools().Select(t => t!.AsObject()).First(t => t["name"]?.GetValue<string>() == "vm_record");
        Assert.Contains("before vm_exec", vmRecord["description"]!.GetValue<string>());
    }
}

public class McpHostPaths : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("vmlab-root-").FullName;
    readonly string _outside = Directory.CreateTempSubdirectory("vmlab-outside-").FullName;

    public void Dispose()
    {
        foreach (var d in Directory.GetDirectories(_root)) if (new DirectoryInfo(d).LinkTarget is not null) Directory.Delete(d);
        Directory.Delete(_root, true); Directory.Delete(_outside, true);
    }

    [Fact]
    public void PathsInsideTheRootAreAllowed()
    {
        Assert.Equal(Path.Combine(_root, "out", "a.png"), Mcp.HostPath(_root, @"out\a.png"));
        Assert.Equal(Path.Combine(_root, "b"), Mcp.HostPath(_root, Path.Combine(_root, "b")));
        Assert.Equal(_root, Mcp.HostPath(_root, "."));
    }

    [Theory]
    [InlineData(@"..\x")]
    [InlineData(@"C:\Windows\x")]
    [InlineData(@"\\server\share\x")]
    [InlineData(@"\\.\pipe\vmlab")]
    public void PathsOutsideTheRootAreRefused(string p) => Assert.Throws<ArgumentException>(() => Mcp.HostPath(_root, p));

    [Fact]
    public void ADriveCanBeTheRoot() => Assert.Equal(@"C:\x.png", Mcp.HostPath(@"C:\", "x.png"));

    [Fact]
    public void ASiblingFolderWithTheSamePrefixIsOutside() =>
        Assert.Throws<ArgumentException>(() => Mcp.HostPath(_root, _root + "-evil\\x"));

    [Fact]
    public void PathsThroughAJunctionAreRefused()
    {
        var link = Path.Combine(_root, "link");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{_outside}\"") { CreateNoWindow = true, UseShellExecute = false })!) p.WaitForExit();
        Assert.True(Directory.Exists(link));
        Assert.Throws<ArgumentException>(() => Mcp.HostPath(_root, @"link\secret.txt"));
        Assert.Throws<ArgumentException>(() => Mcp.HostPath(_root, "link"));
    }
}
