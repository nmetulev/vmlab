using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

// Focused regression tests for Issue #6: conhost.exe --headless isolation, logon-task migration, and dead-helper fast-fail.
public class GuestHelper
{
    static string GuestInitSnippet()
    {
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        return $"$ast = [Management.Automation.Language.Parser]::ParseFile('{corePath}', [ref]$null, [ref]$null); " +
               $"$assign = $ast.Find({{ param($a) $a -is [Management.Automation.Language.AssignmentStatementAst] -and $a.Left.Extent.Text -eq '$script:GuestClientInit' }}, $true); " +
               $". ([scriptblock]::Create($assign.Right.Expression.Value)); ";
    }

    [Fact]
    public void ScriptsParseCleanlyAndUseHeadlessConhost()
    {
        foreach (var name in new[] { "build-image.ps1", "guest-helper.ps1", "vmlab-core.ps1" })
        {
            var path = Path.Combine(Ps.Scripts, name).Replace("'", "''");
            Assert.Equal("0", Ps.RunCode($"$errs = $null; $null = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$errs); $errs.Count"));
        }

        var buildImage = File.ReadAllText(Path.Combine(Ps.Scripts, "build-image.ps1"));
        Assert.Contains(@"C:\Windows\System32\conhost.exe --headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\vmlab\guest-helper.ps1", buildImage);
        Assert.Contains(@"New-ScheduledTaskAction -Execute 'C:\Windows\System32\conhost.exe' -Argument '--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\vmlab\guest-helper.ps1'", buildImage);
    }

    [Fact]
    public void SyncGuestHelperTaskMigratesAndPreservesRunKeyOnRemoteContinueError()
    {
        var init = GuestInitSnippet();

        // H2 regression test: run under default remote ErrorActionPreference = 'Continue' so a non-terminating
        // Register-ScheduledTask error MUST trigger catch and leave the v0.1.0 Run key intact.
        var failRes = JsonNode.Parse(Ps.RunCode(
            "$ErrorActionPreference = 'Continue'; " + init +
            "$script:runDeleted = $false; " +
            "function Get-ScheduledTask { [CmdletBinding()] param($TaskName) $null }; " +
            "function New-ScheduledTaskAction { [CmdletBinding()] param($Execute, $Argument) [pscustomobject]@{ Execute = $Execute; Arguments = $Argument } }; " +
            "function New-ScheduledTaskTrigger { [CmdletBinding()] param([switch]$AtLogOn, $User) 'trig' }; " +
            "function New-ScheduledTaskPrincipal { [CmdletBinding()] param($UserId, $LogonType, $RunLevel) 'prin' }; " +
            "function New-ScheduledTaskSettingsSet { [CmdletBinding()] param($ExecutionTimeLimit, [switch]$AllowStartIfOnBatteries, [switch]$DontStopIfGoingOnBatteries, $Priority) 'set' }; " +
            "function Register-ScheduledTask { [CmdletBinding()] param($TaskName, $Action, $Trigger, $Principal, $Settings, [switch]$Force) Write-Error 'simulated registration failure' }; " +
            "function Remove-ItemProperty { [CmdletBinding()] param($Path, $Name) if ($Name -eq 'vmlab-guest') { $script:runDeleted = $true } }; " +
            "$r = Sync-GuestHelperTask 'C:\\Windows\\System32\\conhost.exe' '--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\vmlab\\guest-helper.ps1'; " +
            "@{ state = $r.state; changed = $r.changed; runDeleted = $script:runDeleted } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.Equal("Missing", failRes["state"]!.GetValue<string>());
        Assert.False(failRes["changed"]!.GetValue<bool>());
        Assert.False(failRes["runDeleted"]!.GetValue<bool>());

        // Happy-path v0.1.0 migration: missing task registers conhost.exe --headless and removes Run key.
        var createRes = JsonNode.Parse(Ps.RunCode(
            "$ErrorActionPreference = 'Continue'; " + init +
            "$script:runDeleted = $false; $script:regExec = ''; $script:regArgs = ''; " +
            "function Get-ScheduledTask { [CmdletBinding()] param($TaskName) $null }; " +
            "function New-ScheduledTaskAction { [CmdletBinding()] param($Execute, $Argument) [pscustomobject]@{ Execute = $Execute; Arguments = $Argument } }; " +
            "function New-ScheduledTaskTrigger { [CmdletBinding()] param([switch]$AtLogOn, $User) 'trig' }; " +
            "function New-ScheduledTaskPrincipal { [CmdletBinding()] param($UserId, $LogonType, $RunLevel) 'prin' }; " +
            "function New-ScheduledTaskSettingsSet { [CmdletBinding()] param($ExecutionTimeLimit, [switch]$AllowStartIfOnBatteries, [switch]$DontStopIfGoingOnBatteries, $Priority) 'set' }; " +
            "function Register-ScheduledTask { [CmdletBinding()] param($TaskName, $Action, $Trigger, $Principal, $Settings, [switch]$Force) $script:regExec = $Action.Execute; $script:regArgs = $Action.Arguments; [pscustomobject]@{ State = 'Ready'; Actions = @($Action) } }; " +
            "function Remove-ItemProperty { [CmdletBinding()] param($Path, $Name) if ($Name -eq 'vmlab-guest') { $script:runDeleted = $true } }; " +
            "$r = Sync-GuestHelperTask 'C:\\Windows\\System32\\conhost.exe' '--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\vmlab\\guest-helper.ps1'; " +
            "@{ state = $r.state; changed = $r.changed; runDeleted = $script:runDeleted; exec = $script:regExec; args = $script:regArgs } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.Equal("Ready", createRes["state"]!.GetValue<string>());
        Assert.True(createRes["changed"]!.GetValue<bool>());
        Assert.True(createRes["runDeleted"]!.GetValue<bool>());
        Assert.Equal(@"C:\Windows\System32\conhost.exe", createRes["exec"]!.GetValue<string>());
        Assert.Contains("--headless", createRes["args"]!.GetValue<string>());

        // Existing pre-conhost task and multi-action task both migrate; already-migrated task is a no-op.
        var driftRes = JsonNode.Parse(Ps.RunCode(
            "$ErrorActionPreference = 'Stop'; " + init +
            "$script:setCount = 0; " +
            "function New-ScheduledTaskAction { [CmdletBinding()] param($Execute, $Argument) [pscustomobject]@{ Execute = $Execute; Arguments = $Argument } }; " +
            "function Set-ScheduledTask { [CmdletBinding()] param($TaskName, $Action) $script:setCount++ }; " +
            "$exe = 'C:\\Windows\\System32\\conhost.exe'; $arg = '--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\vmlab\\guest-helper.ps1'; " +
            "function Get-ScheduledTask { [CmdletBinding()] param($TaskName) [pscustomobject]@{ State = 'Ready'; Actions = @([pscustomobject]@{ Execute = 'powershell.exe'; Arguments = '-NoProfile -WindowStyle Hidden' }) } }; " +
            "$r1 = Sync-GuestHelperTask $exe $arg; " +
            "function Get-ScheduledTask { [CmdletBinding()] param($TaskName) [pscustomobject]@{ State = 'Ready'; Actions = @([pscustomobject]@{ Execute = $exe; Arguments = $arg }, [pscustomobject]@{ Execute = 'cmd.exe'; Arguments = '/c echo 1' }) } }; " +
            "$r2 = Sync-GuestHelperTask $exe $arg; " +
            "function Get-ScheduledTask { [CmdletBinding()] param($TaskName) [pscustomobject]@{ State = 'Ready'; Actions = @([pscustomobject]@{ Execute = $exe; Arguments = $arg }) } }; " +
            "$r3 = Sync-GuestHelperTask $exe $arg; " +
            "@{ c1 = $r1.changed; c2 = $r2.changed; c3 = $r3.changed; sets = $script:setCount } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.True(driftRes["c1"]!.GetValue<bool>());
        Assert.True(driftRes["c2"]!.GetValue<bool>());
        Assert.False(driftRes["c3"]!.GetValue<bool>());
        Assert.Equal(2, driftRes["sets"]!.GetValue<int>());
    }

    [Fact]
    public void TestHelperHeadlessHostDistinguishesConhostHeadlessFromDirectLaunch()
    {
        var init = GuestInitSnippet();
        var tag = "vmlab-conhost-probe-" + Guid.NewGuid().ToString("N");
        Process? conhost = null;
        Process? direct = null;
        int headlessChildPid = 0;
        try
        {
            conhost = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "conhost.exe"))
            {
                UseShellExecute = true,
                Arguments = $"--headless powershell.exe -NoProfile -Command \"$null = '{tag}'; Start-Sleep -Seconds 30\""
            })!;
            direct = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -Command \"$null = '{tag}-direct'; Start-Sleep -Seconds 30\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            })!;

            var sw = Stopwatch.StartNew();
            while (headlessChildPid == 0 && sw.Elapsed < TimeSpan.FromSeconds(15))
            {
                var found = Ps.RunCode(
                    $"$p = Get-CimInstance Win32_Process -Filter \"Name='powershell.exe'\" | Where-Object {{ $_.ProcessId -ne $PID -and $_.CommandLine -like \"*'{tag}';*\" }} | Select-Object -First 1; " +
                    $"if ($p) {{ [int]$p.ProcessId }} else {{ 0 }}");
                headlessChildPid = int.Parse(found);
                if (headlessChildPid == 0) Thread.Sleep(100);
            }
            Assert.True(headlessChildPid > 0, "headless conhost child powershell.exe did not start within 15s");

            var check = JsonNode.Parse(Ps.RunCode(
                "$ErrorActionPreference = 'Stop'; " + init +
                $"@{{ headless = (Test-HelperHeadlessHost {headlessChildPid}); direct = (Test-HelperHeadlessHost {direct.Id}) }} | ConvertTo-Json -Compress"))!.AsObject();
            Assert.True(check["headless"]!.GetValue<bool>());
            Assert.False(check["direct"]!.GetValue<bool>());
        }
        finally
        {
            if (headlessChildPid > 0) try { Process.GetProcessById(headlessChildPid).Kill(true); } catch { }
            if (conhost is not null) { try { conhost.Kill(true); } catch { } conhost.Dispose(); }
            if (direct is not null) { try { direct.Kill(true); } catch { } direct.Dispose(); }
        }
    }

    [Fact]
    public void TestSavedHelperDeadDetectsExitedAndReplacedProcesses()
    {
        var init = GuestInitSnippet();
        var dir = Directory.CreateTempSubdirectory("vmlab-pid-").FullName;
        try
        {
            var pidFile = Path.Combine(dir, "helper.pid").Replace("'", "''");
            using var shortProc = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"exit 0\"") { UseShellExecute = false, CreateNoWindow = true })!;
            shortProc.WaitForExit(10_000);
            var deadPid = shortProc.Id;

            using var liveProc = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"Start-Sleep 30\"") { UseShellExecute = false, CreateNoWindow = true })!;
            try
            {
                var liveTicks = liveProc.StartTime.ToUniversalTime().Ticks;
                var res = JsonNode.Parse(Ps.RunCode(
                    "$ErrorActionPreference = 'Stop'; " + init +
                    $"$missing = Test-SavedHelperDead '{pidFile}'; " +
                    $"Set-Content -LiteralPath '{pidFile}' '{deadPid};12345' -Encoding ASCII; $exited = Test-SavedHelperDead '{pidFile}'; " +
                    $"Set-Content -LiteralPath '{pidFile}' '{liveProc.Id};{liveTicks}' -Encoding ASCII; $alive = Test-SavedHelperDead '{pidFile}'; " +
                    $"Set-Content -LiteralPath '{pidFile}' '{liveProc.Id};{liveTicks - 1}' -Encoding ASCII; $reused = Test-SavedHelperDead '{pidFile}'; " +
                    "@{ missing = $missing; exited = $exited; alive = $alive; reused = $reused } | ConvertTo-Json -Compress"))!.AsObject();
                Assert.False(res["missing"]!.GetValue<bool>());
                Assert.True(res["exited"]!.GetValue<bool>());
                Assert.False(res["alive"]!.GetValue<bool>());
                Assert.True(res["reused"]!.GetValue<bool>());
            }
            finally
            {
                try { liveProc.Kill(true); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void VerifyHelperPidAcceptsHeadlessConhostCommandLine()
    {
        var init = GuestInitSnippet();
        var res = Ps.RunCode(
            "$ErrorActionPreference = 'Stop'; " + init +
            "$psExe = Join-Path $env:SystemRoot 'System32\\WindowsPowerShell\\v1.0\\powershell.exe'; " +
            "function Test-Path { param($LiteralPath) if ($LiteralPath -eq 'C:\\vmlab\\admin\\helper.pid') { return $false }; Microsoft.PowerShell.Management\\Test-Path -LiteralPath $LiteralPath }; " +
            "function Protect-VmlabAdminDir { }; " +
            "function Set-Content { param($LiteralPath, $Value, $Encoding) }; " +
            "function Get-CimInstance { param($ClassName, $Filter) [pscustomobject]@{ ProcessId = 7777; SessionId = 1; ExecutablePath = $psExe; CommandLine = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\vmlab\\guest-helper.ps1' } }; " +
            "Verify-HelperPid 7777");
        Assert.Equal("True", res);
    }
}
