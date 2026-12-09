using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class Images
{
    [Fact]
    public void AVmlab04ConfigBecomesTheDefaultImageWithItsOwnFile()
    {
        var c = Config.Parse("""{"allowedSids":["S-1-5-21-1"],"password":"pw1","evalExpires":"2027-03-05"}""");
        var d = Assert.Single(c.Images);
        Assert.Equal(("default", "master.vhdx", "pw1", "2027-03-05"), (d.Key, d.Value.File, d.Value.Password, d.Value.EvalExpires));
        Assert.Equal("default", c.DefaultImage);
    }

    [Fact]
    public void NamedImagesRoundTrip()
    {
        var c = Config.Parse("""{"allowedSids":[],"defaultImage":"w10","images":{"w10":{"file":"w10.vhdx","password":"a","windows":"Windows 10 Enterprise LTSC 2021, 19044.1288"},"default":{"file":"master.vhdx","password":"b"}}}""");
        Assert.Equal("w10", c.DefaultImage);
        Assert.Equal("Windows 10 Enterprise LTSC 2021, 19044.1288", c.Image("W10").Windows);   // names ignore case
        Assert.Throws<ArgumentException>(() => c.Image("nope"));
    }

    [Theory]
    [InlineData("default", true)]
    [InlineData("win10-ltsc.2021", true)]
    [InlineData("a", false)]
    [InlineData("..\\x", false)]
    [InlineData("has space", false)]
    public void ImageNames(string name, bool ok) => Assert.Equal(ok, Config.ValidName(name));

    [Fact]
    public void StandbyDefaultsOnForSingleUserOffForSharedHostsAndRespectsOverride()
    {
        Assert.True(Config.Parse("""{"allowedSids":["S-1-5-21-1"]}""").EffectiveStandby);
        Assert.False(Config.Parse("""{"allowedSids":["S-1-5-21-1","S-1-5-21-2"]}""").EffectiveStandby);
        Assert.False(Config.Parse("""{"allowedSids":["S-1-5-21-1"],"standby":false}""").EffectiveStandby);
        Assert.True(Config.Parse("""{"allowedSids":["S-1-5-21-1","S-1-5-21-2"],"standby":true}""").EffectiveStandby);
    }

    [Theory]
    [InlineData("--standby")]
    [InlineData("--standby", "--force")]
    [InlineData("--standby", "maybe")]
    [InlineData("--standby=off")]
    [InlineData("--standy", "off")]
    [InlineData("--unknown-flag")]
    public void SetupRejectsMissingInvalidOrUnknownFlags(params string[] args) =>
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(args));

    [Theory]
    [InlineData(null)]
    [InlineData(true, "--standby", "on")]
    [InlineData(true, "--standby", "true")]
    [InlineData(false, "--standby", "off")]
    [InlineData(false, "--standby", "false")]
    [InlineData(false, "--standby", "off", "--user-sid", "S-1-5-21-1", "--log-pipe", "vmlab-setup-123", "--log-pid", "456")]
    public void SetupParsesValidStandbyValues(bool? expected, params string[] args)
    {
        var opts = Setup.ParseArgs(args);
        Assert.Equal(expected, opts.Standby);
    }

    [Fact]
    public void ConfigAdminMutexSecurityGrantsSystemAndAdminsOnly()
    {
        var sec = Config.AdminMutexSecurity();
        var rules = sec.GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<MutexAccessRule>()
            .ToArray();
        Assert.Equal(2, rules.Length);
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-18" && r.MutexRights.HasFlag(MutexRights.FullControl) && r.AccessControlType == AccessControlType.Allow);
        Assert.Contains(rules, r => r.IdentityReference.Value == "S-1-5-32-544" && r.MutexRights.HasFlag(MutexRights.FullControl) && r.AccessControlType == AccessControlType.Allow);
    }

    [Fact]
    public void SetupRunPsWithEnvThrowsOnNonZeroAndDrainsLargeStderr()
    {
        // Normal exit-0 script returns stdout with env vars passed cleanly.
        var ok = Setup.RunPsWithEnv("Write-Output $env:VMLAB_TEST_VAL", new() { ["VMLAB_TEST_VAL"] = "hello-env" });
        Assert.Equal("hello-env", ok.Trim());

        // Large stderr (> 64 KB) + non-zero exit must drain without pipe deadlock and throw InvalidOperationException.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            Setup.RunPsWithEnv("1..2000 | % { [Console]::Error.WriteLine('err-line-012345678901234567890123456789') }; [Console]::Error.WriteLine('FATAL_MARKER'); exit 7", []));
        Assert.Contains("exit 7", ex.Message);
        Assert.Contains("FATAL_MARKER", ex.Message);
    }
}

public class Outcomes
{
    static JsonObject R(string json) => JsonNode.Parse(json)!.AsObject();

    [Theory]
    [InlineData("""{"ok":true,"exit":"0","stdout":"hi"}""", null, "ok", 0, 0)]
    [InlineData("""{"ok":true,"exit":"7"}""", null, "script_failed", 7, 7)]
    [InlineData("""{"ok":true,"exit":"timeout"}""", null, "timeout", null, 1)]
    [InlineData("""{"ok":true,"exit":"no result (VM busy?)"}""", null, "vm_error", null, 1)]
    [InlineData("""{"ok":false,"error":"no VM named 'x'"}""", null, "vm_error", null, 1)]
    [InlineData("""{"ok":false,"error":"cancelled"}""", null, "cancelled", null, 130)]
    [InlineData("""{"ok":true}""", null, "ok", null, 0)]                                  // cp: no exit code
    [InlineData(null, "the vmlab service isn't running", "vm_error", null, 1)]
    public void ScriptResultsAreKeptApartFromVmlabFailures(string? json, string? error, string outcome, int? exit, int processExit)
    {
        var o = Outcome.From("vm1", json is null ? null : R(json), error, 600, 1.23);
        Assert.Equal(outcome, o["outcome"]!.GetValue<string>());
        Assert.Equal(exit, o["exit"]?.GetValue<int>());
        Assert.Equal(processExit, Outcome.ExitCode(o));
        Assert.Equal(outcome is "ok" or "script_failed", o["error"] is null);
        Assert.Equal(1.2, o["durationSec"]!.GetValue<double>());
    }
}
