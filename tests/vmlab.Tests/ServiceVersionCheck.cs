using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public sealed class ServiceVersionCheck : IDisposable
{
    public ServiceVersionCheck() => Client.ResetVersionCache();
    public void Dispose() => Client.ResetVersionCache();

    [Fact]
    public async Task MatchingVersionPingsOnceAndCachesPerServicePid()
    {
        uint servicePid = 4242;
        var sentVerbs = new List<string>();

        Task<(JsonObject Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            if (verb == "ping")
            {
                Assert.Equal(10, timeoutSec);
                Assert.Null(progress);
                Assert.False(resetOnProgress);
                return Task.FromResult((new JsonObject { ["ok"] = true, ["version"] = "0.8.0" }, servicePid));
            }
            return Task.FromResult((new JsonObject { ["ok"] = true, ["verb"] = verb }, servicePid));
        }

        var r1 = await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => servicePid, Send);
        Assert.True(r1["ok"]!.GetValue<bool>());
        Assert.Equal(["ping", "list"], sentVerbs);

        // Same PID and CLI version hits cache without another ping.
        var r2 = await Client.CallAsync(new JsonObject { ["verb"] = "images" }, 900, null, false, true, "0.8.0", () => servicePid, Send);
        Assert.True(r2["ok"]!.GetValue<bool>());
        Assert.Equal(["ping", "list", "images"], sentVerbs);
    }

    [Fact]
    public async Task ServicePidChangeTriggersReverification()
    {
        uint servicePid = 1001;
        string serviceVersion = "0.8.0";
        var sentVerbs = new List<string>();

        Task<(JsonObject Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            if (verb == "ping")
                return Task.FromResult((new JsonObject { ["ok"] = true, ["version"] = serviceVersion }, servicePid));
            return Task.FromResult((new JsonObject { ["ok"] = true }, servicePid));
        }

        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => servicePid, Send);
        Assert.Equal(["ping", "list"], sentVerbs);

        // Simulate service restart with a new PID.
        servicePid = 2002;
        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => servicePid, Send);
        Assert.Equal(["ping", "list", "ping", "list"], sentVerbs);

        // Simulate service restart running an older version.
        servicePid = 3003;
        serviceVersion = "0.7.0";
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client.CallAsync(
                new JsonObject { ["verb"] = "new" },
                900,
                null,
                false,
                true,
                "0.8.0",
                () => servicePid,
                Send,
                @"C:\Program Files\vmlab\vmlab.exe"));
        Assert.Contains("the vmlab service needs to be updated", ex.Message);
        Assert.Equal(["ping", "list", "ping", "list", "ping"], sentVerbs);
    }

    [Fact]
    public async Task VersionMismatchThrowsBeforeSendingCallerRequest()
    {
        var sentVerbs = new List<string>();

        Task<(JsonObject Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            if (verb == "ping")
                return Task.FromResult((new JsonObject { ["ok"] = true, ["version"] = "0.7.0" }, 5555u));
            return Task.FromResult((new JsonObject { ["ok"] = true }, 5555u));
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client.CallAsync(
                new JsonObject { ["verb"] = "image-add" },
                7200,
                null,
                true,
                true,
                "0.8.0",
                () => 5555u,
                Send,
                @"C:\Program Files\vmlab\vmlab.exe"));

        Assert.Equal(Errors.ServiceVersionMismatch("0.7.0", "0.8.0", @"C:\Program Files\vmlab\vmlab.exe"), ex.Message);
        Assert.Equal(["ping"], sentVerbs);
    }

    [Fact]
    public async Task MissingPingVersionIsTreatedAsUnknownAndThrowsBeforeCallerRequest()
    {
        var sentVerbs = new List<string>();

        Task<(JsonObject Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            return Task.FromResult((new JsonObject { ["ok"] = true }, 7777u));
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client.CallAsync(
                new JsonObject { ["verb"] = "list" },
                900,
                null,
                false,
                true,
                "0.8.0",
                () => 7777u,
                Send,
                @"C:\Program Files\vmlab\vmlab.exe"));

        Assert.Equal(Errors.ServiceVersionMismatch("unknown", "0.8.0", @"C:\Program Files\vmlab\vmlab.exe"), ex.Message);
        Assert.Equal(["ping"], sentVerbs);
    }

    [Fact]
    public async Task FailedPingThrowsWithoutSendingCallerRequest()
    {
        var sentVerbs = new List<string>();

        Task<(JsonObject Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            return Task.FromResult((new JsonObject { ["ok"] = false, ["error"] = "service busy" }, 8888u));
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => 8888u, Send));

        Assert.Equal("service busy", ex.Message);
        Assert.Equal(["ping"], sentVerbs);
    }

    [Fact]
    public async Task PingVerbBypassesVersionCheckEvenWhenVersionsDiffer()
    {
        var sentVerbs = new List<string>();

        Task<(JsonObject Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress)
        {
            sentVerbs.Add(req["verb"]!.GetValue<string>());
            return Task.FromResult((new JsonObject { ["ok"] = true, ["version"] = "0.6.0" }, 9001u));
        }

        var res = await Client.CallAsync(new JsonObject { ["verb"] = "ping" }, 10, null, false, true, "0.8.0", () => 9001u, Send);
        Assert.Equal("0.6.0", res["version"]!.GetValue<string>());
        Assert.Equal(["ping"], sentVerbs);
    }

    [Fact]
    public async Task CheckVersionFalseBypassesVersionCheck()
    {
        var sentVerbs = new List<string>();

        Task<(JsonObject Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress)
        {
            sentVerbs.Add(req["verb"]!.GetValue<string>());
            return Task.FromResult((new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() }, 9002u));
        }

        var res = await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, checkVersion: false, "0.8.0", () => 9002u, Send);
        Assert.True(res["ok"]!.GetValue<bool>());
        Assert.Equal(["list"], sentVerbs);
    }

    [Fact]
    public async Task ZeroServicePidNeverHitsCache()
    {
        uint currentPid = 4444;
        var sentVerbs = new List<string>();

        Task<(JsonObject Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            if (verb == "ping")
                return Task.FromResult((new JsonObject { ["ok"] = true, ["version"] = "0.8.0" }, 4444u));
            return Task.FromResult((new JsonObject { ["ok"] = true }, 4444u));
        }

        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => currentPid, Send);
        currentPid = 0;
        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => currentPid, Send);
        Assert.Equal(["ping", "list", "ping", "list"], sentVerbs);
    }
}
