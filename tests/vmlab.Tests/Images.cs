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
        // H2 + M9: When setup skipped stopping the service because the image name didn't exist before the build,
        // a concurrent 'vmlab image save' creating that name in config (or writing its VHDX file) must be
        // rejected inside Config.Update without touching the existing image or calling RemoveVm.
        // Also verify post-move failure (e.g., Save() throwing) cleans up target.
        var dir = Directory.CreateTempSubdirectory("vmlab-h2-").FullName;
        try
        {
            var newImg = Path.Combine(dir, ".custom.1.tmp.vhdx");
            var target = Path.Combine(dir, "custom.vhdx");
            File.WriteAllText(newImg, "new-image-bytes");
            File.WriteAllText(target, "saved-by-concurrent-image-save");

            var cfg = new Config();
            cfg.Images["custom"] = new ImageInfo { File = "custom.vhdx", Password = "old-pw" };
            var removed = new List<Guid>();

            var ex = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImage(
                    "custom", newImg, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: true, serviceRunning: true, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id)));

            Assert.Contains("created while setup was running", ex.Message);
            Assert.Equal("saved-by-concurrent-image-save", File.ReadAllText(target));
            Assert.Equal("old-pw", cfg.Images["custom"].Password);
            Assert.False(File.Exists(newImg));
            Assert.Empty(removed);

            // Also reject if Convert-VHD already created target on disk before config.json was updated.
            var newImg2 = Path.Combine(dir, ".custom.2.tmp.vhdx");
            File.WriteAllText(newImg2, "new-image-bytes-2");
            var cfgWithoutEntry = new Config();
            var ex2 = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImage(
                    "custom", newImg2, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: false, serviceRunning: true, imagesDir: dir,
                    loadConfig: () => cfgWithoutEntry,
                    updateConfig: change => { change(cfgWithoutEntry); return cfgWithoutEntry; }));
            Assert.Contains("created while setup was running", ex2.Message);
            Assert.Equal("saved-by-concurrent-image-save", File.ReadAllText(target));
            Assert.False(cfgWithoutEntry.Images.ContainsKey("custom"));
            Assert.False(File.Exists(newImg2));

            // M9: If Config.Update throws after File.Move succeeded (e.g. disk full on config.Save()), target is rolled back.
            var newImg3 = Path.Combine(dir, ".fresh.tmp.vhdx");
            var target3 = Path.Combine(dir, "fresh.vhdx");
            File.WriteAllText(newImg3, "fresh-bytes");
            var freshCfg = new Config();
            Assert.Throws<IOException>(() =>
                Setup.SwapImage(
                    "fresh", newImg3, new ImageInfo { File = "fresh.vhdx", Password = "new-pw" },
                    force: false, serviceRunning: true, imagesDir: dir,
                    loadConfig: () => freshCfg,
                    updateConfig: change => { change(freshCfg); throw new IOException("simulated save failure"); }));
            Assert.False(File.Exists(target3));
            Assert.False(File.Exists(newImg3));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SwapImageEnforcesForceAllowReplaceAndRollsBackBackupAndConfig()
    {
        // H2 + M2 + M9: Verify stopped-service enforcement of --force, allowReplace=false,
        // force=true failing when VMs remain (left.Length > 0), and rollback restoring .old backup + defaultBefore.
        var dir = Directory.CreateTempSubdirectory("vmlab-h2-stop-").FullName;
        try
        {
            var newImg = Path.Combine(dir, ".custom.1.tmp.vhdx");
            var target = Path.Combine(dir, "custom.vhdx");
            File.WriteAllText(newImg, "new-image");
            File.WriteAllText(target, "existing-image");

            var cfg = new Config { DefaultImage = "custom" };
            cfg.Images["custom"] = new ImageInfo { File = "custom.vhdx", Password = "old-pw" };
            var vmId = Guid.NewGuid();
            var removed = new List<Guid>();

            // 1. --force refused when live VMs exist.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImage(
                    "custom", newImg, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: false, serviceRunning: false, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [(vmId, "user-vm")],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id)));
            Assert.Contains("--force", ex.Message);
            Assert.Contains("user-vm", ex.Message);
            Assert.Empty(removed);
            Assert.Equal("existing-image", File.ReadAllText(target));
            Assert.False(File.Exists(newImg));

            // 2. M2: allowReplace=false refuses overwriting an image that appeared concurrently even when service is stopped.
            var newImgAllow = Path.Combine(dir, ".custom.allow.tmp.vhdx");
            File.WriteAllText(newImgAllow, "new-image");
            var exAllow = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImage(
                    "custom", newImgAllow, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: true, serviceRunning: false, allowReplace: false, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { }));
            Assert.Contains("created while setup was running", exAllow.Message);
            Assert.Equal("existing-image", File.ReadAllText(target));
            Assert.False(File.Exists(newImgAllow));

            // 3. M9: force=true fails closed if RemoveVm leaves a VM behind (left.Length > 0).
            var newImgLeft = Path.Combine(dir, ".custom.left.tmp.vhdx");
            File.WriteAllText(newImgLeft, "new-image");
            var exLeft = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImage(
                    "custom", newImgLeft, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: true, serviceRunning: false, imagesDir: dir,
                    loadConfig: () => cfg,
                    updateConfig: change => { change(cfg); return cfg; },
                    getVmlabVms: _ => [(vmId, "stuck-vm")],
                    getStandbyVms: _ => [],
                    removeVm: (id, _) => removed.Add(id)));
            Assert.Contains("couldn't delete stuck-vm", exLeft.Message);
            Assert.Single(removed, vmId);
            Assert.Equal("existing-image", File.ReadAllText(target));
            Assert.False(File.Exists(newImgLeft));

            // 4. M9: Existing-image rollback restores .old backup to oldPath AND restores defaultBefore/before in config.
            var oldPath = Path.Combine(dir, "master.vhdx");
            File.WriteAllText(oldPath, "master-backup-bytes");
            var newImgRb = Path.Combine(dir, ".default.rb.tmp.vhdx");
            var targetRb = Path.Combine(dir, "default.vhdx");
            File.WriteAllText(newImgRb, "new-default-bytes");
            var rbCfg = new Config { DefaultImage = "missing-default" };
            rbCfg.Images["default"] = new ImageInfo { File = "master.vhdx", Password = "pw-before" };
            int updateCalls = 0;
            Assert.Throws<IOException>(() =>
                Setup.SwapImage(
                    "default", newImgRb, new ImageInfo { File = "default.vhdx", Password = "pw-after" },
                    force: true, serviceRunning: false, imagesDir: dir,
                    loadConfig: () => rbCfg,
                    updateConfig: change =>
                    {
                        updateCalls++;
                        change(rbCfg);
                        if (updateCalls == 1) throw new IOException("simulated save failure after mutating config");
                        return rbCfg;
                    },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { }));
            Assert.Equal(2, updateCalls);
            Assert.True(File.Exists(oldPath));
            Assert.Equal("master-backup-bytes", File.ReadAllText(oldPath));
            Assert.False(File.Exists(targetRb));
            Assert.False(File.Exists(targetRb + ".old"));
            Assert.Equal("pw-before", rbCfg.Images["default"].Password);
            Assert.Equal("master.vhdx", rbCfg.Images["default"].File);
            Assert.Equal("missing-default", rbCfg.DefaultImage);

            // 5. Concurrent config change between loadConfig and updateConfig rolls back target file.
            var newImg2 = Path.Combine(dir, ".fresh.tmp.vhdx");
            var target2 = Path.Combine(dir, "fresh.vhdx");
            File.WriteAllText(newImg2, "fresh-bytes");
            var emptyCfg = new Config();
            var racedCfg = new Config();
            racedCfg.Images["fresh"] = new ImageInfo { File = "fresh.vhdx", Password = "raced-pw" };

            var ex2 = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImage(
                    "fresh", newImg2, new ImageInfo { File = "fresh.vhdx", Password = "new-pw" },
                    force: false, serviceRunning: false, imagesDir: dir,
                    loadConfig: () => emptyCfg,
                    updateConfig: change => { change(racedCfg); return racedCfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    removeVm: (_, _) => { }));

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
            var newImg = Path.Combine(dir, ".win10.tmp.vhdx");
            var target = Path.Combine(dir, "win10.vhdx");
            File.WriteAllText(newImg, "win10-bytes");
            var cfg = new Config();
            cfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "pw0" };

            Setup.SwapImage(
                "win10", newImg, new ImageInfo { File = "win10.vhdx", Password = "pw1" },
                force: false, serviceRunning: true, imagesDir: dir,
                loadConfig: () => cfg,
                updateConfig: change => { change(cfg); return cfg; });

            Assert.True(File.Exists(target));
            Assert.Equal("win10-bytes", File.ReadAllText(target));
            Assert.False(File.Exists(newImg));
            Assert.Equal("pw1", cfg.Images["win10"].Password);
            Assert.Equal("default", cfg.DefaultImage);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SetupRepairInterruptedResetsReplaysJournalsAndProtectsNonStandbyNotes()
    {
        // H3 + H4: RepairInterruptedResets skips PowerShell when no journals exist, recovers a mid-reset VM
        // with standby Notes, refuses to overwrite reassigned non-standby Notes, and keeps journal on WMI error.
        var dir = Directory.CreateTempSubdirectory("vmlab-h3-setup-").FullName;
        try
        {
            // Fast path: zero journals -> runPs is never called.
            bool called = false;
            Setup.RepairInterruptedResets(dir, (_, _) => { called = true; return ""; }, "Local\\vmlab-test-" + Guid.NewGuid().ToString("N"));
            Assert.False(called);

            var strandedId = Guid.NewGuid();
            var reassignedId = Guid.NewGuid();
            var wmiErrId = Guid.NewGuid();
            var jStranded = Path.Combine(dir, $"reset-{strandedId:D}.notes");
            var jReassigned = Path.Combine(dir, $"reset-{reassignedId:D}.notes");
            var jWmiErr = Path.Combine(dir, $"reset-{wmiErrId:D}.notes");
            File.WriteAllText(jStranded, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(jReassigned, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(jWmiErr, "vmlab;S-1-5-21-1-1001");

            var mutexName = "Local\\vmlab-test-h3-" + Guid.NewGuid().ToString("N");
            var harness = $$"""
                $script:vms = @{
                  ([guid]'{{strandedId:D}}')   = [pscustomobject]@{ Id = [guid]'{{strandedId:D}}'; Name = 'my-vm'; Notes = 'vmlab-standby-building;default'; State = 'Off' }
                  ([guid]'{{reassignedId:D}}') = [pscustomobject]@{ Id = [guid]'{{reassignedId:D}}'; Name = 'other-vm'; Notes = 'vmlab;S-1-5-21-2-9999'; State = 'Off' }
                }
                function Get-VM {
                  param([guid]$Id, $ErrorAction)
                  if ($Id -eq [guid]'{{wmiErrId:D}}') { throw 'WMI RPC server unavailable' }
                  $script:vms[$Id]
                }
                function Set-VM { param($VM, [string]$Notes, $ErrorAction) $VM.Notes = $Notes }
                """ + "\n" + Setup.RepairResetScript + "\n" + $$"""
                "s=$($script:vms[[guid]'{{strandedId:D}}'].Notes);r=$($script:vms[[guid]'{{reassignedId:D}}'].Notes)"
                """;
            var outText = Setup.RunPsWithEnv(harness, new() { ["VMLAB_DATA"] = dir, ["VMLAB_MUTEX"] = mutexName }).Trim();

            Assert.Equal("s=vmlab;S-1-5-21-1-1001;r=vmlab;S-1-5-21-2-9999", outText);
            Assert.False(File.Exists(jStranded));
            Assert.False(File.Exists(jReassigned));
            Assert.True(File.Exists(jWmiErr));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SetupRemoveVmByIdFailsClosedOnWildcardDiskPathAndUsesLiteralPath()
    {
        // M1: A hostile or malformed disk path containing wildcards (e.g. clones\..\images\*) makes GetFullPath throw;
        // RemoveVmByIdScript must fail closed and delete only canonicalized clone files with -LiteralPath, never images\*.
        var dir = Directory.CreateTempSubdirectory("vmlab-m1-").FullName;
        try
        {
            var clonesDir = Path.Combine(dir, "clones");
            var imagesDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(clonesDir);
            Directory.CreateDirectory(imagesDir);
            var baseImg = Path.Combine(imagesDir, "base.vhdx");
            var legitClone = Path.Combine(clonesDir, "vm1.vhdx");
            File.WriteAllText(baseImg, "base-image-must-survive");
            File.WriteAllText(legitClone, "clone-to-remove");

            var vmId = Guid.NewGuid();
            var wildcardPath = Path.Combine(clonesDir, @"..\images\*");
            var harness = $$"""
                $script:alive = $true
                $script:vm = [pscustomobject]@{ Id = [guid]'{{vmId:D}}'; Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off' }
                function Get-VM { param([guid]$Id, $ErrorAction) if ($script:alive -and $Id -eq $script:vm.Id) { $script:vm } }
                function Get-VMHardDiskDrive {
                  param($VM, $VMSnapshot, $ErrorAction)
                  if ($VM) { @([pscustomobject]@{ Path = '{{wildcardPath}}' }, [pscustomobject]@{ Path = '{{legitClone}}' }) } else { @() }
                }
                function Get-VMSnapshot { @() }
                function Get-VHD { param($Path, $ErrorAction) [pscustomobject]@{ ParentPath = '{{baseImg}}' } }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:alive = $false }
                """ + "\n" + Setup.RemoveVmByIdScript;

            Setup.RunPsWithEnv(harness, new()
            {
                ["VMLAB_VM_ID"] = vmId.ToString("D"),
                ["VMLAB_REQ_SB"] = "0",
                ["VMLAB_CLONES"] = clonesDir,
            });

            Assert.True(File.Exists(baseImg));
            Assert.Equal("base-image-must-survive", File.ReadAllText(baseImg));
            Assert.False(File.Exists(legitClone));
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
