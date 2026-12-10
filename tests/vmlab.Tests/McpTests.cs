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
        Assert.True(PipeServer.ShouldDropWorkerAffinity("sleep"));
        Assert.True(PipeServer.ShouldScheduleStandbyReplenish("sleep"));
        Assert.True(PipeServer.ShouldScheduleStandbyReplenish("stop"));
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
