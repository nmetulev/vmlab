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
    public void WithoutDirRemovesMatchingFolder()
    {
        const string dir = @"C:\Program Files\vmlab";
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
    public void TryDeleteDirAndSweepProgramTempsHandleBackupsAndJunctions()
    {
        var tmp = Directory.CreateTempSubdirectory("vmlab-helpers-").FullName;
        try
        {
            // TryDeleteDir with read-only file AND a nested directory junction must NOT delete target files.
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

            // M6: SweepProgramTemps removes vmlab.exe.*.old, scripts.*.old, and scripts\vmlab-ui.exe.*.old while preserving live files.
            var progDir = Path.Combine(tmp, "Program Files", "vmlab");
            var scriptsDir = Path.Combine(progDir, "scripts");
            var oldScriptsDir = Path.Combine(progDir, "scripts.{11111111-2222-3333-4444-555555555555}.old");
            Directory.CreateDirectory(scriptsDir);
            Directory.CreateDirectory(oldScriptsDir);
            File.WriteAllText(Path.Combine(progDir, "vmlab.exe"), "live-exe");
            File.WriteAllText(Path.Combine(progDir, "vmlab.exe.{11111111-2222-3333-4444-555555555555}.old"), "old-exe");
            File.WriteAllText(Path.Combine(scriptsDir, "vmlab-ui.exe"), "live-ui");
            File.WriteAllText(Path.Combine(scriptsDir, "vmlab-ui.exe.123.old"), "old-ui");
            File.WriteAllText(Path.Combine(oldScriptsDir, "vmlab-core.ps1"), "old-script");

            Setup.SweepProgramTemps(progDir, includeOldBackups: false);
            Assert.True(File.Exists(Path.Combine(progDir, "vmlab.exe.{11111111-2222-3333-4444-555555555555}.old")));
            Assert.True(Directory.Exists(oldScriptsDir));

            Setup.SweepProgramTemps(progDir, includeOldBackups: true);
            Assert.True(File.Exists(Path.Combine(progDir, "vmlab.exe")));
            Assert.True(File.Exists(Path.Combine(scriptsDir, "vmlab-ui.exe")));
            Assert.False(File.Exists(Path.Combine(progDir, "vmlab.exe.{11111111-2222-3333-4444-555555555555}.old")));
            Assert.False(File.Exists(Path.Combine(scriptsDir, "vmlab-ui.exe.123.old")));
            Assert.False(Directory.Exists(oldScriptsDir));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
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
