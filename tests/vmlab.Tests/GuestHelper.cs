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
        foreach (var name in new[] { "build-image.ps1", "guest-helper.ps1", "job-worker.ps1", "vmlab-core.ps1" })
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

    [Fact]
    public void DesktopSparePoolMaintainsExactlyOneIdleSpareAndRefills()
    {
        var helperPath = Path.Combine(Ps.Scripts, "guest-helper.ps1").Replace("'", "''");
        var workerPath = Path.Combine(Ps.Scripts, "job-worker.ps1").Replace("'", "''");
        var dir = Directory.CreateTempSubdirectory("vmlab-spare-").FullName;
        try
        {
            var jobScript = Path.Combine(dir, "job.ps1").Replace("'", "''");
            File.WriteAllText(Path.Combine(dir, "job.ps1"), "[Console]::WriteLine('from-warm-spare'); exit 0");

            var json = Ps.RunCode($$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{helperPath}}', [ref]$null, [ref]$null)
                $ensureCalls = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] -and $a.GetCommandName() -eq 'Ensure-Spares' }, $true))
                $callCounts = @($ensureCalls | ForEach-Object { if ($_.CommandElements.Count -gt 1) { [int]$_.CommandElements[1].Extent.Text } else { -1 } })

                foreach ($fn in 'Start-SpareWorker', 'Ensure-Spares', 'Take-SpareWorker', 'Stop-AllSpares') {
                  $def = $ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true)
                  . ([scriptblock]::Create($def.Extent.Text))
                }

                $script:workerPath = '{{workerPath}}'
                $script:spares = New-Object System.Collections.Generic.Queue[hashtable]
                $picked = $null
                try {
                  Ensure-Spares
                  $afterInit = $script:spares.Count
                  $firstPid = $script:spares.Peek().P.Id

                  # Second Ensure-Spares (main loop tick) must keep the same single idle spare.
                  Ensure-Spares
                  $afterTick = $script:spares.Count
                  $tickPid = $script:spares.Peek().P.Id

                  # Taking the spare must return it and asynchronously refill exactly 1 new spare.
                  $picked = Take-SpareWorker
                  $afterTake = $script:spares.Count
                  $refillPid = $script:spares.Peek().P.Id

                  $ready = $picked.ReadyTask.Wait(15000) -and $picked.ReadyTask.Result -eq '@ready'
                  $picked.P.StandardInput.WriteLine('{{jobScript}}')
                  $picked.P.StandardInput.Close()
                  $out = $picked.P.StandardOutput.ReadToEnd().Trim()
                  $null = $picked.P.WaitForExit(15000)
                  $exitCode = $picked.P.ExitCode

                  Stop-AllSpares
                  $afterStop = $script:spares.Count

                  @{
                    callCounts = $callCounts
                    afterInit = $afterInit
                    afterTick = $afterTick
                    samePid = ($firstPid -eq $tickPid)
                    pickedPid = $picked.P.Id
                    firstPid = $firstPid
                    afterTake = $afterTake
                    refillDistinct = ($refillPid -ne $firstPid)
                    ready = $ready
                    out = $out
                    exitCode = $exitCode
                    afterStop = $afterStop
                  } | ConvertTo-Json -Compress
                } finally {
                  Stop-AllSpares
                  if ($picked) {
                    try { if (-not $picked.P.HasExited) { $picked.P.Kill() } } catch { }
                    try { $picked.P.Dispose() } catch { }
                  }
                }
                """);

            var res = JsonNode.Parse(json)!.AsObject();
            var callCounts = res["callCounts"]!.AsArray().Select(n => n!.GetValue<int>()).ToArray();
            Assert.NotEmpty(callCounts);
            Assert.All(callCounts, c => Assert.Equal(1, c));
            Assert.Equal(1, res["afterInit"]!.GetValue<int>());
            Assert.Equal(1, res["afterTick"]!.GetValue<int>());
            Assert.True(res["samePid"]!.GetValue<bool>());
            Assert.Equal(res["firstPid"]!.GetValue<int>(), res["pickedPid"]!.GetValue<int>());
            Assert.Equal(1, res["afterTake"]!.GetValue<int>());
            Assert.True(res["refillDistinct"]!.GetValue<bool>());
            Assert.True(res["ready"]!.GetValue<bool>());
            Assert.Equal("from-warm-spare", res["out"]!.GetValue<string>());
            Assert.Equal(0, res["exitCode"]!.GetValue<int>());
            Assert.Equal(0, res["afterStop"]!.GetValue<int>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ExecAdminRunsOnDemandWithoutIdleSparesAndPreservesIsolation()
    {
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var workerPath = Path.Combine(Ps.Scripts, "job-worker.ps1").Replace("'", "''");
        var dir = Directory.CreateTempSubdirectory("vmlab-admin-").FullName;
        try
        {
            var dirEsc = dir.Replace("'", "''");
            var json = Ps.RunCode($$"""
                $ErrorActionPreference = 'Stop'
                $coreAst = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                $initAssign = $coreAst.Find({ param($a) $a -is [Management.Automation.Language.AssignmentStatementAst] -and $a.Left.Extent.Text -eq '$script:GuestClientInit' }, $true)
                $testInit = $initAssign.Right.Expression.Value + "`nfunction Protect-VmlabTree { }`nfunction Protect-AdminFile { param([string]`$path) }`n"

                $swAst = $coreAst.Find({ param($a) $a -is [Management.Automation.Language.SwitchStatementAst] -and ($a.Clauses | Where-Object { $_.Item1.Extent.Text -eq "'exec-admin'" }) }, $true)
                $clause = ($swAst.Clauses | Where-Object { $_.Item1.Extent.Text -eq "'exec-admin'" } | Select-Object -First 1).Item2
                $sbAst = $clause.Find({ param($a) $a -is [Management.Automation.Language.ScriptBlockExpressionAst] -and $null -ne $a.ScriptBlock.ParamBlock }, $true)
                $rawText = $sbAst.ScriptBlock.Extent.Text
                $hasAdminSpares = ($rawText -match 'adminSpares|Start-AdminSpare')

                $body = $rawText.Substring(1, $rawText.Length - 2).Replace('C:\vmlab\admin', '{{dirEsc}}')
                $execAdminSb = [scriptblock]::Create($body)
                $wBytes = [IO.File]::ReadAllBytes('{{workerPath}}')
                $wHash = (Get-FileHash -LiteralPath '{{workerPath}}' -Algorithm SHA256).Hash.Substring(0, 16)

                # Job 1: Add-Type + [Console]::WriteLine + default CWD + [Environment]::Exit(7)
                $r1 = & $execAdminSb $testInit 'job-iso1' "Add-Type -TypeDefinition 'public static class VmlabAdminIso { public static int V = 42; }'; [Console]::WriteLine((Get-Location).Path + '|' + [VmlabAdminIso]::V); [Environment]::Exit(7)" 30 $wBytes $wHash

                # Job 2: Same Add-Type name with a different value proves full OS-process isolation (no state leak from Job 1)
                $r2 = & $execAdminSb $testInit 'job-iso2' "Add-Type -TypeDefinition 'public static class VmlabAdminIso { public static int V = 99; }'; [Console]::WriteLine([VmlabAdminIso]::V); exit 0" 30 $wBytes $wHash

                # Job 3: Timeout kills the worker cleanly
                $r3 = & $execAdminSb $testInit 'job-tmo' 'Start-Sleep -Seconds 30' 1 $wBytes $wHash

                # Job 4: Pre-set cancel flag short-circuits and cleans up
                Set-Content -LiteralPath '{{dirEsc}}\cancel-job-can.flag' -Value '1' -Encoding ASCII
                $r4 = & $execAdminSb $testInit 'job-can' 'Write-Output should-not-run' 30 $wBytes $wHash

                $leftoverWorkers = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
                  Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -and $_.CommandLine.IndexOf('{{dirEsc}}', [StringComparison]::OrdinalIgnoreCase) -ge 0 }).Count
                $leftoverJobFiles = @(Get-ChildItem -LiteralPath '{{dirEsc}}' -ErrorAction SilentlyContinue |
                  Where-Object { $_.Name -ne 'job-worker.ps1' }).Count

                @{
                  hasAdminSpares = $hasAdminSpares
                  r1Exit = $r1.exit; r1Out = $r1.stdout.Trim()
                  r2Exit = $r2.exit; r2Out = $r2.stdout.Trim()
                  r3Exit = $r3.exit
                  r4Exit = $r4.exit; r4Out = $r4.stdout.Trim()
                  leftoverWorkers = $leftoverWorkers
                  leftoverJobFiles = $leftoverJobFiles
                } | ConvertTo-Json -Compress
                """);

            var res = JsonNode.Parse(json)!.AsObject();
            Assert.False(res["hasAdminSpares"]!.GetValue<bool>());
            Assert.Equal("7", res["r1Exit"]!.GetValue<string>());
            Assert.Equal(@"C:\Windows\System32|42", res["r1Out"]!.GetValue<string>());
            Assert.Equal("0", res["r2Exit"]!.GetValue<string>());
            Assert.Equal("99", res["r2Out"]!.GetValue<string>());
            Assert.Equal("timeout", res["r3Exit"]!.GetValue<string>());
            Assert.Equal("cancelled", res["r4Exit"]!.GetValue<string>());
            Assert.Equal("", res["r4Out"]!.GetValue<string>());
            Assert.Equal(0, res["leftoverWorkers"]!.GetValue<int>());
            Assert.Equal(0, res["leftoverJobFiles"]!.GetValue<int>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void JobWorkerCapturesAllStreamsAndMatchesCliForwarding()
    {
        var workerPath = Path.Combine(Ps.Scripts, "job-worker.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-streams-").FullName;
        try
        {
            static (int Exit, string Stdout, string Stderr) RunWorker(string worker, string dirPath, string name, string code)
            {
                var sf = Path.Combine(dirPath, name + ".ps1");
                File.WriteAllText(sf, code, new System.Text.UTF8Encoding(true));
                var psi = new ProcessStartInfo("powershell.exe")
                {
                    WorkingDirectory = @"C:\Windows\System32",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                };
                foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", worker }) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!;
                Assert.Equal("@ready", p.StandardOutput.ReadLine());
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                p.StandardInput.WriteLine(sf);
                p.StandardInput.Close();
                Assert.True(p.WaitForExit(15_000));
                return (p.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
            }

            static void AssertCliParity((int Exit, string Stdout, string Stderr) run)
            {
                var serverResp = new JsonObject { ["ok"] = true, ["exit"] = run.Exit.ToString(), ["stdout"] = run.Stdout, ["stderr"] = run.Stderr };
                var outcome = Outcome.From("vm1", serverResp, null, 600, 0.5);

                using var plainOut = new StringWriter();
                using var plainErr = new StringWriter();
                var plainExit = Cli.WriteJobResult(outcome, json: false, plainOut, plainErr);

                using var jsonOut = new StringWriter();
                using var jsonErr = new StringWriter();
                var jsonExit = Cli.WriteJobResult(outcome, json: true, jsonOut, jsonErr);
                var parsed = JsonNode.Parse(jsonOut.ToString())!.AsObject();

                Assert.Equal(run.Exit, plainExit);
                Assert.Equal(jsonExit, plainExit);
                Assert.Equal(parsed["stdout"]!.GetValue<string>(), plainOut.ToString());
                Assert.Equal(parsed["stderr"]!.GetValue<string>(), plainErr.ToString());
                Assert.Equal("", jsonErr.ToString());
            }

            // Combined stdout streams (Write-Output, Write-Host, Write-Warning, object formatting).
            var streams = RunWorker(workerPath, dir, "streams", """
                Write-Output 'from-output'
                Write-Host 'from-host'
                Write-Warning 'from-warning'
                [pscustomobject]@{ Key = 'val' }
                """);
            Assert.Equal(0, streams.Exit);
            Assert.Contains("from-output", streams.Stdout);
            Assert.Contains("from-host", streams.Stdout);
            Assert.Contains("WARNING: from-warning", streams.Stdout);
            Assert.Contains("val", streams.Stdout);
            Assert.Equal("", streams.Stderr);
            AssertCliParity(streams);

            // Output without a trailing newline ([Console]::Write and Write-Host -NoNewline).
            var noNewline = RunWorker(workerPath, dir, "no-newline", "[Console]::Write('cw-'); Write-Host -NoNewline 'host-end'");
            Assert.Equal(0, noNewline.Exit);
            Assert.Equal("cw-host-end", noNewline.Stdout);
            Assert.Equal("", noNewline.Stderr);
            AssertCliParity(noNewline);

            // Non-terminating Write-Error writes to stderr with exit 0.
            var writeErr = RunWorker(workerPath, dir, "write-error", "Write-Error 'non-terminating'");
            Assert.Equal(0, writeErr.Exit);
            Assert.Equal("", writeErr.Stdout);
            Assert.Contains("non-terminating", writeErr.Stderr);
            AssertCliParity(writeErr);

            // Native exe with stdout, stderr, and non-zero exit code.
            var nativeNz = RunWorker(workerPath, dir, "native-nz", """cmd.exe /c "echo native-out & echo native-err 1>&2 & exit /b 5" """);
            Assert.Equal(5, nativeNz.Exit);
            Assert.Contains("native-out", nativeNz.Stdout);
            Assert.Contains("native-err", nativeNz.Stderr);
            AssertCliParity(nativeNz);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
