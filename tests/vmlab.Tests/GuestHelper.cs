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

                foreach ($fn in 'Get-ShortSha256', 'Start-SpareWorker', 'Ensure-Spares', 'Take-SpareWorker', 'Stop-AllSpares') {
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

    private static (int Exit, string Stdout, string Stderr) RunWorker(
        string worker, string dirPath, string name, string code, IDictionary<string, string>? extraEnv = null)
    {
        var sf = Path.Combine(dirPath, name + ".ps1");
        File.WriteAllText(sf, code, new System.Text.UTF8Encoding(true));
        var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            @"System32\WindowsPowerShell\v1.0\powershell.exe"))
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
        psi.Environment.Remove("PSModulePath");
        if (extraEnv is not null)
            foreach (var (k, v) in extraEnv) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        try
        {
            Assert.Equal("@ready", p.StandardOutput.ReadLine());
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            p.StandardInput.WriteLine(sf);
            p.StandardInput.Close();
            Assert.True(p.WaitForExit(15_000));
            return (p.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
        }
        finally
        {
            try { if (!p.HasExited) p.Kill(); } catch { }
        }
    }

    [Fact]
    public void JobWorkerCapturesAllStreamsAndMatchesCliForwarding()
    {
        var workerPath = Path.Combine(Ps.Scripts, "job-worker.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-streams-").FullName;
        try
        {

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

    [Fact]
    public void JobWorkerDefaultsRedirectionToUtf8AndRefreshesPersistentEnvVars()
    {
        var workerPath = Path.Combine(Ps.Scripts, "job-worker.ps1");
        var workerEsc = workerPath.Replace("'", "''");
        var dir = Directory.CreateTempSubdirectory("vmlab-worker-utf8-env-").FullName;
        var staleVar = $"VMLAB_STALE_PARENT_{Guid.NewGuid():N}";
        try
        {
            // 1. End-to-end warm spare: redirection (> / >>) and Out-File default to UTF-8 (no UTF-16LE null bytes),
            // stale persistent env vars inherited from a long-lived parent are pruned on every job (H1), real HKLM
            // values overwrite stale child overrides (M3), -ExecutionPolicy Bypass (PSExecutionPolicyPreference) is
            // preserved (C1), volatile session vars stay intact, Sync-WorkerEnvironment is not leaked, and temporary
            // $env: assignments never leak to the next job.
            var redirFile = Path.Combine(dir, "redir.log");
            var outFile = Path.Combine(dir, "outfile.log");
            var job1 = RunWorker(workerPath, dir, "utf8-and-env-job1", $$"""
                'line1-ascii' > '{{redirFile.Replace("'", "''")}}'
                'line2-café' >> '{{redirFile.Replace("'", "''")}}'
                'outfile-café' | Out-File -LiteralPath '{{outFile.Replace("'", "''")}}'
                $env:TEMP_ONLY = '1'
                [Console]::Out.WriteLine("STALE=$($env:{{staleVar}})")
                [Console]::Out.WriteLine("TEMP_IN_JOB=$($env:TEMP_ONLY)")
                [Console]::Out.WriteLine("USER=$($env:USERNAME)")
                [Console]::Out.WriteLine("PSMOD_NONEMPTY=$([bool]$env:PSModulePath)")
                [Console]::Out.WriteLine("EXEC_POL_ENV=$($env:PSExecutionPolicyPreference)")
                [Console]::Out.WriteLine("EXEC_POL_PROC=$(Get-ExecutionPolicy -Scope Process)")
                [Console]::Out.WriteLine("OS_VAL=$($env:OS)")
                [Console]::Out.WriteLine("COMSPEC_VAL=$($env:ComSpec)")
                [Console]::Out.WriteLine("PATH_REFRESHED=$($env:Path -ne 'C:\vmlab-stale-only')")
                [Console]::Out.WriteLine("SYNC_FN_LEAKED=$(Test-Path Function:\Sync-WorkerEnvironment)")
                """,
                new Dictionary<string, string>
                {
                    [staleVar] = "resurrected-from-parent",
                    ["OS"] = "STALE_OS",
                    ["ComSpec"] = @"C:\stale\cmd.exe",
                    ["Path"] = @"C:\vmlab-stale-only",
                });
            Assert.Equal(0, job1.Exit);
            Assert.Equal("", job1.Stderr);
            var strictUtf8 = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true);
            foreach (var (path, expected) in new[] { (redirFile, new[] { "line1-ascii", "line2-café" }), (outFile, new[] { "outfile-café" }) })
            {
                var bytes = File.ReadAllBytes(path);
                Assert.DoesNotContain((byte)0, bytes);
                var text = strictUtf8.GetString(bytes).TrimStart('\uFEFF');
                foreach (var e in expected) Assert.Contains(e, text);
            }
            var job1Out = job1.Stdout.Replace("\r\n", "\n");
            Assert.Contains("STALE=\n", job1Out);
            Assert.Contains("TEMP_IN_JOB=1\n", job1Out);
            Assert.Contains($"USER={Environment.UserName}\n", job1Out);
            Assert.Contains("PSMOD_NONEMPTY=True\n", job1Out);
            Assert.Contains("EXEC_POL_ENV=Bypass\n", job1Out);
            Assert.Contains("EXEC_POL_PROC=Bypass\n", job1Out);
            Assert.Contains("OS_VAL=Windows_NT\n", job1Out);
            Assert.DoesNotContain(@"COMSPEC_VAL=C:\stale\cmd.exe", job1Out);
            Assert.Contains(@"\cmd.exe" + "\n", job1Out, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("PATH_REFRESHED=True\n", job1Out);
            Assert.Contains("SYNC_FN_LEAKED=False\n", job1Out);

            // Second consecutive warm spare spawned after deletion (still inheriting staleVar from parent):
            // staleVar must stay pruned and TEMP_ONLY must not leak.
            var job2 = RunWorker(workerPath, dir, "env-job2", $$"""
                [Console]::Out.WriteLine("STALE=$($env:{{staleVar}})")
                [Console]::Out.WriteLine("TEMP_LEAKED=$($env:TEMP_ONLY)")
                """,
                new Dictionary<string, string> { [staleVar] = "resurrected-from-parent" });
            Assert.Equal(0, job2.Exit);
            var job2Out = job2.Stdout.Replace("\r\n", "\n");
            Assert.Contains("STALE=\n", job2Out);
            Assert.Contains("TEMP_LEAKED=\n", job2Out);

            // 2. Unit-test Sync-WorkerEnvironment directly with injected registry maps (never mutates host HKCU):
            // covers C1 PSExecutionPolicyPreference, H1 stale deletion, L1 Arm64 OS vars, M1 sequential Machine->User
            // expansion (including User REG_EXPAND_SZ extending Machine vars without doubling and Machine Path/vars
            // isolated from User overrides), L3 literal %VAR% in REG_SZ, User-over-Machine fallback, and Path merge.
            var json = Ps.RunCode($$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{workerEsc}}', [ref]$null, [ref]$null)
                $def = $ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Sync-WorkerEnvironment' }, $true)
                . ([scriptblock]::Create($def.Extent.Text))

                $origUser = $env:USERNAME
                $origPsMod = $env:PSModulePath
                [Environment]::SetEnvironmentVariable('PSExecutionPolicyPreference', 'Bypass', 'Process')
                [Environment]::SetEnvironmentVariable('ProgramFiles(Arm)', 'C:\Program Files (Arm)', 'Process')
                [Environment]::SetEnvironmentVariable('CommonProgramFiles(Arm)', 'C:\Program Files (Arm)\Common Files', 'Process')
                [Environment]::SetEnvironmentVariable('PROCESSOR_ARCHITEW6432', 'ARM64', 'Process')
                [Environment]::SetEnvironmentVariable('VMLAB_STALE_PREBOOT', 'old-val', 'Process')
                [Environment]::SetEnvironmentVariable('VMLAB_CUSTOM_VOLATILE', 'keep-volatile', 'Process')
                [Environment]::SetEnvironmentVariable('VMLAB_SDK_ROOT', 'C:\sdk1', 'Process')
                [Environment]::SetEnvironmentVariable('VMLAB_SDK_BIN', 'C:\sdk1\bin', 'Process')
                [Environment]::SetEnvironmentVariable('VMLAB_EXT_INHERITED', '.COM;.EXE;.PY', 'Process')

                $machine1 = @{
                  USERNAME                    = @{ Value = 'SYSTEM'; Expand = $false }
                  PSModulePath                = @{ Value = 'C:\OnlyMachineModules'; Expand = $false }
                  PSExecutionPolicyPreference = @{ Value = 'Restricted'; Expand = $false }
                  TEMP                        = @{ Value = '%SystemRoot%\TEMP'; Expand = $true }
                  TMP                         = @{ Value = '%SystemRoot%\TEMP'; Expand = $true }
                  VMLAB_SDK_ROOT              = @{ Value = 'C:\sdk2'; Expand = $false }
                  VMLAB_SDK_BIN               = @{ Value = '%VMLAB_SDK_ROOT%\bin'; Expand = $true }
                  VMLAB_LITERAL_PCT           = @{ Value = '%VMLAB_SDK_ROOT%\lit'; Expand = $false }
                  VMLAB_CHAIN_BASE            = @{ Value = '%VMLAB_SDK_ROOT%\base'; Expand = $true }
                  VMLAB_CHAIN_SUB             = @{ Value = '%VMLAB_CHAIN_BASE%\sub'; Expand = $true }
                  VMLAB_M_BASE                = @{ Value = 'C:\machine-base'; Expand = $false }
                  VMLAB_M_BIN                 = @{ Value = '%VMLAB_M_BASE%\bin'; Expand = $true }
                  VMLAB_EXT_INHERITED         = @{ Value = '.COM;.EXE'; Expand = $false }
                  VMLAB_EXT_NEW               = @{ Value = 'base'; Expand = $false }
                  VMLAB_SHARED                = @{ Value = 'from-machine'; Expand = $false }
                  Path                        = @{ Value = '%VMLAB_M_BASE%\sys'; Expand = $true }
                }
                $user1 = @{
                  TEMP                = @{ Value = 'C:\Users\demo\Temp'; Expand = $true }
                  TMP                 = @{ Value = 'C:\Users\demo\Temp'; Expand = $true }
                  VMLAB_TMP_SUB       = @{ Value = '%TEMP%\sub'; Expand = $true }
                  VMLAB_USER_TOOL     = @{ Value = '%VMLAB_SDK_BIN%\tool'; Expand = $true }
                  VMLAB_M_BASE        = @{ Value = 'C:\user-override'; Expand = $false }
                  VMLAB_EXT_INHERITED = @{ Value = '%VMLAB_EXT_INHERITED%;.PY'; Expand = $true }
                  VMLAB_EXT_NEW       = @{ Value = '%VMLAB_EXT_NEW%;extra'; Expand = $true }
                  VMLAB_SHARED        = @{ Value = 'from-user'; Expand = $false }
                  Path                = @{ Value = '%VMLAB_M_BASE%\user'; Expand = $true }
                }
                Sync-WorkerEnvironment -Machine $machine1 -User $user1 -VolatileKeys @('VMLAB_CUSTOM_VOLATILE')
                $step1 = @{
                  staleDeleted  = ($null -eq [Environment]::GetEnvironmentVariable('VMLAB_STALE_PREBOOT', 'Process'))
                  volatileKept  = [Environment]::GetEnvironmentVariable('VMLAB_CUSTOM_VOLATILE', 'Process')
                  usernameKept  = ($env:USERNAME -eq $origUser)
                  psModKept     = ($env:PSModulePath -eq $origPsMod)
                  execPolKept   = [Environment]::GetEnvironmentVariable('PSExecutionPolicyPreference', 'Process')
                  armPfKept     = [Environment]::GetEnvironmentVariable('ProgramFiles(Arm)', 'Process')
                  armCpfKept    = [Environment]::GetEnvironmentVariable('CommonProgramFiles(Arm)', 'Process')
                  archW64Kept   = [Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITEW6432', 'Process')
                  sdkBin        = $env:VMLAB_SDK_BIN
                  literalPct    = $env:VMLAB_LITERAL_PCT
                  chainSub      = $env:VMLAB_CHAIN_SUB
                  userTool      = $env:VMLAB_USER_TOOL
                  machineBin    = $env:VMLAB_M_BIN
                  userMBase     = $env:VMLAB_M_BASE
                  extInherited  = $env:VMLAB_EXT_INHERITED
                  extNew        = $env:VMLAB_EXT_NEW
                  shared        = $env:VMLAB_SHARED
                  temp          = $env:TEMP
                  tmpSub        = $env:VMLAB_TMP_SUB
                  path          = $env:Path
                }

                # Remove User override for VMLAB_SHARED -> falls back to Machine value.
                $user2 = $user1.Clone()
                $user2.Remove('VMLAB_SHARED')
                Sync-WorkerEnvironment -Machine $machine1 -User $user2 -VolatileKeys @('VMLAB_CUSTOM_VOLATILE')
                $fallbackShared = $env:VMLAB_SHARED

                # Remove Machine value too -> deleted completely from Process.
                $machine2 = $machine1.Clone()
                $machine2.Remove('VMLAB_SHARED')
                Sync-WorkerEnvironment -Machine $machine2 -User $user2 -VolatileKeys @('VMLAB_CUSTOM_VOLATILE')
                $removedShared = ($null -eq [Environment]::GetEnvironmentVariable('VMLAB_SHARED', 'Process'))

                @{
                  step1          = $step1
                  fallbackShared = $fallbackShared
                  removedShared  = $removedShared
                } | ConvertTo-Json -Depth 4 -Compress
                """);

            var res = JsonNode.Parse(json)!.AsObject();
            var step1 = res["step1"]!.AsObject();
            Assert.True(step1["staleDeleted"]!.GetValue<bool>());
            Assert.Equal("keep-volatile", step1["volatileKept"]!.GetValue<string>());
            Assert.True(step1["usernameKept"]!.GetValue<bool>());
            Assert.True(step1["psModKept"]!.GetValue<bool>());
            Assert.Equal("Bypass", step1["execPolKept"]!.GetValue<string>());
            Assert.Equal(@"C:\Program Files (Arm)", step1["armPfKept"]!.GetValue<string>());
            Assert.Equal(@"C:\Program Files (Arm)\Common Files", step1["armCpfKept"]!.GetValue<string>());
            Assert.Equal("ARM64", step1["archW64Kept"]!.GetValue<string>());
            Assert.Equal(@"C:\sdk2\bin", step1["sdkBin"]!.GetValue<string>());
            Assert.Equal(@"%VMLAB_SDK_ROOT%\lit", step1["literalPct"]!.GetValue<string>());
            Assert.Equal(@"C:\sdk2\base\sub", step1["chainSub"]!.GetValue<string>());
            Assert.Equal(@"C:\sdk2\bin\tool", step1["userTool"]!.GetValue<string>());
            Assert.Equal(@"C:\machine-base\bin", step1["machineBin"]!.GetValue<string>());
            Assert.Equal(@"C:\user-override", step1["userMBase"]!.GetValue<string>());
            Assert.Equal(".COM;.EXE;.PY", step1["extInherited"]!.GetValue<string>());
            Assert.Equal("base;extra", step1["extNew"]!.GetValue<string>());
            Assert.Equal("from-user", step1["shared"]!.GetValue<string>());
            Assert.Equal(@"C:\Users\demo\Temp", step1["temp"]!.GetValue<string>());
            Assert.Equal(@"C:\Users\demo\Temp\sub", step1["tmpSub"]!.GetValue<string>());
            Assert.Equal(@"C:\machine-base\sys;C:\user-override\user", step1["path"]!.GetValue<string>());
            Assert.Equal("from-machine", res["fallbackShared"]!.GetValue<string>());
            Assert.True(res["removedShared"]!.GetValue<bool>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void WorkerOnlyUpdateRefreshesConvergenceHashAndFirstDesktopJobRunsNewWorker()
    {
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var helperSrc = Path.Combine(Ps.Scripts, "guest-helper.ps1");
        var workerSrc = Path.Combine(Ps.Scripts, "job-worker.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-m4-worker-").FullName;
        try
        {
            var tmpHelper = Path.Combine(dir, "guest-helper.ps1");
            var tmpWorker = Path.Combine(dir, "job-worker.ps1");
            var jobScript = Path.Combine(dir, "job.ps1");
            File.Copy(helperSrc, tmpHelper);

            var baseWorker = File.ReadAllText(workerSrc);
            const string markerAnchor = "if (-not $scriptPath) { exit 0 }";
            Assert.Contains(markerAnchor, baseWorker);
            var workerV1 = baseWorker.Replace(markerAnchor, markerAnchor + "\n[Console]::Out.WriteLine('WORKER_VER=v1')");
            var workerV2 = baseWorker.Replace(markerAnchor, markerAnchor + "\n[Console]::Out.WriteLine('WORKER_VER=v2')");
            File.WriteAllText(tmpWorker, workerV1, new System.Text.UTF8Encoding(false));
            File.WriteAllText(jobScript, "[Console]::Out.WriteLine('JOB_BODY=ok'); exit 0", new System.Text.UTF8Encoding(false));

            var tmpHelperEsc = tmpHelper.Replace("'", "''");
            var tmpWorkerEsc = tmpWorker.Replace("'", "''");
            var jobScriptEsc = jobScript.Replace("'", "''");
            var workerV2Esc = workerV2.Replace("'", "''");

            var json = Ps.RunCode($$"""
                $ErrorActionPreference = 'Stop'
                $helperAst = [Management.Automation.Language.Parser]::ParseFile('{{tmpHelperEsc}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Get-ShortSha256', 'Get-HelperVersionHash', 'Start-SpareWorker', 'Ensure-Spares', 'Take-SpareWorker', 'Stop-AllSpares', 'Invoke-HelperPing') {
                  $def = $helperAst.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true)
                  . ([scriptblock]::Create($def.Extent.Text))
                }

                # Also verify vmlab-core.ps1's combined $script:helperHash matches guest-helper.ps1's Get-HelperVersionHash
                # and changes on a job-worker.ps1-only update while $script:helperFileHash stays identical.
                $coreAst = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                $coreHashAssigns = @(
                  '$script:helperFileHash', '$script:workerHash', '$script:helperHash' | ForEach-Object {
                    $name = $_
                    $coreAst.Find({ param($a) $a -is [Management.Automation.Language.AssignmentStatementAst] -and $a.Left.Extent.Text -eq $name }, $true).Extent.Text
                  }
                )
                $evalCoreHashes = {
                  $script:helperPath = '{{tmpHelperEsc}}'
                  $script:workerPath = '{{tmpWorkerEsc}}'
                  $script:helperBytes = [IO.File]::ReadAllBytes($script:helperPath)
                  $script:workerBytes = [IO.File]::ReadAllBytes($script:workerPath)
                  foreach ($stmt in $coreHashAssigns) { . ([scriptblock]::Create($stmt)) }
                  @{
                    helperFileHash = $script:helperFileHash
                    workerHash     = $script:workerHash
                    helperHash     = $script:helperHash
                  }
                }

                $coreV1 = & $evalCoreHashes
                $guestV1 = Get-HelperVersionHash '{{tmpHelperEsc}}' '{{tmpWorkerEsc}}'

                $script:workerPath = '{{tmpWorkerEsc}}'
                $script:spares = New-Object System.Collections.Generic.Queue[hashtable]
                $picked = $null
                $oldSpareProc = $null
                $v1Handle = $null
                try {
                  # Pre-spawn warm spare running v1 and wait until it is genuinely warm (@ready).
                  Ensure-Spares 1
                  $oldSpare = $script:spares.Peek()
                  $oldSpareProc = $oldSpare.P
                  $v1WarmReady = $oldSpare.ReadyTask.Wait(15000) -and $oldSpare.ReadyTask.Result -eq '@ready'
                  $v1SparePid = $oldSpareProc.Id
                  $v1Handle = Get-Process -Id $v1SparePid -ErrorAction SilentlyContinue
                  if ($v1Handle) { try { $null = $v1Handle.Handle } catch { $v1Handle.Dispose(); $v1Handle = $null } }

                  # Worker-only upgrade: overwrite ONLY job-worker.ps1 with v2 (guest-helper.ps1 is untouched).
                  [IO.File]::WriteAllText('{{tmpWorkerEsc}}', '{{workerV2Esc}}', (New-Object Text.UTF8Encoding $false))

                  $coreV2 = & $evalCoreHashes
                  $guestV2 = Get-HelperVersionHash '{{tmpHelperEsc}}' '{{tmpWorkerEsc}}'

                  # Very first desktop job after worker-only update MUST run v2 and discard the stale v1 spare.
                  $picked = Take-SpareWorker
                  $pickedReady = $picked.ReadyTask.Wait(15000) -and $picked.ReadyTask.Result -eq '@ready'
                  $picked.P.StandardInput.WriteLine('{{jobScriptEsc}}')
                  $picked.P.StandardInput.Close()
                  $firstOut = $picked.P.StandardOutput.ReadToEnd().Trim()
                  $null = $picked.P.WaitForExit(15000)
                  $firstExit = $picked.P.ExitCode
                  $refillHash = if ($script:spares.Count -gt 0) { $script:spares.Peek().WorkerHash } else { '' }
                  $oldExited = ($null -eq $v1Handle) -or $v1Handle.WaitForExit(15000)

                  Stop-AllSpares
                  @{
                    coreV1HelperFile = $coreV1.helperFileHash
                    coreV2HelperFile = $coreV2.helperFileHash
                    coreV1Worker     = $coreV1.workerHash
                    coreV2Worker     = $coreV2.workerHash
                    coreV1Hash       = $coreV1.helperHash
                    coreV2Hash       = $coreV2.helperHash
                    guestV1Hash      = $guestV1
                    guestV2Hash      = $guestV2
                    v1WarmReady      = $v1WarmReady
                    pickedDistinct   = ($picked.P.Id -ne $v1SparePid)
                    oldExited        = $oldExited
                    pickedReady      = $pickedReady
                    firstOut         = $firstOut
                    firstExit        = $firstExit
                    refillHash       = $refillHash
                  } | ConvertTo-Json -Compress
                } finally {
                  if ($v1Handle) { try { $v1Handle.Dispose() } catch { } }
                  Stop-AllSpares
                  if ($picked) {
                    try { if (-not $picked.P.HasExited) { $picked.P.Kill() } } catch { }
                    try { $picked.P.Dispose() } catch { }
                  }
                  if ($oldSpareProc) {
                    try { if (-not $oldSpareProc.HasExited) { $oldSpareProc.Kill() } } catch { }
                    try { $oldSpareProc.Dispose() } catch { }
                  }
                }
                """);

            var res = JsonNode.Parse(json)!.AsObject();
            Assert.Equal(res["coreV1HelperFile"]!.GetValue<string>(), res["coreV2HelperFile"]!.GetValue<string>());
            Assert.NotEqual(res["coreV1Worker"]!.GetValue<string>(), res["coreV2Worker"]!.GetValue<string>());
            Assert.Equal(res["coreV1Hash"]!.GetValue<string>(), res["guestV1Hash"]!.GetValue<string>());
            Assert.Equal(res["coreV2Hash"]!.GetValue<string>(), res["guestV2Hash"]!.GetValue<string>());
            Assert.NotEqual(res["coreV1Hash"]!.GetValue<string>(), res["coreV2Hash"]!.GetValue<string>());
            Assert.True(res["v1WarmReady"]!.GetValue<bool>());
            Assert.True(res["pickedDistinct"]!.GetValue<bool>());
            Assert.True(res["oldExited"]!.GetValue<bool>());
            Assert.True(res["pickedReady"]!.GetValue<bool>());
            Assert.Equal(0, res["firstExit"]!.GetValue<int>());
            Assert.Contains("WORKER_VER=v2", res["firstOut"]!.GetValue<string>());
            Assert.DoesNotContain("WORKER_VER=v1", res["firstOut"]!.GetValue<string>());
            Assert.Contains("JOB_BODY=ok", res["firstOut"]!.GetValue<string>());
            Assert.Equal(res["coreV2Worker"]!.GetValue<string>(), res["refillHash"]!.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void WorkerOnlyUpdateConvergesViaPingEvenWhenLogonTaskDisabledAndHandlesEnsureSparesAndMissingWorker()
    {
        // M3 + M5 + L4 regression tests:
        // 1. Ensure-FastHelper's real scriptblock converges on a job-worker.ps1-only update even when vmlab-guest task
        //    is Disabled (because guest-helper.ps1's Invoke-HelperPing refreshes spares and updates its reported ver).
        // 2. Ensure-Spares 1 evicts a stale spare before any job runs.
        // 3. Get-HelperVersionHash falls back to helper-only hash when worker is missing, and empty '' hashes never match.
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var helperSrc = Path.Combine(Ps.Scripts, "guest-helper.ps1");
        var workerSrc = Path.Combine(Ps.Scripts, "job-worker.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-m3-m5-").FullName;
        try
        {
            var tmpHelper = Path.Combine(dir, "guest-helper.ps1");
            var tmpWorker = Path.Combine(dir, "job-worker.ps1");
            var outDir = Path.Combine(dir, "outbox");
            Directory.CreateDirectory(outDir);
            File.Copy(helperSrc, tmpHelper);

            var baseWorker = File.ReadAllText(workerSrc);
            const string markerAnchor = "if (-not $scriptPath) { exit 0 }";
            var workerV1 = baseWorker.Replace(markerAnchor, markerAnchor + "\n[Console]::Out.WriteLine('W=v1')");
            var workerV2 = baseWorker.Replace(markerAnchor, markerAnchor + "\n[Console]::Out.WriteLine('W=v2')");
            var workerV3 = baseWorker.Replace(markerAnchor, markerAnchor + "\n[Console]::Out.WriteLine('W=v3')");
            File.WriteAllText(tmpWorker, workerV1, new System.Text.UTF8Encoding(false));

            var tmpHelperEsc = tmpHelper.Replace("'", "''");
            var tmpWorkerEsc = tmpWorker.Replace("'", "''");
            var outDirEsc = outDir.Replace("'", "''");
            var workerV2Esc = workerV2.Replace("'", "''");
            var workerV3Esc = workerV3.Replace("'", "''");
            var dirEsc = dir.Replace("'", "''");

            var json = Ps.RunCode($$"""
                $ErrorActionPreference = 'Stop'
                $helperAst = [Management.Automation.Language.Parser]::ParseFile('{{tmpHelperEsc}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Get-ShortSha256', 'Get-HelperVersionHash', 'Start-SpareWorker', 'Ensure-Spares', 'Take-SpareWorker', 'Stop-AllSpares', 'Invoke-HelperPing') {
                  $def = $helperAst.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true)
                  . ([scriptblock]::Create($def.Extent.Text))
                }

                # Extract Ensure-FastHelper's real remote scriptblock from vmlab-core.ps1
                $coreAst = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                $efhFn = $coreAst.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Ensure-FastHelper' }, $true)
                $sbAst = $efhFn.Find({ param($a) $a -is [Management.Automation.Language.ScriptBlockExpressionAst] -and $null -ne $a.ScriptBlock.ParamBlock }, $true)
                $rawSb = $sbAst.ScriptBlock.Extent.Text
                $patchedSbText = $rawSb.Substring(1, $rawSb.Length - 2).
                  Replace('C:\vmlab\job-worker.ps1', '{{tmpWorkerEsc}}').
                  Replace('C:\vmlab\guest-helper.ps1', '{{tmpHelperEsc}}').
                  Replace('C:\vmlab\cancel', '{{dirEsc}}\cancel').
                  Replace('C:\vmlab\admin\helper.pid', '{{dirEsc}}\helper.pid')
                $ensureSb = [scriptblock]::Create($patchedSbText)

                $out = '{{outDirEsc}}'
                $script:workerPath = '{{tmpWorkerEsc}}'
                $script:loadedHelperHash = Get-ShortSha256 '{{tmpHelperEsc}}'
                $script:myHash = Get-HelperVersionHash '{{tmpHelperEsc}}' '{{tmpWorkerEsc}}'
                $script:spares = New-Object System.Collections.Generic.Queue[hashtable]
                $script:schtasksRunCount = 0
                $trackedHandles = New-Object System.Collections.Generic.List[Diagnostics.Process]
                function Open-ProcHandle([int]$PidToTrack) {
                  $h = Get-Process -Id $PidToTrack -ErrorAction SilentlyContinue
                  if ($h) {
                    try { $null = $h.Handle; $trackedHandles.Add($h); return $h }
                    catch { $h.Dispose(); return $null }
                  }
                  $null
                }
                try {
                  # Start warm spare at v1
                  Ensure-Spares 1
                  $v1Pid = $script:spares.Peek().P.Id
                  $v1Handle = Open-ProcHandle $v1Pid
                  $null = $script:spares.Peek().ReadyTask.Wait(15000)

                  # 1. M3 + M5: Run Ensure-FastHelper's real scriptblock with a worker-only update (v2) while logon task is Disabled.
                  $hBytes = [IO.File]::ReadAllBytes('{{tmpHelperEsc}}')
                  $wV2Bytes = [Text.Encoding]::UTF8.GetBytes('{{workerV2Esc}}')
                  $hFileHash = Get-ShortSha256 '{{tmpHelperEsc}}'
                  $sha = [Security.Cryptography.SHA256]::Create()
                  $wV2Hash = ([BitConverter]::ToString($sha.ComputeHash($wV2Bytes)).Replace('-', '')).Substring(0, 16)
                  $sha.Dispose()
                  $expectedCombinedV2 = "$hFileHash-$wV2Hash"

                  $mockInit = "function Protect-VmlabTree { }`nfunction Protect-HelperFile { param([string]`$p) }`nfunction Write-FileFlushed { param([string]`$p, [byte[]]`$b) [IO.File]::WriteAllBytes(`$p, `$b) }`nfunction Sync-GuestHelperTask { param(`$e, `$a) @{ state = 'Disabled'; changed = `$false } }`nfunction Test-HelperHeadlessHost { param([int]`$id) `$true }`nfunction Invoke-VerifiedPipe { param([string]`$payload, [int]`$c, [int]`$r) @{ ok = `$true; data = (Invoke-HelperPing) } }"
                  $disabledTaskOk = & $ensureSb $mockInit $hBytes $wV2Bytes $expectedCombinedV2 $hFileHash $wV2Hash 'conhost.exe' '--headless' 5
                  $afterPingPid = $script:spares.Peek().P.Id
                  $afterPingHandle = Open-ProcHandle $afterPingPid
                  $afterPingHash = $script:spares.Peek().WorkerHash
                  $v1GoneAfterPing = ($null -eq $v1Handle) -or $v1Handle.WaitForExit(15000)

                  # 1b. L3: Modifying guest-helper.ps1 on disk MUST NOT change Invoke-HelperPing's pinned $script:loadedHelperHash,
                  # so Ensure-FastHelper with a Disabled task refuses to falsely converge on a helper-only update.
                  $hBytesNew = [Text.Encoding]::UTF8.GetBytes(([IO.File]::ReadAllText('{{tmpHelperEsc}}') + "`n# helper-v2"))
                  $shaH = [Security.Cryptography.SHA256]::Create()
                  $hNewHash = ([BitConverter]::ToString($shaH.ComputeHash($hBytesNew)).Replace('-', '')).Substring(0, 16)
                  $shaH.Dispose()
                  $expectedCombinedNewHelper = "$hNewHash-$wV2Hash"
                  [IO.File]::WriteAllBytes('{{tmpHelperEsc}}', $hBytesNew)
                  $pingAfterHelperEdit = (Invoke-HelperPing)['ver']
                  $helperUpdateDisabledOk = & $ensureSb $mockInit $hBytesNew $wV2Bytes $expectedCombinedNewHelper $hNewHash $wV2Hash 'conhost.exe' '--headless' 5
                  # Restore original tmpHelper for remaining checks.
                  [IO.File]::WriteAllBytes('{{tmpHelperEsc}}', $hBytes)

                  # 2. M5: Ensure-Spares 1 directly evicts stale spare on worker update (v2 -> v3) before any job runs.
                  [IO.File]::WriteAllText('{{tmpWorkerEsc}}', '{{workerV3Esc}}', (New-Object Text.UTF8Encoding $false))
                  $wV3Hash = Get-ShortSha256 '{{tmpWorkerEsc}}'
                  Ensure-Spares 1
                  $afterEnsurePid = $script:spares.Peek().P.Id
                  $afterEnsureHash = $script:spares.Peek().WorkerHash
                  $v2GoneAfterEnsure = ($null -eq $afterPingHandle) -or $afterPingHandle.WaitForExit(15000)

                  # 3. L4 + M5: Missing worker falls back to helper-only hash; empty WorkerHash ('') is never treated as a match.
                  $missingHash = Get-HelperVersionHash '{{tmpHelperEsc}}' '{{dirEsc}}\does-not-exist.ps1'
                  $fakeSpare = Start-SpareWorker ''
                  $fakeSpare.WorkerHash = ''
                  Stop-AllSpares
                  $script:spares.Enqueue($fakeSpare)
                  $fakePid = $fakeSpare.P.Id
                  $fakeHandle = Open-ProcHandle $fakePid
                  # Temporarily make Get-ShortSha256 return '' by passing empty hash and checking Ensure-Spares rejects '' -eq ''.
                  $origFn = (Get-Item Function:\Get-ShortSha256).ScriptBlock
                  Set-Item Function:\Get-ShortSha256 -Value { param([string]$Path) '' }
                  try {
                    Ensure-Spares 0
                  } finally {
                    Set-Item Function:\Get-ShortSha256 -Value $origFn
                  }
                  $fakeExited = ($null -eq $fakeHandle) -or $fakeHandle.WaitForExit(15000)
                  $emptyHashEvicted = ($script:spares.Count -eq 0) -and $fakeExited

                  Stop-AllSpares
                  @{
                    disabledTaskOk         = [bool]$disabledTaskOk
                    v1ReplacedByPing       = ($afterPingPid -ne $v1Pid)
                    v1GoneAfterPing        = $v1GoneAfterPing
                    afterPingHash          = $afterPingHash
                    expectedW2Hash         = $wV2Hash
                    helperVerFile          = (Get-Content -LiteralPath "$out\helper.ver" -Raw).Trim()
                    expectedCombined       = $expectedCombinedV2
                    pingAfterHelperEdit    = $pingAfterHelperEdit
                    helperUpdateDisabledOk = [bool]$helperUpdateDisabledOk
                    v2ReplacedByEnsure     = ($afterEnsurePid -ne $afterPingPid)
                    v2GoneAfterEnsure      = $v2GoneAfterEnsure
                    afterEnsureHash        = $afterEnsureHash
                    expectedW3Hash         = $wV3Hash
                    missingHash            = $missingHash
                    hFileHash              = $hFileHash
                    emptyHashEvicted       = $emptyHashEvicted
                  } | ConvertTo-Json -Compress
                } finally {
                  foreach ($h in $trackedHandles) { try { $h.Dispose() } catch { } }
                  Stop-AllSpares
                }
                """);

            var res = JsonNode.Parse(json)!.AsObject();
            Assert.True(res["disabledTaskOk"]!.GetValue<bool>());
            Assert.True(res["v1ReplacedByPing"]!.GetValue<bool>());
            Assert.True(res["v1GoneAfterPing"]!.GetValue<bool>());
            Assert.Equal(res["expectedW2Hash"]!.GetValue<string>(), res["afterPingHash"]!.GetValue<string>());
            Assert.Equal(res["expectedCombined"]!.GetValue<string>(), res["helperVerFile"]!.GetValue<string>());
            Assert.Equal(res["expectedCombined"]!.GetValue<string>(), res["pingAfterHelperEdit"]!.GetValue<string>());
            Assert.False(res["helperUpdateDisabledOk"]!.GetValue<bool>());
            Assert.True(res["v2ReplacedByEnsure"]!.GetValue<bool>());
            Assert.True(res["v2GoneAfterEnsure"]!.GetValue<bool>());
            Assert.Equal(res["expectedW3Hash"]!.GetValue<string>(), res["afterEnsureHash"]!.GetValue<string>());
            Assert.Equal(res["hFileHash"]!.GetValue<string>(), res["missingHash"]!.GetValue<string>());
            Assert.True(res["emptyHashEvicted"]!.GetValue<bool>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
