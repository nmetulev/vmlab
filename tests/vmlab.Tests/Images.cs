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

    [Fact]
    public void SwapImageRefusesConcurrentImageSaveWhenServiceIsRunning()
    {
        // H2: When setup skipped stopping the service because the image name didn't exist before the build,
        // a concurrent 'vmlab image save' creating that name in config (or writing its VHDX file) must be
        // rejected inside Config.Update without touching the existing image or calling RemoveVm.
        var dir = Directory.CreateTempSubdirectory("vmlab-h2-").FullName;
        try
        {
            var newImg = Path.Combine(dir, "custom-new.vhdx");
            var target = Path.Combine(dir, "custom.vhdx");
            File.WriteAllText(newImg, "new-image-bytes");
            File.WriteAllText(target, "saved-by-concurrent-image-save");

            var cfg = new Config();
            cfg.Images["custom"] = new ImageInfo { File = "custom.vhdx", Password = "old-pw" };
            var removed = new List<Guid>();

            var ex = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImageCore(
                    "custom", newImg, new ImageInfo { File = "custom.vhdx", Password = "new-pw" }, target,
                    force: true, serviceRunning: true,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id),
                    pathOf: i => Path.Combine(dir, i.File)));

            Assert.Contains("created while setup was running", ex.Message);
            Assert.Equal("saved-by-concurrent-image-save", File.ReadAllText(target));
            Assert.Equal("old-pw", cfg.Images["custom"].Password);
            Assert.False(File.Exists(newImg));
            Assert.Empty(removed);

            // Also reject if Convert-VHD already created target on disk before config.json was updated.
            var newImg2 = Path.Combine(dir, "custom-new2.vhdx");
            File.WriteAllText(newImg2, "new-image-bytes-2");
            var cfgWithoutEntry = new Config();
            var ex2 = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImageCore(
                    "custom", newImg2, new ImageInfo { File = "custom.vhdx", Password = "new-pw" }, target,
                    force: false, serviceRunning: true,
                    loadConfig: () => cfgWithoutEntry,
                    updateConfig: change => { change(cfgWithoutEntry); return cfgWithoutEntry; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id),
                    pathOf: i => Path.Combine(dir, i.File)));
            Assert.Contains("created while setup was running", ex2.Message);
            Assert.Equal("saved-by-concurrent-image-save", File.ReadAllText(target));
            Assert.False(cfgWithoutEntry.Images.ContainsKey("custom"));
            Assert.False(File.Exists(newImg2));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SwapImageEnforcesForceWhenImageAppearsBeforeServiceStopAndRollsBackOnConcurrentChange()
    {
        // H2: Even when the service is stopped (e.g. --image with a new exe), if an image of that name appeared
        // concurrently with live VMs, SwapImage must enforce --force and refuse to delete VMs without it.
        var dir = Directory.CreateTempSubdirectory("vmlab-h2-stop-").FullName;
        try
        {
            var newImg = Path.Combine(dir, "custom-new.vhdx");
            var target = Path.Combine(dir, "custom.vhdx");
            File.WriteAllText(newImg, "new-image");
            File.WriteAllText(target, "existing-image");

            var cfg = new Config();
            cfg.Images["custom"] = new ImageInfo { File = "custom.vhdx", Password = "old-pw" };
            var vmId = Guid.NewGuid();
            var removed = new List<Guid>();

            var ex = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImageCore(
                    "custom", newImg, new ImageInfo { File = "custom.vhdx", Password = "new-pw" }, target,
                    force: false, serviceRunning: false,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [(vmId, "user-vm")],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id),
                    pathOf: i => Path.Combine(dir, i.File)));

            Assert.Contains("--force", ex.Message);
            Assert.Contains("user-vm", ex.Message);
            Assert.Empty(removed);
            Assert.Equal("existing-image", File.ReadAllText(target));
            Assert.False(File.Exists(newImg));

            // If config changes between loadConfig and updateConfig, SwapImage rolls back the target file.
            var newImg2 = Path.Combine(dir, "fresh-new.vhdx");
            var target2 = Path.Combine(dir, "fresh.vhdx");
            File.WriteAllText(newImg2, "fresh-bytes");
            var emptyCfg = new Config();
            var racedCfg = new Config();
            racedCfg.Images["fresh"] = new ImageInfo { File = "fresh.vhdx", Password = "raced-pw" };

            var ex2 = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImageCore(
                    "fresh", newImg2, new ImageInfo { File = "fresh.vhdx", Password = "new-pw" }, target2,
                    force: false, serviceRunning: false,
                    loadConfig: () => emptyCfg,
                    updateConfig: change => { change(racedCfg); return racedCfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { },
                    pathOf: i => Path.Combine(dir, i.File)));

            Assert.Contains("changed while setup was running", ex2.Message);
            Assert.False(File.Exists(target2));
            Assert.False(File.Exists(newImg2));
            Assert.Equal("raced-pw", racedCfg.Images["fresh"].Password);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SwapImageSucceedsCleanlyForNewImageWhileServiceIsRunning()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-h2-ok-").FullName;
        try
        {
            var newImg = Path.Combine(dir, "win10-new.vhdx");
            var target = Path.Combine(dir, "win10.vhdx");
            File.WriteAllText(newImg, "win10-bytes");
            var cfg = new Config();
            cfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "pw0" };

            Setup.SwapImageCore(
                "win10", newImg, new ImageInfo { File = "win10.vhdx", Password = "pw1" }, target,
                force: false, serviceRunning: true,
                loadConfig: () => cfg,
                updateConfig: change => { change(cfg); return cfg; },
                getVmlabVms: _ => [],
                getStandbyVms: _ => [],
                removeVm: (_, _) => { },
                pathOf: i => Path.Combine(dir, i.File));

            Assert.True(File.Exists(target));
            Assert.Equal("win10-bytes", File.ReadAllText(target));
            Assert.False(File.Exists(newImg));
            Assert.Equal("pw1", cfg.Images["win10"].Password);
            Assert.Equal("default", cfg.DefaultImage);
        }
        finally { Directory.Delete(dir, true); }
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
