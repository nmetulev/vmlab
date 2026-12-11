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
        Assert.Equal(("default", "master.vhdx", "pw1", "vmlab", "2027-03-05"), (d.Key, d.Value.File, d.Value.Password, d.Value.AdminUser, d.Value.EvalExpires));
        Assert.Equal("default", c.DefaultImage);
    }

    [Fact]
    public void NamedImagesRoundTrip()
    {
        var c = Config.Parse("""{"allowedSids":[],"defaultImage":"w10","images":{"w10":{"file":"w10.vhdx","password":"a","adminUser":" vmlab-admin ","windows":"Windows 10 Enterprise LTSC 2021, 19044.1288"},"default":{"file":"master.vhdx","password":"b"},"empty":{"file":"e.vhdx","password":"c","adminUser":""},"nullAu":{"file":"n.vhdx","password":"d","adminUser":null},"ws":{"file":"w.vhdx","password":"e","adminUser":"   "}}}""");
        Assert.Equal("w10", c.DefaultImage);
        Assert.Equal("Windows 10 Enterprise LTSC 2021, 19044.1288", c.Image("W10").Windows);   // names ignore case
        Assert.Equal("vmlab-admin", c.Image("w10").AdminUser);
        Assert.Equal("vmlab", c.Image("default").AdminUser);
        Assert.Equal("vmlab", c.Image("empty").AdminUser);
        Assert.Equal("vmlab", c.Image("nullAu").AdminUser);
        Assert.Equal("vmlab", c.Image("ws").AdminUser);
        Assert.Throws<ArgumentException>(() => c.Image("nope"));

        // Directly exercise Config.ToJson() fallback when an in-memory ImageInfo has blank AdminUser.
        c.Images["blank"] = new ImageInfo { File = "blank.vhdx", Password = "f", AdminUser = "  " };
        var roundTripped = Config.Parse(c.ToJson());
        Assert.Equal("vmlab-admin", roundTripped.Image("w10").AdminUser);
        Assert.Equal("vmlab", roundTripped.Image("default").AdminUser);
        Assert.Equal("vmlab", roundTripped.Image("blank").AdminUser);
        Assert.Null(roundTripped.Standby);

        c.Standby = false;
        Assert.False(Config.Parse(c.ToJson()).Standby);
    }

    [Fact]
    public void ImageSavePreservesSourceAdminUser()
    {
        var c = new Config();
        c.Images["modern"] = new ImageInfo { File = "modern.vhdx", Password = "p1", AdminUser = ImageInfo.CurrentAdminUser, Windows = "Win 11" };
        c.Images["legacy"] = new ImageInfo { File = "legacy.vhdx", Password = "p2", AdminUser = ImageInfo.LegacyAdminUser, Windows = "Win 10" };

        PipeServer.RecordSavedImage(c, "modern", "modern-saved", "modern-saved.vhdx", "S-1-5-21-1");
        PipeServer.RecordSavedImage(c, "legacy", "legacy-saved", "legacy-saved.vhdx", "S-1-5-21-1");

        Assert.Equal("vmlab-admin", c.Image("modern-saved").AdminUser);
        Assert.Equal("p1", c.Image("modern-saved").Password);
        Assert.Equal("vmlab", c.Image("legacy-saved").AdminUser);
        Assert.Equal("p2", c.Image("legacy-saved").Password);
    }

    [Fact]
    public void ImageLineFlagsLegacyAdminDesktopOnly()
    {
        var legacy = Cli.ImageLine(new JsonObject { ["name"] = "old", ["default"] = true, ["windows"] = "Win 11", ["sizeGB"] = 18.0, ["vms"] = 0, ["adminUser"] = "vmlab", ["exists"] = true });
        var modern = Cli.ImageLine(new JsonObject { ["name"] = "new", ["default"] = false, ["windows"] = "Win 11", ["sizeGB"] = 18.0, ["vms"] = 0, ["adminUser"] = "vmlab-admin", ["exists"] = true });
        Assert.Contains("(legacy admin desktop)", legacy);
        Assert.DoesNotContain("(legacy admin desktop)", modern);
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

    [Theory]
    [InlineData(".\\clean-retail.ps1", "default", true, null, "--eval", "--provision", ".\\clean-retail.ps1")]
    [InlineData("C:\\cfg\\dev-box.dsc.yaml", "dev-box", true, null, "--eval", "--name", "dev-box", "--provision", "C:\\cfg\\dev-box.dsc.yaml")]
    [InlineData("C:\\cfg\\dev.winget", "win11", false, "C:\\iso\\win11.iso", "--image", "C:\\iso\\win11.iso", "--name", "win11", "--provision", "C:\\cfg\\dev.winget")]
    public void SetupParsesProvisionFlagWithEvalOrImage(string expectedProvision, string expectedName, bool expectedEval, string? expectedImage, params string[] args)
    {
        var opts = Setup.ParseArgs(args);
        Assert.Equal(expectedProvision, opts.Provision);
        Assert.Equal(expectedName, opts.ImageName);
        Assert.Equal(expectedEval, opts.Eval);
        Assert.Equal(expectedImage, opts.Image);
    }

    [Theory]
    [InlineData("--provision")]
    [InlineData("--provision", "--eval")]
    [InlineData("--eval", "--provision")]
    [InlineData("--provision", ".\\script.ps1")]
    [InlineData("--provision", ".\\script.ps1", "--standby", "on")]
    [InlineData("--provision", ".\\script.ps1", "--user", "DOMAIN\\alice")]
    public void SetupRejectsInvalidProvisionArgs(params string[] args) =>
        Assert.Throws<ArgumentException>(() => Setup.ParseArgs(args));

    [Fact]
    public void SetupValidatesStagesAndForwardsProvisionFiles()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-prov-").FullName;
        var work = Directory.CreateTempSubdirectory("vmlab-prov-work-").FullName;
        try
        {
            foreach (var (fileName, expectedExt) in new[]
            {
                ("clean.ps1", ".ps1"),
                ("dev-box.dsc.yaml", ".dsc.yaml"),
                ("UPPER.DSC.YAML", ".dsc.yaml"),
                ("tools.winget", ".winget"),
                ("setup.yaml", ".yaml"),
            })
            {
                var p = Path.Combine(dir, fileName);
                File.WriteAllText(p, $"# {fileName}");
                var validated = Setup.ValidateProvisionFile(p);
                Assert.Equal(Path.GetFullPath(p), validated.FullPath);
                Assert.Equal(expectedExt, validated.Extension);

                var staged = Setup.StageProvisionFile(p, work);
                Assert.Equal(Path.Combine(work, "provision" + expectedExt), staged);
                Assert.Equal($"# {fileName}", File.ReadAllText(staged));
            }

            var original = new[] { "--image", ".\\win.iso", "--provision", ".\\clean.ps1", "--force" };
            var resolved = Setup.WithResolvedPaths(original, ".\\win.iso", @"C:\abs\clean.ps1");
            Assert.Equal(@".\win.iso", original[1]);
            Assert.Equal(@".\clean.ps1", original[3]);
            Assert.Equal(Path.GetFullPath(@".\win.iso"), resolved[1]);
            Assert.Equal(@"C:\abs\clean.ps1", resolved[3]);

            var withProv = Setup.BuildImageArgs(@"C:\work\build-image.ps1", @"C:\iso\win.iso", @"C:\out\img.vhdx", @"C:\work\password.txt", @"C:\work\provision.dsc.yaml", "dev-box.dsc.yaml");
            Assert.Contains("-Provision", withProv);
            Assert.Contains(@"C:\work\provision.dsc.yaml", withProv);
            Assert.Contains("-ProvisionName", withProv);
            Assert.Contains("dev-box.dsc.yaml", withProv);

            var withoutProv = Setup.BuildImageArgs(@"C:\work\build-image.ps1", @"C:\iso\win.iso", @"C:\out\img.vhdx", @"C:\work\password.txt");
            Assert.DoesNotContain("-Provision", withoutProv);
            Assert.DoesNotContain("-ProvisionName", withoutProv);
        }
        finally
        {
            Directory.Delete(dir, true);
            Directory.Delete(work, true);
        }
    }

    [Fact]
    public void SetupValidateProvisionFileRejectsMissingUnsupportedUncDirectoryAndLinks()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-prov-bad-").FullName;
        var work = Directory.CreateTempSubdirectory("vmlab-prov-bad-work-").FullName;
        var targetDir = Path.Combine(dir, "target");
        var juncDir = Path.Combine(dir, "junc");
        var juncNamedPs1 = Path.Combine(dir, "junc.ps1");
        try
        {
            Directory.CreateDirectory(targetDir);
            var targetFile = Path.Combine(targetDir, "real.ps1");
            File.WriteAllText(targetFile, "Write-Output 'ok'");

            // Missing file
            Assert.Throws<FileNotFoundException>(() => Setup.ValidateProvisionFile(Path.Combine(dir, "missing.ps1")));

            // UNC, verbatim (\\?\), and device (\\.\) paths must be rejected before touching the filesystem.
            foreach (var remote in new[]
            {
                @"\\server\share\provision.ps1",
                @"\\?\C:\provision.ps1",
                @"\\?\UNC\server\share\provision.ps1",
                @"\\.\C:\provision.ps1",
                "//server/share/provision.ps1",
            })
            {
                var exUnc = Assert.Throws<ArgumentException>(() => Setup.ValidateProvisionFile(remote));
                Assert.Contains("local file path", exUnc.Message, StringComparison.OrdinalIgnoreCase);
            }

            // Unsupported extensions and malformed names
            foreach (var bad in new[] { "notes.txt", "cfg.yml", "run.bat", "script.ps1.txt", "noext", ".ps1", "foo.txt:bar.ps1" })
            {
                var p = Path.Combine(dir, bad);
                if (!bad.Contains(':')) File.WriteAllText(p, "x");
                Assert.Throws<ArgumentException>(() => Setup.ValidateProvisionFile(p));
            }

            // Directory with valid extension
            var dirAsPs1 = Path.Combine(dir, "folder.ps1");
            Directory.CreateDirectory(dirAsPs1);
            var exDir = Assert.Throws<ArgumentException>(() => Setup.ValidateProvisionFile(dirAsPs1));
            Assert.Contains("directory", exDir.Message, StringComparison.OrdinalIgnoreCase);

            // Directory junctions work without admin rights and exercise both leaf LinkTarget and ancestor LinkTarget checks.
            using (var p1 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncDir}\" \"{targetDir}\"") { CreateNoWindow = true, UseShellExecute = false })!)
            {
                p1.WaitForExit();
                Assert.Equal(0, p1.ExitCode);
            }
            using (var p2 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncNamedPs1}\" \"{targetDir}\"") { CreateNoWindow = true, UseShellExecute = false })!)
            {
                p2.WaitForExit();
                Assert.Equal(0, p2.ExitCode);
            }

            var exLeaf = Assert.Throws<ArgumentException>(() => Setup.ValidateProvisionFile(juncNamedPs1));
            Assert.Contains("link", exLeaf.Message, StringComparison.OrdinalIgnoreCase);

            var viaJunction = Path.Combine(juncDir, "real.ps1");
            var exAncestor = Assert.Throws<ArgumentException>(() => Setup.ValidateProvisionFile(viaJunction));
            Assert.Contains("link", exAncestor.Message, StringComparison.OrdinalIgnoreCase);

            // Handle-verified StageProvisionFile also rejects junction-redirected paths and leaves no staged artifact.
            Assert.Throws<ArgumentException>(() => Setup.StageProvisionFile(viaJunction, work));
            Assert.Empty(Directory.GetFiles(work));
        }
        finally
        {
            if (Directory.Exists(juncDir)) Directory.Delete(juncDir);
            if (Directory.Exists(juncNamedPs1)) Directory.Delete(juncNamedPs1);
            Directory.Delete(dir, true);
            Directory.Delete(work, true);
        }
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

            // M1: Unregistered target file on disk (not in config.json) gets a distinct actionable error naming target.
            var newImg2 = Path.Combine(dir, ".custom.2.tmp.vhdx");
            File.WriteAllText(newImg2, "new-image-bytes-2");
            var cfgWithoutEntry = new Config();
            var ex2 = Assert.Throws<InvalidOperationException>(() =>
                Setup.SwapImage(
                    "custom", newImg2, new ImageInfo { File = "custom.vhdx", Password = "new-pw" },
                    force: false, serviceRunning: true, imagesDir: dir,
                    loadConfig: () => cfgWithoutEntry,
                    updateConfig: change => { change(cfgWithoutEntry); return cfgWithoutEntry; }));
            Assert.Contains("unregistered file already exists", ex2.Message);
            Assert.Contains(target, ex2.Message);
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
    public void SwapImageReplacesReadOnlyImageRemovesUserAndStandbyVmsAndDeletesBackup()
    {
        // L3: Exercise the serviceRunning=false happy path: removes user and standby VMs, clears ReadOnly
        // on the existing base image, swaps the new image into place, updates config, and cleans up .old backup.
        var dir = Directory.CreateTempSubdirectory("vmlab-l3-swap-").FullName;
        try
        {
            var oldTarget = Path.Combine(dir, "default.vhdx");
            var newImg = Path.Combine(dir, ".default.abc.tmp.vhdx");
            File.WriteAllText(oldTarget, "old-readonly-base");
            File.SetAttributes(oldTarget, FileAttributes.ReadOnly);
            File.WriteAllText(newImg, "new-base-bytes");

            var cfg = new Config { DefaultImage = "default" };
            cfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "pw-old" };
            var userVmId = Guid.NewGuid();
            var standbyVmId = Guid.NewGuid();
            var removed = new List<(Guid Id, bool Standby)>();

            Setup.SwapImage(
                "default", newImg, new ImageInfo { File = "default.vhdx", Password = "pw-new" },
                force: true, serviceRunning: false, imagesDir: dir,
                loadConfig: () => cfg,
                updateConfig: change => { change(cfg); return cfg; },
                getVmlabVms: _ => removed.Any(r => r.Id == userVmId) ? [] : [(userVmId, "vm1")],
                getStandbyVms: _ => removed.Any(r => r.Id == standbyVmId) ? [] : [(standbyVmId, "vmlab-standby-1")],
                removeVm: (id, sb) => removed.Add((id, sb)));

            Assert.Equal([(userVmId, false), (standbyVmId, true)], removed);
            Assert.Equal("new-base-bytes", File.ReadAllText(oldTarget));
            Assert.False(File.Exists(oldTarget + ".old"));
            Assert.False(File.Exists(newImg));
            Assert.Equal("pw-new", cfg.Images["default"].Password);
        }
        finally
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task SetupAssertDataDirTrustedRejectsReparsePointsAndSweepHonorsSetupMutex()
    {
        // H1 + M5: AssertDataDirTrusted rejects a directory junction/reparse point before elevated reads/deletes,
        // and SweepOrphanImageTemps deletes read-only .*.tmp.vhdx files only when the setup mutex is free.
        var dir = Directory.CreateTempSubdirectory("vmlab-h1-m5-").FullName;
        try
        {
            var realTarget = Path.Combine(dir, "real");
            var junction = Path.Combine(dir, "junction");
            Directory.CreateDirectory(realTarget);
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{realTarget}\"") { CreateNoWindow = true, UseShellExecute = false })!)
                p.WaitForExit();
            var exLink = Assert.Throws<InvalidOperationException>(() => Setup.AssertDataDirTrusted(junction));
            Assert.Contains("link", exLink.Message);

            // Non-existent dir is trusted (nothing to distrust yet).
            Setup.AssertDataDirTrusted(Path.Combine(dir, "does-not-exist"));

            // M5: SweepOrphanImageTemps skips while setup mutex is held, then cleans read-only .*.tmp.vhdx when free.
            var imgDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imgDir);
            var orphan = Path.Combine(imgDir, ".saved.1234.tmp.vhdx");
            var legit = Path.Combine(imgDir, "default.vhdx");
            File.WriteAllText(orphan, "orphan-tmp");
            File.SetAttributes(orphan, FileAttributes.ReadOnly);
            File.WriteAllText(legit, "legit-base");

            var mutexName = "Local\\vmlab-test-m5-" + Guid.NewGuid().ToString("N");
            var held = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var holder = Task.Run(() =>
            {
                using var m = new Mutex(false, mutexName);
                bool got = m.WaitOne(5000);
                try { held.Set(); release.Wait(10_000); }
                finally { if (got) m.ReleaseMutex(); }
            });
            Assert.True(held.Wait(5000));
            try
            {
                Setup.SweepOrphanImageTemps(imgDir, mutexName);
                Assert.True(File.Exists(orphan), "active setup mutex must prevent sweeping in-flight staging file");
            }
            finally
            {
                release.Set();
                await holder.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Setup.SweepOrphanImageTemps(imgDir, mutexName);
            Assert.False(File.Exists(orphan));
            Assert.True(File.Exists(legit));
        }
        finally
        {
            var junction = Path.Combine(dir, "junction");
            if (Directory.Exists(junction)) try { Directory.Delete(junction, false); } catch { }
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void SetupRepairInterruptedResetsReplaysJournalsFailsClosedAndProtectsNonStandbyNotes()
    {
        // H2 + H3 + H4: RepairInterruptedResets skips PowerShell when no journals exist, recovers a mid-reset VM
        // with standby Notes, refuses to overwrite reassigned non-standby Notes, retains journals on WMI error,
        // and fails closed (throws) when any reset-*.notes journal remains unresolved.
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
                  ([guid]'{{strandedId:D}}')   = [pscustomobject]@{ Id = [guid]'{{strandedId:D}}'; Name = 'my-vm'; Notes = 'vmlab-standby-building;default'; State = 'Off'; OperationalStatus = @('Ok') }
                  ([guid]'{{reassignedId:D}}') = [pscustomobject]@{ Id = [guid]'{{reassignedId:D}}'; Name = 'other-vm'; Notes = 'vmlab;S-1-5-21-2-9999'; State = 'Off'; OperationalStatus = @('Ok') }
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

            // H2: RepairInterruptedResets fails closed when an unresolved journal remains after the script runs.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                Setup.RepairInterruptedResets(dir, (_, _) => "", mutexName, failIfUnresolved: true));
            Assert.Contains("could not finish recovering 1 interrupted VM reset", ex.Message);
            Assert.Contains(Path.GetFileName(jWmiErr), ex.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SetupRemoveVmByIdFailsClosedUsesLiteralPathAndRespectsStandbyFilters()
    {
        // M1 + M6: Verify RemoveVmByIdScript fails closed on wildcard path (clones\..\images\*), deletes vm[1].vhdx
        // via -LiteralPath without touching sibling vm1.vhdx, and with VMLAB_REQ_SB=1 preserves legacy vmlab-standby-*
        // VMs while removing genuine stranded standby VMs. Also verify Setup.UserVmFilter and Setup.StandbyVmFilter.
        var dir = Directory.CreateTempSubdirectory("vmlab-m1-m6-").FullName;
        try
        {
            var clonesDir = Path.Combine(dir, "clones");
            var imagesDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(clonesDir);
            Directory.CreateDirectory(imagesDir);
            var baseImg = Path.Combine(imagesDir, "base.vhdx");
            var bracketClone = Path.Combine(clonesDir, "vm[1].vhdx");
            var siblingClone = Path.Combine(clonesDir, "vm1.vhdx");
            File.WriteAllText(baseImg, "base-image-must-survive");
            File.WriteAllText(bracketClone, "bracket-clone-to-remove");
            File.WriteAllText(siblingClone, "sibling-must-survive");

            var vmId = Guid.NewGuid();
            var wildcardPath = Path.Combine(clonesDir, @"..\images\*");
            var harness = $$"""
                $script:alive = $true
                $script:vm = [pscustomobject]@{ Id = [guid]'{{vmId:D}}'; Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off' }
                function Get-VM { param([guid]$Id, $ErrorAction) if ($script:alive -and $Id -eq $script:vm.Id) { $script:vm } }
                function Get-VMHardDiskDrive {
                  param($VM, $VMSnapshot, $ErrorAction)
                  if ($VM) { @([pscustomobject]@{ Path = '{{wildcardPath}}' }, [pscustomobject]@{ Path = '{{bracketClone}}' }) } else { @() }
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
            Assert.False(File.Exists(bracketClone));
            Assert.True(File.Exists(siblingClone), "-LiteralPath must not expand vm[1].vhdx to delete vm1.vhdx");

            // M6: VMLAB_REQ_SB=1 with parameterized VMLAB_MUTEX + UserVmFilter / StandbyVmFilter checks.
            var legacyId = Guid.NewGuid();
            var strandedId = Guid.NewGuid();
            var mutexName = "Local\\vmlab-test-m6-" + Guid.NewGuid().ToString("N");
            var sbHarness = $$"""
                $script:vms = @{
                  ([guid]'{{legacyId:D}}')   = [pscustomobject]@{ Id = [guid]'{{legacyId:D}}';   Name = 'vmlab-standby-legacy'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off' }
                  ([guid]'{{strandedId:D}}') = [pscustomobject]@{ Id = [guid]'{{strandedId:D}}'; Name = 'vmlab-standby-crash';  Notes = 'vmlab;S-1-5-21-1'; State = 'Saved' }
                }
                function Get-VM { param([guid]$Id, $ErrorAction) if ($Id) { $script:vms[$Id] } else { @($script:vms.Values) } }
                function Get-VMHardDiskDrive { @() }
                function Get-VMSnapshot {
                  param($VM, [string]$Name, $ErrorAction)
                  if ($VM -and $VM.Id -eq [guid]'{{strandedId:D}}') { [pscustomobject]@{ Name = 'vmlab-clean' } } else { @() }
                }
                function Stop-VM { param($VM, [switch]$TurnOff, [switch]$Force, $ErrorAction) $VM.State = 'Off' }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:vms.Remove($VM.Id) }

                $users = @(Get-VM | ? { {{Setup.UserVmFilter}} } | % Name) -join ','
                $sbs   = @(Get-VM | ? { {{Setup.StandbyVmFilter}} } | % Name) -join ','

                $env:VMLAB_VM_ID = '{{legacyId:D}}'
                & ([scriptblock]::Create($env:VMLAB_RM_SCRIPT))
                $legacyKept = $script:vms.ContainsKey([guid]'{{legacyId:D}}')

                $env:VMLAB_VM_ID = '{{strandedId:D}}'
                & ([scriptblock]::Create($env:VMLAB_RM_SCRIPT))
                $strandedGone = -not $script:vms.ContainsKey([guid]'{{strandedId:D}}')

                "users=$users;sbs=$sbs;legacyKept=$legacyKept;strandedGone=$strandedGone"
                """;
            var sbOut = Setup.RunPsWithEnv(sbHarness, new()
            {
                ["VMLAB_REQ_SB"] = "1",
                ["VMLAB_CLONES"] = clonesDir,
                ["VMLAB_MUTEX"] = mutexName,
                ["VMLAB_RM_SCRIPT"] = Setup.RemoveVmByIdScript,
            }).Trim();
            Assert.Equal("users=vmlab-standby-legacy;sbs=vmlab-standby-crash;legacyKept=True;strandedGone=True", sbOut);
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

    [Fact]
    public void WriteJobResultForwardsStdoutStderrAndFlushesWithoutJson()
    {
        // Use non-AutoFlush StreamWriters to verify explicit Flush() even when output has no trailing newline.
        static (int Exit, string Stdout, string Stderr, Exception? Thrown) Capture(JsonObject o, bool json)
        {
            using var outMs = new MemoryStream();
            using var errMs = new MemoryStream();
            using var outW = new StreamWriter(outMs, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = false };
            using var errW = new StreamWriter(errMs, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = false };
            try
            {
                var exit = Cli.WriteJobResult(o, json, outW, errW);
                return (exit, System.Text.Encoding.UTF8.GetString(outMs.ToArray()), System.Text.Encoding.UTF8.GetString(errMs.ToArray()), null);
            }
            catch (Exception ex)
            {
                return (-1, System.Text.Encoding.UTF8.GetString(outMs.ToArray()), System.Text.Encoding.UTF8.GetString(errMs.ToArray()), ex);
            }
        }

        // Stdout without trailing newline is written and flushed verbatim without --json.
        var noNewline = Outcome.From("vm1", R("""{"ok":true,"exit":"0","stdout":"no-newline","stderr":""}"""), null, 600, 0.5);
        var plainNoNl = Capture(noNewline, json: false);
        Assert.Equal(0, plainNoNl.Exit);
        Assert.Equal("no-newline", plainNoNl.Stdout);
        Assert.Equal("", plainNoNl.Stderr);
        var jsonNoNl = Capture(noNewline, json: true);
        Assert.Equal(0, jsonNoNl.Exit);
        Assert.Equal("no-newline", JsonNode.Parse(jsonNoNl.Stdout)!["stdout"]!.GetValue<string>());

        // Stderr-only output goes to stderr without --json (stdout stays empty), while --json embeds it on stdout.
        var errOnly = Outcome.From("vm1", R("""{"ok":true,"exit":"0","stdout":"","stderr":"stderr-only"}"""), null, 600, 0.5);
        var plainErr = Capture(errOnly, json: false);
        Assert.Equal(0, plainErr.Exit);
        Assert.Equal("", plainErr.Stdout);
        Assert.Equal("stderr-only", plainErr.Stderr);
        var jsonErr = Capture(errOnly, json: true);
        Assert.Equal("stderr-only", JsonNode.Parse(jsonErr.Stdout)!["stderr"]!.GetValue<string>());
        Assert.Equal("", jsonErr.Stderr);

        // Non-zero exit preserves both stdout and stderr and returns the script's exit code.
        var failed = Outcome.From("vm1", R("""{"ok":true,"exit":"5","stdout":"out-line\n","stderr":"err-line\n"}"""), null, 600, 1.0);
        var plainFail = Capture(failed, json: false);
        Assert.Equal(5, plainFail.Exit);
        Assert.Equal("out-line\n", plainFail.Stdout);
        Assert.Equal("err-line\n", plainFail.Stderr);

        // Timeout forwards partial stdout/stderr and appends the timeout diagnostic on stderr.
        var timedOut = Outcome.From("vm1", R("""{"ok":true,"exit":"timeout","stdout":"partial-out","stderr":"partial-err"}"""), null, 30, 30.0);
        var plainTmo = Capture(timedOut, json: false);
        Assert.Equal(1, plainTmo.Exit);
        Assert.Equal("partial-out", plainTmo.Stdout);
        Assert.StartsWith("partial-err", plainTmo.Stderr);
        Assert.Contains("timed out after 30 s", plainTmo.Stderr);

        // vm_error and cancelled preserve any partial stdout/stderr before throwing (matching --json).
        var vmErr = Outcome.From("vm1", R("""{"ok":true,"exit":"no result (VM busy?)","stdout":"before-drop","stderr":"err-before-drop"}"""), null, 600, 2.0);
        var plainVmErr = Capture(vmErr, json: false);
        Assert.IsType<InvalidOperationException>(plainVmErr.Thrown);
        Assert.Equal("before-drop", plainVmErr.Stdout);
        Assert.Equal("err-before-drop", plainVmErr.Stderr);

        var cancelled = Outcome.From("vm1", R("""{"ok":false,"error":"cancelled","stdout":"before-cancel","stderr":""}"""), null, 600, 1.0);
        var plainCancel = Capture(cancelled, json: false);
        Assert.IsType<InvalidOperationException>(plainCancel.Thrown);
        Assert.Equal("before-cancel", plainCancel.Stdout);
    }
}
