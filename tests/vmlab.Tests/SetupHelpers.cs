using System.Diagnostics;
using System.Runtime.InteropServices;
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

            var res = Setup.UpgradeService(ops);
            Assert.True(res.StoppedService);
            Assert.True(res.ServiceWasRunning);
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
}
