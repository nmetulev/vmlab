using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace Vmlab.Tests;

public class SetupHelpers
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern nint CommandLineToArgvW(string cmd, out int argc);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint p);

    // How a Windows program reads its command line back into arguments.
    static string[] Parse(string line)
    {
        var p = CommandLineToArgvW("x.exe " + line, out var n);
        try { return Enumerable.Range(1, n - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * IntPtr.Size))!).ToArray(); }
        finally { LocalFree(p); }
    }

    [Theory]
    [InlineData(@"C:\images\")]
    [InlineData(@"C:\My Images\win.iso")]
    [InlineData(@"C:\My Images\")]
    [InlineData(@"say ""hi""")]
    [InlineData(@"a\\""b")]
    [InlineData("")]
    [InlineData("plain")]
    public void QuotedArgumentsComeBackUnchanged(string arg)
    {
        Assert.Equal([arg, "next"], Parse(Setup.Quote(arg) + " next"));
    }

    [Fact]
    public void PathGetsTheFolderOnce()
    {
        const string dir = @"C:\Program Files\vmlab";
        Assert.Equal(@"%SystemRoot%\system32;C:\Program Files\vmlab", Setup.WithDir(@"%SystemRoot%\system32;", dir));
        Assert.Equal(@"%SystemRoot%;C:\Program Files\vmlab\", Setup.WithDir(@"%SystemRoot%;C:\Program Files\vmlab\", dir));
        Assert.Equal(@"%SystemRoot%;C:\x", Setup.WithoutDir(@"%SystemRoot%;C:\Program Files\vmlab;C:\x", dir));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3010, true)]
    [InlineData(1, false)]
    [InlineData(50, false)]
    public void DismSuccessAcceptsZeroAndRebootRequired(int code, bool expected) =>
        Assert.Equal(expected, Setup.IsDismSuccessExitCode(code));

    [Fact]
    public async Task PoisonedPsModulePathFailsWithoutSanitizationAndSucceedsWithVmlabLauncher()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "vmlab-psmod-" + Guid.NewGuid().ToString("N"));
        try
        {
            var modDir = Path.Combine(tmp, "Microsoft.PowerShell.Security");
            Directory.CreateDirectory(modDir);
            File.WriteAllText(
                Path.Combine(modDir, "Microsoft.PowerShell.Security.psd1"),
                "@{ ModuleVersion = '7.0.0.0'; CompatiblePSEditions = @('Core'); PowerShellVersion = '7.0'; CmdletsToExport = @('ConvertTo-SecureString') }");

            var winPsModules = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
            var poisoned = $"{tmp};{winPsModules}";
            const string cmd = "$ErrorActionPreference = 'Stop'; $s = ConvertTo-SecureString 'test' -AsPlainText -Force; Write-Output ($null -ne $s)";

            static ProcessStartInfo MakePs(string script)
            {
                var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-NonInteractive");
                psi.ArgumentList.Add("-Command");
                psi.ArgumentList.Add(script);
                return psi;
            }

            // Without sanitization, Windows PowerShell 5.1 fails trying to autoload the Core-only module.
            var unsanitized = MakePs(cmd);
            unsanitized.Environment["PSModulePath"] = poisoned;
            using (var p = Process.Start(unsanitized)!)
            {
                var errTask = p.StandardError.ReadToEndAsync();
                _ = await p.StandardOutput.ReadToEndAsync();
                var err = await errTask;
                await p.WaitForExitAsync();
                Assert.NotEqual(0, p.ExitCode);
                Assert.Contains("Microsoft.PowerShell.Security", err, StringComparison.OrdinalIgnoreCase);
            }

            // With SanitizePowerShellEnv, powershell.exe rebuilds its clean 5.1 module path and succeeds.
            var sanitized = MakePs(cmd);
            sanitized.Environment["PSModulePath"] = poisoned;
            Setup.SanitizePowerShellEnv(sanitized);
            using (var p = Process.Start(sanitized)!)
            {
                var errTask = p.StandardError.ReadToEndAsync();
                var stdout = (await p.StandardOutput.ReadToEndAsync()).Trim();
                var err = await errTask;
                await p.WaitForExitAsync();
                Assert.True(p.ExitCode == 0, $"expected exit 0, got {p.ExitCode}: {err}");
                Assert.Equal("True", stdout);
            }

            // End-to-end through Setup.RunPsWithEnv: strips PSModulePath while keeping caller env vars.
            var output = Setup.RunPsWithEnv(
                "$ErrorActionPreference = 'Stop'; $s = ConvertTo-SecureString 'test' -AsPlainText -Force; Write-Output \"$($null -ne $s)|$env:VMLAB_KEEP\"",
                new() { ["PSModulePath"] = poisoned, ["VMLAB_KEEP"] = "kept-value" }).Trim();
            Assert.Equal("True|kept-value", output);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("powershell")]
    [InlineData("pwsh.exe")]
    [InlineData("pwsh")]
    [InlineData(@"C:\Program Files\PowerShell\7\pwsh.exe")]
    public void SanitizePowerShellEnvStripsPsModulePathForPowerShellHosts(string exe)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.Environment["psmodulepath"] = @"C:\Program Files\PowerShell\7\Modules";
        psi.Environment["VMLAB_KEEP"] = "keep-me";

        Setup.SanitizePowerShellEnv(psi);

        Assert.False(psi.Environment.ContainsKey("PSModulePath"));
        Assert.Equal("keep-me", psi.Environment["VMLAB_KEEP"]);
    }

    [Fact]
    public void SanitizePowerShellEnvLeavesNonPowerShellProcessesUntouched()
    {
        var psi = new ProcessStartInfo("sc.exe") { UseShellExecute = false };
        psi.Environment["PSModulePath"] = @"C:\custom\modules";
        psi.Environment["VMLAB_KEEP"] = "keep-me";

        Setup.SanitizePowerShellEnv(psi);

        Assert.Equal(@"C:\custom\modules", psi.Environment["PSModulePath"]);
        Assert.Equal("keep-me", psi.Environment["VMLAB_KEEP"]);
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData(@"C:\Program Files\PowerShell\7\pwsh.exe")]
    public void SetupAndWorkerStartInfoStripPsModulePathAndPreserveOtherEnvVars(string shell)
    {
        var setupPsi = Setup.CreateStartInfo(shell, "-NoProfile");
        Assert.False(setupPsi.Environment.ContainsKey("PSModulePath"));
        Assert.False(string.IsNullOrEmpty(setupPsi.Environment["SystemRoot"]));

        var workerPsi = PipeServer.Worker.CreateStartInfo(shell);
        Assert.False(workerPsi.Environment.ContainsKey("PSModulePath"));
        Assert.False(string.IsNullOrEmpty(workerPsi.Environment["SystemRoot"]));

        var psEnvPsi = Setup.CreatePsWithEnvStartInfo("Write-Output ok", new() { ["PSModulePath"] = @"C:\fake", ["VMLAB_TEST"] = "val" });
        Assert.False(psEnvPsi.Environment.ContainsKey("PSModulePath"));
        Assert.Equal("val", psEnvPsi.Environment["VMLAB_TEST"]);
        Assert.False(string.IsNullOrEmpty(psEnvPsi.Environment["SystemRoot"]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3010)]
    public void EnableHyperVReturns3010OnDismSuccess(int dismExitCode)
    {
        var logs = new List<string>();
        var exit = Setup.EnableHyperV(() => dismExitCode, logs.Add);
        Assert.Equal(Setup.ExitRebootRequired, exit);
        Assert.Equal(3010, exit);
        Assert.Contains(logs, l => l.Contains("Restart your PC", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void EnableHyperVThrowsOnDismFailure(int dismExitCode)
    {
        var logs = new List<string>();
        var ex = Assert.Throws<InvalidOperationException>(() => Setup.EnableHyperV(() => dismExitCode, logs.Add));
        Assert.Contains($"({dismExitCode})", ex.Message);
    }

    // Fake service harness that loads the installed vmlab.exe and scripts\vmlab-core.ps1 from disk when started,
    // so rollback tests prove the restored previous version actually starts and answers ping (not just file existence).
    sealed class FakeInstalledService
    {
        public string ProgramDir { get; }
        public string ExePath { get; }
        public string ScriptsDir { get; }
        public bool Exists { get; set; } = true;
        public bool Running { get; private set; }
        public string? RunningVersion { get; private set; }
        public string? RunningCoreScript { get; private set; }
        public int StopCount { get; private set; }
        public int StartCount { get; private set; }
        public Func<string, bool>? FailWaitForRunning { get; set; }
        public Func<string, string?>? OverridePingForVersion { get; set; }

        public FakeInstalledService(string root, string initialVersion)
        {
            ProgramDir = Path.Combine(root, "ProgramFiles", "vmlab");
            ExePath = Path.Combine(ProgramDir, "vmlab.exe");
            ScriptsDir = Path.Combine(ProgramDir, "scripts");
            Directory.CreateDirectory(ScriptsDir);
            File.WriteAllText(ExePath, $"version={initialVersion}");
            File.WriteAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1"), $"core={initialVersion}");
            File.WriteAllText(Path.Combine(ScriptsDir, "guest-helper.ps1"), $"helper={initialVersion}");
            File.WriteAllText(Path.Combine(ScriptsDir, "job-worker.ps1"), $"worker={initialVersion}");
            Start();
        }

        public bool Stop()
        {
            StopCount++;
            Running = false;
            RunningVersion = null;
            RunningCoreScript = null;
            return true;
        }

        public void Start()
        {
            StartCount++;
            if (!File.Exists(ExePath)) return;
            var exeText = File.ReadAllText(ExePath);
            var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
            if (!exeText.StartsWith("version=", StringComparison.Ordinal) || !File.Exists(corePath)) return;
            var ver = exeText["version=".Length..].Trim();
            var coreText = File.ReadAllText(corePath).Trim();
            // Reject mixed exe + scripts versions just like a mismatched deployment would break.
            if (coreText != $"core={ver}") return;
            RunningVersion = ver;
            RunningCoreScript = coreText;
            Running = true;
        }

        public bool WaitForRunning()
        {
            if (!Running || RunningVersion is null) return false;
            if (FailWaitForRunning?.Invoke(RunningVersion) == true)
            {
                Running = false;
                return false;
            }
            return true;
        }

        public string? Ping()
        {
            if (!Running || RunningVersion is null) return null;
            if (OverridePingForVersion is not null) return OverridePingForVersion(RunningVersion);
            return RunningVersion;
        }

        public void AssertHealthyVersion(string expectedVersion)
        {
            Assert.True(Running, "service should be running");
            Assert.Equal(expectedVersion, Ping());
            Assert.Equal($"version={expectedVersion}", File.ReadAllText(ExePath));
            Assert.Equal($"core={expectedVersion}", File.ReadAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1")));
            Assert.Equal($"helper={expectedVersion}", File.ReadAllText(Path.Combine(ScriptsDir, "guest-helper.ps1")));
            Assert.Equal($"worker={expectedVersion}", File.ReadAllText(Path.Combine(ScriptsDir, "job-worker.ps1")));
            AssertNoLeftoverTemps();
        }

        public void AssertNoLeftoverTemps()
        {
            Assert.Equal([ExePath], Directory.GetFiles(ProgramDir));
            Assert.Equal([ScriptsDir], Directory.GetDirectories(ProgramDir));
        }

        public Setup.ServiceUpgradeOps BuildUpgradeOps(
            string newVersion,
            Action<string>? stageExe = null,
            Action<string>? stageScripts = null,
            Action<string, string>? moveFile = null,
            Action<string, string>? moveDir = null) =>
            new(
                ProgramDir: ProgramDir,
                ExePath: ExePath,
                ScriptsDir: ScriptsDir,
                ExpectedVersion: newVersion,
                UpdateExe: true,
                UpdateScripts: true,
                StageExe: stageExe ?? (dst => File.WriteAllText(dst, $"version={newVersion}")),
                StageScripts: stageScripts ?? (dir =>
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "vmlab-core.ps1"), $"core={newVersion}");
                    File.WriteAllText(Path.Combine(dir, "guest-helper.ps1"), $"helper={newVersion}");
                    File.WriteAllText(Path.Combine(dir, "job-worker.ps1"), $"worker={newVersion}");
                }),
                ServiceExists: () => Exists,
                IsServiceRunning: () => Running,
                StopService: Stop,
                CreateService: () => Exists = true,
                StartService: Start,
                WaitForRunning: WaitForRunning,
                PingServiceVersion: Ping,
                DeleteService: () => Exists = false,
                MoveFile: moveFile,
                MoveDirectory: moveDir);
    }

    [Fact]
    public void UpgradeServiceHappyPathSwapsExeAndScriptsVerifiesPingAndDeletesBackups()
    {
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-ok-").FullName;
        try
        {
            var svc = new FakeInstalledService(tmp, "0.6.0");
            bool sawBackupsDuringPing = false;
            var ops = svc.BuildUpgradeOps("0.7.0-rc1") with
            {
                PingServiceVersion = () =>
                {
                    sawBackupsDuringPing =
                        Directory.GetFiles(svc.ProgramDir, "vmlab.exe.*.old").Length == 1 &&
                        Directory.GetDirectories(svc.ProgramDir, "scripts.*.old").Length == 1;
                    return svc.Ping();
                },
            };

            Setup.UpgradeService(ops);
            Assert.True(svc.StopCount >= 1);
            Assert.True(sawBackupsDuringPing, "backups must be retained until versioned ping succeeds");
            svc.AssertHealthyVersion("0.7.0-rc1");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Theory]
    [InlineData("exe")]
    [InlineData("scripts")]
    public void UpgradeServiceStagingFailureLeavesRunningServiceUntouched(string failStage)
    {
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-stage-").FullName;
        try
        {
            var svc = new FakeInstalledService(tmp, "0.6.0");
            var ops = svc.BuildUpgradeOps(
                "0.7.0-rc1",
                stageExe: failStage == "exe"
                    ? dst => { File.WriteAllText(dst, "partial"); throw new IOException("There is not enough space on the disk."); }
                    : null,
                stageScripts: failStage == "scripts"
                    ? dir => { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "vmlab-core.ps1"), "partial"); throw new IOException("There is not enough space on the disk."); }
                    : null);

            var ex = Assert.Throws<IOException>(() => Setup.UpgradeService(ops));
            Assert.Contains("not enough space", ex.Message);
            Assert.Equal(0, svc.StopCount);
            svc.AssertHealthyVersion("0.6.0");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Theory]
    [InlineData("exe")]
    [InlineData("scripts")]
    public void UpgradeServicePublishFailureRestoresPreviousExeAndScriptsAndAnswersPing(string failPublish)
    {
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-pub-").FullName;
        try
        {
            var svc = new FakeInstalledService(tmp, "0.6.0");
            var ops = svc.BuildUpgradeOps(
                "0.7.0-rc1",
                moveFile: failPublish == "exe"
                    ? (src, dst) =>
                    {
                        if (src.EndsWith(".stage", StringComparison.Ordinal))
                            throw new IOException("simulated copy/publish failure for vmlab.exe");
                        File.Move(src, dst);
                    }
                    : null,
                moveDir: failPublish == "scripts"
                    ? (src, dst) =>
                    {
                        if (src.EndsWith(".stage", StringComparison.Ordinal))
                            throw new IOException("simulated copy/publish failure for scripts");
                        Directory.Move(src, dst);
                    }
                    : null);

            var ex = Assert.Throws<InvalidOperationException>(() => Setup.UpgradeService(ops));
            Assert.Contains("simulated copy/publish failure", ex.Message);
            Assert.Contains("Restored the previous vmlab service", ex.Message);
            Assert.True(svc.StopCount >= 1);
            svc.AssertHealthyVersion("0.6.0");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Theory]
    [InlineData("start-timeout")]
    [InlineData("ping-null")]
    [InlineData("ping-wrong-version")]
    public void UpgradeServiceStartupOrPingFailureRestoresPreviousVersionAndAnswersPing(string failureMode)
    {
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-start-").FullName;
        try
        {
            var svc = new FakeInstalledService(tmp, "0.6.0");
            if (failureMode == "start-timeout")
                svc.FailWaitForRunning = ver => ver == "0.7.0-rc1";
            else if (failureMode == "ping-null")
                svc.OverridePingForVersion = ver => ver == "0.7.0-rc1" ? null : ver;
            else if (failureMode == "ping-wrong-version")
                svc.OverridePingForVersion = ver => ver == "0.7.0-rc1" ? "0.6.9-stale" : ver;

            var ops = svc.BuildUpgradeOps("0.7.0-rc1");

            var ex = Assert.Throws<InvalidOperationException>(() => Setup.UpgradeService(ops));
            Assert.Contains("Restored the previous vmlab service", ex.Message);
            svc.AssertHealthyVersion("0.6.0");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void WaitForServicePingRetriesUntilReadyAndFailsFastWhenStopped()
    {
        int attempts = 0;
        var ver = Setup.WaitForServicePing(
            pingOnce: () => ++attempts < 3 ? throw new TimeoutException("starting") : "0.7.0-rc1",
            isServiceRunning: () => true,
            timeout: TimeSpan.FromSeconds(5),
            pollMs: 10);
        Assert.Equal("0.7.0-rc1", ver);
        Assert.Equal(3, attempts);

        int stoppedAttempts = 0;
        var failed = Setup.WaitForServicePing(
            pingOnce: () => { stoppedAttempts++; return null; },
            isServiceRunning: () => false,
            timeout: TimeSpan.FromSeconds(5),
            pollMs: 10);
        Assert.Null(failed);
        Assert.Equal(1, stoppedAttempts);
    }

    [Fact]
    public void UpgradeServiceFreshInstallPingFailureCleansUpAndRetryStillVerifiesPing()
    {
        // H1 + M1 regression: a failed fresh-install ping must stop and delete the newly created service and remove
        // placed files, a retry with an orphaned stopped service must never falsely claim "Restored the previous vmlab service.",
        // and a no-swap retry against an unverified running service must still run PingServiceVersion.
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-fresh-").FullName;
        try
        {
            var svc = new FakeInstalledService(tmp, "0.6.0");
            svc.Stop();
            File.Delete(svc.ExePath);
            Directory.Delete(svc.ScriptsDir, recursive: true);
            svc.Exists = false;
            svc.OverridePingForVersion = _ => null;

            var ops = svc.BuildUpgradeOps("0.7.0-rc1");
            var ex = Assert.Throws<InvalidOperationException>(() => Setup.UpgradeService(ops));
            Assert.Contains("did not respond to ping", ex.Message);
            Assert.DoesNotContain("Restored the previous", ex.Message);
            Assert.False(svc.Running, "failed fresh install must stop the unverified service");
            Assert.False(svc.Exists, "failed fresh install must delete the newly created SCM service");
            Assert.False(File.Exists(svc.ExePath), "failed fresh install must clean up placed exe");
            Assert.False(Directory.Exists(svc.ScriptsDir), "failed fresh install must clean up placed scripts");

            // Orphaned stopped SCM entry with no previous exe/scripts: a failed retry must not claim previous service was restored.
            svc.Exists = true;
            var exOrphan = Assert.Throws<InvalidOperationException>(() => Setup.UpgradeService(ops));
            Assert.DoesNotContain("Restored the previous", exOrphan.Message);
            Assert.False(File.Exists(svc.ExePath));
            Assert.False(Directory.Exists(svc.ScriptsDir));

            // Even if files + running service already exist (no-swap retry), ping verification MUST still run.
            var svc2 = new FakeInstalledService(tmp + "-retry", "0.7.0-rc1");
            svc2.OverridePingForVersion = _ => null;
            var retryOps = svc2.BuildUpgradeOps("0.7.0-rc1") with { UpdateExe = false, UpdateScripts = false };
            var retryEx = Assert.Throws<InvalidOperationException>(() => Setup.UpgradeService(retryOps));
            Assert.Contains("did not respond to ping", retryEx.Message);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
            try { Directory.Delete(tmp + "-retry", true); } catch { }
        }
    }

    [Fact]
    public void UpgradeServiceRollbackDoesNotTouchFilesWhenRollbackStopFails()
    {
        // Round-2 H1 regression: if StopService() fails during rollback, rollback MUST leave live exe, scripts,
        // and *.old backups untouched rather than mutating files underneath a still-running service.
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-r2h1-").FullName;
        try
        {
            var svc = new FakeInstalledService(tmp, "0.6.0");
            svc.OverridePingForVersion = ver => ver == "0.7.0-rc1" ? null : ver;
            int stopCalls = 0;
            var ops = svc.BuildUpgradeOps("0.7.0-rc1") with
            {
                StopService = () => ++stopCalls == 1 ? svc.Stop() : false,
            };

            var ex = Assert.Throws<InvalidOperationException>(() => Setup.UpgradeService(ops));
            Assert.Contains("could not stop failed service before rollback", ex.Message);
            Assert.Equal("version=0.7.0-rc1", File.ReadAllText(svc.ExePath));
            Assert.Equal("core=0.7.0-rc1", File.ReadAllText(Path.Combine(svc.ScriptsDir, "vmlab-core.ps1")));
            Assert.Single(Directory.GetFiles(svc.ProgramDir, "vmlab.exe.*.old"));
            Assert.Single(Directory.GetDirectories(svc.ProgramDir, "scripts.*.old"));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void UpgradeServicePostPingCleanupFailureDoesNotRollBackVerifiedService()
    {
        // Round-2 H2 regression: once versioned ping passes (commit point), a failure during post-ping backup sweep
        // must NOT roll back or delete the verified running service.
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-r2h2-").FullName;
        try
        {
            var svc = new FakeInstalledService(tmp, "0.6.0");
            var logs = new List<string>();
            var ops = svc.BuildUpgradeOps("0.7.0-rc1") with
            {
                SweepBackups = _ => throw new IOException("simulated transient AV lock during post-commit sweep"),
                Log = logs.Add,
            };

            Setup.UpgradeService(ops);
            Assert.Contains(logs, l => l.Contains("post-upgrade backup cleanup failed", StringComparison.OrdinalIgnoreCase));
            svc.AssertHealthyVersion("0.7.0-rc1");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void UpgradeServiceRollbackDoesNotRestartServiceWhenRestoreFails()
    {
        // H2 regression: if restoring backup scripts fails, rollback MUST NOT call StartService (avoids mixed versions).
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-h2-").FullName;
        try
        {
            var svc = new FakeInstalledService(tmp, "0.6.0");
            svc.FailWaitForRunning = ver => ver == "0.7.0-rc1";
            int startsBeforeUpgrade = svc.StartCount;

            var ops = svc.BuildUpgradeOps(
                "0.7.0-rc1",
                moveDir: (src, dst) =>
                {
                    if (src.Contains(".old", StringComparison.Ordinal))
                        throw new IOException("simulated restore failure for scripts");
                    Directory.Move(src, dst);
                });

            var ex = Assert.Throws<InvalidOperationException>(() => Setup.UpgradeService(ops));
            Assert.Contains("rollback also failed", ex.Message);
            Assert.Contains("restoring scripts", ex.Message);
            // Only the failed v2 start should have occurred; rollback must NOT restart a half-restored service.
            Assert.Equal(startsBeforeUpgrade + 1, svc.StartCount);
            Assert.False(svc.Running);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void UpgradeServicePreservesPriorOldBackupsUntilVersionedPingSucceeds()
    {
        // M1 regression: pre-existing *.old recovery backups must survive a failed staging attempt and only be swept after ping succeeds.
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-m1-").FullName;
        try
        {
            var svc = new FakeInstalledService(tmp, "0.6.0");
            var priorOldExe = Path.Combine(svc.ProgramDir, "vmlab.exe.deadbeef.old");
            var priorOldScripts = Path.Combine(svc.ProgramDir, "scripts.deadbeef.old");
            var staleStage = Path.Combine(svc.ProgramDir, "vmlab.exe.11111111.stage");
            File.WriteAllText(priorOldExe, "recovery-exe");
            Directory.CreateDirectory(priorOldScripts);
            File.WriteAllText(Path.Combine(priorOldScripts, "vmlab-core.ps1"), "recovery-core");
            File.WriteAllText(staleStage, "stale-stage");

            var failOps = svc.BuildUpgradeOps("0.7.0-rc1", stageExe: _ => throw new IOException("disk full"));
            Assert.Throws<IOException>(() => Setup.UpgradeService(failOps));

            Assert.False(File.Exists(staleStage), "stale *.stage should be swept before staging");
            Assert.True(File.Exists(priorOldExe), "prior *.old exe backup must be preserved when staging fails");
            Assert.True(Directory.Exists(priorOldScripts), "prior *.old scripts backup must be preserved when staging fails");

            // After a successful upgrade + versioned ping, prior *.old backups are swept cleanly.
            Setup.UpgradeService(svc.BuildUpgradeOps("0.7.0-rc1"));
            svc.AssertHealthyVersion("0.7.0-rc1");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void UpgradeServiceHandlesLockedFailedExeScriptsOnlySwapNoOpAndStopFailure()
    {
        // M4 coverage: locked-file .failed move-aside, scripts-only swap, no-op running/stopped, and StopService returning false.
        var tmp = Directory.CreateTempSubdirectory("vmlab-upg-m4-").FullName;
        try
        {
            // 1. Standalone running-exe (SEC_IMAGE) lock during rollback triggers .failed move-aside fallback and still restores v1.
            var svc1 = new FakeInstalledService(Path.Combine(tmp, "c1"), "0.6.0");
            var waiterSrc = Path.Combine(tmp, "Waiter.cs");
            var waiterExe = Path.Combine(tmp, "waiter.exe");
            File.WriteAllText(waiterSrc, "using System; class Waiter { static int Main() { Console.WriteLine(\"@ready\"); Console.Out.Flush(); Console.In.ReadLine(); return 0; } }");
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var csc = new[] { "FrameworkArm64", "Framework64", "Framework" }
                .Select(f => Path.Combine(winDir, "Microsoft.NET", f, @"v4.0.30319\csc.exe"))
                .FirstOrDefault(File.Exists);
            Assert.False(string.IsNullOrEmpty(csc), "Could not locate inbox .NET Framework csc.exe");
            using (var cp = Process.Start(new ProcessStartInfo(csc!, $"/nologo /t:exe /out:\"{waiterExe}\" \"{waiterSrc}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
            {
                var cOut = cp.StandardOutput.ReadToEnd();
                var cErr = cp.StandardError.ReadToEnd();
                cp.WaitForExit(15_000);
                Assert.True(cp.ExitCode == 0, $"csc failed ({cp.ExitCode}): {cOut} {cErr}");
            }
            Process? runningNewExe = null;
            try
            {
                var ops1 = svc1.BuildUpgradeOps(
                    "0.7.0-rc1",
                    stageExe: dst => File.Copy(waiterExe, dst, overwrite: true)) with
                {
                    StartService = () =>
                    {
                        // On v2 (standalone PE binary), launch and wait for @ready so Windows holds a live SEC_IMAGE lock.
                        if (new FileInfo(svc1.ExePath).Length > 1024)
                        {
                            runningNewExe = Process.Start(new ProcessStartInfo(svc1.ExePath)
                            {
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                RedirectStandardInput = true,
                                RedirectStandardOutput = true,
                                RedirectStandardError = true,
                            })!;
                            Assert.Equal("@ready", runningNewExe.StandardOutput.ReadLine());
                            return;
                        }
                        svc1.Start();
                    },
                    WaitForRunning = () => runningNewExe is { HasExited: false } || svc1.WaitForRunning(),
                    PingServiceVersion = () => runningNewExe is not null && !File.ReadAllText(svc1.ExePath).StartsWith("version=", StringComparison.Ordinal) ? null : svc1.Ping(),
                };
                var ex1 = Assert.Throws<InvalidOperationException>(() => Setup.UpgradeService(ops1));
                Assert.Contains("Restored the previous vmlab service", ex1.Message);
                Assert.NotNull(runningNewExe);
                Assert.False(runningNewExe!.HasExited, "standalone PE process must remain running across rollback so SEC_IMAGE lock was truly exercised");
                Assert.Equal("0.6.0", svc1.Ping());
                Assert.Equal("version=0.6.0", File.ReadAllText(svc1.ExePath));
                Assert.NotEmpty(Directory.GetFiles(svc1.ProgramDir, "vmlab.exe.*.failed"));
            }
            finally
            {
                if (runningNewExe is not null)
                {
                    try { if (!runningNewExe.HasExited) runningNewExe.Kill(true); } catch { }
                    try { runningNewExe.WaitForExit(5000); } catch { }
                    runningNewExe.Dispose();
                }
            }

            // 2. Scripts-only swap (UpdateExe = false, UpdateScripts = true) upgrades scripts cleanly without replacing exe.
            var svc2 = new FakeInstalledService(Path.Combine(tmp, "c2"), "0.6.0");
            int svc2StopsBefore = svc2.StopCount;
            var scriptsOnlyOps = svc2.BuildUpgradeOps(
                "0.6.0",
                stageScripts: dir =>
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "vmlab-core.ps1"), "core=0.6.0");
                    File.WriteAllText(Path.Combine(dir, "guest-helper.ps1"), "helper=patched");
                    File.WriteAllText(Path.Combine(dir, "job-worker.ps1"), "worker=patched");
                }) with { UpdateExe = false, UpdateScripts = true };
            Setup.UpgradeService(scriptsOnlyOps);
            Assert.Equal(svc2StopsBefore + 1, svc2.StopCount);
            Assert.Equal("helper=patched", File.ReadAllText(Path.Combine(svc2.ScriptsDir, "guest-helper.ps1")));
            Assert.Equal("0.6.0", svc2.Ping());
            svc2.AssertNoLeftoverTemps();

            // 3. No-op when running (doesn't stop) vs no-op when stopped (starts and pings).
            var svc3 = new FakeInstalledService(Path.Combine(tmp, "c3"), "0.7.0-rc1");
            int stopsBefore = svc3.StopCount;
            Setup.UpgradeService(svc3.BuildUpgradeOps("0.7.0-rc1") with { UpdateExe = false, UpdateScripts = false });
            Assert.Equal(stopsBefore, svc3.StopCount);

            svc3.Stop();
            Setup.UpgradeService(svc3.BuildUpgradeOps("0.7.0-rc1") with { UpdateExe = false, UpdateScripts = false });
            Assert.True(svc3.Running);
            Assert.Equal("0.7.0-rc1", svc3.Ping());

            // 4. StopService returning false aborts cleanly and cleans staging temps.
            var svc4 = new FakeInstalledService(Path.Combine(tmp, "c4"), "0.6.0");
            var stopFailOps = svc4.BuildUpgradeOps("0.7.0-rc1") with { StopService = () => false };
            var ex4 = Assert.Throws<InvalidOperationException>(() => Setup.UpgradeService(stopFailOps));
            Assert.Contains("didn't stop", ex4.Message);
            svc4.AssertHealthyVersion("0.6.0");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void OpenPinnedExecutablePinsFileAndScriptsUpToDateAndTryDeleteDirHandleJunctions()
    {
        // M2 + L1 + L3 coverage: pinned executable stream blocks rename/write, ExtractScripts/ScriptsUpToDate match,
        // and TryDeleteDir removes a nested junction without touching target files.
        var tmp = Directory.CreateTempSubdirectory("vmlab-helpers-").FullName;
        try
        {
            // M2: OpenPinnedExecutable + SameFile + CopyStreamToFile
            var srcBin = Path.Combine(tmp, "vmlab-src.exe");
            var dstBin = Path.Combine(tmp, "vmlab-dst.exe");
            File.WriteAllText(srcBin, "pinned-binary-payload");
            using (var pinned = Setup.OpenPinnedExecutable(srcBin))
            {
                Assert.True(Setup.SameFile(pinned, srcBin));
                Assert.False(Setup.SameFile(pinned, dstBin));
                // Concurrent rename must be blocked while the pinned handle (FileShare.Read only) is held.
                Assert.Throws<IOException>(() => File.Move(srcBin, Path.Combine(tmp, "renamed.exe")));
                Setup.CopyStreamToFile(pinned, dstBin);
                Assert.True(Setup.SameFile(pinned, dstBin));
            }

            // Also verify CurrentProcessImagePath matches the mapped image and rejects an unrelated file under verifyMappedImage.
            var currentExe = Setup.CurrentProcessImagePath();
            Assert.True(File.Exists(currentExe));
            using (var selfPinned = Setup.OpenPinnedExecutable(currentExe, verifyMappedImage: true))
                Assert.True(selfPinned.Length > 0);
            var mismatchEx = Assert.Throws<InvalidOperationException>(() => Setup.OpenPinnedExecutable(srcBin, verifyMappedImage: true));
            Assert.Contains("no longer matches the running vmlab image", mismatchEx.Message);

            // L3: ExtractScripts + ScriptsUpToDate
            var scriptsDir = Path.Combine(tmp, "scripts");
            Assert.False(Setup.ScriptsUpToDate(scriptsDir));
            Setup.ExtractScripts(scriptsDir);
            Assert.True(File.Exists(Path.Combine(scriptsDir, "provision.ps1")));
            Assert.True(Setup.ScriptsUpToDate(scriptsDir));
            File.WriteAllText(Path.Combine(scriptsDir, "job-worker.ps1"), "tampered");
            Assert.False(Setup.ScriptsUpToDate(scriptsDir));

            // L1: TryDeleteDir with read-only file AND a nested directory junction must NOT delete target files.
            var victimTarget = Path.Combine(tmp, "victim-target");
            Directory.CreateDirectory(victimTarget);
            var victimFile = Path.Combine(victimTarget, "keep.txt");
            File.WriteAllText(victimFile, "must-survive");
            File.SetAttributes(victimFile, FileAttributes.ReadOnly);

            var deleteRoot = Path.Combine(tmp, "to-delete");
            Directory.CreateDirectory(deleteRoot);
            var roFile = Path.Combine(deleteRoot, "readonly.txt");
            File.WriteAllText(roFile, "removable");
            File.SetAttributes(roFile, FileAttributes.ReadOnly);
            var junctionPath = Path.Combine(deleteRoot, "linked-dir");
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{victimTarget}\"") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                mk.WaitForExit(10_000);
                Assert.Equal(0, mk.ExitCode);
            }

            Assert.True(Setup.TryDeleteDir(deleteRoot));
            Assert.False(Directory.Exists(deleteRoot));
            Assert.True(File.Exists(victimFile), "junction target file must never be deleted");
            Assert.True(File.GetAttributes(victimFile).HasFlag(FileAttributes.ReadOnly), "junction target attributes must not be modified");
            File.SetAttributes(victimFile, FileAttributes.Normal);

            // Root reparse point is refused by TryDeleteDir.
            var rootJunction = Path.Combine(tmp, "root-junction");
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{rootJunction}\" \"{victimTarget}\"") { UseShellExecute = false, CreateNoWindow = true })!)
            {
                mk.WaitForExit(10_000);
                Assert.Equal(0, mk.ExitCode);
            }
            Assert.False(Setup.TryDeleteDir(rootJunction));
            Assert.True(Directory.Exists(rootJunction));
            Assert.True(File.Exists(victimFile));
            Directory.Delete(rootJunction, false);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void ResolveTargetSidPrefersExplicitUserOverImplicitUserSidAndCurrentUser()
    {
        const string callerSid = "S-1-5-21-100-200-300-1001";
        const string currentSid = "S-1-5-21-100-200-300-500";
        const string targetSid = "S-1-5-21-100-200-300-1002";

        // Explicit --user always wins even when UAC elevation also supplied --user-sid.
        string? translated = null;
        var resolvedBoth = Setup.ResolveTargetSid(
            @"CONTOSO\bob",
            callerSid,
            account => { translated = account; return targetSid; },
            () => currentSid);
        Assert.Equal(targetSid, resolvedBoth);
        Assert.Equal(@"CONTOSO\bob", translated);

        // Explicit --user without --user-sid translates the account.
        var resolvedUserOnly = Setup.ResolveTargetSid(
            @"CONTOSO\bob",
            null,
            _ => targetSid,
            () => currentSid);
        Assert.Equal(targetSid, resolvedUserOnly);

        // Implicit --user-sid (no --user) keeps and canonicalizes the original non-admin caller SID.
        var resolvedUserSidOnly = Setup.ResolveTargetSid(
            null,
            $" {callerSid.ToLowerInvariant()} ",
            _ => throw new InvalidOperationException("should not translate"),
            () => currentSid);
        Assert.Equal(callerSid, resolvedUserSidOnly);

        // Invalid --user-sid throws ArgumentException instead of entering config.json.
        foreach (var badSid in new[] { "not-a-sid", "", "   ", "S-1-5-evil" })
        {
            var ex = Assert.Throws<ArgumentException>(() => Setup.ResolveTargetSid(
                null,
                badSid,
                _ => throw new InvalidOperationException("should not translate"),
                () => currentSid));
            Assert.Contains("--user-sid", ex.Message);
        }

        // Neither --user nor --user-sid falls back to the current elevated user.
        var resolvedCurrent = Setup.ResolveTargetSid(
            null,
            null,
            _ => throw new InvalidOperationException("should not translate"),
            () => currentSid);
        Assert.Equal(currentSid, resolvedCurrent);
    }

    [Fact]
    public void BuildLogsDirectorySecurityGrantsSystemAdminsFullControlAndAllowedSidsReadExecute()
    {
        const string alice = "S-1-5-21-100-200-300-1001";
        const string bob = "S-1-5-21-100-200-300-1002";

        var acl = Setup.BuildLogsDirectorySecurity([alice, "not-a-sid", $" {bob.ToLowerInvariant()} "]);
        Assert.True(acl.AreAccessRulesProtected);
        Assert.Equal(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            acl.GetOwner(typeof(SecurityIdentifier)));

        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

        Assert.Equal(4, rules.Length);
        const InheritanceFlags oiCi = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        Assert.Contains(rules, r =>
            r.IdentityReference.Value == "S-1-5-18"
            && r.FileSystemRights == FileSystemRights.FullControl
            && r.InheritanceFlags == oiCi
            && r.AccessControlType == AccessControlType.Allow);
        Assert.Contains(rules, r =>
            r.IdentityReference.Value == "S-1-5-32-544"
            && r.FileSystemRights == FileSystemRights.FullControl
            && r.InheritanceFlags == oiCi
            && r.AccessControlType == AccessControlType.Allow);
        Assert.Contains(rules, r =>
            r.IdentityReference.Value == alice
            && r.FileSystemRights == (FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize)
            && r.InheritanceFlags == oiCi
            && r.AccessControlType == AccessControlType.Allow);
        Assert.Contains(rules, r =>
            r.IdentityReference.Value == bob
            && r.FileSystemRights == (FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize)
            && r.InheritanceFlags == oiCi
            && r.AccessControlType == AccessControlType.Allow);
    }

    [Fact]
    public void MergeAllowedSidsPreservesEarlierUsersAndDeduplicates()
    {
        const string alice = "S-1-5-21-100-200-300-1001";
        const string bob = "S-1-5-21-100-200-300-1002";

        Assert.Equal([alice], Setup.MergeAllowedSids(null, alice));
        Assert.Equal([alice, bob], Setup.MergeAllowedSids([alice], bob));
        Assert.Equal([alice, bob], Setup.MergeAllowedSids([alice, bob, "  "], alice.ToLowerInvariant()));

        Assert.True(Setup.TryNormalizeSid($" {alice} ", out var normalized));
        Assert.Equal(alice, normalized);
        Assert.False(Setup.TryNormalizeSid("not-a-sid", out _));
        Assert.False(Setup.TryNormalizeSid("", out _));
    }

    [Fact]
    public void AccessEnabledMessagePrefersResolvedNameThenRequestedUserThenSid()
    {
        const string sid = "S-1-5-21-100-200-300-1001";

        Assert.Equal(
            @"Non-admin access is enabled for MYPC\alice.",
            Setup.AccessEnabledMessage(sid, "alice", _ => @"MYPC\alice"));
        Assert.Equal(
            @"Non-admin access is enabled for CONTOSO\bob.",
            Setup.AccessEnabledMessage(sid, @"CONTOSO\bob", _ => null));
        Assert.Equal(
            $"Non-admin access is enabled for {sid}.",
            Setup.AccessEnabledMessage(sid, null, _ => throw new InvalidOperationException("offline")));
    }

    [Theory]
    [InlineData(0x80000017u, true)]   // IO_REPARSE_TAG_WOF (CompactOS)
    [InlineData(0x9000001Au, true)]   // IO_REPARSE_TAG_CLOUD
    [InlineData(0x9000101Au, true)]   // IO_REPARSE_TAG_CLOUD_1
    [InlineData(0x9000F01Au, true)]   // IO_REPARSE_TAG_CLOUD_F
    [InlineData(0x8000001Bu, false)]  // IO_REPARSE_TAG_APPEXECLINK
    [InlineData(0xA000000Cu, false)]  // IO_REPARSE_TAG_SYMLINK
    [InlineData(0xA0000003u, false)]  // IO_REPARSE_TAG_MOUNT_POINT (junction)
    [InlineData(0x00000000u, false)]
    [InlineData(0x80000000u, false)]
    public void IsBenignFileReparseTagAllowsOnlyWofAndCloudTags(uint tag, bool expected)
    {
        Assert.Equal(expected, Setup.IsBenignFileReparseTag(tag));
    }

    [Fact]
    public void StripLegacyNonSlashProgramPathIsWindowsHomeAndProbeHyperVHostWorkCleanly()
    {
        const string prog = @"C:\Program Files\vmlab";
        Assert.Equal(
            @"C:\Windows\System32;C:\Program Files\vmlab\",
            Setup.StripLegacyNonSlashProgramPath(@"C:\Windows\System32;C:\Program Files\vmlab;C:\Program Files\vmlab\", prog));
        // When the trailing-backslash MSI entry is absent, leave existing non-slash entry untouched.
        Assert.Equal(
            @"C:\Windows\System32;C:\Program Files\vmlab",
            Setup.StripLegacyNonSlashProgramPath(@"C:\Windows\System32;C:\Program Files\vmlab", prog));

        Assert.True(Setup.IsWindowsHome(() => "Core"));
        Assert.True(Setup.IsWindowsHome(() => "CoreSingleLanguage"));
        Assert.False(Setup.IsWindowsHome(() => "Professional"));
        Assert.False(Setup.IsWindowsHome(() => "Enterprise"));
        Assert.False(Setup.IsWindowsHome(() => null));

        Assert.Equal((true, true), Setup.ProbeHyperVHost(() => "True True"));
        Assert.Equal((true, false), Setup.ProbeHyperVHost(() => "True False"));
        Assert.Equal((false, false), Setup.ProbeHyperVHost(() => "False False"));
        Assert.Equal((false, false), Setup.ProbeHyperVHost(() => ""));
    }
}
