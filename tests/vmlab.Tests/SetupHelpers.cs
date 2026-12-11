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
}
