using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public sealed class ServiceVersionCheck
{
    [Fact]
    public async Task MatchingVersionPingsOnceAndCachesPerServicePid()
    {
        var cache = new Client.VersionCache();
        uint servicePid = 4242;
        var sent = new List<(string Verb, uint? ExpectedPid)>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            var verb = req["verb"]!.GetValue<string>();
            sent.Add((verb, expectedPid));
            if (verb == "ping")
            {
                Assert.Equal(10, timeoutSec);
                Assert.Null(progress);
                Assert.False(resetOnProgress);
                Assert.Null(expectedPid);
                return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["version"] = "0.8.0" }, servicePid));
            }
            return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["verb"] = verb }, servicePid));
        }

        var r1 = await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => servicePid, Send, cache: cache);
        Assert.True(r1["ok"]!.GetValue<bool>());
        Assert.Equal([("ping", null), ("list", 4242u)], sent);

        // Same PID and CLI version hits cache without another ping and still pins expectedServerPid.
        var r2 = await Client.CallAsync(new JsonObject { ["verb"] = "images" }, 900, null, false, true, "0.8.0", () => servicePid, Send, cache: cache);
        Assert.True(r2["ok"]!.GetValue<bool>());
        Assert.Equal([("ping", null), ("list", 4242u), ("images", 4242u)], sent);
    }

    [Fact]
    public async Task ServicePidChangeTriggersReverificationAndInvalidatesCacheOnMismatch()
    {
        var cache = new Client.VersionCache();
        uint servicePid = 1001;
        string serviceVersion = "0.8.0";
        var sentVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            if (verb == "ping")
                return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["version"] = serviceVersion }, servicePid));
            return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true }, servicePid));
        }

        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => servicePid, Send, cache: cache);
        Assert.Equal(["ping", "list"], sentVerbs);

        // Simulate service restart with a new PID and matching version.
        servicePid = 2002;
        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => servicePid, Send, cache: cache);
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
                @"C:\Program Files\vmlab\vmlab.exe",
                cache));
        Assert.Contains("the vmlab service needs to be updated", ex.Message);
        Assert.Null(cache.Current);
        Assert.Equal(["ping", "list", "ping", "list", "ping"], sentVerbs);

        // Even if the previous PID is reused later, the cleared cache forces a fresh ping.
        servicePid = 2002;
        serviceVersion = "0.8.0";
        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => servicePid, Send, cache: cache);
        Assert.Equal(["ping", "list", "ping", "list", "ping", "ping", "list"], sentVerbs);
    }

    [Fact]
    public async Task ExpectedServerPidMismatchReverifiesOnceAndSucceedsWhenNewServiceMatches()
    {
        var cache = new Client.VersionCache();
        uint servicePid = 1001;
        var writtenVerbs = new List<string>();
        int listAttempts = 0;

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            var verb = req["verb"]!.GetValue<string>();
            if (verb == "ping")
            {
                writtenVerbs.Add($"ping:{servicePid}");
                return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["version"] = "0.8.0" }, servicePid));
            }

            listAttempts++;
            if (listAttempts == 1)
            {
                // Simulate service restarting to PID 2002 right before the command pipe connects.
                servicePid = 2002;
                Assert.Equal(1001u, expectedPid);
                return Task.FromResult<(JsonObject?, uint)>((null, 2002u));
            }

            Assert.Equal(2002u, expectedPid);
            writtenVerbs.Add($"list:{servicePid}");
            return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true }, servicePid));
        }

        var res = await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => servicePid, Send, cache: cache);
        Assert.True(res["ok"]!.GetValue<bool>());
        Assert.Equal(["ping:1001", "ping:2002", "list:2002"], writtenVerbs);
        Assert.Equal(new Client.VerifiedService(2002u, "0.8.0"), cache.Current);
    }

    [Fact]
    public async Task ExpectedServerPidMismatchReverifiesOnceAndBlocksWhenNewServiceDiffers()
    {
        var cache = new Client.VersionCache();
        uint servicePid = 1001;
        string serviceVersion = "0.8.0";
        var writtenVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            var verb = req["verb"]!.GetValue<string>();
            if (verb == "ping")
            {
                writtenVerbs.Add($"ping:{servicePid}");
                return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["version"] = serviceVersion }, servicePid));
            }

            // Simulate service restarting to an older version before the command pipe writes.
            servicePid = 2002;
            serviceVersion = "0.7.0";
            return Task.FromResult<(JsonObject?, uint)>((null, 2002u));
        }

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
                @"C:\Program Files\vmlab\vmlab.exe",
                cache));

        Assert.Equal(Errors.ServiceVersionMismatch("0.7.0", "0.8.0", @"C:\Program Files\vmlab\vmlab.exe"), ex.Message);
        Assert.Equal(["ping:1001", "ping:2002"], writtenVerbs);
        Assert.Null(cache.Current);
    }

    [Fact]
    public async Task RepeatedServerPidMismatchThrowsAfterSingleReverifyWithoutWriting()
    {
        var cache = new Client.VersionCache();
        uint servicePid = 1001;
        var writtenVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            var verb = req["verb"]!.GetValue<string>();
            if (verb == "ping")
            {
                writtenVerbs.Add($"ping:{servicePid}");
                return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["version"] = "0.8.0" }, servicePid));
            }

            servicePid++;
            return Task.FromResult<(JsonObject?, uint)>((null, servicePid));
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => servicePid, Send, cache: cache));

        Assert.Contains("restarted while connecting", ex.Message);
        Assert.Equal(["ping:1001", "ping:1002"], writtenVerbs);
        Assert.Null(cache.Current);
    }

    [Fact]
    public async Task VersionMismatchThrowsBeforeSendingCallerRequest()
    {
        var cache = new Client.VersionCache();
        var sentVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            if (verb == "ping")
                return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["version"] = "0.7.0" }, 5555u));
            return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true }, 5555u));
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
                @"C:\Program Files\vmlab\vmlab.exe",
                cache));

        Assert.Equal(Errors.ServiceVersionMismatch("0.7.0", "0.8.0", @"C:\Program Files\vmlab\vmlab.exe"), ex.Message);
        Assert.Equal(["ping"], sentVerbs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingOrBlankPingVersionIsTreatedAsUnknownAndThrowsBeforeCallerRequest(string? rawVersion)
    {
        var cache = new Client.VersionCache();
        var sentVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            var res = new JsonObject { ["ok"] = true };
            if (rawVersion is not null) res["version"] = rawVersion;
            return Task.FromResult<(JsonObject?, uint)>((res, 7777u));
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
                @"C:\Program Files\vmlab\vmlab.exe",
                cache));

        Assert.Equal(Errors.ServiceVersionMismatch("unknown", "0.8.0", @"C:\Program Files\vmlab\vmlab.exe"), ex.Message);
        Assert.Contains("(unknown)", ex.Message);
        Assert.Equal(["ping"], sentVerbs);
    }

    [Fact]
    public async Task FailedPingAndThrowingPingClearCacheWithoutSendingCallerRequest()
    {
        var cache = new Client.VersionCache();
        cache.Set(new Client.VerifiedService(1001u, "0.8.0"));
        var sentVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> SendError(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            sentVerbs.Add(req["verb"]!.GetValue<string>());
            return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = false, ["error"] = "service busy" }, 8888u));
        }

        var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => 8888u, SendError, cache: cache));
        Assert.Equal("service busy", ex1.Message);
        Assert.Null(cache.Current);
        Assert.Equal(["ping"], sentVerbs);

        // Repopulate for PID 1001, then simulate ping throwing on a cache miss (PID changed to 0 / service stopped).
        cache.Set(new Client.VerifiedService(1001u, "0.8.0"));
        sentVerbs.Clear();
        Task<(JsonObject? Response, uint ServerPid)> SendThrows(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            sentVerbs.Add(req["verb"]!.GetValue<string>());
            throw new InvalidOperationException("the vmlab service is stopped");
        }

        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => 0u, SendThrows, cache: cache));
        Assert.Contains("stopped", ex2.Message);
        Assert.Null(cache.Current);
        Assert.Equal(["ping"], sentVerbs);
    }

    [Fact]
    public async Task PingVerbBypassesVersionCheckEvenWhenVersionsDiffer()
    {
        var cache = new Client.VersionCache();
        var sentVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            sentVerbs.Add(req["verb"]!.GetValue<string>());
            return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["version"] = "0.6.0" }, 9001u));
        }

        var res = await Client.CallAsync(new JsonObject { ["verb"] = "ping" }, 10, null, false, true, "0.8.0", () => 9001u, Send, cache: cache);
        Assert.Equal("0.6.0", res["version"]!.GetValue<string>());
        Assert.Equal(["ping"], sentVerbs);
    }

    [Fact]
    public async Task CheckVersionFalseBypassesVersionCheck()
    {
        var cache = new Client.VersionCache();
        var sentVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            sentVerbs.Add(req["verb"]!.GetValue<string>());
            return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["vms"] = new JsonArray() }, 9002u));
        }

        var res = await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, checkVersion: false, "0.8.0", () => 9002u, Send, cache: cache);
        Assert.True(res["ok"]!.GetValue<bool>());
        Assert.Equal(["list"], sentVerbs);
    }

    [Fact]
    public async Task ZeroServicePidAndZeroServerPidDoNotCache()
    {
        var cache = new Client.VersionCache();
        uint currentPid = 4444;
        uint returnedServerPid = 4444;
        var sentVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            if (verb == "ping")
                return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true, ["version"] = "0.8.0" }, returnedServerPid));
            return Task.FromResult<(JsonObject?, uint)>((new JsonObject { ["ok"] = true }, returnedServerPid));
        }

        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => currentPid, Send, cache: cache);
        Assert.Equal(new Client.VerifiedService(4444u, "0.8.0"), cache.Current);

        // currentPid == 0 forces a fresh ping and clears stale cache.
        currentPid = 0;
        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => currentPid, Send, cache: cache);
        Assert.Null(cache.Current);
        Assert.Equal(["ping", "list", "ping", "list"], sentVerbs);

        // serverPid == 0 from ping never populates the cache.
        currentPid = 5555;
        returnedServerPid = 0;
        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => currentPid, Send, cache: cache);
        Assert.Null(cache.Current);
        await Client.CallAsync(new JsonObject { ["verb"] = "list" }, 900, null, false, true, "0.8.0", () => currentPid, Send, cache: cache);
        Assert.Equal(["ping", "list", "ping", "list", "ping", "list", "ping", "list"], sentVerbs);
    }

    [Fact]
    public async Task StatusCommandSucceedsWhenCliAndServiceVersionsDiffer()
    {
        var cache = new Client.VersionCache();
        var sentVerbs = new List<string>();

        Task<(JsonObject? Response, uint ServerPid)> Send(JsonObject req, int timeoutSec, Action<string>? progress, bool resetOnProgress, uint? expectedPid)
        {
            var verb = req["verb"]!.GetValue<string>();
            sentVerbs.Add(verb);
            if (verb == "ping")
            {
                return Task.FromResult<(JsonObject?, uint)>((new JsonObject
                {
                    ["ok"] = true,
                    ["version"] = "0.7.0",
                    ["defaultImage"] = "default",
                    ["standbyEnabled"] = false,
                    ["images"] = new JsonArray(new JsonObject { ["name"] = "default" }),
                }, 6001u));
            }
            return Task.FromResult<(JsonObject?, uint)>((new JsonObject
            {
                ["ok"] = true,
                ["standby"] = "off",
                ["vms"] = new JsonArray(),
            }, 6001u));
        }

        var stdout = new StringWriter();
        int exitCode = await Cli.RunStatus(
            ["status"],
            stdout,
            (req, timeoutSec, checkVersion) =>
                Client.CallAsync(req, timeoutSec, null, false, checkVersion, "0.8.0", () => 6001u, Send, @"C:\Program Files\vmlab\vmlab.exe", cache),
            cliVersion: "0.8.0");

        Assert.Equal(0, exitCode);
        Assert.Equal(["ping", "list"], sentVerbs);
        var output = stdout.ToString();
        Assert.Contains("Service:  running (v0.7.0)", output);
        Assert.Contains("Note: CLI and service versions differ (this CLI is 0.8.0, service is 0.7.0).", output);

        await Assert.ThrowsAsync<ArgumentException>(() => Cli.RunStatus(["status", "extra"]));
    }
}
