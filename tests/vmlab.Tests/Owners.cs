using System.Diagnostics;
using Xunit;

namespace Vmlab.Tests;

// Runs functions straight out of the shipped PowerShell scripts, in Windows PowerShell like the service does.
static class Ps
{
    internal static readonly string Scripts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "scripts"));

    public static string Run(string script, string function, string call) =>
        Run(script, new[] { function }, call);

    public static string Run(string script, string[] functions, string call) =>
        RunFile(Path.Combine(Scripts, script), functions, call);

    internal static string RunFile(string fullPath, string[] functions, string call, bool strict = false)
    {
        var path = fullPath.Replace("'", "''");
        var defs = string.Join(" ", functions.Select(f =>
            $". ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq '{f}' }}, $true).Extent.Text));"));
        var prefix = strict ? "Set-StrictMode -Version Latest; " : "";
        var code = $"{prefix}$ErrorActionPreference = 'Stop'; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$null); {defs} {call}";
        return RunCode(code);
    }

    public static string RunCode(string code)
    {
        var psi = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var x in new[] { "-NoProfile", "-NonInteractive", "-Command", code }) psi.ArgumentList.Add(x);
        psi.Environment.Remove("PSModulePath");
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd(); p.WaitForExit();
        Assert.True(p.ExitCode == 0 && e.Length == 0, e);
        return o.Trim();
    }
}

public class Owners
{
    const string Alice = "S-1-5-21-1-2-3-1001", Bob = "S-1-5-21-1-2-3-1002";

    [Theory]
    [InlineData($"vmlab;{Alice}", Alice, "false", false, "True")]   // own VM
    [InlineData($"vmlab;{Bob}", Alice, "false", false, "False")]    // someone else's
    [InlineData($"vmlab;{Bob}", Alice, "false", true, "False")]     // not an admin
    [InlineData($"vmlab;{Bob}", Alice, "true", true, "True")]       // elevated admin, by name
    [InlineData($"vmlab;{Bob}", Alice, "true", false, "False")]     // admins' list/rm --all still only show their own
    [InlineData("vmlab", Alice, "false", false, "True")]            // made by vmlab 0.2: shared
    [InlineData("", Alice, "true", true, "False")]                  // not a vmlab VM
    [InlineData("my vm", Alice, "true", true, "False")]
    [InlineData($"vmlab;{Alice}", "", "false", false, "False")]     // no caller
    [InlineData("vmlab-standby", Alice, "true", true, "False")]     // internal standby VM: never exposed
    [InlineData("vmlab-standby;default;100-1;172.25.0.1;abcd", Alice, "true", true, "False")]
    [InlineData("vmlab-standby-building", Alice, "true", true, "False")]
    [InlineData("vmlab-standby-building;default", Alice, "true", true, "False")]
    public void OnlyTheCreatorUsesAVm(string notes, string caller, string admin, bool allowAdmin, string expected) =>
        Assert.Equal(expected, Ps.Run("vmlab-core.ps1", "Test-Owner", $"Test-Owner '{notes}' '{caller}' '{admin}'{(allowAdmin ? " -AllowAdmin" : "")}"));
}

public class CoreFunctions
{
    static readonly string ScriptsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "scripts"));

    static string RunPs(string code)
    {
        var psi = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var x in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", code }) psi.ArgumentList.Add(x);
        psi.Environment.Remove("PSModulePath");
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd(); p.WaitForExit();
        Assert.True(p.ExitCode == 0 && e.Length == 0, $"exit={p.ExitCode} err={e} out={o}");
        return o.Trim();
    }

    [Fact]
    public void EnsureVmRunningWaitsForStoppingBeforeStarting()
    {
        var script = @"
          $script:states = @('Stopping', 'Stopping', 'Off', 'Off')
          $script:idx = 0
          $script:started = 0
          function Get-VM([string]$Name) {
            $s = $script:states[[Math]::Min($script:idx, $script:states.Length - 1)]
            $script:idx++
            [pscustomobject]@{ State = $s }
          }
          function Start-VM([string]$Name) { $script:started++ }
          function Resume-VM([string]$Name) { throw 'unexpected Resume-VM' }
          Ensure-VmRunning 'demo' 5
          ""started=$script:started"""
        ;
        Assert.Equal("started=1", Ps.Run("vmlab-core.ps1", "Ensure-VmRunning", script));
    }

    [Fact]
    public void EnsureVmRunningResumesPausedVm()
    {
        var script = @"
          $script:resumed = 0
          function Get-VM([string]$Name) { [pscustomobject]@{ State = 'Paused' } }
          function Start-VM([string]$Name) { throw 'unexpected Start-VM' }
          function Resume-VM([string]$Name) { $script:resumed++ }
          Ensure-VmRunning 'demo' 5
          ""resumed=$script:resumed"""
        ;
        Assert.Equal("resumed=1", Ps.Run("vmlab-core.ps1", "Ensure-VmRunning", script));
    }

    [Fact]
    public void WorkerShellPrefersSystemPwshAndFallsBack()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-pf-").FullName;
        try
        {
            Assert.Equal("powershell.exe", PipeServer.Worker.ResolveShell(true, dir));
            var pwshDir = Path.Combine(dir, "PowerShell", "7");
            Directory.CreateDirectory(pwshDir);
            var pwsh = Path.Combine(pwshDir, "pwsh.exe");
            File.WriteAllText(pwsh, "");
            Assert.Equal(pwsh, PipeServer.Worker.ResolveShell(true, dir));
            Assert.Equal("powershell.exe", PipeServer.Worker.ResolveShell(false, dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void EnvironmentExitInJobWorkerReturnsCodeAndNextJobStillRuns()
    {
        // Scenario 14.1: [Environment]::Exit(3) inside a job runs in its isolated job-worker.ps1 child process
        // (returning exit 3) without harming the caller, and a subsequent job runs cleanly with full isolation.
        var dir = Directory.CreateTempSubdirectory("vmlab-jw-").FullName;
        try
        {
            var worker = Path.Combine(ScriptsDir, "job-worker.ps1");
            var s1 = Path.Combine(dir, "j1.ps1");
            var s2 = Path.Combine(dir, "j2.ps1");
            File.WriteAllText(s1, "Write-Output 'bye'; [Environment]::Exit(3)");
            File.WriteAllText(s2, "[Console]::WriteLine('still-alive'); exit 0");

            static (int Exit, string Out) RunWorker(string workerPath, string jobScript)
            {
                var psi = new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                };
                foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", workerPath }) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!;
                Assert.Equal("@ready", p.StandardOutput.ReadLine());
                p.StandardInput.WriteLine(jobScript);
                p.StandardInput.Close();
                var stdout = p.StandardOutput.ReadToEnd();
                p.WaitForExit(15_000);
                return (p.ExitCode, stdout.Trim());
            }

            var r1 = RunWorker(worker, s1);
            Assert.Equal(3, r1.Exit);
            Assert.Equal("bye", r1.Out);

            var r2 = RunWorker(worker, s2);
            Assert.Equal(0, r2.Exit);
            Assert.Equal("still-alive", r2.Out);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AdminScriptEndingSessionRunsStrictlyOnceWithoutReplay()
    {
        // Scenario 14.2: Invoke-Vm without -AllowRetry must NEVER replay a user script if the session breaks mid-call.
        var script = @"
          $script:Name = 'vm1'
          $script:sessions = @{}
          $script:vmSessionMeta = @{}
          $script:calls = 0
          function Session { [pscustomobject]@{ State = 'Opened' } }
          function Remove-PSSession($s) { }
          function Invoke-Command {
            param($Session, $ScriptBlock, $ArgumentList, $ErrorAction)
            $script:calls++
            $Session.State = 'Broken'
            throw (New-Object System.Management.Automation.Remoting.PSRemotingTransportException 'The Hyper-V socket target process has ended.')
          }
          $threw = $false
          try { Invoke-Vm -ScriptBlock { 'user-script' } } catch { $threw = ($_.Exception.Message -like 'the script ended the VM session*') }
          $callsNoRetry = $script:calls

          $script:calls = 0
          $retried = $false
          function Invoke-Command {
            param($Session, $ScriptBlock, $ArgumentList, $ErrorAction)
            $script:calls++
            if ($script:calls -eq 1) {
              $Session.State = 'Broken'
              throw (New-Object System.Management.Automation.Remoting.PSRemotingTransportException 'stale')
            }
            return 'ok'
          }
          $resRetry = Invoke-Vm -AllowRetry -ScriptBlock { 'probe' }
          ""noRetry=$callsNoRetry;threw=$threw;retryCalls=$script:calls;res=$resRetry"""
        ;
        Assert.Equal("noRetry=1;threw=True;retryCalls=2;res=ok", Ps.Run("vmlab-core.ps1", "Invoke-Vm", script));
    }

    [Fact]
    public async Task ParallelStandbyClaimsAllowExactlyOneWinner()
    {
        // Scenario 14.3: Two parallel 'new' callers contending for 1 standby VM via Try-ClaimStandby's Global mutex
        // must result in exactly 1 winner and 1 clean fallback ($false), with matching Name and Owner.
        var dir = Directory.CreateTempSubdirectory("vmlab-sb-race-").FullName;
        try
        {
            var stateFile = Path.Combine(dir, "state.json");
            var expectedNote = "vmlab-standby;default;100-1;172.25.0.1;abcd";
            File.WriteAllText(stateFile, $$"""{"Id":"sb-id-1","Name":"vmlab-standby-abc","Notes":"{{expectedNote}}","State":"Saved"}""");
            var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");

            var mutexName = "Local\\vmlab-test-" + Guid.NewGuid().ToString("N");
            string MakeCaller(string targetName, string owner) => $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Try-ClaimStandby') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $script:standbyMutexName = '{{mutexName}}'
                $sf = '{{stateFile}}'
                function Read-St { Get-Content -LiteralPath $sf -Raw | ConvertFrom-Json }
                function Write-St($o) { $o | ConvertTo-Json | Set-Content -LiteralPath $sf -Encoding UTF8 }
                function Get-VM {
                  param([string]$Name, [string]$Id, $ErrorAction)
                  $o = Read-St
                  if ($Name) { if ($o.Name -eq $Name) { return $o } else { return $null } }
                  if ($Id) { if ($o.Id -eq $Id) { return $o } else { return $null } }
                  return @($o)
                }
                function Set-VM { param($VM, [string]$Notes, $ErrorAction) Start-Sleep -Milliseconds 150; $o = Read-St; $o.Notes = $Notes; Write-St $o }
                function Rename-VM { param($VM, [string]$NewName, $ErrorAction) Start-Sleep -Milliseconds 150; $o = Read-St; $o.Name = $NewName; Write-St $o }
                $won = Try-ClaimStandby '{{targetName}}' '{{expectedNote}}' '{{owner}}'
                Write-Output $won
                """;

            var t1 = Task.Run(() => RunPs(MakeCaller("vm-one", "S-1-5-21-1-1001")));
            var t2 = Task.Run(() => RunPs(MakeCaller("vm-two", "S-1-5-21-1-1002")));
            var outcomes = await Task.WhenAll(t1, t2);
            Assert.Equal(1, outcomes.Count(x => x == "True"));
            Assert.Equal(1, outcomes.Count(x => x == "False"));

            var finalState = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(stateFile))!.AsObject();
            if (outcomes[0] == "True")
            {
                Assert.Equal("vm-one", finalState["Name"]!.GetValue<string>());
                Assert.Equal("vmlab;S-1-5-21-1-1001", finalState["Notes"]!.GetValue<string>());
            }
            else
            {
                Assert.Equal("vm-two", finalState["Name"]!.GetValue<string>());
                Assert.Equal("vmlab;S-1-5-21-1-1002", finalState["Notes"]!.GetValue<string>());
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void StandbyForImageAIsNotClaimedForImageBOrModifiedFile()
    {
        // Scenario 14.4: Standby notes key binds image name + file identity (size/mtime) + gateway + helper hash.
        var dir = Directory.CreateTempSubdirectory("vmlab-sb-img-").FullName;
        try
        {
            var imgA = Path.Combine(dir, "imageA.vhdx");
            var imgB = Path.Combine(dir, "imageB.vhdx");
            File.WriteAllText(imgA, "image-a-v1");
            File.WriteAllText(imgB, "image-b-v1");
            var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");

            var mutexName = "Local\\vmlab-test-" + Guid.NewGuid().ToString("N");
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Get-ImageFileIdentity','Get-ExpectedStandbyNote','Try-ClaimStandby') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $script:standbyMutexName = '{{mutexName}}'
                $images = '{{dir}}'
                $script:helperHash = 'h123'
                $imageInfo = @{
                  imageA = [pscustomobject]@{ file = 'imageA.vhdx' }
                  imageB = [pscustomobject]@{ file = 'imageB.vhdx' }
                }
                $noteA = Get-ExpectedStandbyNote 'imageA' '172.25.0.1'
                $noteB = Get-ExpectedStandbyNote 'imageB' '172.25.0.1'
                $sb = [pscustomobject]@{ Id = 'id1'; Name = 'vmlab-standby-1'; Notes = $noteA; State = 'Saved' }
                function Get-VM { param([string]$Name, [string]$Id, $ErrorAction) if ($Name) { return $null }; @($sb) }
                function Set-VM { throw 'should not claim mismatched standby' }
                function Rename-VM { throw 'should not claim mismatched standby' }
                $claimForB = Try-ClaimStandby 'vm-b' $noteB 'S-1-5-21-1'
                Set-Content -LiteralPath '{{imgA}}' -Value 'image-a-v2-rebuilt' -Encoding ASCII
                $noteA2 = Get-ExpectedStandbyNote 'imageA' '172.25.0.1'
                $claimAfterRebuild = Try-ClaimStandby 'vm-a2' $noteA2 'S-1-5-21-1'
                "claimB=$claimForB;claimRebuild=$claimAfterRebuild;sameKey=$($noteA -eq $noteA2)"
                """;
            Assert.Equal("claimB=False;claimRebuild=False;sameKey=False", RunPs(code));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ListJsonExcludesStandbyVms()
    {
        // Scenario 14.5: Standby VMs must never appear in vmlab list or list --json output.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var code = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
            . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Test-Owner' }, $true).Extent.Text))
            $owner = 'S-1-5-21-1-1001'
            $all = @(
              [pscustomobject]@{ Name = 'user-vm1'; Notes = "vmlab;$owner" },
              [pscustomobject]@{ Name = 'vmlab-standby-111'; Notes = 'vmlab-standby;default;100-1;172.25.0.1;h1' },
              [pscustomobject]@{ Name = 'vmlab-standby-222'; Notes = 'vmlab-standby-building' },
              [pscustomobject]@{ Name = 'other-user-vm'; Notes = 'vmlab;S-1-5-21-1-9999' }
            )
            $listed = @($all | Where-Object { Test-Owner $_.Notes $owner 'true' } | ForEach-Object { @{ name = $_.Name } })
            ConvertTo-Json -InputObject $listed -Compress
            """;
        var json = RunPs(code);
        var arr = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsArray();
        var item = Assert.Single(arr);
        Assert.Equal("user-vm1", item!["name"]!.GetValue<string>());
    }

    [Fact]
    public void EnsureVmRunningWaitsForStartingWithoutDoubleStart()
    {
        var script = @"
          $script:states = @('Starting', 'Starting', 'Running', 'Running')
          $script:idx = 0
          $script:started = 0
          function Get-VM([string]$Name) {
            $s = $script:states[[Math]::Min($script:idx, $script:states.Length - 1)]
            $script:idx++
            [pscustomobject]@{ State = $s }
          }
          function Start-VM([string]$Name) { $script:started++ }
          function Resume-VM([string]$Name) { throw 'unexpected Resume-VM' }
          Ensure-VmRunning 'demo' 5
          ""started=$script:started"""
        ;
        Assert.Equal("started=0", Ps.Run("vmlab-core.ps1", "Ensure-VmRunning", script));
    }

    [Fact]
    public void CancelOnlyTargetsItsOwnJobAndNeverKillsRecorder()
    {
        // B8 + Scenario 14.6: vmlab-core.ps1 cancel signals guest-helper via cancel-$jid.flag (never reading a
        // desktop-writable outbox PID file), reads only admin-only C:\vmlab\admin\pid-$jid.txt, removes stale admin
        // PID/flag/script files after taskkill, scopes legacy WMI fallback strictly to $escapedJid, and never touches
        // vmlab-ui.exe __record processes.
        var coreText = File.ReadAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1"));
        var cancelIdx = coreText.IndexOf("'cancel' {", StringComparison.Ordinal);
        Assert.True(cancelIdx > 0);
        var nextVerbIdx = coreText.IndexOf("'cp-in' {", cancelIdx, StringComparison.Ordinal);
        var cancelCode = string.Join("\n", coreText[cancelIdx..nextVerbIdx].Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
        Assert.Contains(@"C:\vmlab\cancel\cancel-$jid.flag", cancelCode);
        Assert.Contains(@"C:\vmlab\admin\pid-$jid.txt", cancelCode);
        Assert.Contains(@"Remove-Item -LiteralPath $adminPidFile", cancelCode);
        Assert.DoesNotContain(@"C:\vmlab\outbox\pid-", cancelCode);
        Assert.DoesNotContain("vmlab-ui.exe", cancelCode);
    }

    [Fact]
    public void CancelRemovesStaleAdminPidAndJobFilesForCancelledJobOnly()
    {
        // Executing the exact cancel remote scriptblock (with C:\vmlab redirected to a temp folder) must remove
        // pid-$jid.txt, cancel-$jid.flag, and $jid.script.ps1 for a cancelled admin job without creating a desktop
        // flag, and for a desktop job write only under cancel\ without touching admin\ or other jobs (H6 + L4).
        var coreText = File.ReadAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1"));
        var cancelIdx = coreText.IndexOf("'cancel' {", StringComparison.Ordinal);
        var nextVerbIdx = coreText.IndexOf("'cp-in' {", cancelIdx, StringComparison.Ordinal);
        var cancelSection = coreText[cancelIdx..nextVerbIdx];
        var sbMatch = System.Text.RegularExpressions.Regex.Match(cancelSection, @"-ScriptBlock\s*\{([\s\S]*?)\r?\n      \}");
        Assert.True(sbMatch.Success);

        var dir = Directory.CreateTempSubdirectory("vmlab-cancel-").FullName;
        try
        {
            var adminDir = Path.Combine(dir, "admin");
            var cancelDir = Path.Combine(dir, "cancel");
            Directory.CreateDirectory(adminDir);
            Directory.CreateDirectory(cancelDir);
            File.WriteAllText(Path.Combine(adminDir, "pid-job-1111.txt"), "99999999");
            File.WriteAllText(Path.Combine(adminDir, "job-1111.script.ps1"), "Start-Sleep 60");
            File.WriteAllText(Path.Combine(adminDir, "pid-job-other.txt"), "88888888");

            var body = sbMatch.Groups[1].Value.Replace(@"C:\vmlab", dir);
            var scriptFile = Path.Combine(dir, "run-cancel.ps1");
            File.WriteAllText(scriptFile, body);

            var stubInit = "function Protect-VmlabTree { }; function Assert-NoReparsePoint([string]$p) { }";
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $global:killed = @()
                function taskkill { $global:killed += ($args -join ' ') }
                function Get-CimInstance { @() }
                & '{{scriptFile}}' '{{stubInit}}' 'job-1111' 'admin'
                $gonePid = -not (Test-Path '{{Path.Combine(adminDir, "pid-job-1111.txt")}}')
                $goneFlag = -not (Test-Path '{{Path.Combine(adminDir, "cancel-job-1111.flag")}}')
                $goneScript = -not (Test-Path '{{Path.Combine(adminDir, "job-1111.script.ps1")}}')
                $noDeskOrphan = -not (Test-Path '{{Path.Combine(cancelDir, "cancel-job-1111.flag")}}')
                $keptOther = Test-Path '{{Path.Combine(adminDir, "pid-job-other.txt")}}'

                & '{{scriptFile}}' '{{stubInit}}' 'job-2222' 'desktop'
                $hasDeskFlag = Test-Path '{{Path.Combine(cancelDir, "cancel-job-2222.flag")}}'
                $noAdminOrphan = -not (Test-Path '{{Path.Combine(adminDir, "cancel-job-2222.flag")}}')
                "killed=$($global:killed -join '|');gonePid=$gonePid;goneFlag=$goneFlag;goneScript=$goneScript;noDeskOrphan=$noDeskOrphan;keptOther=$keptOther;hasDeskFlag=$hasDeskFlag;noAdminOrphan=$noAdminOrphan"
                """;
            Assert.Equal("killed=/PID 99999999 /T /F;gonePid=True;goneFlag=True;goneScript=True;noDeskOrphan=True;keptOther=True;hasDeskFlag=True;noAdminOrphan=True", RunPs(code));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void StandbyDiskFloorAvoidsDeadlockingNew()
    {
        // standby-prepare requires >= 28 GB free (so allocating a ~5.4 GB standby never drops C: below new's 20 GB floor);
        // new allows claiming an already-allocated standby down to 14 GB free while keeping 20 GB for cold creation.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-diskfloor-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            File.WriteAllText(Path.Combine(imgDir, "master.vhdx"), "fake-base");
            var rPrep = Path.Combine(dir, "prep.json");
            var rClaim18 = Path.Combine(dir, "claim18.json");
            var rCold18 = Path.Combine(dir, "cold18.json");
            var rClaim12 = Path.Combine(dir, "claim12.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:helperHash = 'h1'
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $true; allowedSids = @('S-1-5-21-1') }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'master.vhdx'; windows = 'Windows 11' } }
                }
                function Progress($m) { }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-VM { param([string]$Name, $ErrorAction) @() }
                function Get-DefaultSwitchGateway { '172.25.0.1' }
                function Get-ExpectedStandbyNote($i, $g) { "vmlab-standby;$i;1-1;$g;h1" }
                function Start-VM($Name) { }
                function Wait-Desktop { }

                # 1) standby-prepare at 25 GB free must skip (below 28 GB floor).
                $script:fakeDisk = 25.0
                function Get-FreeDiskGB($p) { $script:fakeDisk }
                Invoke-Request -Verb 'standby-prepare' -Result '{{rPrep}}'

                # 2) new at 18 GB free with ready standby must claim and succeed (>= 14 GB standby floor).
                $script:fakeDisk = 18.0
                $script:claimOk = $true
                function Try-ClaimStandby($n, $e, $o) { $script:claimOk }
                Invoke-Request -Verb 'new' -Name 'sb-ok' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rClaim18}}'

                # 3) new at 18 GB free with NO standby must fail with 20 GB cold-creation error.
                $script:claimOk = $false
                Invoke-Request -Verb 'new' -Name 'cold-fail' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rCold18}}'

                # 4) new at 12 GB free even with ready standby must refuse (< 14 GB floor) and fail with 20 GB error.
                $script:fakeDisk = 12.0
                $script:claimOk = $true
                Invoke-Request -Verb 'new' -Name 'low-fail' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rClaim12}}'
                """;
            RunPs(code);

            var prep = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rPrep))!.AsObject();
            Assert.True(prep["ok"]!.GetValue<bool>());
            Assert.Equal("low-resources", prep["skipped"]!.GetValue<string>());

            var claim18 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rClaim18))!.AsObject();
            Assert.True(claim18["ok"]!.GetValue<bool>());
            Assert.True(claim18["standby"]!.GetValue<bool>());

            var cold18 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rCold18))!.AsObject();
            Assert.False(cold18["ok"]!.GetValue<bool>());
            Assert.Contains("20 GB needed", cold18["error"]!.GetValue<string>());

            var claim12 = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rClaim12))!.AsObject();
            Assert.False(claim12["ok"]!.GetValue<bool>());
            Assert.Contains("20 GB needed", claim12["error"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void BrokenPipeUnconditionalDisconnectAllowsImmediateReuse()
    {
        // B1: When a client disconnects abruptly so pipe.IsConnected becomes false, unconditional Disconnect()
        // resets the single hardened server handle so the next client connects immediately without spinning.
        var helperPath = Path.Combine(ScriptsDir, "guest-helper.ps1");
        var helperText = File.ReadAllText(helperPath);
        Assert.DoesNotContain("if ($pipe.IsConnected)", helperText);
        Assert.Contains("try { $pipe.Disconnect() } catch { }", helperText);

        var pipeName = "vmlab-test-b1-" + Guid.NewGuid().ToString("N")[..8];
        var typeMatch = System.Text.RegularExpressions.Regex.Match(helperText, @"Add-Type -TypeDefinition @""([\s\S]*?)""@");
        Assert.True(typeMatch.Success);
        var csDef = typeMatch.Groups[1].Value;
        var csFile = Path.Combine(Path.GetTempPath(), pipeName + ".cs");
        File.WriteAllText(csFile, csDef);
        try
        {
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                Add-Type -TypeDefinition (Get-Content -LiteralPath '{{csFile}}' -Raw)
                $sec = New-Object System.IO.Pipes.PipeSecurity
                $sec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule(([Security.Principal.WindowsIdentity]::GetCurrent().User), [System.IO.Pipes.PipeAccessRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow)))
                $srv = [VmlabGuestNet]::CreateHardenedServer('{{pipeName}}', $sec)
                try {
                  # Client 1 connects and disconnects immediately without reading (simulating Ctrl+C mid-call).
                  $ar = $srv.BeginWaitForConnection($null, $null)
                  $c1 = New-Object System.IO.Pipes.NamedPipeClientStream('.', '{{pipeName}}', [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)
                  $c1.Connect(2000)
                  $srv.EndWaitForConnection($ar)
                  $c1.Dispose()
                  try { [VmlabGuestNet]::WriteLineBounded($srv, '{"ok":true}', 1000, $true) } catch { }
                  $isConnAfterBreak = $srv.IsConnected
                  try { $srv.Disconnect() } catch { }

                  # Client 2 must immediately succeed on the reused single-instance server handle.
                  $ar2 = $srv.BeginWaitForConnection($null, $null)
                  $c2 = New-Object System.IO.Pipes.NamedPipeClientStream('.', '{{pipeName}}', [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)
                  $c2.Connect(2000)
                  $srv.EndWaitForConnection($ar2)
                  [VmlabGuestNet]::WriteLineBounded($c2, '{"op":"ping"}', 1000, $false)
                  $req = [VmlabGuestNet]::ReadLineBounded($srv, 65536, 1000)
                  $psBg = [powershell]::Create()
                  $null = $psBg.AddScript('param($s) [VmlabGuestNet]::WriteLineBounded($s, ''{"ok":true,"reused":true}'', 2000, $true)').AddArgument($srv)
                  $bgAr = $psBg.BeginInvoke()
                  $resp = [VmlabGuestNet]::ReadLineBounded($c2, 65536, 2000)
                  $c2.Dispose()
                  $null = $psBg.EndInvoke($bgAr)
                  $psBg.Dispose()
                  try { $srv.Disconnect() } catch { }
                  "conn=$isConnAfterBreak;req=$req;resp=$resp"
                } finally { $srv.Dispose() }
                """;
            var outText = RunPs(code);
            Assert.Contains("req={\"op\":\"ping\"}", outText);
            Assert.Contains("resp={\"ok\":true,\"reused\":true}", outText);
        }
        finally { try { File.Delete(csFile); } catch { } }
    }

    [Fact]
    public void StandbyResetPreservesOwnerNotesAfterSnapshotRestore()
    {
        // B2: Resetting a standby-claimed VM restores vmlab-clean (taken while Notes was vmlab-standby-building;default).
        // reset must save the owner's Notes before Restore-VMSnapshot and immediately re-apply them afterwards.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var resFile = Path.Combine(Path.GetTempPath(), $"vmlab-b2-{Guid.NewGuid():N}.json");
        try
        {
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $script:cleanCheckpoint = 'vmlab-clean'
                $script:vmState = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'my-vm'; Notes = 'vmlab;S-1-5-21-1-1001'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(1) }
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Progress($m) { }
                function Get-VM { param([string]$Name, [guid]$Id, $ErrorAction) if ($Name -eq 'my-vm' -or $Id -eq $script:vmState.Id -or (-not $Name -and -not $Id)) { $script:vmState } }
                function Get-VMNetworkAdapter { param($VMName, $ErrorAction) @() }
                function Get-VMSnapshot { param([string]$VMName, [string]$Name, $ErrorAction) [pscustomobject]@{ Name = $Name } }
                function Restore-VMSnapshot { param($VMSnapshot, [switch]$Confirm) $script:vmState.Notes = 'vmlab-standby-building;default' }
                function Set-VM { param($VM, [string]$Name, [string]$Notes) $script:vmState.Notes = $Notes }
                function Ensure-VmRunning($n) { }
                function Wait-Desktop([switch]$AllowRetryStart) { }
                Invoke-Request -Verb 'reset' -Name 'my-vm' -Owner 'S-1-5-21-1-1001' -Admin 'false' -Result '{{resFile}}'
                $script:vmState.Notes
                """;
            var notesAfter = RunPs(code);
            Assert.Equal("vmlab;S-1-5-21-1-1001", notesAfter);
            var res = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(resFile))!.AsObject();
            Assert.True(res["ok"]!.GetValue<bool>());
        }
        finally { try { File.Delete(resFile); } catch { } }
    }

    [Fact]
    public void TailCapturePreservesStdoutWhenChildInheritsPipeHandles()
    {
        // B3: When a job spawns a lingering child that inherits stdout/stderr pipe handles, TailCapture.Finish must
        // preserve all captured output instead of returning empty string on EOF wait timeout.
        var helperText = File.ReadAllText(Path.Combine(ScriptsDir, "guest-helper.ps1"));
        var typeMatch = System.Text.RegularExpressions.Regex.Match(helperText, @"Add-Type -TypeDefinition @""([\s\S]*?)""@");
        Assert.True(typeMatch.Success);
        var dir = Directory.CreateTempSubdirectory("vmlab-b3-").FullName;
        try
        {
            var csFile = Path.Combine(dir, "net.cs");
            var jobScript = Path.Combine(dir, "job.ps1");
            var childPidFile = Path.Combine(dir, "child.pid");
            File.WriteAllText(csFile, typeMatch.Groups[1].Value);
            File.WriteAllText(jobScript, $$"""
                $cp = Start-Process -NoNewWindow -PassThru ping -ArgumentList '-n 10 127.0.0.1'
                Set-Content -LiteralPath '{{childPidFile}}' -Value "$($cp.Id)" -Encoding ASCII
                Write-Output 'after-bg-marker'
                """);
            var workerPath = Path.Combine(ScriptsDir, "job-worker.ps1");
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                Add-Type -TypeDefinition (Get-Content -LiteralPath '{{csFile}}' -Raw)
                $psi = New-Object System.Diagnostics.ProcessStartInfo 'powershell.exe'
                $psi.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{{workerPath}}"'
                $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
                $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
                $psi.StandardOutputEncoding = [Text.Encoding]::UTF8; $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
                $p = [System.Diagnostics.Process]::Start($psi)
                $outCap = $null; $errCap = $null
                try {
                  $ready = $p.StandardOutput.ReadLine()
                  if ($ready -ne '@ready') { throw "not ready: $ready" }
                  $outCap = New-Object VmlabGuestNet+TailCapture ($p.StandardOutput, 262144)
                  $errCap = New-Object VmlabGuestNet+TailCapture ($p.StandardError, 262144)
                  $p.StandardInput.WriteLine('{{jobScript}}')
                  $p.StandardInput.Close()
                  $null = $p.WaitForExit(15000)
                  $stdout = $outCap.Finish(750)
                  $stderr = $errCap.Finish(250)
                  Write-Output $stdout
                } finally {
                  if ($outCap) { $outCap.Dispose() }
                  if ($errCap) { $errCap.Dispose() }
                  try { $p.Dispose() } catch { }
                  if (Test-Path '{{childPidFile}}') {
                    $cid = [int](Get-Content '{{childPidFile}}' -Raw).Trim()
                    try { Stop-Process -Id $cid -Force -ErrorAction SilentlyContinue } catch { }
                  }
                }
                """;
            var stdout = RunPs(code);
            Assert.Contains("after-bg-marker", stdout);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void VerifyHelperPidRejectsSpoofedCommandLineAndLivePidOverwrite()
    {
        // B4: Verify-HelperPid must anchor ExecutablePath & CommandLine end-to-end and refuse to overwrite helper.pid
        // while a different legitimate saved PID is still alive.
        var coreText = File.ReadAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1"));
        var initMatch = System.Text.RegularExpressions.Regex.Match(coreText, @"\$script:GuestClientInit\s*=\s*@'\r?\n([\s\S]*?)\r?\n'@");
        Assert.True(initMatch.Success);
        var dir = Directory.CreateTempSubdirectory("vmlab-b4-").FullName;
        try
        {
            var pidFile = Path.Combine(dir, "helper.pid");
            // Point the helper.pid path to our temp directory and neutralize ACL writes for unit testing.
            var snippet = initMatch.Groups[1].Value
                .Replace(@"C:\vmlab\admin\helper.pid", pidFile);
            var snippetFile = Path.Combine(dir, "init.ps1");
            File.WriteAllText(snippetFile, snippet);

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{snippetFile}}'
                function Protect-VmlabAdminDir { }
                $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
                $script:mockProcs = @{
                  1001 = [pscustomobject]@{ ProcessId = 1001; SessionId = 1; ExecutablePath = $psExe; CommandLine = "`"$psExe`" -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File C:\vmlab\guest-helper.ps1" }
                  1002 = [pscustomobject]@{ ProcessId = 1002; SessionId = 1; ExecutablePath = $psExe; CommandLine = 'powershell.exe -Command "evil; # -File C:\vmlab\guest-helper.ps1"' }
                  1003 = [pscustomobject]@{ ProcessId = 1003; SessionId = 1; ExecutablePath = 'C:\Temp\powershell.exe'; CommandLine = 'powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File C:\vmlab\guest-helper.ps1' }
                  1004 = [pscustomobject]@{ ProcessId = 1004; SessionId = 0; ExecutablePath = $psExe; CommandLine = 'powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File C:\vmlab\guest-helper.ps1' }
                }
                function Get-CimInstance {
                  param($ClassName, $Filter, $ErrorAction)
                  if ($Filter -match 'ProcessId=(\d+)') { return $script:mockProcs[[int]$Matches[1]] }
                  $null
                }
                $rSpoof = Verify-HelperPid 1002
                $rBadPath = Verify-HelperPid 1003
                $rSess0 = Verify-HelperPid 1004
                $rGood = Verify-HelperPid 1001

                # Simulate an alive saved PID (this test process itself) and confirm a different PID is rejected without overwriting helper.pid.
                $me = [System.Diagnostics.Process]::GetCurrentProcess()
                $myTicks = $me.StartTime.ToUniversalTime().Ticks
                Set-Content -LiteralPath '{{pidFile}}' -Value "$($me.Id);$myTicks" -Encoding ASCII
                $rOverwrite = Verify-HelperPid 1001
                $savedAfter = (Get-Content -LiteralPath '{{pidFile}}' -Raw).Trim()
                $rSelf = Verify-HelperPid ([uint32]$me.Id)
                "spoof=$rSpoof;badPath=$rBadPath;sess0=$rSess0;good=$rGood;overwrite=$rOverwrite;self=$rSelf;kept=$($savedAfter -eq ""$($me.Id);$myTicks"")"
                """;
            Assert.Equal("spoof=False;badPath=False;sess0=False;good=True;overwrite=False;self=True;kept=True", RunPs(code));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ImageOfMatchesCanonicalFullPathDespiteCheckpointBasenameCollision()
    {
        // B5: A VM named 'default' made from images\custom.vhdx with a checkpoint has parent clones\default.vhdx ->
        // images\custom.vhdx. Image-Of must match canonical full paths against $images and return 'custom', not 'default'.
        var script = @"
          $images = 'C:\ProgramData\vmlab\images'
          $imageInfo = @{
            default = [pscustomobject]@{ file = 'default.vhdx' }
            custom  = [pscustomobject]@{ file = 'custom.vhdx' }
          }
          $script:parents = @{
            'C:\ProgramData\vmlab\clones\default_GUID.avhdx' = 'C:\ProgramData\vmlab\clones\default.vhdx'
            'C:\ProgramData\vmlab\clones\default.vhdx'       = 'C:\ProgramData\vmlab\images\custom.vhdx'
            'C:\ProgramData\vmlab\clones\orphan.vhdx'        = 'C:\Other\missing.vhdx'
          }
          function Get-VMHardDiskDrive {
            param($VMName, $ErrorAction)
            if ($VMName -eq 'default') { [pscustomobject]@{ Path = 'C:\ProgramData\vmlab\clones\default_GUID.avhdx' } }
            elseif ($VMName -eq 'orphan') { [pscustomobject]@{ Path = 'C:\ProgramData\vmlab\clones\orphan.vhdx' } }
          }
          function Get-VHD {
            param($Path, $ErrorAction)
            [pscustomobject]@{ ParentPath = $script:parents[$Path] }
          }
          $a = Image-Of 'default'
          $b = Image-Of 'orphan'
          ""a=$a;bIsNull=$($null -eq $b)"""
        ;
        Assert.Equal("a=custom;bIsNull=True", Ps.Run("vmlab-core.ps1", "Image-Of", script));
    }

    [Fact]
    public void PullFileTransfersChunksRetriesAndBlocksMaliciousResponses()
    {
        // H5: Covers Pull-File multi-chunk raw + adaptive GZip transfer, transient session-reset retry, and host-side
        // security guards (GZip bomb > 4 MB, forged length mismatch, oversized raw chunk, disk-budget exhaustion).
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-pull-").FullName;
        try
        {
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Get-HostFileBudget','Pull-File') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $Name = 'vm1'; $sessions = @{ vm1 = 's1' }; $vmSessionMeta = @{ vm1 = @{} }
                function Session { $sessions[$Name] = 's-open'; 's-open' }
                function Remove-PSSession($s) { }
                $script:budget = 64MB
                function Get-HostFileBudget($f) { $script:budget }

                # 1) Multi-chunk compressible + transient retry on attempt 1
                $src1 = '{{Path.Combine(dir, "src1.txt")}}'
                $dst1 = '{{Path.Combine(dir, "dst1.txt")}}'
                $payload1 = [Text.Encoding]::UTF8.GetBytes(("hello-vmlab-compress-line-0123456789`n" * 130000))
                [IO.File]::WriteAllBytes($src1, $payload1)
                $script:failOnce = $true
                function Invoke-Command {
                  param($Session, $ArgumentList, $ErrorAction, $ScriptBlock)
                  if ($script:failOnce) { $script:failOnce = $false; throw 'transient PSRP error' }
                  & $ScriptBlock @ArgumentList
                }
                Pull-File $src1 $dst1 -TryCompress
                $h1 = (Get-FileHash $src1 -Algorithm SHA256).Hash -eq (Get-FileHash $dst1 -Algorithm SHA256).Hash

                # 2) Multi-chunk incompressible raw bytes
                $src2 = '{{Path.Combine(dir, "src2.bin")}}'
                $dst2 = '{{Path.Combine(dir, "dst2.bin")}}'
                $b2 = New-Object byte[] (4MB + 12345); (New-Object Random 7).NextBytes($b2)
                [IO.File]::WriteAllBytes($src2, $b2)
                Pull-File $src2 $dst2 -TryCompress
                $h2 = (Get-FileHash $src2 -Algorithm SHA256).Hash -eq (Get-FileHash $dst2 -Algorithm SHA256).Hash

                # 3) Adversarial: GZip bomb expanding past 4 MB chunk cap
                $msBomb = New-Object IO.MemoryStream
                $gsBomb = New-Object IO.Compression.GZipStream($msBomb, [IO.Compression.CompressionLevel]::Fastest, $true)
                $zeros = New-Object byte[] (5MB)
                $gsBomb.Write($zeros, 0, $zeros.Length); $gsBomb.Dispose()
                $bombBytes = $msBomb.ToArray(); $msBomb.Dispose()
                function Invoke-Command { param($Session, $ArgumentList, $ErrorAction, $ScriptBlock) @{ d = $bombBytes; n = 4MB; gz = $true } }
                $bombBlocked = $false
                try { Pull-File 'C:\x' '{{Path.Combine(dir, "bomb.bin")}}' -TryCompress } catch { $bombBlocked = ($_.Exception.Message -like '*other than file data*') }

                # 4) Adversarial: Forged n mismatch (raw length != n)
                function Invoke-Command { param($Session, $ArgumentList, $ErrorAction, $ScriptBlock) @{ d = [byte[]](1,2,3); n = 10; gz = $false } }
                $mismatchBlocked = $false
                try { Pull-File 'C:\x' '{{Path.Combine(dir, "mis.bin")}}' } catch { $mismatchBlocked = ($_.Exception.Message -like '*other than file data*') }

                # 5) Adversarial: Oversized raw chunk (> 4 MB)
                $over = New-Object byte[] (4MB + 1)
                function Invoke-Command { param($Session, $ArgumentList, $ErrorAction, $ScriptBlock) @{ d = $over; n = $over.Length; gz = $false } }
                $overBlocked = $false
                try { Pull-File 'C:\x' '{{Path.Combine(dir, "over.bin")}}' } catch { $overBlocked = ($_.Exception.Message -like '*other than file data*') }

                # 6) Adversarial: Budget exhaustion
                $script:budget = 100
                function Invoke-Command { param($Session, $ArgumentList, $ErrorAction, $ScriptBlock) @{ d = (New-Object byte[] 200); n = 200; gz = $false } }
                $budgetBlocked = $false
                try { Pull-File 'C:\x' '{{Path.Combine(dir, "bud.bin")}}' } catch { $budgetBlocked = ($_.Exception.Message -like '*not enough free disk space*') }

                "h1=$h1;h2=$h2;bomb=$bombBlocked;mismatch=$mismatchBlocked;over=$overBlocked;budget=$budgetBlocked"
                """;
            Assert.Equal("h1=True;h2=True;bomb=True;mismatch=True;over=True;budget=True", RunPs(code));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ProtectVmlabTreeRejectsReparsePointsAndHasNoBooleanCache()
    {
        // H6: Assert-NoReparsePoint must refuse directory junctions/symlinks and GuestClientInit must not cache a boolean.
        var coreText = File.ReadAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1"));
        var initMatch = System.Text.RegularExpressions.Regex.Match(coreText, @"\$script:GuestClientInit\s*=\s*@'\r?\n([\s\S]*?)\r?\n'@");
        Assert.True(initMatch.Success);
        Assert.DoesNotContain("adminDirSecured", initMatch.Groups[1].Value);
        Assert.Contains("SetOwner(", initMatch.Groups[1].Value);

        var dir = Directory.CreateTempSubdirectory("vmlab-h6-").FullName;
        try
        {
            var realTarget = Path.Combine(dir, "real");
            var junction = Path.Combine(dir, "link");
            Directory.CreateDirectory(realTarget);
            var snippetFile = Path.Combine(dir, "init.ps1");
            File.WriteAllText(snippetFile, initMatch.Groups[1].Value);

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{snippetFile}}'
                $null = New-Item -ItemType Junction -Path '{{junction}}' -Target '{{realTarget}}'
                $threw = $false
                try { Assert-NoReparsePoint '{{junction}}' } catch { $threw = ($_.Exception.Message -like '*reparse point*') }
                $normalOk = $true
                try { Assert-NoReparsePoint '{{realTarget}}' } catch { $normalOk = $false }
                "threw=$threw;normalOk=$normalOk"
                """;
            Assert.Equal("threw=True;normalOk=True", RunPs(code));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void HeartbeatCheckIsLanguageIndependentAndWaitDesktopFallsThrough()
    {
        // H7: Test-VmHeartbeatOk matches by GUID + non-localized PrimaryOperationalStatus='Ok', and Wait-Desktop falls
        // through to PowerShell Direct after HeartbeatGraceSec when Heartbeat is disabled/unavailable.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var code = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
            foreach ($fn in 'Test-VmHeartbeatOk','Wait-Desktop') {
              . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
            }
            # 1) Localized Heartbeat service name with standard GUID and enum Ok
            function Get-VMIntegrationService {
              param($VMName, $ErrorAction)
              @([pscustomobject]@{ Id = 'Microsoft:1234\84E2B2A2-4929-4248-A510-B1A808F04F11'; Name = 'Takt'; PrimaryOperationalStatus = @('Ok'); PrimaryStatusDescription = 'In Ordnung' })
            }
            $locOk = Test-VmHeartbeatOk 'vm1'

            # 2) Heartbeat disabled -> Wait-Desktop falls through to PS Direct probe
            function Get-VMIntegrationService { param($VMName, $ErrorAction) @() }
            $Name = 'vm1'; $sessions = @{}; $vmSessionMeta = @{}; $sw = [Diagnostics.Stopwatch]::StartNew()
            $script:GuestClientInit = ''
            $script:helperBytes = $null
            function Progress($m) { }
            function Get-VM { param($Name) [pscustomobject]@{ Id = [guid]::NewGuid(); State = 'Running'; Uptime = [TimeSpan]::FromSeconds(10) } }
            function Cred($n) { $null }
            $script:psDirectTried = $false
            function New-PSSession { param($VMName, $Credential, $ErrorAction) $script:psDirectTried = $true; [pscustomobject]@{ State = 'Opened' } }
            function Invoke-Command { param($Session, $ArgumentList, $ErrorAction, $ScriptBlock) @{ ready = $true; kicked = $false } }
            function Ensure-NoWinRE { }
            Wait-Desktop -HeartbeatGraceSec 0
            "locOk=$locOk;psDirectTried=$script:psDirectTried"
            """;
        Assert.Equal("locOk=True;psDirectTried=True", RunPs(code));
    }

    [Fact]
    public void ColdNewFailureBeforeVhdCreationDoesNotDeleteExistingDisk()
    {
        // H8: If New-VHD fails before creating the new VHDX, cold new must NOT delete any pre-existing disk.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h8-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            File.WriteAllText(Path.Combine(imgDir, "default.vhdx"), "base");
            var preExisting = Path.Combine(cloneDir, "myvm.vhdx");
            File.WriteAllText(preExisting, "existing-user-disk");
            var resFile = Path.Combine(dir, "res.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','Remove-VmAndDisks','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $false }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } }
                }
                function Progress($m) { }
                function Get-VM { param([string]$Name, $ErrorAction) $null }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                $script:newVhdPath = ''
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) $script:newVhdPath = $Path; throw 'disk creation failed' }
                Invoke-Request -Verb 'new' -Name 'myvm' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'false' -Result '{{resFile}}'
                $kept = Test-Path -LiteralPath '{{preExisting}}'
                $avoidedCollision = ($script:newVhdPath -ine '{{preExisting}}')
                "kept=$kept;avoidedCollision=$avoidedCollision"
                """;
            Assert.Equal("kept=True;avoidedCollision=True", RunPs(code));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void StandbyPruneNeverDeletesRenamedUserVmEvenWithStandbyNotes()
    {
        // H9: Standby prune/removal requires BOTH Notes -like 'vmlab-standby*' AND Name -like 'vmlab-standby-*',
        // so a user VM can never be pruned even if its Notes transiently reverted during checkpoint restore.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var mutexName = "Local\\vmlab-test-" + Guid.NewGuid().ToString("N");
        var code = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
            foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-StrandedStandbyClaim','Test-StandbyVm','Test-UserVmlabVm','Remove-StandbyVmById','Remove-StandbyVms') {
              . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
            }
            $script:standbyMutexName = '{{mutexName}}'
            $clones = 'C:\ProgramData\vmlab\clones'
            $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}
            $userId = [guid]::NewGuid(); $sbId = [guid]::NewGuid()
            $script:vms = @{
              $userId = [pscustomobject]@{ Id = $userId; Name = 'my-user-vm'; Notes = 'vmlab-standby-building;default'; State = 'Off' }
              $sbId   = [pscustomobject]@{ Id = $sbId; Name = 'vmlab-standby-abc123'; Notes = 'vmlab-standby-building;default'; State = 'Off' }
            }
            $script:removed = @()
            function Get-VM {
              param([guid]$Id, $ErrorAction)
              if ($Id) { return $script:vms[$Id] }
              @($script:vms.Values)
            }
            function Get-VMHardDiskDrive { @() }
            function Get-VMSnapshot { @() }
            function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:removed += $VM.Name; $script:vms.Remove($VM.Id) }
            Remove-StandbyVms 'default'
            Remove-StandbyVmById $userId
            "removed=$($script:removed -join ',');userAlive=$($script:vms.ContainsKey($userId))"
            """;
        Assert.Equal("removed=vmlab-standby-abc123;userAlive=True", RunPs(code));
    }

    [Fact]
    public void ColdResetRefusesUnexpectedCheckpointsOrMultipleDrives()
    {
        // H10: Cold reset must fail cleanly without deleting disks if non-clean checkpoints or >1 drives are attached.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h10-").FullName;
        try
        {
            var rSnap = Path.Combine(dir, "rsnap.json");
            var rDrive = Path.Combine(dir, "rdrive.json");
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:cleanCheckpoint = 'vmlab-clean'
                $vmObj = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'cold1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off'; Uptime = [TimeSpan]::Zero }
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Get-VM { param([string]$Name, $ErrorAction) $vmObj }
                function Get-VMNetworkAdapter { param($VMName, $ErrorAction) @() }
                function Stop-VM { throw 'should not stop VM on rejected cold reset' }

                # Case 1: unexpected user checkpoint present
                function Get-VMSnapshot { param([string]$VMName, [string]$Name, $ErrorAction) if ($Name) { $null } else { @([pscustomobject]@{ Name = 'user-snap' }) } }
                Invoke-Request -Verb 'reset' -Name 'cold1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rSnap}}'

                # Case 2: multiple hard drives attached
                function Get-VMSnapshot { param([string]$VMName, [string]$Name, $ErrorAction) @() }
                function Get-VMHardDiskDrive { param([string]$VMName) @([pscustomobject]@{ Path = 'C:\a.vhdx' }, [pscustomobject]@{ Path = 'C:\b.vhdx' }) }
                Invoke-Request -Verb 'reset' -Name 'cold1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rDrive}}'
                """;
            RunPs(code);
            var jSnap = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rSnap))!.AsObject();
            var jDrive = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rDrive))!.AsObject();
            Assert.False(jSnap["ok"]!.GetValue<bool>());
            Assert.Contains("unexpected checkpoint", jSnap["error"]!.GetValue<string>());
            Assert.False(jDrive["ok"]!.GetValue<bool>());
            Assert.Contains("virtual hard drives", jDrive["error"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ColdResetSwapsDiskDeletesOnlyReplacedOldFilesAndCheckpointsCleanState()
    {
        // H10 happy path: cold reset swaps drive[0] to a fresh differencing VHDX, deletes only the replaced old clone
        // files (preserving the new VHDX and any unrelated disk), sets UEFI FirstBootDevice, and takes vmlab-clean.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h10-ok-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            var baseVhd = Path.Combine(imgDir, "default.vhdx");
            var oldVhd = Path.Combine(cloneDir, "cold1.vhdx");
            var otherVhd = Path.Combine(cloneDir, "other.vhdx");
            File.WriteAllText(baseVhd, "base");
            File.WriteAllText(oldVhd, "old");
            File.WriteAllText(otherVhd, "other");
            var resFile = Path.Combine(dir, "res.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','Image-Of','Get-VmCloneFiles','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:cleanCheckpoint = 'vmlab-clean'
                $script:curPath = '{{oldVhd}}'
                $script:vmObj = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'cold1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(1) }
                $script:snapped = $false; $script:fwSet = $false
                function Read-Images {
                  $script:cfg = [pscustomobject]@{}
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx' } }
                }
                function Progress($m) { }
                function Get-VM { param([string]$Name, $ErrorAction) $script:vmObj }
                function Get-VMNetworkAdapter { param($VMName, $ErrorAction) @() }
                function Get-VMSnapshot { param($VM, [string]$VMName, [string]$Name, $ErrorAction) @() }
                function Get-VMHardDiskDrive { param($VM, [string]$VMName, $ErrorAction) @([pscustomobject]@{ Path = $script:curPath }) }
                function Get-VHD { param($Path, $ErrorAction) [pscustomobject]@{ ParentPath = '{{baseVhd}}' } }
                function Stop-VM { param($Name, [switch]$TurnOff, [switch]$Force) $script:vmObj.State = 'Off' }
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) Set-Content -LiteralPath $Path -Value 'fresh' }
                function Set-VMHardDiskDrive { param($VMHardDiskDrive, $Path) $script:curPath = $Path }
                function Set-VMFirmware { param($VMName, $FirstBootDevice) $script:fwSet = $true }
                function Set-VM { param($Name, $CheckpointType) }
                function Start-VM { param($Name) $script:vmObj.State = 'Running' }
                function Wait-Desktop { param([switch]$AllowRetryStart) }
                function Invoke-Vm { param([switch]$AllowRetry, $ScriptBlock) }
                function Checkpoint-VM { param($Name, $SnapshotName) $script:snapped = ($SnapshotName -eq 'vmlab-clean') }

                Invoke-Request -Verb 'reset' -Name 'cold1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resFile}}'
                $oldGone = -not (Test-Path -LiteralPath '{{oldVhd}}')
                $newKept = Test-Path -LiteralPath $script:curPath
                $otherKept = Test-Path -LiteralPath '{{otherVhd}}'
                "oldGone=$oldGone;newKept=$newKept;otherKept=$otherKept;fwSet=$script:fwSet;snapped=$script:snapped"
                """;
            Assert.Equal("oldGone=True;newKept=True;otherKept=True;fwSet=True;snapped=True", RunPs(code));
            var res = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(resFile))!.AsObject();
            Assert.True(res["ok"]!.GetValue<bool>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ImageRmFailsClosedWhenStandbyRemovalFails()
    {
        // H11: image-rm must fail closed and keep the base VHDX intact if removing a dependent standby VM throws.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h11-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imgDir);
            var baseFile = Path.Combine(imgDir, "custom.vhdx");
            File.WriteAllText(baseFile, "base-image");
            var resFile = Path.Combine(dir, "res.json");
            var mutexName = "Local\\vmlab-test-" + Guid.NewGuid().ToString("N");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-StrandedStandbyClaim','Test-StandbyVm','Test-UserVmlabVm','Remove-StandbyVmById','Remove-StandbyVms','Image-Of','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $script:standbyMutexName = '{{mutexName}}'
                $images = '{{imgDir}}'; $clones = '{{Path.Combine(dir, "clones")}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $sbId = [guid]::NewGuid()
                $sbVm = [pscustomobject]@{ Id = $sbId; Name = 'vmlab-standby-999'; Notes = 'vmlab-standby;custom;1-1;172.25.0.1;h1'; State = 'Off' }
                function Read-Images {
                  $script:cfg = [pscustomobject]@{}
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ custom = [pscustomobject]@{ file = 'custom.vhdx' } }
                }
                function Get-VM { param([guid]$Id, $ErrorAction) if ($Id -eq $sbId) { $sbVm } elseif (-not $Id) { @($sbVm) } }
                function Get-VMHardDiskDrive { @() }
                function Get-VMSnapshot { @() }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) throw 'Hyper-V busy' }
                Invoke-Request -Verb 'image-rm' -Image 'custom' -Owner 'S-1-5-21-1' -Admin 'true' -Result '{{resFile}}'
                """;
            RunPs(code);
            var res = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(resFile))!.AsObject();
            Assert.False(res["ok"]!.GetValue<bool>());
            Assert.Contains("Hyper-V busy", res["error"]!.GetValue<string>());
            Assert.True(File.Exists(baseFile));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void SessionProbesAndReconnectsAfterIdleTimeout()
    {
        // M7: Cached sessions idle > 5 min are probed before reuse; if the probe fails (WinRM IdleTimeout), Session
        // transparently reconnects instead of failing the next user command.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var code = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
            foreach ($fn in 'Assert-VmRunning','Session') {
              . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
            }
            $Name = 'vm1'
            $sOld = [pscustomobject]@{ State = 'Opened'; Tag = 'old' }
            $sessions = @{ vm1 = $sOld }
            $vmSessionMeta = @{ vm1 = @{ Id = [guid]::NewGuid(); Boot = (Get-Date); LastUsed = [DateTime]::UtcNow.AddMinutes(-10) } }
            $script:probed = 0; $script:recreated = 0
            function Invoke-Command { param($Session, $ScriptBlock, $ErrorAction) $script:probed++; throw 'WinRM IdleTimeout' }
            function Remove-PSSession($s) { }
            function Get-VM { param($Name) [pscustomobject]@{ Id = [guid]::NewGuid(); State = 'Running'; Uptime = [TimeSpan]::FromMinutes(15) } }
            function Cred($n) { $null }
            function New-PSSession { param($VMName, $Credential) $script:recreated++; [pscustomobject]@{ State = 'Opened'; Tag = 'fresh' } }
            $got = Session
            "probed=$script:probed;recreated=$script:recreated;tag=$($got.Tag)"
            """;
        Assert.Equal("probed=1;recreated=1;tag=fresh", RunPs(code));
    }

    [Fact]
    public void StandbyMutexSecurityGrantsSystemAndAdminsOnly()
    {
        // H1: Global standby mutex DACL must grant FullControl strictly to SYSTEM and Administrators.
        var script = @"
          $ms = New-AdminMutexSecurity
          $rules = @($ms.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]))
          $sids = @($rules | Where-Object { $_.MutexRights -band [System.Security.AccessControl.MutexRights]::FullControl -and $_.AccessControlType -eq 'Allow' } | ForEach-Object { $_.IdentityReference.Value } | Sort-Object)
          ""count=$($rules.Count);sids=$($sids -join ',')"""
        ;
        Assert.Equal("count=2;sids=S-1-5-18,S-1-5-32-544", Ps.Run("vmlab-core.ps1", "New-AdminMutexSecurity", script));
    }

    [Fact]
    public void TestAliveFileFreshRejectsNegativeAgeAndPreBootTimestamps()
    {
        // H5: Wait-Desktop alive.txt check must reject negative age (after backward Set-Date) and pre-boot timestamps.
        var coreText = File.ReadAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1"));
        var initMatch = System.Text.RegularExpressions.Regex.Match(coreText, @"\$script:GuestClientInit\s*=\s*@'\r?\n([\s\S]*?)\r?\n'@");
        Assert.True(initMatch.Success);

        var dir = Directory.CreateTempSubdirectory("vmlab-h5-").FullName;
        try
        {
            var snippetFile = Path.Combine(dir, "init.ps1");
            File.WriteAllText(snippetFile, initMatch.Groups[1].Value);
            var aliveFile = Path.Combine(dir, "alive.txt");
            File.WriteAllText(aliveFile, "alive");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{snippetFile}}'
                $now = [DateTime]::UtcNow
                $boot = $now.AddSeconds(-30)
                # 1) Valid post-boot timestamp 3 s old -> True
                [IO.File]::SetLastWriteTimeUtc('{{aliveFile}}', $now.AddSeconds(-3))
                $rValid = Test-AliveFileFresh '{{aliveFile}}' $now $boot 10
                # 2) Backward Set-Date -> LastWriteTimeUtc is 120 s in the future (negative age) -> False
                [IO.File]::SetLastWriteTimeUtc('{{aliveFile}}', $now.AddSeconds(120))
                $rNeg = Test-AliveFileFresh '{{aliveFile}}' $now $boot 10
                # 3) Pre-boot timestamp (2 s old relative to $now, but boot happened 1 s ago) -> False
                [IO.File]::SetLastWriteTimeUtc('{{aliveFile}}', $now.AddSeconds(-2))
                $rPreBoot = Test-AliveFileFresh '{{aliveFile}}' $now ($now.AddSeconds(-1)) 10
                # 4) Stale timestamp (15 s old) -> False
                [IO.File]::SetLastWriteTimeUtc('{{aliveFile}}', $now.AddSeconds(-15))
                $rStale = Test-AliveFileFresh '{{aliveFile}}' $now $boot 10
                "valid=$rValid;neg=$rNeg;preBoot=$rPreBoot;stale=$rStale"
                """;
            Assert.Equal("valid=True;neg=False;preBoot=False;stale=False", RunPs(code));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void AdminWorkerAclExcludesUsersAndFastHelperAvoidsInboxUpgradeStall()
    {
        // H6 + M1: Protect-AdminFile enforces admin-only ACL (no Users SID) on C:\vmlab\admin\job-worker.ps1,
        // and Ensure-FastHelper restarts via schtasks directly instead of stalling on C:\vmlab\inbox\upgrade-helper.ps1.
        var coreText = File.ReadAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1"));
        var pAdminIdx = coreText.IndexOf("function Protect-AdminFile", StringComparison.Ordinal);
        Assert.True(pAdminIdx > 0);
        var pAdminEnd = coreText.IndexOf("\n}", pAdminIdx, StringComparison.Ordinal);
        var pAdminBody = coreText[pAdminIdx..pAdminEnd];
        Assert.Contains("SetOwner($adminSid)", pAdminBody);
        Assert.Contains("S-1-5-18", pAdminBody);
        Assert.Contains("S-1-5-32-544", pAdminBody);
        Assert.DoesNotContain("S-1-5-32-545", pAdminBody);

        var execAdmIdx = coreText.IndexOf("'exec-admin' {", StringComparison.Ordinal);
        var execAdmSnippet = coreText[execAdmIdx..(execAdmIdx + 1200)];
        Assert.Contains("Protect-AdminFile $worker", execAdmSnippet);

        Assert.DoesNotContain("upgrade-helper.ps1", coreText);
    }

    [Fact]
    public void MidClaimCrashStrandedStandbyIsHiddenAndCleanedUpAcrossOperations()
    {
        // H4 + M5 + M10: If a worker is killed between Set-VM -Notes and Rename-VM in Try-ClaimStandby,
        // the VM is left with reserved Name 'vmlab-standby-*', user Notes 'vmlab;<owner>', State='Saved',
        // and the vmlab-clean checkpoint. Verify:
        //  - 'list', 'images', 'image-rm', and per-VM verbs exclude/reject it; 'list' cleans it up;
        //  - Try-ClaimStandby cleans it up before claiming, and rolls back Notes on verify failure;
        //  - Remove-StandbyVms cleans it up respecting imageFilter;
        //  - Real user VMs, unrelated non-vmlab VMs, and legacy pre-standby user VMs named vmlab-standby-*
        //    (without Saved+vmlab-clean) are never deleted.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h4-claim-").FullName;
        var mutexName = "Local\\vmlab-test-h4-claim-" + Guid.NewGuid().ToString("N");
        var listRes = Path.Combine(dir, "list.json");
        var imagesRes = Path.Combine(dir, "images.json");
        var startRes = Path.Combine(dir, "start.json");
        var imgRmRes = Path.Combine(dir, "imgrm.json");
        try
        {
            var imgDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imgDir);
            File.WriteAllText(Path.Combine(imgDir, "default.vhdx"), "def");
            File.WriteAllText(Path.Combine(imgDir, "custom.vhdx"), "cust");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmMemoryInfo','Get-VmCloneFiles','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','Test-Owner','Test-StandbyEnabled','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-StrandedStandbyClaim','Test-StandbyVm','Test-UserVmlabVm','Remove-StandbyVmById','Remove-StandbyVms','Remove-StrandedStandbyClaims','Try-ClaimStandby','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $script:standbyMutexName = '{{mutexName}}'
                $script:cleanCheckpoint = 'vmlab-clean'
                $images = '{{imgDir}}'
                $clones = 'C:\ProgramData\vmlab\clones'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $owner = 'S-1-5-21-1-1001'
                $stranded1 = [guid]::NewGuid()
                $stranded2 = [guid]::NewGuid()
                $stranded3 = [guid]::NewGuid()
                $stranded4 = [guid]::NewGuid()
                $userVm    = [guid]::NewGuid()
                $legacyOffSnap  = [guid]::NewGuid()
                $legacySavedNo  = [guid]::NewGuid()
                $unrelated = [guid]::NewGuid()
                $healthySb = [guid]::NewGuid()
                $badVerify = [guid]::NewGuid()
                $expectedNote = 'vmlab-standby;default;100-1;172.25.0.1;abcd'
                $script:hasCleanSnap = @{ $stranded1 = $true; $stranded2 = $true; $stranded3 = $true; $stranded4 = $true; $healthySb = $true; $badVerify = $true; $legacyOffSnap = $true }
                $script:vmImageMap = @{ 'vmlab-standby-crash1'='default'; 'vmlab-standby-crash2'='default'; 'vmlab-standby-crash3'='custom'; 'vmlab-standby-crash4'='custom'; 'my-vm'='default'; 'vmlab-standby-leg-off'='default'; 'vmlab-standby-leg-saved'='default'; 'fresh-vm'='default' }
                $script:vms = @{
                  $stranded1     = [pscustomobject]@{ Id = $stranded1;     Name = 'vmlab-standby-crash1';    Notes = "vmlab;$owner"; State = 'Saved';   Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                  $userVm        = [pscustomobject]@{ Id = $userVm;        Name = 'my-vm';                   Notes = "vmlab;$owner"; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(5); ProcessorCount = 4; MemoryStartup = 4GB }
                  $legacyOffSnap = [pscustomobject]@{ Id = $legacyOffSnap; Name = 'vmlab-standby-leg-off';   Notes = "vmlab;$owner"; State = 'Off';     Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                  $legacySavedNo = [pscustomobject]@{ Id = $legacySavedNo; Name = 'vmlab-standby-leg-saved'; Notes = "vmlab;$owner"; State = 'Saved';   Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                  $unrelated     = [pscustomobject]@{ Id = $unrelated;     Name = 'vmlab-standby-other';     Notes = 'not-vmlab';    State = 'Off';     Uptime = [TimeSpan]::Zero; ProcessorCount = 2; MemoryStartup = 2GB }
                }
                $script:removed = @()
                $script:skipRenameFor = $null
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ allowedSids = @($owner); standby = $true }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx' }; custom = [pscustomobject]@{ file = 'custom.vhdx' } }
                }
                function Get-DefaultSwitchGateway { '172.25.0.1' }
                function Get-ExpectedStandbyNote($i, $g) { $expectedNote }
                function Image-Of($n) { $script:vmImageMap[$n] }
                function Get-VM {
                  param([string]$Name, [guid]$Id, $ErrorAction)
                  if ($Id) { return $script:vms[$Id] }
                  if ($Name) { return @($script:vms.Values | Where-Object { $_.Name -eq $Name }) | Select-Object -First 1 }
                  @($script:vms.Values)
                }
                function Get-VMHardDiskDrive { @() }
                function Get-VMSnapshot {
                  param($VM, [string]$Name, $ErrorAction)
                  if ($VM -and $script:hasCleanSnap[$VM.Id]) { return [pscustomobject]@{ Name = 'vmlab-clean' } }
                  @()
                }
                function Stop-VM { param($VM, [switch]$TurnOff, [switch]$Force, $ErrorAction) $VM.State = 'Off' }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:removed += $VM.Name; $script:vms.Remove($VM.Id) }
                function Set-VM { param($VM, [string]$Notes, $ErrorAction) $VM.Notes = $Notes }
                function Rename-VM {
                  param($VM, [string]$NewName, $ErrorAction)
                  if ($script:skipRenameFor -eq $VM.Id) { return }
                  $VM.Name = $NewName
                }

                # 1. Per-VM verb rejects stranded standby; 'images' does not count it.
                Invoke-Request -Verb 'start' -Name 'vmlab-standby-crash1' -Owner $owner -Admin 'false' -Result '{{startRes}}'
                Invoke-Request -Verb 'images' -Owner $owner -Admin 'false' -Result '{{imagesRes}}'

                # 2. 'list' hides and removes stranded mid-claim standby while preserving real user VM, legacy VM, and unrelated VM.
                Invoke-Request -Verb 'list' -Owner $owner -Admin 'false' -Result '{{listRes}}'
                $afterList = ($script:removed -join ',')

                # 3. Try-ClaimStandby cleans up another stranded mid-claim VM and claims a healthy standby VM.
                $script:vms[$stranded2] = [pscustomobject]@{ Id = $stranded2; Name = 'vmlab-standby-crash2'; Notes = "vmlab;$owner"; State = 'Saved'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                $script:vms[$healthySb] = [pscustomobject]@{ Id = $healthySb; Name = 'vmlab-standby-good';   Notes = $expectedNote;  State = 'Saved'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                $claimed = Try-ClaimStandby 'fresh-vm' $expectedNote $owner

                # 4. Try-ClaimStandby verify failure rolls back Notes to $expectedNote.
                $script:vms[$badVerify] = [pscustomobject]@{ Id = $badVerify; Name = 'vmlab-standby-badv'; Notes = $expectedNote; State = 'Saved'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                $script:skipRenameFor = $badVerify
                $badClaim = Try-ClaimStandby 'never-renamed' $expectedNote $owner
                $rolledBack = ($script:vms[$badVerify].Notes -eq $expectedNote)
                $script:vms.Remove($badVerify) | Out-Null
                $script:skipRenameFor = $null

                # 5. Remove-StandbyVms respects imageFilter (keeps 'custom' stranded standby when filtering 'default', removes when filtering 'custom').
                $script:vms[$stranded3] = [pscustomobject]@{ Id = $stranded3; Name = 'vmlab-standby-crash3'; Notes = "vmlab;$owner"; State = 'Saved'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                Remove-StandbyVms 'default'
                $keptWrongFilter = $script:vms.ContainsKey($stranded3)
                Remove-StandbyVms 'custom'
                $removedRightFilter = -not $script:vms.ContainsKey($stranded3)

                # 6. image-rm ignores stranded standby as a user VM and deletes it via Remove-StandbyVms.
                $script:vms[$stranded4] = [pscustomobject]@{ Id = $stranded4; Name = 'vmlab-standby-crash4'; Notes = "vmlab;$owner"; State = 'Saved'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                Invoke-Request -Verb 'image-rm' -Image 'custom' -Owner $owner -Admin 'true' -Result '{{imgRmRes}}'
                $removedByImgRm = -not $script:vms.ContainsKey($stranded4)

                "afterList=$afterList;claimed=$claimed;freshName=$($script:vms[$healthySb].Name);badClaim=$badClaim;rolledBack=$rolledBack;keptWrong=$keptWrongFilter;remRight=$removedRightFilter;remImgRm=$removedByImgRm;userAlive=$($script:vms.ContainsKey($userVm));legOffAlive=$($script:vms.ContainsKey($legacyOffSnap));legSavedAlive=$($script:vms.ContainsKey($legacySavedNo));unrelatedAlive=$($script:vms.ContainsKey($unrelated))"
                """;
            var outText = RunPs(code);
            Assert.Equal("afterList=vmlab-standby-crash1;claimed=True;freshName=fresh-vm;badClaim=False;rolledBack=True;keptWrong=True;remRight=True;remImgRm=True;userAlive=True;legOffAlive=True;legSavedAlive=True;unrelatedAlive=True", outText);

            var startJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(startRes))!.AsObject();
            Assert.False(startJson["ok"]!.GetValue<bool>());
            Assert.Contains("no VM named 'vmlab-standby-crash1'", startJson["error"]!.GetValue<string>());

            var imagesJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(imagesRes))!.AsObject();
            Assert.True(imagesJson["ok"]!.GetValue<bool>());
            var defaultImg = imagesJson["images"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == "default")!;
            Assert.Equal(3, defaultImg["vms"]!.GetValue<int>()); // my-vm + 2 half-matching legacy VMs, NOT vmlab-standby-crash1

            var listJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(listRes))!.AsObject();
            Assert.True(listJson["ok"]!.GetValue<bool>());
            var listedVms = listJson["vms"]!.AsArray().Select(v => v!["name"]!.GetValue<string>()).OrderBy(x => x).ToArray();
            Assert.Equal(["my-vm", "vmlab-standby-leg-off", "vmlab-standby-leg-saved"], listedVms);

            var imgRmJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(imgRmRes))!.AsObject();
            Assert.True(imgRmJson["ok"]!.GetValue<bool>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void MidResetCrashRecoversOwnerNotesFromDurableJournalOnNextRequest()
    {
        // H4 (mid-reset): Reset writes a flushed reset-<vmId>.notes journal before Restore-VMSnapshot.
        // Simulate an abrupt worker kill (via a child process killed immediately after Restore-VMSnapshot reverts Notes
        // to vmlab-standby-building;default, before finally runs), then verify the next Invoke-Request transparently
        // recovers the VM's owner Notes, deletes the journal, and serves the user's command normally.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h4-reset-").FullName;
        var mutexName = "Local\\vmlab-test-h4-reset-" + Guid.NewGuid().ToString("N");
        try
        {
            var vmId = Guid.NewGuid();
            var owner = "S-1-5-21-1-1001";
            var vmStateFile = Path.Combine(dir, "vm.json");
            var journalFile = Path.Combine(dir, $"reset-{vmId:D}.notes");
            var resetRes = Path.Combine(dir, "reset-res.json");
            var listRes = Path.Combine(dir, "list-res.json");
            var cleanRes = Path.Combine(dir, "clean-res.json");
            File.WriteAllText(vmStateFile, $$"""{"Id":"{{vmId:D}}","Name":"my-vm","Notes":"vmlab;{{owner}}","State":"Running"}""");

            // Step 1: Run 'reset' in a separate powershell.exe that hard-exits inside Restore-VMSnapshot
            // (bypassing PowerShell finally blocks, just like a worker kill or host crash).
            var crashCode = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-VmBusy','Repair-InterruptedReset','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $data = '{{dir}}'
                $script:standbyMutexName = '{{mutexName}}'
                $script:cleanCheckpoint = 'vmlab-clean'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Progress($m) { }
                function Read-Vm { $o = Get-Content -LiteralPath '{{vmStateFile}}' -Raw | ConvertFrom-Json; [pscustomobject]@{ Id = [guid]$o.Id; Name = $o.Name; Notes = $o.Notes; State = $o.State; Uptime = [TimeSpan]::FromMinutes(1); ProcessorCount = 4; MemoryStartup = 4GB } }
                function Get-VM { param([string]$Name, [guid]$Id, $ErrorAction) $v = Read-Vm; if ($Name -and $v.Name -ne $Name) { return $null }; if ($Id -and $v.Id -ne $Id) { return $null }; $v }
                function Get-VMNetworkAdapter { param($VMName, $ErrorAction) @() }
                function Get-VMSnapshot { param([string]$VMName, [string]$Name, $ErrorAction) [pscustomobject]@{ Name = $Name } }
                function Restore-VMSnapshot {
                  param($VMSnapshot, [switch]$Confirm)
                  $o = Get-Content -LiteralPath '{{vmStateFile}}' -Raw | ConvertFrom-Json
                  $o.Notes = 'vmlab-standby-building;default'
                  $o | ConvertTo-Json | Set-Content -LiteralPath '{{vmStateFile}}' -Encoding UTF8
                  # Hard-exit without running finally or releasing the mutex (simulating Stop-Process -Force / crash).
                  [Environment]::Exit(99)
                }
                Invoke-Request -Verb 'reset' -Name 'my-vm' -Owner '{{owner}}' -Admin 'false' -Result '{{resetRes}}'
                """;
            var psi = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var x in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", crashCode }) psi.ArgumentList.Add(x);
            psi.Environment.Remove("PSModulePath");
            using (var p = Process.Start(psi)!)
            {
                p.WaitForExit();
                Assert.Equal(99, p.ExitCode);
            }

            // Confirm the VM really was stranded with hidden standby Notes and the journal exists on disk.
            var midState = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(vmStateFile))!.AsObject();
            Assert.Equal("vmlab-standby-building;default", midState["Notes"]!.GetValue<string>());
            Assert.True(File.Exists(journalFile));
            Assert.Equal($"vmlab;{owner}", File.ReadAllText(journalFile).Trim());

            // Step 2: Run the very next request ('list') — Repair-InterruptedReset must acquire the abandoned mutex,
            // restore owner Notes, remove the journal, and list 'my-vm' as owned by the user.
            // Also verify a subsequent normal reset cleans up its journal cleanly when done.
            var recoverCode = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmMemoryInfo','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','Test-Owner','Test-StandbyEnabled','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-VmBusy','Repair-InterruptedReset','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $data = '{{dir}}'
                $script:standbyMutexName = '{{mutexName}}'
                $script:cleanCheckpoint = 'vmlab-clean'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images { $script:cfg = [pscustomobject]@{ allowedSids = @('{{owner}}'); standby = $false }; $script:defaultImage = 'default'; $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx' } } }
                function Progress($m) { }
                function Image-Of($n) { 'default' }
                function Read-Vm { $o = Get-Content -LiteralPath '{{vmStateFile}}' -Raw | ConvertFrom-Json; [pscustomobject]@{ Id = [guid]$o.Id; Name = $o.Name; Notes = $o.Notes; State = $o.State; Uptime = [TimeSpan]::FromMinutes(1); ProcessorCount = 4; MemoryStartup = 4GB } }
                function Get-VM { param([string]$Name, [guid]$Id, $ErrorAction) $v = Read-Vm; if ($Name -and $v.Name -ne $Name) { return $null }; if ($Id -and $v.Id -ne $Id) { return $null }; $v }
                function Get-VMNetworkAdapter { param($VMName, $ErrorAction) @() }
                function Set-VM {
                  param($VM, [string]$Notes, $ErrorAction)
                  $o = Get-Content -LiteralPath '{{vmStateFile}}' -Raw | ConvertFrom-Json
                  $o.Notes = $Notes
                  $o | ConvertTo-Json | Set-Content -LiteralPath '{{vmStateFile}}' -Encoding UTF8
                }
                function Get-VMSnapshot { param([string]$VMName, [string]$Name, $ErrorAction) [pscustomobject]@{ Name = $Name } }
                function Restore-VMSnapshot { param($VMSnapshot, [switch]$Confirm) Set-VM -VM $null -Notes 'vmlab-standby-building;default' }
                function Ensure-VmRunning($n) { }
                function Wait-Desktop([switch]$AllowRetryStart) { }

                Invoke-Request -Verb 'list' -Owner '{{owner}}' -Admin 'false' -Result '{{listRes}}'
                $afterRecoverNotes = (Read-Vm).Notes
                $journalAfterRecover = Test-Path -LiteralPath '{{journalFile}}'

                # Normal reset also cleans up its journal upon completion.
                Invoke-Request -Verb 'reset' -Name 'my-vm' -Owner '{{owner}}' -Admin 'false' -Result '{{cleanRes}}'
                $afterCleanResetNotes = (Read-Vm).Notes
                $journalAfterCleanReset = Test-Path -LiteralPath '{{journalFile}}'

                "recovered=$afterRecoverNotes;j1=$journalAfterRecover;clean=$afterCleanResetNotes;j2=$journalAfterCleanReset"
                """;
            var outText = RunPs(recoverCode);
            Assert.Equal($"recovered=vmlab;{owner};j1=False;clean=vmlab;{owner};j2=False", outText);

            var listJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(listRes))!.AsObject();
            Assert.True(listJson["ok"]!.GetValue<bool>());
            Assert.Equal(["my-vm"], listJson["vms"]!.AsArray().Select(v => v!["name"]!.GetValue<string>()).ToArray());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void InvokeVerifiedPipeRejectsSquatterAndNeverSendsPayload()
    {
        // H7: When an untrusted process squats on the guest pipe name, Invoke-VerifiedPipe must detect the
        // mismatch via GetNamedPipeServerProcessId + Verify-HelperPid, terminate the squatter, return
        // squatted=True / connectFailed=True / dead=True, and never write the payload to the squatter.
        var coreText = File.ReadAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1"));
        var initMatch = System.Text.RegularExpressions.Regex.Match(coreText, @"\$script:GuestClientInit\s*=\s*@'\r?\n([\s\S]*?)\r?\n'@");
        Assert.True(initMatch.Success);
        var dir = Directory.CreateTempSubdirectory("vmlab-h7-squat-").FullName;
        var pipeName = "vmlab-test-h7-squat-" + Guid.NewGuid().ToString("N")[..12];
        var readyFile = Path.Combine(dir, "ready.txt");
        var gotPayloadFile = Path.Combine(dir, "got-payload.txt");
        var pidFile = Path.Combine(dir, "helper.pid");
        var snippetFile = Path.Combine(dir, "init.ps1");
        File.WriteAllText(snippetFile, initMatch.Groups[1].Value.Replace(@"C:\vmlab\admin\helper.pid", pidFile));

        // Spawn a real untrusted squatter process listening on $pipeName.
        var squatterCode = $$"""
            $srv = New-Object System.IO.Pipes.NamedPipeServerStream('{{pipeName}}', [System.IO.Pipes.PipeDirection]::InOut, 1)
            try {
              Set-Content -LiteralPath '{{readyFile}}' -Value "$PID" -Encoding ASCII
              $srv.WaitForConnection()
              $buf = New-Object byte[] 1024
              $n = $srv.Read($buf, 0, $buf.Length)
              if ($n -gt 0) { Set-Content -LiteralPath '{{gotPayloadFile}}' -Value 'LEAKED' -Encoding ASCII }
              Start-Sleep -Seconds 30
            } finally { $srv.Dispose() }
            """;
        var sqPsi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var x in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", squatterCode }) sqPsi.ArgumentList.Add(x);
        sqPsi.Environment.Remove("PSModulePath");
        using var sqProc = Process.Start(sqPsi)!;
        try
        {
            var sw = Stopwatch.StartNew();
            while (!File.Exists(readyFile) && !sqProc.HasExited && sw.Elapsed.TotalSeconds < 10) Thread.Sleep(50);
            Assert.True(File.Exists(readyFile), "squatter pipe server did not start");

            var clientCode = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{snippetFile}}'
                function Protect-VmlabAdminDir { }
                $r = Invoke-VerifiedPipe '{"op":"exec","code":"secret-payload"}' 3000 3000 '{{pipeName}}'
                "ok=$([bool]$r.ok);dead=$([bool]$r.dead);connectFailed=$([bool]$r.connectFailed);squatted=$([bool]$r.squatted);err=$($r.err)"
                """;
            var outText = RunPs(clientCode);
            Assert.Contains("ok=False;dead=True;connectFailed=True;squatted=True;", outText);
            Assert.Contains($"untrusted process {sqProc.Id} on guest pipe", outText);
            Assert.True(sqProc.WaitForExit(5000), "Invoke-VerifiedPipe should terminate the squatter process");
            Assert.False(File.Exists(gotPayloadFile), "payload must never be written to an untrusted squatter");
        }
        finally
        {
            try { if (!sqProc.HasExited) sqProc.Kill(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void InvokeVerifiedPipeDoesNotReplayAfterSendAndRetriesOnlyPreConnectFailure()
    {
        // H7: Once Invoke-VerifiedPipe passes PID verification and begins writing the payload, any subsequent
        // disconnect or read timeout must return connectFailed=False so the exec retry loop never replays the job.
        // Pre-connect failures (connectFailed=True) still recover and retry once.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var coreText = File.ReadAllText(corePath);
        var initMatch = System.Text.RegularExpressions.Regex.Match(coreText, @"\$script:GuestClientInit\s*=\s*@'\r?\n([\s\S]*?)\r?\n'@");
        Assert.True(initMatch.Success);
        var dir = Directory.CreateTempSubdirectory("vmlab-h7-noreplay-").FullName;
        var pipeDrop = "vmlab-test-h7-drop-" + Guid.NewGuid().ToString("N")[..10];
        var pipeHang = "vmlab-test-h7-hang-" + Guid.NewGuid().ToString("N")[..10];
        var pidFile = Path.Combine(dir, "helper.pid");
        var snippetFile = Path.Combine(dir, "init.ps1");
        File.WriteAllText(snippetFile, initMatch.Groups[1].Value.Replace(@"C:\vmlab\admin\helper.pid", pidFile));

        try
        {
            // Part 1: Direct behavioral tests of Invoke-VerifiedPipe on post-send drop and post-send read timeout.
            var pipeCode = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{snippetFile}}'
                function Protect-VmlabAdminDir { }
                # Trust this test process's PID via helper.pid (exact production fast-path).
                $me = [System.Diagnostics.Process]::GetCurrentProcess()
                Set-Content -LiteralPath '{{pidFile}}' -Value "$($me.Id);$($me.StartTime.ToUniversalTime().Ticks)" -Encoding ASCII

                # Scenario A: Server reads payload then drops connection without replying (synchronized via ManualResetEventSlim).
                $readyDrop = New-Object System.Threading.ManualResetEventSlim($false)
                $srvDrop = New-Object System.IO.Pipes.NamedPipeServerStream('{{pipeDrop}}', [System.IO.Pipes.PipeDirection]::InOut, 1, [System.IO.Pipes.PipeTransmissionMode]::Byte, [System.IO.Pipes.PipeOptions]::Asynchronous)
                $psDrop = [powershell]::Create()
                try {
                  $null = $psDrop.AddScript({
                    param($s, $ev)
                    $ar = $s.BeginWaitForConnection($null, $null)
                    $ev.Set()
                    $s.EndWaitForConnection($ar)
                    $sr = New-Object System.IO.StreamReader($s, [Text.Encoding]::UTF8, $false, 1024, $true)
                    $line = $sr.ReadLine()
                    $s.Disconnect()
                    $line
                  }).AddArgument($srvDrop).AddArgument($readyDrop)
                  $arDrop = $psDrop.BeginInvoke()
                  $null = $readyDrop.Wait(5000)
                  $rDrop = Invoke-VerifiedPipe '{"op":"exec","code":"once"}' 3000 3000 '{{pipeDrop}}'
                  $seenDrop = ($psDrop.EndInvoke($arDrop) | Select-Object -First 1)
                } finally { $psDrop.Dispose(); $srvDrop.Dispose(); $readyDrop.Dispose() }

                # Scenario B: Server reads payload then stalls past readTimeoutMs (synchronized so runspace init never races timeout).
                $readyHang = New-Object System.Threading.ManualResetEventSlim($false)
                $srvHang = New-Object System.IO.Pipes.NamedPipeServerStream('{{pipeHang}}', [System.IO.Pipes.PipeDirection]::InOut, 1, [System.IO.Pipes.PipeTransmissionMode]::Byte, [System.IO.Pipes.PipeOptions]::Asynchronous)
                $psHang = [powershell]::Create()
                try {
                  $null = $psHang.AddScript({
                    param($s, $ev)
                    $ar = $s.BeginWaitForConnection($null, $null)
                    $ev.Set()
                    $s.EndWaitForConnection($ar)
                    $sr = New-Object System.IO.StreamReader($s, [Text.Encoding]::UTF8, $false, 1024, $true)
                    $line = $sr.ReadLine()
                    Start-Sleep -Milliseconds 1200
                    $line
                  }).AddArgument($srvHang).AddArgument($readyHang)
                  $arHang = $psHang.BeginInvoke()
                  $null = $readyHang.Wait(5000)
                  $sw = [Diagnostics.Stopwatch]::StartNew()
                  $rHang = Invoke-VerifiedPipe '{"op":"exec","code":"slow"}' 3000 250 '{{pipeHang}}'
                  $hangMs = $sw.ElapsedMilliseconds
                  $seenHang = ($psHang.EndInvoke($arHang) | Select-Object -First 1)
                } finally { $psHang.Dispose(); $srvHang.Dispose(); $readyHang.Dispose() }

                "dropDead=$($rDrop.dead);dropCF=$($rDrop.connectFailed);dropSeen=$($seenDrop -eq '{"op":"exec","code":"once"}');hangDead=$($rHang.dead);hangCF=$($rHang.connectFailed);hangTimedOut=$($rHang.err -like '*pipe read timed out*');hangFast=$($hangMs -lt 2000);hangSeen=$($seenHang -eq '{"op":"exec","code":"slow"}')"
                """;
            var outPipe = RunPs(pipeCode);
            Assert.Equal("dropDead=True;dropCF=False;dropSeen=True;hangDead=True;hangCF=False;hangTimedOut=True;hangFast=True;hangSeen=True", outPipe);

            // Part 2: Verify Invoke-Request 'exec' retry loop never replays when connectFailed=False,
            // and retries exactly once when connectFailed=True.
            var scriptFile = Path.Combine(dir, "job.ps1");
            File.WriteAllText(scriptFile, "Write-Output 'hi'");
            var resNoReplay = Path.Combine(dir, "noreplay.json");
            var resRetry = Path.Combine(dir, "retry.json");
            var loopCode = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','Done','Normalize-GuestExit','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:GuestClientInit = ''
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Get-VM { param([string]$Name, $ErrorAction) [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(1) } }
                function Ensure-NoWinRE { }
                $script:helperCalls = 0
                function Ensure-FastHelper { $script:helperCalls++; $true }
                $script:mode = 'post-send'
                $script:pipeCalls = 0
                function Invoke-Vm {
                  param([scriptblock]$ScriptBlock, [object[]]$ArgumentList, [switch]$AllowRetry)
                  $script:pipeCalls++
                  if ($script:mode -eq 'post-send') { return @{ dead = $true; connectFailed = $false; err = 'empty response' } }
                  if ($script:pipeCalls -eq 1) { return @{ dead = $true; connectFailed = $true; err = 'pipe connect failed' } }
                  return @{ exit = '0'; stdout = 'recovered-ok'; stderr = '' }
                }

                Invoke-Request -Verb 'exec' -Name 'vm1' -Script '{{scriptFile}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resNoReplay}}'
                $postSendPipeCalls = $script:pipeCalls
                $postSendHelperCalls = $script:helperCalls

                $script:mode = 'pre-connect'
                $script:pipeCalls = 0; $script:helperCalls = 0
                Invoke-Request -Verb 'exec' -Name 'vm1' -Script '{{scriptFile}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resRetry}}'
                $preConnPipeCalls = $script:pipeCalls
                $preConnHelperCalls = $script:helperCalls

                "postPipe=$postSendPipeCalls;postHelper=$postSendHelperCalls;prePipe=$preConnPipeCalls;preHelper=$preConnHelperCalls"
                """;
            Assert.Equal("postPipe=1;postHelper=1;prePipe=2;preHelper=2", RunPs(loopCode));

            var noReplayJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(resNoReplay))!.AsObject();
            Assert.False(noReplayJson["ok"]!.GetValue<bool>());
            Assert.Contains("empty response", noReplayJson["error"]!.GetValue<string>());

            var retryJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(resRetry))!.AsObject();
            Assert.True(retryJson["ok"]!.GetValue<bool>());
            Assert.Equal("recovered-ok", retryJson["stdout"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void VmlabGuestNetEnforcesSingleInstanceAndBoundedReads()
    {
        // H7: Directly test VmlabGuestNet from guest-helper.ps1 for:
        //  1. CreateHardenedServer single-instance refusal (both a 2nd CreateHardenedServer and a squatter
        //     NamedPipeServerStream fail; CreateHardenedServer also refuses to share a pre-existing pipe).
        //  2. ReadLineBounded exact-at-cap, CRLF stripping, multi-chunk (>4096B) reads, size-cap rejection
        //     (single-chunk and multi-chunk), and timeout-cap rejection (silent client and partial line).
        var helperText = File.ReadAllText(Path.Combine(ScriptsDir, "guest-helper.ps1"));
        var typeMatch = System.Text.RegularExpressions.Regex.Match(helperText, @"Add-Type -TypeDefinition @""([\s\S]*?)""@");
        Assert.True(typeMatch.Success);
        var dir = Directory.CreateTempSubdirectory("vmlab-h7-guestnet-").FullName;
        var csFile = Path.Combine(dir, "guestnet.cs");
        File.WriteAllText(csFile, typeMatch.Groups[1].Value);
        var pipe1 = "vmlab-test-h7-s1-" + Guid.NewGuid().ToString("N")[..10];
        var pipe2 = "vmlab-test-h7-s2-" + Guid.NewGuid().ToString("N")[..10];
        var pipe3 = "vmlab-test-h7-rd-" + Guid.NewGuid().ToString("N")[..10];
        try
        {
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                Add-Type -TypeDefinition (Get-Content -LiteralPath '{{csFile}}' -Raw)
                $sec = New-Object System.IO.Pipes.PipeSecurity
                $sec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule(([Security.Principal.WindowsIdentity]::GetCurrent().User), [System.IO.Pipes.PipeAccessRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow)))

                # 1a. Second CreateHardenedServer AND second plain NamedPipeServerStream must both fail while server 1 is open.
                $srv1 = [VmlabGuestNet]::CreateHardenedServer('{{pipe1}}', $sec)
                $dupHardenedRefused = $false; $dupPlainRefused = $false
                try {
                  try { $s = [VmlabGuestNet]::CreateHardenedServer('{{pipe1}}', $sec); $s.Dispose() } catch [System.ComponentModel.Win32Exception] { $dupHardenedRefused = $true }
                  try { $s = New-Object System.IO.Pipes.NamedPipeServerStream('{{pipe1}}', [System.IO.Pipes.PipeDirection]::InOut, 2); $s.Dispose() } catch { $dupPlainRefused = $true }
                } finally { $srv1.Dispose() }

                # 1b. CreateHardenedServer refuses to join an already-existing squatter pipe (FILE_FLAG_FIRST_PIPE_INSTANCE).
                $preSquat = New-Object System.IO.Pipes.NamedPipeServerStream('{{pipe2}}', [System.IO.Pipes.PipeDirection]::InOut, 2)
                $preExistRefused = $false
                try {
                  try { $s = [VmlabGuestNet]::CreateHardenedServer('{{pipe2}}', $sec); $s.Dispose() } catch [System.ComponentModel.Win32Exception] { $preExistRefused = $true }
                } finally { $preSquat.Dispose() }

                # 2. ReadLineBounded size & timeout caps over a real hardened server pipe.
                $srv = [VmlabGuestNet]::CreateHardenedServer('{{pipe3}}', $sec)
                function Connect-Pair {
                  $ar = $srv.BeginWaitForConnection($null, $null)
                  $c = New-Object System.IO.Pipes.NamedPipeClientStream('.', '{{pipe3}}', [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)
                  $c.Connect(2000)
                  $srv.EndWaitForConnection($ar)
                  $c
                }
                try {
                  # Exact cap (64 bytes + \n) succeeds.
                  $c = Connect-Pair
                  $exactStr = 'a' * 64
                  $b = [Text.Encoding]::UTF8.GetBytes($exactStr + "`n"); $c.Write($b, 0, $b.Length); $c.Flush()
                  $rExact = [VmlabGuestNet]::ReadLineBounded($srv, 64, 2000)
                  $c.Dispose(); try { $srv.Disconnect() } catch { }

                  # CRLF trimming works within cap.
                  $c = Connect-Pair
                  $b = [Text.Encoding]::UTF8.GetBytes("hello-crlf`r`n"); $c.Write($b, 0, $b.Length); $c.Flush()
                  $rCrlf = [VmlabGuestNet]::ReadLineBounded($srv, 64, 2000)
                  $c.Dispose(); try { $srv.Disconnect() } catch { }

                  # Multi-chunk (>4096 bytes) read succeeds within cap.
                  $c = Connect-Pair
                  $bigStr = 'x' * 6000
                  $b = [Text.Encoding]::UTF8.GetBytes($bigStr + "`n"); $c.Write($b, 0, $b.Length); $c.Flush()
                  $rBig = [VmlabGuestNet]::ReadLineBounded($srv, 8192, 2000)
                  $c.Dispose(); try { $srv.Disconnect() } catch { }

                  # Single-chunk over size cap (65 bytes > 64) throws InvalidDataException.
                  $c = Connect-Pair
                  $b = [Text.Encoding]::UTF8.GetBytes(('b' * 65) + "`n"); $c.Write($b, 0, $b.Length); $c.Flush()
                  $overSingle = $false
                  try { $null = [VmlabGuestNet]::ReadLineBounded($srv, 64, 2000) } catch [System.IO.InvalidDataException] { $overSingle = $_.Exception.Message -like '*too large*' }
                  $c.Dispose(); try { $srv.Disconnect() } catch { }

                  # Multi-chunk over size cap (5000 bytes, no newline, cap 4500) throws InvalidDataException.
                  $c = Connect-Pair
                  $b = [Text.Encoding]::UTF8.GetBytes('z' * 5000); $c.Write($b, 0, $b.Length); $c.Flush()
                  $overMulti = $false
                  try { $null = [VmlabGuestNet]::ReadLineBounded($srv, 4500, 2000) } catch [System.IO.InvalidDataException] { $overMulti = $_.Exception.Message -like '*too large*' }
                  $c.Dispose(); try { $srv.Disconnect() } catch { }

                  # Silent client hits timeout cap promptly.
                  $c = Connect-Pair
                  $sw1 = [Diagnostics.Stopwatch]::StartNew()
                  $silentTimedOut = $false
                  try { $null = [VmlabGuestNet]::ReadLineBounded($srv, 4096, 250) } catch [System.TimeoutException] { $silentTimedOut = $true }
                  $t1 = $sw1.ElapsedMilliseconds
                  $c.Dispose(); try { $srv.Disconnect() } catch { }

                  # Partial line with no newline hits timeout cap promptly.
                  $c = Connect-Pair
                  $b = [Text.Encoding]::UTF8.GetBytes('partial-without-newline'); $c.Write($b, 0, $b.Length); $c.Flush()
                  $sw2 = [Diagnostics.Stopwatch]::StartNew()
                  $partialTimedOut = $false
                  try { $null = [VmlabGuestNet]::ReadLineBounded($srv, 4096, 250) } catch [System.TimeoutException] { $partialTimedOut = $true }
                  $t2 = $sw2.ElapsedMilliseconds
                  $c.Dispose(); try { $srv.Disconnect() } catch { }

                  "dupH=$dupHardenedRefused;dupP=$dupPlainRefused;pre=$preExistRefused;exact=$($rExact -eq $exactStr);crlf=$($rCrlf -eq 'hello-crlf');big=$($rBig.Length -eq 6000);over1=$overSingle;overM=$overMulti;to1=$silentTimedOut;to1Fast=$($t1 -lt 2000);to2=$partialTimedOut;to2Fast=$($t2 -lt 2000)"
                } finally { $srv.Dispose() }
                """;
            Assert.Equal("dupH=True;dupP=True;pre=True;exact=True;crlf=True;big=True;over1=True;overM=True;to1=True;to1Fast=True;to2=True;to2Fast=True", RunPs(code));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void GetVmCloneFilesWalksMultiLevelSnapshotChainsAndStopsAtImagesBoundary()
    {
        // H8: Directly test Get-VmCloneFiles on multi-level .avhdx/snapshot chains (including sidecars .mrt/.rct),
        // GetFullPath canonicalization (mixed slashes, '..' traversal into images\, sibling clones-other\ prefix),
        // deduplication across snapshot branches, and cyclic parent termination.
        var script = @"
          $clones = 'C:\ProgramData\vmlab\clones'
          $vmObj = [pscustomobject]@{ Name = 'demo' }
          $snapClean = [pscustomobject]@{ Name = 'vmlab-clean' }
          $snapBranch = [pscustomobject]@{ Name = 'branch-snap' }
          $script:parents = @{
            'C:\ProgramData\vmlab\clones\demo_lvl2.avhdx'       = 'C:\ProgramData\vmlab\clones\demo_lvl1.avhdx'
            'C:\ProgramData\vmlab\clones\demo_lvl1.avhdx'       = 'C:\ProgramData\vmlab\clones\vmlab-standby-abc.vhdx'
            'C:\ProgramData\vmlab\clones\vmlab-standby-abc.vhdx'= 'C:\ProgramData\vmlab\clones\..\images\default.vhdx'
            'C:\ProgramData\vmlab\clones\branch_alt.avhdx'      = 'C:\ProgramData\vmlab\clones\vmlab-standby-abc.vhdx'
            'C:\ProgramData\vmlab\clones\escape_test.avhdx'     = 'C:\ProgramData\vmlab\clones-other\outside.vhdx'
            'C:\ProgramData\vmlab\clones\cycleA.avhdx'          = 'C:\ProgramData\vmlab\clones\cycleB.avhdx'
            'C:\ProgramData\vmlab\clones\cycleB.avhdx'          = 'C:\ProgramData\vmlab\clones\cycleA.avhdx'
          }
          function Get-VM { param([string]$Name, $ErrorAction) if ($Name -eq 'demo') { $vmObj } else { $null } }
          function Get-VMSnapshot { param($VM, $ErrorAction) if ($VM.Name -eq 'demo') { @($snapClean, $snapBranch) } else { @() } }
          function Get-VMHardDiskDrive {
            param($VM, $VMSnapshot, $ErrorAction)
            if ($VMSnapshot -and $VMSnapshot.Name -eq 'vmlab-clean') {
              return @([pscustomobject]@{ Path = 'C:/ProgramData/vmlab/clones/sub/../demo_lvl1.avhdx' })
            }
            if ($VMSnapshot -and $VMSnapshot.Name -eq 'branch-snap') {
              return @(
                [pscustomobject]@{ Path = 'C:\ProgramData\vmlab\clones\branch_alt.avhdx' },
                [pscustomobject]@{ Path = 'C:\ProgramData\vmlab\clones\escape_test.avhdx' },
                [pscustomobject]@{ Path = 'C:\ProgramData\vmlab\clones\bad|disk.vhdx' }
              )
            }
            if ($VM -and $VM.Name -eq 'demo') {
              return @([pscustomobject]@{ Path = 'C:\ProgramData\vmlab\clones\demo_lvl2.avhdx' })
            }
            if ($VM -and $VM.Name -eq 'cyclic') {
              return @([pscustomobject]@{ Path = 'C:\ProgramData\vmlab\clones\cycleA.avhdx' })
            }
            @()
          }
          function Get-VHD {
            param([string]$Path, $ErrorAction)
            [pscustomobject]@{ ParentPath = $script:parents[$Path] }
          }

          $files = @(Get-VmCloneFiles 'demo')
          $hasLvl2 = $files -contains 'C:\ProgramData\vmlab\clones\demo_lvl2.avhdx'
          $hasLvl2Mrt = $files -contains 'C:\ProgramData\vmlab\clones\demo_lvl2.mrt'
          $hasLvl2Rct = $files -contains 'C:\ProgramData\vmlab\clones\demo_lvl2.rct'
          $hasLvl1 = $files -contains 'C:\ProgramData\vmlab\clones\demo_lvl1.avhdx'
          $hasSbBase = $files -contains 'C:\ProgramData\vmlab\clones\vmlab-standby-abc.vhdx'
          $hasBranch = $files -contains 'C:\ProgramData\vmlab\clones\branch_alt.avhdx'
          $hasEscapeClone = $files -contains 'C:\ProgramData\vmlab\clones\escape_test.avhdx'
          $leakedImage = @($files | Where-Object { $_ -like '*\images\*' -or $_ -like '*default.*' }).Count -gt 0
          $leakedSibling = @($files | Where-Object { $_ -like '*clones-other*' -or $_ -like '*outside.*' }).Count -gt 0
          $countUnique = $files.Count
          $missingEmpty = (@(Get-VmCloneFiles 'no-such-vm').Count -eq 0)
          $cyclicFiles = @(Get-VmCloneFiles ([pscustomobject]@{ Name = 'cyclic' }))
          $cyclicCount = $cyclicFiles.Count

          ""lvl2=$hasLvl2;mrt=$hasLvl2Mrt;rct=$hasLvl2Rct;lvl1=$hasLvl1;sb=$hasSbBase;br=$hasBranch;esc=$hasEscapeClone;imgLeak=$leakedImage;sibLeak=$leakedSibling;cnt=$countUnique;miss=$missingEmpty;cyc=$cyclicCount""
        ";
        // 5 unique clone disks (demo_lvl2, demo_lvl1, vmlab-standby-abc, branch_alt, escape_test) * 3 (disk + .mrt + .rct) = 15
        // Cyclic chain (cycleA, cycleB) * 3 = 6; malformed bad|disk.vhdx is skipped safely via GetFullPath catch.
        Assert.Equal("lvl2=True;mrt=True;rct=True;lvl1=True;sb=True;br=True;esc=True;imgLeak=False;sibLeak=False;cnt=15;miss=True;cyc=6",
            Ps.Run("vmlab-core.ps1", "Get-VmCloneFiles", script));
    }

    [Fact]
    public void RepairInterruptedResetIsNonBlockingWhileResetHoldsStandbyMutex()
    {
        // H1: While a live 'vmlab reset' holds Global\vmlab-standby-claim with a reset-<guid>.notes file on disk,
        // Repair-InterruptedReset (default TimeoutMs=0, used by worker startup, 'rm', and unrelated verbs) must
        // return immediately without blocking or deleting the journal, and 'rm' on another VM must not stall.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h1-nonblock-").FullName;
        var mutexName = "Local\\vmlab-test-h1-" + Guid.NewGuid().ToString("N");
        var rmRes = Path.Combine(dir, "rm.json");
        try
        {
            var resettingId = Guid.NewGuid();
            var journal = Path.Combine(dir, $"reset-{resettingId:D}.notes");
            File.WriteAllText(journal, "vmlab;S-1-5-21-1-1001");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','Remove-VmAndDisks','Test-CreatingVm','Test-Owner','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-StrandedStandbyClaim','Test-UserVmlabVm','Test-VmBusy','Repair-InterruptedReset','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $data = '{{dir}}'
                $clones = '{{Path.Combine(dir, "clones")}}'
                $script:standbyMutexName = '{{mutexName}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $otherVmId = [guid]::NewGuid()
                $script:otherAlive = $true
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Get-VM {
                  param([string]$Name, [guid]$Id, $ErrorAction)
                  if (-not $script:otherAlive) { return $null }
                  if ($Name -eq 'other-vm' -or $Id -eq $otherVmId) { return [pscustomobject]@{ Id = $otherVmId; Name = 'other-vm'; Notes = 'vmlab;S-1-5-21-1-1001'; State = 'Off'; Uptime = [TimeSpan]::Zero } }
                  $null
                }
                function Get-VMHardDiskDrive { @() }
                function Get-VMSnapshot { @() }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:otherAlive = $false }

                $held = New-Object System.Threading.ManualResetEventSlim($false)
                $release = New-Object System.Threading.ManualResetEventSlim($false)
                $ps = [powershell]::Create()
                try {
                  $null = $ps.AddScript({
                    param($mName, $evHeld, $evRel)
                    $m = New-Object System.Threading.Mutex($false, $mName)
                    $got = $m.WaitOne(5000)
                    try { $evHeld.Set(); $null = $evRel.Wait(10000) }
                    finally { if ($got) { $m.ReleaseMutex() }; $m.Dispose() }
                  }).AddArgument('{{mutexName}}').AddArgument($held).AddArgument($release)
                  $ar = $ps.BeginInvoke()
                  $null = $held.Wait(5000)

                  $sw = [Diagnostics.Stopwatch]::StartNew()
                  Repair-InterruptedReset 0
                  $probeMs = $sw.ElapsedMilliseconds

                  $sw2 = [Diagnostics.Stopwatch]::StartNew()
                  Invoke-Request -Verb 'rm' -Name 'other-vm' -Owner 'S-1-5-21-1-1001' -Admin 'false' -Result '{{rmRes}}'
                  $rmMs = $sw2.ElapsedMilliseconds

                  $journalStillThere = Test-Path -LiteralPath '{{journal}}'
                  $release.Set()
                  $null = $ps.EndInvoke($ar)
                  "probeFast=$($probeMs -lt 1000);rmFast=$($rmMs -lt 1000);removed=$(-not $script:otherAlive);journalKept=$journalStillThere"
                } finally { $release.Set(); $ps.Dispose(); $held.Dispose(); $release.Dispose() }
                """;
            Assert.Equal("probeFast=True;rmFast=True;removed=True;journalKept=True", RunPs(code));
            var res = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rmRes))!.AsObject();
            Assert.True(res["ok"]!.GetValue<bool>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ImageSaveStagesToTempFileAndNeverDeletesConcurrentlyCommittedImage()
    {
        // H5: PowerShell image-save converts to a unique hidden-prefix temp VHDX (never moving to the final filename
        // before config.json commits), and C# ImageBuilder.CommitSavedImage atomically publishes and commits it under
        // Global\vmlab-config without touching any concurrently committed image.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h5-save-ps-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imgDir);
            var cfgPath = Path.Combine(dir, "config.json");
            var raceDst = Path.Combine(imgDir, "race.vhdx");
            var okDst = Path.Combine(imgDir, "clean.vhdx");
            var failDst = Path.Combine(imgDir, "fail.vhdx");
            var resRace = Path.Combine(dir, "race.json");
            var resFail = Path.Combine(dir, "fail.json");
            var resOk = Path.Combine(dir, "ok.json");

            var initCfg = new Config { DefaultImage = "default" };
            initCfg.Images["default"] = new ImageInfo { File = "default.vhdx", Password = "pw-1", Owner = "S-1-5-21-1" };
            initCfg.Save(cfgPath);

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','New-AdminMutexSecurity','New-StandbyMutex','Test-StrandedStandbyClaim','Test-UserVmlabVm','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:knownImages = @{ default = [pscustomobject]@{ file = 'default.vhdx' } }
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = $script:knownImages }
                function Progress($m) { }
                function Image-Of($n) { 'default' }
                function Get-VM { param([string]$Name, $ErrorAction) [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name; Notes = 'vmlab;S-1-5-21-1'; State = 'Off'; Uptime = [TimeSpan]::Zero } }
                function Get-VMHardDiskDrive { @([pscustomobject]@{ Path = 'C:\ProgramData\vmlab\clones\vm1.vhdx' }) }
                function Get-VMSnapshot { @() }

                # Case 1: Setup commits read-only race.vhdx while Convert-VHD is running (PS only stages temp file).
                $script:mode = 'race'
                function Convert-VHD {
                  param($Path, $DestinationPath, $VHDType)
                  Set-Content -LiteralPath $DestinationPath -Value 'from-image-save' -Encoding ASCII
                  if ($script:mode -eq 'race') {
                    Set-Content -LiteralPath '{{raceDst}}' -Value 'committed-by-setup' -Encoding ASCII
                    Set-ItemProperty -LiteralPath '{{raceDst}}' IsReadOnly $true
                  } elseif ($script:mode -eq 'fail') {
                    throw 'disk full during convert'
                  }
                }
                Invoke-Request -Verb 'image-save' -Name 'vm1' -NewImage 'race' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resRace}}'

                # Case 2: Convert-VHD throws after writing partial temp file -> PS cleans up its temp file.
                $script:mode = 'fail'
                Invoke-Request -Verb 'image-save' -Name 'vm1' -NewImage 'fail' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resFail}}'

                # Case 3: Normal image-save stages temp file without moving to clean.vhdx yet.
                $script:mode = 'ok'
                Invoke-Request -Verb 'image-save' -Name 'vm1' -NewImage 'clean' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{resOk}}'

                "failExists=$(Test-Path -LiteralPath '{{failDst}}');cleanMovedEarly=$(Test-Path -LiteralPath '{{okDst}}')"
                """;
            Assert.Equal("failExists=False;cleanMovedEarly=False", RunPs(code));

            var jFail = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(resFail))!.AsObject();
            Assert.False(jFail["ok"]!.GetValue<bool>());

            // Case 1: Service-side CommitSavedImage rejects concurrent race, deletes only its staged temp file, and preserves race.vhdx.
            var jRace = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(resRace))!.AsObject();
            Assert.True(jRace["ok"]!.GetValue<bool>());
            var raceStaged = Path.Combine(imgDir, jRace["stagedFile"]!.GetValue<string>());
            Assert.True(File.Exists(raceStaged));
            Config.Update(cfgPath, c => c.Images["race"] = new ImageInfo { File = "race.vhdx", Password = "pw-setup" });
            var raceEx = Assert.Throws<InvalidOperationException>(() =>
                ImageBuilder.CommitSavedImage(
                    jRace["source"]!.GetValue<string>(), "race", raceStaged, "S-1-5-21-1",
                    imagesDir: imgDir, updateConfig: change => Config.Update(cfgPath, change)));
            Assert.Contains("already exists", raceEx.Message);
            Assert.False(File.Exists(raceStaged));
            Assert.Equal("committed-by-setup", File.ReadAllText(raceDst).Trim());
            Assert.True(File.GetAttributes(raceDst).HasFlag(FileAttributes.ReadOnly));

            // Case 3: Service-side CommitSavedImage atomically publishes clean.vhdx as ReadOnly and commits config.json.
            var jOk = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(resOk))!.AsObject();
            Assert.True(jOk["ok"]!.GetValue<bool>());
            var okStaged = Path.Combine(imgDir, jOk["stagedFile"]!.GetValue<string>());
            Assert.True(File.Exists(okStaged));
            var (committedCfg, committedFile) = ImageBuilder.CommitSavedImage(
                jOk["source"]!.GetValue<string>(), "clean", okStaged, "S-1-5-21-1",
                imagesDir: imgDir, updateConfig: change => Config.Update(cfgPath, change));
            Assert.Equal("clean.vhdx", committedFile);
            Assert.Equal("clean.vhdx", committedCfg.Images["clean"].File);
            Assert.Equal("from-image-save", File.ReadAllText(okDst).Trim());
            Assert.True(File.GetAttributes(okDst).HasFlag(FileAttributes.ReadOnly));
            Assert.Empty(Directory.GetFiles(imgDir, ".*.tmp.vhdx"));
            Assert.Empty(Directory.GetFiles(imgDir, Setup.PendingCommitPattern));
        }
        finally
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ImageRemoveRestoresReadOnlyAttributeWhenRemoveItemFails()
    {
        // M5: If Remove-Item fails after image-rm clears IsReadOnly, vmlab-core.ps1 restores IsReadOnly = $true.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-m5-rm-ro-").FullName;
        var mutexName = "Local\\vmlab-test-m5-ro-" + Guid.NewGuid().ToString("N");
        try
        {
            var imgDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imgDir);
            var target = Path.Combine(imgDir, "custom.vhdx");
            File.WriteAllText(target, "base-disk");
            File.SetAttributes(target, FileAttributes.ReadOnly);
            var resPath = Path.Combine(dir, "rm-fail.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Test-Owner','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-StrandedStandbyClaim','Test-UserVmlabVm','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'
                $data = '{{dir}}'
                $script:standbyMutexName = '{{mutexName}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx' }; custom = [pscustomobject]@{ file = 'custom.vhdx' } } }
                function Get-VM { @() }
                function Remove-StandbyVms { param($ImageFilter, [switch]$ThrowOnError) }
                function Remove-Item { param([string]$LiteralPath, [switch]$Force) throw 'simulated file lock' }

                Invoke-Request -Verb 'image-rm' -Image 'custom' -Owner 'S-1-5-21-1' -Admin 'true' -Result '{{resPath}}'
                "exists=$(Test-Path -LiteralPath '{{target}}');ro=$((Get-Item -LiteralPath '{{target}}').IsReadOnly)"
                """;
            Assert.Equal("exists=True;ro=True", RunPs(code));
            var res = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(resPath))!.AsObject();
            Assert.False(res["ok"]!.GetValue<bool>());
            Assert.Contains("simulated file lock", res["error"]!.GetValue<string>());
        }
        finally
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RepairInterruptedResetPreservesNonStandbyNotesAndRetainsJournalOnTransientErrors()
    {
        // H4 + M3 + L4: Verify every defensive branch of Repair-InterruptedReset:
        //  - Non-standby reassigned Notes are NOT overwritten (journal removed).
        //  - Transient Get-VM WMI error retains journal.
        //  - Transient file I/O lock error retains journal.
        //  - Set-VM failure retains journal.
        //  - OperationalStatus 'ApplyingSnapshot' with State='Off' waits until snapshot finishes and restores reverted Notes.
        //  - VM stuck in 'ApplyingSnapshot' past TransitionWaitSec retains journal (post-timeout guard).
        //  - Locale-independent ErrorCategory.ObjectNotFound (non-English message), standby VM, malformed filename,
        //    and non-vmlab content clean up journals.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h4-edges-").FullName;
        var mutexName = "Local\\vmlab-test-h4-edges-" + Guid.NewGuid().ToString("N");
        try
        {
            var idReassigned = Guid.NewGuid();
            var idWmiErr = Guid.NewGuid();
            var idIoLocked = Guid.NewGuid();
            var idSetFail = Guid.NewGuid();
            var idAbsent = Guid.NewGuid();
            var idStandby = Guid.NewGuid();
            var idTrans = Guid.NewGuid();
            var idStuckSnap = Guid.NewGuid();

            var fReassigned = Path.Combine(dir, $"reset-{idReassigned:D}.notes");
            var fWmiErr = Path.Combine(dir, $"reset-{idWmiErr:D}.notes");
            var fIoLocked = Path.Combine(dir, $"reset-{idIoLocked:D}.notes");
            var fSetFail = Path.Combine(dir, $"reset-{idSetFail:D}.notes");
            var fAbsent = Path.Combine(dir, $"reset-{idAbsent:D}.notes");
            var fStandby = Path.Combine(dir, $"reset-{idStandby:D}.notes");
            var fTrans = Path.Combine(dir, $"reset-{idTrans:D}.notes");
            var fStuckSnap = Path.Combine(dir, $"reset-{idStuckSnap:D}.notes");
            var fBadName = Path.Combine(dir, "reset-not-a-guid.notes");
            var fBadBody = Path.Combine(dir, $"reset-{Guid.NewGuid():D}.notes");

            File.WriteAllText(fReassigned, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(fWmiErr, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(fIoLocked, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(fSetFail, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(fAbsent, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(fStandby, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(fTrans, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(fStuckSnap, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(fBadName, "vmlab;S-1-5-21-1-1001");
            File.WriteAllText(fBadBody, "garbage-content");

            // Hold an exclusive lock on fIoLocked to simulate a transient file-read I/O error.
            using var lockStream = new FileStream(fIoLocked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'New-AdminMutexSecurity','New-StandbyMutex','Test-VmBusy','Repair-InterruptedReset') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $data = '{{dir}}'
                $script:standbyMutexName = '{{mutexName}}'
                $script:transPolls = 0
                $script:vms = @{
                  ([guid]'{{idReassigned:D}}') = [pscustomobject]@{ Id = [guid]'{{idReassigned:D}}'; Name = 'vm-reassigned'; Notes = 'vmlab;S-1-5-21-2-9999'; State = 'Off'; OperationalStatus = @('Ok') }
                  ([guid]'{{idSetFail:D}}')    = [pscustomobject]@{ Id = [guid]'{{idSetFail:D}}';    Name = 'vm-setfail';    Notes = 'vmlab-standby-building;default'; State = 'Off'; OperationalStatus = @('Ok') }
                  ([guid]'{{idStandby:D}}')    = [pscustomobject]@{ Id = [guid]'{{idStandby:D}}';    Name = 'vmlab-standby-1'; Notes = 'vmlab-standby-building;default'; State = 'Saved'; OperationalStatus = @('Ok') }
                  ([guid]'{{idTrans:D}}')      = [pscustomobject]@{ Id = [guid]'{{idTrans:D}}';      Name = 'vm-trans';      Notes = 'vmlab;S-1-5-21-1-1001'; State = 'Off'; OperationalStatus = @('Ok', 'ApplyingSnapshot') }
                  ([guid]'{{idStuckSnap:D}}')  = [pscustomobject]@{ Id = [guid]'{{idStuckSnap:D}}';  Name = 'vm-stuck';      Notes = 'vmlab;S-1-5-21-1-1001'; State = 'Off'; OperationalStatus = @('Ok', 'ApplyingSnapshot') }
                }
                function Get-VM {
                  [CmdletBinding()]
                  param([guid]$Id)
                  if ($Id -eq [guid]'{{idWmiErr:D}}') { throw 'WMI provider timeout' }
                  if ($Id -eq [guid]'{{idAbsent:D}}') {
                    # Non-English localized message with ObjectNotFound ErrorCategory (M3).
                    $er = New-Object System.Management.Automation.ErrorRecord (New-Object Exception 'Virtueller Computer wurde nicht gefunden'), 'ObjectNotFound,Microsoft.HyperV.PowerShell.Commands.GetVM', ([System.Management.Automation.ErrorCategory]::ObjectNotFound), $Id
                    $PSCmdlet.ThrowTerminatingError($er)
                  }
                  if ($Id -eq [guid]'{{idTrans:D}}') {
                    $script:transPolls++
                    if ($script:transPolls -eq 2) {
                      # Simulate async ApplySnapshot committing reverted standby Notes as ApplyingSnapshot clears.
                      $script:vms[$Id].OperationalStatus = @('Ok')
                      $script:vms[$Id].Notes = 'vmlab-standby-building;default'
                    }
                  }
                  $script:vms[$Id]
                }
                function Set-VM {
                  param($VM, [string]$Notes, $ErrorAction)
                  if ($VM.Id -eq [guid]'{{idSetFail:D}}') { throw 'transient Set-VM failure' }
                  $VM.Notes = $Notes
                }
                Repair-InterruptedReset 5000 1
                "reassignedNotes=$($script:vms[[guid]'{{idReassigned:D}}'].Notes);transNotes=$($script:vms[[guid]'{{idTrans:D}}'].Notes);transPolls=$($script:transPolls)"
                """;
            Assert.Equal("reassignedNotes=vmlab;S-1-5-21-2-9999;transNotes=vmlab;S-1-5-21-1-1001;transPolls=3", RunPs(code));
            lockStream.Dispose();

            Assert.False(File.Exists(fReassigned));
            Assert.True(File.Exists(fWmiErr));
            Assert.True(File.Exists(fIoLocked));
            Assert.True(File.Exists(fSetFail));
            Assert.False(File.Exists(fAbsent), "localized ObjectNotFound should clean up absent VM journal");
            Assert.False(File.Exists(fStandby));
            Assert.False(File.Exists(fTrans));
            Assert.True(File.Exists(fStuckSnap), "VM still in ApplyingSnapshot past TransitionWaitSec must retain journal");
            Assert.False(File.Exists(fBadName));
            Assert.False(File.Exists(fBadBody));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void InvokeRequestImageRmFailsClosedAndWaitsWhilePerVmFallbackAndListBehaveCorrectly()
    {
        // H2 + M4 + L2:
        //  1. image-rm waits on Global\vmlab-standby-claim, recovers a hidden reset VM under the lock, and refuses to delete its base image.
        //  2. image-rm fails closed if a reset-*.notes journal remains unresolved (e.g. WMI error), preserving the base VHDX.
        //  3. Per-VM fallback in Invoke-Request waits on a contended mutex when the target VM has hidden standby Notes + journal, recovers it, and succeeds.
        //  4. 'list' does not stall or fail when Global\vmlab-standby-claim is held and a stranded standby exists (L2).
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h2-m4-l2-").FullName;
        var mutexName = "Local\\vmlab-test-h2-m4-" + Guid.NewGuid().ToString("N");
        try
        {
            var imgDir = Path.Combine(dir, "images");
            Directory.CreateDirectory(imgDir);
            var customBase = Path.Combine(imgDir, "custom.vhdx");
            File.WriteAllText(customBase, "base-must-survive");
            var rImgWait = Path.Combine(dir, "img-wait.json");
            var rImgUnres = Path.Combine(dir, "img-unres.json");
            var rStop = Path.Combine(dir, "stop.json");
            var rList = Path.Combine(dir, "list.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmMemoryInfo','Get-VmCloneFiles','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','Wait-VmSettled','Test-Owner','Test-StandbyEnabled','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-StrandedStandbyClaim','Test-StandbyVm','Test-UserVmlabVm','Test-VmBusy','Remove-StandbyVmById','Remove-StandbyVms','Remove-StrandedStandbyClaims','Repair-InterruptedReset','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $data = '{{dir}}'
                $images = '{{imgDir}}'
                $clones = '{{Path.Combine(dir, "clones")}}'
                $script:standbyMutexName = '{{mutexName}}'
                $script:cleanCheckpoint = 'vmlab-clean'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $owner = 'S-1-5-21-1-1001'
                $vmId = [guid]::NewGuid()
                $wmiId = [guid]::NewGuid()
                $strandedId = [guid]::NewGuid()
                $script:vms = @{
                  $vmId = [pscustomobject]@{ Id = $vmId; Name = 'hidden-vm'; Notes = 'vmlab-standby-building;custom'; State = 'Off'; OperationalStatus = @('Ok'); Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                }
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ allowedSids = @($owner); standby = $false }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx' }; custom = [pscustomobject]@{ file = 'custom.vhdx' } }
                }
                function Progress($m) { }
                function Image-Of($n) { if ($n -eq 'hidden-vm') { 'custom' } else { 'default' } }
                function Get-VM {
                  param([string]$Name, [guid]$Id, $ErrorAction)
                  if ($Id -eq $wmiId) { throw 'WMI transient error' }
                  if ($Id) { return $script:vms[$Id] }
                  if ($Name) { return @($script:vms.Values | Where-Object { $_.Name -eq $Name }) | Select-Object -First 1 }
                  @($script:vms.Values)
                }
                function Get-VMHardDiskDrive { @() }
                function Get-VMSnapshot { param($VM, [string]$Name, $ErrorAction) if ($VM -and $VM.Id -eq $strandedId) { [pscustomobject]@{ Name = 'vmlab-clean' } } else { @() } }
                function Set-VM { param($VM, [string]$Notes, $ErrorAction) $VM.Notes = $Notes }

                function Hold-MutexBriefly([int]$ms) {
                  $held = New-Object System.Threading.ManualResetEventSlim($false)
                  $ps = [powershell]::Create()
                  $null = $ps.AddScript({
                    param($mName, $holdMs, $ev)
                    $m = New-Object System.Threading.Mutex($false, $mName)
                    $got = $m.WaitOne(5000)
                    try { $ev.Set(); Start-Sleep -Milliseconds $holdMs }
                    finally { if ($got) { $m.ReleaseMutex() }; $m.Dispose() }
                  }).AddArgument('{{mutexName}}').AddArgument($ms).AddArgument($held)
                  $ar = $ps.BeginInvoke()
                  $null = $held.Wait(5000)
                  @{ Ps = $ps; Ar = $ar; Ev = $held }
                }

                # 1. image-rm waits for contended mutex, recovers hidden-vm under lock, and refuses to delete 'custom'.
                Set-Content -LiteralPath (Join-Path $data "reset-$($vmId.ToString('D')).notes") -Value "vmlab;$owner" -Encoding UTF8
                $h1 = Hold-MutexBriefly 300
                try { Invoke-Request -Verb 'image-rm' -Image 'custom' -Owner $owner -Admin 'true' -Result '{{rImgWait}}' }
                finally { $null = $h1.Ps.EndInvoke($h1.Ar); $h1.Ps.Dispose(); $h1.Ev.Dispose() }
                $notesAfterImgRm = $script:vms[$vmId].Notes

                # 2. Per-VM fallback recovers hidden-vm when mutex is briefly held during 'stop'.
                $script:vms[$vmId].Notes = 'vmlab-standby-building;custom'
                Set-Content -LiteralPath (Join-Path $data "reset-$($vmId.ToString('D')).notes") -Value "vmlab;$owner" -Encoding UTF8
                $h2 = Hold-MutexBriefly 300
                try { Invoke-Request -Verb 'stop' -Name 'hidden-vm' -Owner $owner -Admin 'false' -Result '{{rStop}}' }
                finally { $null = $h2.Ps.EndInvoke($h2.Ar); $h2.Ps.Dispose(); $h2.Ev.Dispose() }
                $notesAfterStop = $script:vms[$vmId].Notes

                # 3. image-rm fails closed when an unresolved reset journal remains (WMI error).
                $script:vms.Remove($vmId) | Out-Null
                Set-Content -LiteralPath (Join-Path $data "reset-$($wmiId.ToString('D')).notes") -Value "vmlab;$owner" -Encoding UTF8
                Invoke-Request -Verb 'image-rm' -Image 'custom' -Owner $owner -Admin 'true' -Result '{{rImgUnres}}'
                Remove-Item -LiteralPath (Join-Path $data "reset-$($wmiId.ToString('D')).notes") -Force

                # 4. L2: 'list' does not block or fail when standby mutex is held and a stranded standby exists.
                $script:vms[$strandedId] = [pscustomobject]@{ Id = $strandedId; Name = 'vmlab-standby-busy'; Notes = "vmlab;$owner"; State = 'Saved'; OperationalStatus = @('Ok'); Uptime = [TimeSpan]::Zero; ProcessorCount = 4; MemoryStartup = 4GB }
                $h3 = Hold-MutexBriefly 2000
                $sw = [Diagnostics.Stopwatch]::StartNew()
                try {
                  Invoke-Request -Verb 'list' -Owner $owner -Admin 'false' -Result '{{rList}}'
                  $listMs = $sw.ElapsedMilliseconds
                } finally { $null = $h3.Ps.EndInvoke($h3.Ar); $h3.Ps.Dispose(); $h3.Ev.Dispose() }

                "n1=$notesAfterImgRm;n2=$notesAfterStop;baseExists=$(Test-Path -LiteralPath '{{customBase}}');listFast=$($listMs -lt 1500)"
                """;
            Assert.Equal("n1=vmlab;S-1-5-21-1-1001;n2=vmlab;S-1-5-21-1-1001;baseExists=True;listFast=True", RunPs(code));

            var jImgWait = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rImgWait))!.AsObject();
            Assert.False(jImgWait["ok"]!.GetValue<bool>());
            Assert.Contains("used by 1 VM(s) (hidden-vm)", jImgWait["error"]!.GetValue<string>());

            var jStop = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rStop))!.AsObject();
            Assert.True(jStop["ok"]!.GetValue<bool>());

            var jImgUnres = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rImgUnres))!.AsObject();
            Assert.False(jImgUnres["ok"]!.GetValue<bool>());
            Assert.Contains("still pending recovery", jImgUnres["error"]!.GetValue<string>());

            var jList = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rList))!.AsObject();
            Assert.True(jList["ok"]!.GetValue<bool>());
            Assert.Empty(jList["vms"]!.AsArray());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SleepSavesRunningVmWaitsTransitionalAndEvictsCaches()
    {
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-sleep-").FullName;
        try
        {
            var rRun = Path.Combine(dir, "run.json");
            var rPaused = Path.Combine(dir, "paused.json");
            var rSaving = Path.Combine(dir, "saving.json");
            var rAlready = Path.Combine(dir, "already.json");
            var rOff = Path.Combine(dir, "off.json");
            var rCrit = Path.Combine(dir, "crit.json");
            var rOther = Path.Combine(dir, "other.json");
            var rStandby = Path.Combine(dir, "standby.json");
            var rLowDisk = Path.Combine(dir, "lowdisk.json");
            var rDynLowDisk = Path.Combine(dir, "dynlowdisk.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmSaveMemoryBytes','Wait-VmSettled','Test-Owner','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $clones = 'C:\ProgramData\vmlab\clones'
                $sessions = @{ vm1 = [pscustomobject]@{ State = 'Opened' } }
                $vmSessionMeta = @{ vm1 = @{ Id = [guid]::Empty; Boot = Get-Date; LastUsed = [DateTime]::UtcNow } }
                $vssds = @{ vm1 = 'cached-vssd' }
                $uiDeployed = @{ vm1 = 'C:\vmlab\ui\x\vmlab-ui.exe' }
                $gsiEnabled = @{ vm1 = $true }
                $helperReady = @{ vm1 = 'h1' }
                $noWinRe = @{ vm1 = $true }
                $vmGens = @{}
                $script:removedSessions = 0
                $script:savedVms = @()
                $script:fakeFreeDiskGB = 20.0
                $script:diskCheckedPaths = @()
                $script:fakeMemBytes = 4GB
                $script:fakeAssignedBytes = 0L
                $script:fakeMaxBytes = 4GB
                $script:fakeDynamic = $false
                $script:fakeVmPath = 'D:\HyperV'
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Progress($m) { }
                function Get-FreeDiskGB([string]$p) { $script:diskCheckedPaths += $p; $script:fakeFreeDiskGB }
                function Remove-PSSession($s) { $script:removedSessions++ }
                function Save-VM([string]$Name) {
                  $script:savedVms += $Name
                  if ($sessions.ContainsKey($Name) -or $vssds.ContainsKey($Name) -or $helperReady.ContainsKey($Name)) {
                    throw 'caches were not cleared before Save-VM'
                  }
                }

                # 1) Transitional Starting -> Running calls Save-VM after evicting caches and checking $vm.Path disk space.
                $script:seq = @('Running', 'Starting', 'Running', 'Running')
                $script:seqIdx = 0
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  if (-not $Name) { return @([pscustomobject]@{ Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Id = [guid]::Empty; Uptime = [TimeSpan]::FromMinutes(1); MemoryStartup = $script:fakeMemBytes; MemoryAssigned = $script:fakeAssignedBytes; MemoryMaximum = $script:fakeMaxBytes; DynamicMemoryEnabled = $script:fakeDynamic; Path = $script:fakeVmPath }) }
                  if ($Name -eq 'other') { return [pscustomobject]@{ Name = 'other'; Notes = 'vmlab;S-1-5-21-9'; State = 'Running'; Id = [guid]::Empty; Uptime = [TimeSpan]::Zero; MemoryStartup = 4GB; Path = 'C:\hv' } }
                  if ($Name -eq 'vmlab-standby-abc123') { return [pscustomobject]@{ Name = $Name; Notes = 'vmlab-standby;default;1-1;172.25.0.1;h1;dyn'; State = 'Saved'; Id = [guid]::Empty; Uptime = [TimeSpan]::Zero; MemoryStartup = 2GB; MemoryMaximum = 4GB; DynamicMemoryEnabled = $true; Path = 'C:\hv' } }
                  $st = $script:seq[[Math]::Min($script:seqIdx, $script:seq.Length - 1)]
                  $script:seqIdx++
                  [pscustomobject]@{ Name = $Name; Notes = 'vmlab;S-1-5-21-1'; State = $st; Id = [guid]::Empty; Uptime = [TimeSpan]::FromMinutes(1); MemoryStartup = $script:fakeMemBytes; MemoryAssigned = $script:fakeAssignedBytes; MemoryMaximum = $script:fakeMaxBytes; DynamicMemoryEnabled = $script:fakeDynamic; Path = $script:fakeVmPath }
                }
                Invoke-Request -Verb 'sleep' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rRun}}'

                # 2) Paused VM with missing Path falls back to $clones for disk check and calls Save-VM.
                $script:fakeVmPath = ''
                $script:seq = @('Paused', 'Paused', 'Paused')
                $script:seqIdx = 0
                Invoke-Request -Verb 'sleep' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rPaused}}'

                # 3) Saving -> Saved settles cleanly to alreadySaved=true without calling Save-VM again.
                $script:seq = @('Saving', 'Saving', 'Saved')
                $script:seqIdx = 0
                Invoke-Request -Verb 'sleep' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rSaving}}'

                # 4) Already Saved is a clean no-op without calling Save-VM again.
                $script:seq = @('Saved', 'Saved', 'Saved')
                $script:seqIdx = 0
                Invoke-Request -Verb 'sleep' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rAlready}}'

                # 5) Off VM fails with a clear message pointing to vmlab start.
                $script:seq = @('Off', 'Off', 'Off')
                $script:seqIdx = 0
                Invoke-Request -Verb 'sleep' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rOff}}'

                # 6) Unsupported steady state (OffCritical) fails clearly without Save-VM.
                $script:seq = @('OffCritical', 'OffCritical', 'OffCritical')
                $script:seqIdx = 0
                Invoke-Request -Verb 'sleep' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rCrit}}'

                # 7) Non-owner VM and internal standby VM are rejected by Test-Owner.
                Invoke-Request -Verb 'sleep' -Name 'other' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rOther}}'
                Invoke-Request -Verb 'sleep' -Name 'vmlab-standby-abc123' -Owner 'S-1-5-21-1' -Admin 'true' -Result '{{rStandby}}'

                # 8) H1: 16 GB static VM on drive with 18 GB free (< 16 + 5 = 21 GB) must refuse Save-VM.
                $script:fakeVmPath = 'D:\HyperV'
                $script:fakeMemBytes = 16GB
                $script:fakeAssignedBytes = 0L
                $script:fakeDynamic = $false
                $script:fakeFreeDiskGB = 18.0
                $script:seq = @('Running', 'Running', 'Running')
                $script:seqIdx = 0
                Invoke-Request -Verb 'sleep' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rLowDisk}}'

                # 9) Dynamic Memory VM with 2 GB startup, 8 GB max, 6.5 GB assigned on 10 GB free (< ceil(6.5)+5 = 12 GB) must refuse Save-VM.
                $script:fakeMemBytes = 2GB
                $script:fakeAssignedBytes = [int64](6.5 * 1GB)
                $script:fakeMaxBytes = 8GB
                $script:fakeDynamic = $true
                $script:fakeFreeDiskGB = 10.0
                $script:seq = @('Running', 'Running', 'Running')
                $script:seqIdx = 0
                Invoke-Request -Verb 'sleep' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rDynLowDisk}}'

                # Fallback check: Dynamic Memory VM with 0 MemoryAssigned uses MemoryMaximum (8 GB).
                $dynMaxFallback = [int]((Get-VmSaveMemoryBytes ([pscustomobject]@{ DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 8GB; MemoryAssigned = 0L })) / 1GB)

                "removed=$($script:removedSessions);saved=$($script:savedVms -join ',');paths=$($script:diskCheckedPaths -join '|');dynMax=$dynMaxFallback"
                """;
            Assert.Equal(@"removed=1;saved=vm1,vm1;paths=D:\HyperV|C:\ProgramData\vmlab\clones|D:\HyperV|D:\HyperV;dynMax=8", RunPs(code));

            var run = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rRun))!.AsObject();
            Assert.True(run["ok"]!.GetValue<bool>());
            Assert.False(run["alreadySaved"]!.GetValue<bool>());

            var paused = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rPaused))!.AsObject();
            Assert.True(paused["ok"]!.GetValue<bool>());
            Assert.False(paused["alreadySaved"]!.GetValue<bool>());

            var saving = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rSaving))!.AsObject();
            Assert.True(saving["ok"]!.GetValue<bool>());
            Assert.True(saving["alreadySaved"]!.GetValue<bool>());

            var already = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rAlready))!.AsObject();
            Assert.True(already["ok"]!.GetValue<bool>());
            Assert.True(already["alreadySaved"]!.GetValue<bool>());

            var off = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rOff))!.AsObject();
            Assert.False(off["ok"]!.GetValue<bool>());
            Assert.Contains("is off", off["error"]!.GetValue<string>());
            Assert.Contains("vmlab start vm1", off["error"]!.GetValue<string>());

            var crit = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rCrit))!.AsObject();
            Assert.False(crit["ok"]!.GetValue<bool>());
            Assert.Contains("OffCritical", crit["error"]!.GetValue<string>());

            var other = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rOther))!.AsObject();
            Assert.False(other["ok"]!.GetValue<bool>());
            Assert.Contains("no VM named 'other'", other["error"]!.GetValue<string>());

            var standby = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rStandby))!.AsObject();
            Assert.False(standby["ok"]!.GetValue<bool>());
            Assert.Contains("no VM named 'vmlab-standby-abc123'", standby["error"]!.GetValue<string>());

            var lowDisk = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rLowDisk))!.AsObject();
            Assert.False(lowDisk["ok"]!.GetValue<bool>());
            Assert.Contains("21 GB needed", lowDisk["error"]!.GetValue<string>());
            Assert.Contains("vmlab stop vm1", lowDisk["error"]!.GetValue<string>());

            var dynLowDisk = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rDynLowDisk))!.AsObject();
            Assert.False(dynLowDisk["ok"]!.GetValue<bool>());
            Assert.Contains("12 GB needed", dynLowDisk["error"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void StartResumesSavedVmAndCommandsOnSavedVmFailFastWithWakeHint()
    {
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-saved-").FullName;
        try
        {
            var rStart = Path.Combine(dir, "start.json");
            var rExec = Path.Combine(dir, "exec.json");
            var rExecAdmin = Path.Combine(dir, "execadmin.json");
            var rUi = Path.Combine(dir, "ui.json");
            var rCpIn = Path.Combine(dir, "cpin.json");
            var rCpOut = Path.Combine(dir, "cpout.json");
            var rRecStart = Path.Combine(dir, "recstart.json");
            var rRecStop = Path.Combine(dir, "recstop.json");
            var rShot = Path.Combine(dir, "shot.json");
            var rConsole = Path.Combine(dir, "console.json");
            var rStop = Path.Combine(dir, "stop.json");
            var rSaveImg = Path.Combine(dir, "saveimg.json");
            var dummyScript = Path.Combine(dir, "s.ps1");
            File.WriteAllText(dummyScript, "echo hi");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Wait-VmSettled','Assert-VmRunning','Session','Invoke-Vm','Ensure-VmRunning','Test-Owner','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{dir}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{ vm1 = 'h1' }; $noWinRe = @{}; $vmGens = @{}
                $script:started = 0; $script:waitResuming = $false; $script:waitRetry = $false
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{ default = [pscustomobject]@{ file = 'master.vhdx' } } }
                function Progress($m) { }
                function Image-Of($n) { 'default' }
                function Get-VM { param([string]$Name, $ErrorAction) [pscustomobject]@{ Name = $Name; Notes = 'vmlab;S-1-5-21-1'; State = 'Saved'; Id = [guid]::Empty; Uptime = [TimeSpan]::Zero } }
                function Start-VM([string]$Name) { $script:started++ }
                function Wait-Desktop([switch]$AllowRetryStart, [switch]$Resuming) {
                  if ($helperReady.ContainsKey('vm1')) { throw 'helperReady not cleared before Wait-Desktop' }
                  $script:waitRetry = [bool]$AllowRetryStart
                  $script:waitResuming = [bool]$Resuming
                }
                function Ensure-NoWinRE { }
                function Ensure-FastHelper { Session | Out-Null; $true }

                Invoke-Request -Verb 'start' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rStart}}'
                Invoke-Request -Verb 'exec' -Name 'vm1' -Script '{{dummyScript}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rExec}}'
                Invoke-Request -Verb 'exec-admin' -Name 'vm1' -Script '{{dummyScript}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rExecAdmin}}'
                Invoke-Request -Verb 'ui' -Name 'vm1' -UiArgs '["list-windows"]' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rUi}}'
                Invoke-Request -Verb 'cp-in' -Name 'vm1' -Src '{{dummyScript}}' -Dst 'C:\a.ps1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rCpIn}}'
                Invoke-Request -Verb 'cp-out' -Name 'vm1' -Src 'C:\a.ps1' -Dst '{{Path.Combine(dir, "out.ps1")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rCpOut}}'
                Invoke-Request -Verb 'record-start' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rRecStart}}'
                Invoke-Request -Verb 'record-stop' -Name 'vm1' -Dst '{{Path.Combine(dir, "rec.mp4")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rRecStop}}'
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{Path.Combine(dir, "s.png")}}' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rShot}}'
                Invoke-Request -Verb 'console' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rConsole}}'
                Invoke-Request -Verb 'stop' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rStop}}'
                Invoke-Request -Verb 'image-save' -Name 'vm1' -NewImage 'img2' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rSaveImg}}'

                $offMsg = try { $null = Assert-VmRunning 'vm1' ([pscustomobject]@{ State = 'Off' }); 'ok' } catch { $_.Exception.Message }
                $pausedMsg = try { $null = Assert-VmRunning 'vm1' ([pscustomobject]@{ State = 'Paused' }); 'ok' } catch { $_.Exception.Message }
                "started=$($script:started);retry=$($script:waitRetry);resuming=$($script:waitResuming);offOk=$($offMsg -like '*is off*');pausedOk=$($pausedMsg -like '*state: Paused*')"
                """;
            Assert.Equal("started=1;retry=True;resuming=True;offOk=True;pausedOk=True", RunPs(code));

            var start = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rStart))!.AsObject();
            Assert.True(start["ok"]!.GetValue<bool>());
            Assert.True(start["resumed"]!.GetValue<bool>());

            foreach (var p in new[] { rExec, rExecAdmin, rUi, rCpIn, rCpOut, rRecStart, rRecStop, rShot, rConsole })
            {
                var r = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(p))!.AsObject();
                Assert.False(r["ok"]!.GetValue<bool>());
                Assert.Equal("VM 'vm1' is sleeping; run 'vmlab start vm1' to wake it", r["error"]!.GetValue<string>());
            }

            // M2: Shell-neutral hint (no PowerShell 5.1 incompatible '&&').
            var stop = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rStop))!.AsObject();
            Assert.False(stop["ok"]!.GetValue<bool>());
            Assert.DoesNotContain("&&", stop["error"]!.GetValue<string>());
            Assert.Contains("run 'vmlab start vm1', then 'vmlab stop vm1'", stop["error"]!.GetValue<string>());

            var saveImg = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rSaveImg))!.AsObject();
            Assert.False(saveImg["ok"]!.GetValue<bool>());
            Assert.DoesNotContain("&&", saveImg["error"]!.GetValue<string>());
            Assert.Contains("run 'vmlab start vm1', then 'vmlab stop vm1'", saveImg["error"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void StandbyPrepareSkipsOnLowRamHostWhileUserVmIsRunning()
    {
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-lowram-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            File.WriteAllText(Path.Combine(imgDir, "master.vhdx"), "fake-base");
            var r16Run = Path.Combine(dir, "r16run.json");
            var r16Saved = Path.Combine(dir, "r16saved.json");
            var r32Run = Path.Combine(dir, "r32run.json");
            var r16Ready = Path.Combine(dir, "r16ready.json");
            var rListPaused = Path.Combine(dir, "listpaused.json");
            var rListSaved = Path.Combine(dir, "listsaved.json");
            var rPruneBuild = Path.Combine(dir, "prunebuild.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','Test-StandbyEnabled','Get-VmMemoryConfig','Get-VmMemoryInfo','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-StandbyVm','Remove-StandbyVms','Try-ClaimStandby','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:helperHash = 'h1'
                $script:getVmCount = 0
                $script:prunedIds = @()
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $true; allowedSids = @('S-1-5-21-1') }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'master.vhdx'; windows = 'Windows 11' } }
                }
                function Progress($m) { }
                function Image-Of($n) { 'default' }
                function Get-DefaultSwitchGateway { '172.25.0.1' }
                function Get-ExpectedStandbyNote($i, $g) { "vmlab-standby;$i;1-1;$g;h1;dyn" }
                function Get-FreeDiskGB($p) { 20.0 } # below 28 GB so unblocked calls stop cleanly at low-resources without touching Hyper-V
                function Remove-StandbyVmById([guid]$vmId) { $script:prunedIds += "$vmId" }

                # 1) 16 GB host with a Running user VM -> skipped due to low-ram-vm-running.
                $script:totalKb = 16 * 1024 * 1024
                $script:vms = @([pscustomobject]@{ Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Id = [guid]::NewGuid(); Uptime = [TimeSpan]::FromMinutes(2); ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = [int64](2.4 * 1GB) })
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 10MB; TotalVisibleMemorySize = $script:totalKb } }
                function Get-VM { param([string]$Name, $ErrorAction) $script:getVmCount++; if ($Name) { $script:vms | Where-Object Name -eq $Name } else { $script:vms } }
                Invoke-Request -Verb 'standby-prepare' -Result '{{r16Run}}'
                # M3: list reports standby='paused-low-ram' on <=16 GB host when a user VM is running.
                Invoke-Request -Verb 'list' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rListPaused}}'

                # 2) 16 GB host where user VMs are only Saved (sleeping) or Off -> NOT blocked by low-RAM guard; list reports standby='idle' (user Saved VM never counts as standby='ready'); Try-ClaimStandby skips user Saved VM.
                $script:vms = @(
                  [pscustomobject]@{ Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Saved'; Id = [guid]::NewGuid(); Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 0L },
                  [pscustomobject]@{ Name = 'vm2'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off'; Id = [guid]::NewGuid(); Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 0L }
                )
                Invoke-Request -Verb 'standby-prepare' -Result '{{r16Saved}}'
                Invoke-Request -Verb 'list' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rListSaved}}'
                $claimUserSaved = Try-ClaimStandby 'newvm' 'vmlab-standby;default;1-1;172.25.0.1;h1;dyn' 'S-1-5-21-1'

                # 3) 32 GB host with a Running user VM -> NOT blocked by low-RAM guard, and L2 avoids extra Get-VM call.
                $script:totalKb = 32 * 1024 * 1024
                $script:vms = @([pscustomobject]@{ Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Id = [guid]::NewGuid(); Uptime = [TimeSpan]::FromMinutes(2); ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = [int64](2.4 * 1GB) })
                $before32 = $script:getVmCount
                $b32Lazy = Test-StandbyBlockedByLowRam 32.0
                $lazyCalls = $script:getVmCount - $before32
                Invoke-Request -Verb 'standby-prepare' -Result '{{r32Run}}'

                # 4) 16 GB host with a Running user VM AND an already-ready Saved standby -> reports ready=true without rebuilding.
                $script:totalKb = 16 * 1024 * 1024
                $readyId = [guid]::NewGuid()
                $buildId = [guid]::NewGuid()
                $script:vms = @(
                  [pscustomobject]@{ Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Id = [guid]::NewGuid(); Uptime = [TimeSpan]::FromMinutes(2); ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = [int64](2.4 * 1GB) },
                  [pscustomobject]@{ Name = 'vmlab-standby-112233'; Notes = 'vmlab-standby;default;1-1;172.25.0.1;h1;dyn'; State = 'Saved'; Id = $readyId; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 0L }
                )
                Invoke-Request -Verb 'standby-prepare' -Result '{{r16Ready}}'

                # 5) H2: standby-prune -BuildingOnly true removes only vmlab-standby-building* and preserves ready Saved standby.
                $script:vms = @(
                  [pscustomobject]@{ Name = 'vmlab-standby-112233'; Notes = 'vmlab-standby;default;1-1;172.25.0.1;h1;dyn'; State = 'Saved'; Id = $readyId },
                  [pscustomobject]@{ Name = 'vmlab-standby-998877'; Notes = 'vmlab-standby-building;default'; State = 'Running'; Id = $buildId }
                )
                Invoke-Request -Verb 'standby-prune' -BuildingOnly 'true' -Result '{{rPruneBuild}}'
                $prunedOnlyBuild = ($script:prunedIds.Count -eq 1 -and $script:prunedIds[0] -eq "$buildId")

                # 6) Direct unit checks for boundary conditions and L3 Get-HostTotalMemoryGB fallback paths.
                $b156 = Test-StandbyBlockedByLowRam 15.6 @([pscustomobject]@{ Notes = 'vmlab;S-1-5-21-1'; State = 'Paused' })
                $b160 = Test-StandbyBlockedByLowRam 16.0 @([pscustomobject]@{ Notes = 'vmlab'; State = 'Running' })
                $bNon = Test-StandbyBlockedByLowRam 16.0 @([pscustomobject]@{ Notes = 'other-vm'; State = 'Running' })
                $b165 = Test-StandbyBlockedByLowRam 16.5 @([pscustomobject]@{ Notes = 'vmlab;S-1-5-21-1'; State = 'Running' })

                function Get-CimInstance($ClassName) {
                  if ($ClassName -eq 'Win32_ComputerSystem') { [pscustomobject]@{ TotalPhysicalMemory = [int64](16GB) } }
                  else { [pscustomobject]@{ FreePhysicalMemory = 8MB } }
                }
                $memFallback = Get-HostTotalMemoryGB ([pscustomobject]@{ FreePhysicalMemory = 8MB })
                function Get-CimInstance($ClassName) { [pscustomobject]@{} }
                $memZero = Get-HostTotalMemoryGB ([pscustomobject]@{})

                "b156=$b156;b160=$b160;bNon=$bNon;b165=$b165;claimUser=$claimUserSaved;lazyCalls=$lazyCalls;b32=$b32Lazy;prunedOnlyBuild=$prunedOnlyBuild;memFallback=$memFallback;memZero=$memZero"
                """;
            Assert.Equal("b156=True;b160=True;bNon=False;b165=False;claimUser=False;lazyCalls=0;b32=False;prunedOnlyBuild=True;memFallback=16;memZero=0", RunPs(code));

            var j16Run = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(r16Run))!.AsObject();
            Assert.True(j16Run["ok"]!.GetValue<bool>());
            Assert.Equal("low-ram-vm-running", j16Run["skipped"]!.GetValue<string>());

            var jListPaused = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rListPaused))!.AsObject();
            Assert.True(jListPaused["ok"]!.GetValue<bool>());
            Assert.Equal("paused-low-ram", jListPaused["standby"]!.GetValue<string>());

            var j16Saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(r16Saved))!.AsObject();
            Assert.True(j16Saved["ok"]!.GetValue<bool>());
            Assert.Equal("low-resources", j16Saved["skipped"]!.GetValue<string>());

            var jListSaved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rListSaved))!.AsObject();
            Assert.True(jListSaved["ok"]!.GetValue<bool>());
            Assert.Equal("idle", jListSaved["standby"]!.GetValue<string>());

            var j32Run = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(r32Run))!.AsObject();
            Assert.True(j32Run["ok"]!.GetValue<bool>());
            Assert.Equal("low-resources", j32Run["skipped"]!.GetValue<string>());

            var j16Ready = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(r16Ready))!.AsObject();
            Assert.True(j16Ready["ok"]!.GetValue<bool>());
            Assert.True(j16Ready["ready"]!.GetValue<bool>());
            Assert.False(j16Ready["created"]!.GetValue<bool>());

            var jPruneBuild = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rPruneBuild))!.AsObject();
            Assert.True(jPruneBuild["ok"]!.GetValue<bool>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ScreenshotHandlesConcurrentStopSleepRemoveAndVssdCacheCleanly()
    {
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-shot-").FullName;
        try
        {
            var rOk1 = Path.Combine(dir, "ok1.json");
            var rOk2 = Path.Combine(dir, "ok2.json");
            var rReplaced = Path.Combine(dir, "replaced.json");
            var rRetryOk = Path.Combine(dir, "retryok.json");
            var rRemovedHit = Path.Combine(dir, "removedhit.json");
            var rStopped = Path.Combine(dir, "stopped.json");
            var rSlept = Path.Combine(dir, "slept.json");
            var rC1OtherUser = Path.Combine(dir, "c1other.json");
            var rC1NonVmlab = Path.Combine(dir, "c1non.json");
            var rC2Replaced = Path.Combine(dir, "c2replaced.json");
            var rC2Reassigned = Path.Combine(dir, "c2reassigned.json");
            var rC2NonVmlab = Path.Combine(dir, "c2non.json");
            var rPersistErr = Path.Combine(dir, "persisterr.json");
            var rPersistEmpty = Path.Combine(dir, "persistempty.json");
            var png1 = Path.Combine(dir, "shot1.png");
            var png2 = Path.Combine(dir, "shot2.png");
            var pngBlocked = Path.Combine(dir, "blocked.png");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Assert-VmRunning','Test-UserVmlabVm','Test-Owner','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:cimSvc = $null
                $script:sysQueries = 0
                $script:cimCalls = 0
                $script:capturedIds = @()
                $script:lastCimFilter = ''
                $script:pixelBytes = New-Object byte[] (1920 * 1080 * 2)
                $script:vmTable = @{}
                $script:mode = 'ok'
                $script:nextId = [guid]::Empty
                $script:nextNotes = ''

                function Set-MockVm([guid]$id, [string]$name, [string]$notes, [string]$state = 'Running') {
                  $script:vmTable[$id] = [pscustomobject]@{ Id = $id; Name = $name; Notes = $notes; State = $state; Uptime = [TimeSpan]::FromMinutes(2) }
                }
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Get-VM {
                  param([string]$Name, [guid]$Id, $ErrorAction)
                  if ($PSBoundParameters.ContainsKey('Id')) {
                    if ($script:vmTable.ContainsKey($Id)) { return $script:vmTable[$Id] }
                    return $null
                  }
                  if ($Name) { return @($script:vmTable.Values | Where-Object { $_.Name -eq $Name }) | Select-Object -First 1 }
                  @($script:vmTable.Values)
                }
                function Get-CimInstance {
                  param($Namespace, $ClassName, $Filter, $ErrorAction)
                  if ($ClassName -eq 'Msvm_VirtualSystemManagementService') { return [pscustomobject]@{ Kind = 'svc' } }
                  if ($ClassName -eq 'Msvm_ComputerSystem') {
                    $script:sysQueries++
                    $script:lastCimFilter = "$Filter"
                    if ($script:mode -eq 'replace-before-cim') {
                      $script:vmTable.Clear()
                      Set-MockVm $script:nextId 'vm1' $script:nextNotes 'Running'
                    }
                    if ($Filter -notmatch "^Name='([0-9a-fA-F-]+)'$") { throw "expected GUID filter, got: $Filter" }
                    $wantId = [guid]$Matches[1]
                    if (-not $script:vmTable.ContainsKey($wantId)) { return $null }
                    # Hyper-V WMI returns uppercase GUIDs in Msvm_ComputerSystem.Name.
                    return [pscustomobject]@{ Kind = 'sys'; Name = $wantId.ToString('D').ToUpperInvariant(); Id = $wantId }
                  }
                }
                function Get-CimAssociatedInstance {
                  param($InputObject, $ResultClassName, $ErrorAction)
                  [pscustomobject]@{ VirtualSystemType = 'Microsoft:Hyper-V:System:Realized'; ForId = $InputObject.Id }
                }
                function Invoke-CimMethod {
                  param($InputObject, $MethodName, $Arguments, $ErrorAction)
                  $script:cimCalls++
                  $targetId = $Arguments['TargetSystem'].ForId
                  $script:capturedIds += $targetId
                  switch ($script:mode) {
                    'ok' { return [pscustomobject]@{ ReturnValue = [uint32]0; ImageData = $script:pixelBytes } }
                    'stale-once' {
                      $script:mode = 'ok'
                      return [pscustomobject]@{ ReturnValue = [uint32]32775; ImageData = $null }
                    }
                    'remove-mid' {
                      $script:vmTable.Clear()
                      return [pscustomobject]@{ ReturnValue = [uint32]32775; ImageData = $null }
                    }
                    'stop-mid' {
                      $script:vmTable[$targetId].State = 'Off'
                      return [pscustomobject]@{ ReturnValue = [uint32]32775; ImageData = $null }
                    }
                    'sleep-mid' {
                      $script:vmTable[$targetId].State = 'Saved'
                      return [pscustomobject]@{ ReturnValue = [uint32]0; ImageData = $null }
                    }
                    'replace-during-retry' {
                      $script:vmTable.Clear()
                      Set-MockVm $script:nextId 'vm1' $script:nextNotes 'Running'
                      $script:mode = 'ok'
                      return [pscustomobject]@{ ReturnValue = [uint32]32775; ImageData = $null }
                    }
                    'reassign-during-retry' {
                      $script:vmTable[$targetId].Notes = $script:nextNotes
                      $script:mode = 'ok'
                      return [pscustomobject]@{ ReturnValue = [uint32]32775; ImageData = $null }
                    }
                    'persist-err' { return [pscustomobject]@{ ReturnValue = [uint32]32775; ImageData = $null } }
                    'persist-empty' { return [pscustomobject]@{ ReturnValue = [uint32]0; ImageData = $null } }
                  }
                }

                # 1) First screenshot pins CIM query by GUID and caches VSSD by VM Id; second call reuses cache.
                $idA = [guid]::NewGuid()
                Set-MockVm $idA 'vm1' 'vmlab;S-1-5-21-1' 'Running'
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{png1}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rOk1}}'
                $q1 = $script:sysQueries
                $filterOk = ($script:lastCimFilter -eq "Name='$($idA.ToString('D'))'")
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{png2}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rOk2}}'
                $q2 = $script:sysQueries

                # 2) Externally replaced VM (same owner, new Id, same VmGen) invalidates cached VSSD and re-queries new GUID.
                $idA2 = [guid]::NewGuid()
                $script:vmTable.Clear()
                Set-MockVm $idA2 'vm1' 'vmlab;S-1-5-21-1' 'Running'
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{png2}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rReplaced}}'
                $q3 = $script:sysQueries
                $filter2Ok = ($script:lastCimFilter -eq "Name='$($idA2.ToString('D'))'")

                # 3) Stale VSSD while VM is still Running clears cache and succeeds on retry.
                $script:mode = 'stale-once'
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{png2}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rRetryOk}}'
                $q4 = $script:sysQueries

                # 4) M1: Concurrent rm on a CACHE-HIT ($vssds['vm1'] already populated!) evicts cached VSSD and returns clean error.
                $hadCacheBeforeRm = $vssds.ContainsKey('vm1')
                $script:mode = 'remove-mid'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rRemovedHit}}'
                $callsRm = $script:cimCalls; $vssdAfterRm = $vssds.ContainsKey('vm1')

                # 5) Concurrent stop mid-screenshot fails immediately on 1st attempt with clean Off error and clears cache.
                $script:vmTable.Clear(); Set-MockVm $idA2 'vm1' 'vmlab;S-1-5-21-1' 'Running'
                $script:mode = 'stop-mid'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rStopped}}'
                $callsStop = $script:cimCalls; $vssdAfterStop = $vssds.ContainsKey('vm1')

                # 6) Concurrent sleep mid-screenshot fails immediately with clean Saved/sleeping error and clears cache.
                $script:vmTable[$idA2].State = 'Running'
                $script:mode = 'sleep-mid'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rSlept}}'
                $callsSleep = $script:cimCalls; $vssdAfterSleep = $vssds.ContainsKey('vm1')

                # 7) C1/H2: Mid-request VM replacement by User B before CIM lookup is rejected (no capture, no cache entry).
                $idB = [guid]::NewGuid()
                $script:vmTable.Clear(); Set-MockVm $idA 'vm1' 'vmlab;S-1-5-21-1' 'Running'
                $script:nextId = $idB; $script:nextNotes = 'vmlab;S-1-5-21-2'; $script:mode = 'replace-before-cim'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rC1OtherUser}}'
                $c1OtherCalls = $script:cimCalls; $c1OtherCache = $vssds.ContainsKey('vm1')

                # 8) C1/H2: Mid-request replacement by a non-vmlab VM before CIM lookup is rejected.
                $idNon = [guid]::NewGuid()
                $script:vmTable.Clear(); Set-MockVm $idA 'vm1' 'vmlab;S-1-5-21-1' 'Running'
                $script:nextId = $idNon; $script:nextNotes = ''; $script:mode = 'replace-before-cim'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rC1NonVmlab}}'
                $c1NonCalls = $script:cimCalls; $c1NonCache = $vssds.ContainsKey('vm1')

                # 9) C2/H2: Mid-request replacement by User B during retry catch does NOT rebind by display name.
                $script:vmTable.Clear(); Set-MockVm $idA 'vm1' 'vmlab;S-1-5-21-1' 'Running'
                $script:nextId = $idB; $script:nextNotes = 'vmlab;S-1-5-21-2'; $script:mode = 'replace-during-retry'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rC2Replaced}}'
                $c2RepCalls = $script:cimCalls; $c2RepCache = $vssds.ContainsKey('vm1')

                # 10) C2/H2: Same GUID reassigned to another user mid-retry is rejected by Test-Owner.
                $script:vmTable.Clear(); Set-MockVm $idA 'vm1' 'vmlab;S-1-5-21-1' 'Running'
                $script:nextNotes = 'vmlab;S-1-5-21-2'; $script:mode = 'reassign-during-retry'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rC2Reassigned}}'
                $c2ReaCalls = $script:cimCalls; $c2ReaCache = $vssds.ContainsKey('vm1')

                # 11) C2/H2: Same GUID stripped of vmlab Notes mid-retry is rejected by Test-UserVmlabVm.
                $script:vmTable.Clear(); Set-MockVm $idA 'vm1' 'vmlab;S-1-5-21-1' 'Running'
                $script:nextNotes = ''; $script:mode = 'reassign-during-retry'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rC2NonVmlab}}'
                $c2NonCalls = $script:cimCalls

                # 12) M1: Retry exhaustion ($try -eq 1) while VM stays Running for persistent ReturnValue != 0 and empty ImageData.
                $script:vmTable.Clear(); Set-MockVm $idA 'vm1' 'vmlab;S-1-5-21-1' 'Running'
                $script:mode = 'persist-err'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rPersistErr}}'
                $callsPersistErr = $script:cimCalls; $vssdPersistErr = $vssds.ContainsKey('vm1')

                $script:mode = 'persist-empty'; $script:cimCalls = 0
                Invoke-Request -Verb 'screenshot' -Name 'vm1' -Dst '{{pngBlocked}}' -Owner 'S-1-5-21-1' -Admin 'false' -VmGen 1 -Result '{{rPersistEmpty}}'
                $callsPersistEmpty = $script:cimCalls; $vssdPersistEmpty = $vssds.ContainsKey('vm1')

                $capturedOther = ($script:capturedIds -contains $idB) -or ($script:capturedIds -contains $idNon)
                "q1=$q1;q2=$q2;q3=$q3;q4=$q4;f1=$filterOk;f2=$filter2Ok;hitRm=$hadCacheBeforeRm;callsRm=$callsRm;vssdRm=$vssdAfterRm;callsStop=$callsStop;vssdStop=$vssdAfterStop;callsSleep=$callsSleep;vssdSleep=$vssdAfterSleep;c1O=$c1OtherCalls/$c1OtherCache;c1N=$c1NonCalls/$c1NonCache;c2Rep=$c2RepCalls/$c2RepCache;c2Rea=$c2ReaCalls/$c2ReaCache;c2N=$c2NonCalls;pErr=$callsPersistErr/$vssdPersistErr;pEmp=$callsPersistEmpty/$vssdPersistEmpty;capOther=$capturedOther"
                """;
            Assert.Equal(
                "q1=1;q2=1;q3=2;q4=3;f1=True;f2=True;hitRm=True;callsRm=1;vssdRm=False;callsStop=1;vssdStop=False;callsSleep=1;vssdSleep=False;c1O=0/False;c1N=0/False;c2Rep=1/False;c2Rea=1/False;c2N=1;pErr=2/False;pEmp=2/False;capOther=False",
                RunPs(code));

            Assert.True(File.Exists(png1) && new FileInfo(png1).Length > 0);
            Assert.False(File.Exists(pngBlocked));
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rOk1))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rOk2))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rReplaced))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rRetryOk))!["ok"]!.GetValue<bool>());

            foreach (var p in new[] { rRemovedHit, rC1OtherUser, rC1NonVmlab, rC2Replaced, rC2Reassigned, rC2NonVmlab })
            {
                var j = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(p))!.AsObject();
                Assert.False(j["ok"]!.GetValue<bool>(), p);
                Assert.Equal("no VM named 'vm1'", j["error"]!.GetValue<string>());
            }

            var jStop = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rStopped))!.AsObject();
            Assert.False(jStop["ok"]!.GetValue<bool>());
            Assert.Contains("vm1 is off", jStop["error"]!.GetValue<string>());

            var jSleep = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rSlept))!.AsObject();
            Assert.False(jSleep["ok"]!.GetValue<bool>());
            Assert.Equal("VM 'vm1' is sleeping; run 'vmlab start vm1' to wake it", jSleep["error"]!.GetValue<string>());

            var jPErr = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rPersistErr))!.AsObject();
            Assert.False(jPErr["ok"]!.GetValue<bool>());
            Assert.Equal("Hyper-V screenshot failed for VM 'vm1' (code 32775)", jPErr["error"]!.GetValue<string>());

            var jPEmp = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rPersistEmpty))!.AsObject();
            Assert.False(jPEmp["ok"]!.GetValue<bool>());
            Assert.Equal("VM 'vm1' returned an empty screen (is it still booting?)", jPEmp["error"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ConsoleSkipsMissingAndDisabledServicesAndDisablesEnabledOnes()
    {
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-console-").FullName;
        try
        {
            var rMissingVmic = Path.Combine(dir, "missing-vmic.json");
            var rMissingBoth = Path.Combine(dir, "missing-both.json");
            var rMixed = Path.Combine(dir, "mixed.json");
            var rAllDisabled = Path.Combine(dir, "all-disabled.json");
            var rTransientErr = Path.Combine(dir, "transient-err.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Assert-VmRunning','Test-UserVmlabVm','Test-Owner','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $script:vmObj = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'vm1'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(2) }
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Get-VM { param([string]$Name, $ErrorAction) if (-not $Name -or $Name -eq 'vm1') { $script:vmObj } }
                function Invoke-Vm { param([scriptblock]$ScriptBlock, [object[]]$ArgumentList, [switch]$AllowRetry) & $ScriptBlock }

                $script:services = @{}
                $script:setCalls = @()
                $script:stopCalls = @()
                $script:emitNonTerminating = $false
                function Get-Service {
                  [CmdletBinding()]
                  param([string]$Name)
                  if ("$($PSBoundParameters['ErrorAction'])" -ne 'SilentlyContinue') { throw "Get-Service missing -ErrorAction SilentlyContinue" }
                  if ($script:services.ContainsKey($Name)) { return $script:services[$Name] }
                  return $null
                }
                function Set-Service {
                  [CmdletBinding()]
                  param([string]$Name, [string]$StartupType)
                  if ("$($PSBoundParameters['ErrorAction'])" -ne 'SilentlyContinue') { throw "Set-Service missing -ErrorAction SilentlyContinue" }
                  if (-not $script:services.ContainsKey($Name)) { throw "Service $Name was not found on computer '.'." }
                  $script:setCalls += "${Name}:${StartupType}"
                  if ($script:emitNonTerminating) { Write-Error "transient set error on $Name" }
                }
                function Stop-Service {
                  [CmdletBinding()]
                  param([string]$Name, [switch]$Force)
                  if ("$($PSBoundParameters['ErrorAction'])" -ne 'SilentlyContinue') { throw "Stop-Service missing -ErrorAction SilentlyContinue" }
                  if (-not $script:services.ContainsKey($Name)) { throw "Service $Name was not found on computer '.'." }
                  $script:stopCalls += "${Name}:$($Force.IsPresent)"
                  if ($script:emitNonTerminating) { Write-Error "transient stop error on $Name" }
                }

                # 1) TermService enabled, vmicrdv missing (e.g. Arm64 / newer Windows 11 builds).
                $script:services = @{ TermService = [pscustomobject]@{ Name = 'TermService'; StartType = 'Manual' } }
                $script:setCalls = @(); $script:stopCalls = @()
                Invoke-Request -Verb 'console' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rMissingVmic}}'
                $c1 = ($script:setCalls -join ',') + '|' + ($script:stopCalls -join ',')

                # 2) Both services missing.
                $script:services = @{}
                $script:setCalls = @(); $script:stopCalls = @()
                Invoke-Request -Verb 'console' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rMissingBoth}}'
                $c2 = ($script:setCalls -join ',') + '|' + ($script:stopCalls -join ',')

                # 3) TermService already Disabled, vmicrdv Automatic.
                $script:services = @{
                  TermService = [pscustomobject]@{ Name = 'TermService'; StartType = 'Disabled' }
                  vmicrdv     = [pscustomobject]@{ Name = 'vmicrdv'; StartType = 'Automatic' }
                }
                $script:setCalls = @(); $script:stopCalls = @()
                Invoke-Request -Verb 'console' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rMixed}}'
                $c3 = ($script:setCalls -join ',') + '|' + ($script:stopCalls -join ',')

                # 4) Both services already Disabled.
                $script:services = @{
                  TermService = [pscustomobject]@{ Name = 'TermService'; StartType = 'Disabled' }
                  vmicrdv     = [pscustomobject]@{ Name = 'vmicrdv'; StartType = 'Disabled' }
                }
                $script:setCalls = @(); $script:stopCalls = @()
                Invoke-Request -Verb 'console' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rAllDisabled}}'
                $c4 = ($script:setCalls -join ',') + '|' + ($script:stopCalls -join ',')

                # 5) Non-terminating errors from Set-Service/Stop-Service are suppressed by -ErrorAction SilentlyContinue.
                $script:services = @{ TermService = [pscustomobject]@{ Name = 'TermService'; StartType = 'Manual' } }
                $script:setCalls = @(); $script:stopCalls = @(); $script:emitNonTerminating = $true
                Invoke-Request -Verb 'console' -Name 'vm1' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rTransientErr}}'
                $c5 = ($script:setCalls -join ',') + '|' + ($script:stopCalls -join ',')

                "c1=$c1;c2=$c2;c3=$c3;c4=$c4;c5=$c5"
                """;
            Assert.Equal(
                "c1=TermService:Disabled|TermService:True;c2=|;c3=vmicrdv:Disabled|vmicrdv:True;c4=|;c5=TermService:Disabled|TermService:True",
                RunPs(code));

            foreach (var p in new[] { rMissingVmic, rMissingBoth, rMixed, rAllDisabled, rTransientErr })
            {
                var j = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(p))!.AsObject();
                Assert.True(j["ok"]!.GetValue<bool>(), p);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void NewRandomVmNameGeneratesValidVariedFriendlyNames()
    {
        // L1: Deterministically validate every wordlist entry and all adjective-noun (+ fallback) combinations,
        // plus verify live random draws produce varied valid names.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var wordsCode = $$"""
            $ErrorActionPreference = 'Stop'
            $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
            $fn = $ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'New-RandomVmName' }, $true)
            $adj = @($fn.Find({ param($a) $a -is [Management.Automation.Language.AssignmentStatementAst] -and $a.Left.Extent.Text -eq '$adjectives' }, $true).Right.FindAll({ param($a) $a -is [Management.Automation.Language.StringConstantExpressionAst] }, $true) | ForEach-Object Value)
            $nouns = @($fn.Find({ param($a) $a -is [Management.Automation.Language.AssignmentStatementAst] -and $a.Left.Extent.Text -eq '$nouns' }, $true).Right.FindAll({ param($a) $a -is [Management.Automation.Language.StringConstantExpressionAst] }, $true) | ForEach-Object Value)
            @{ adjectives = $adj; nouns = $nouns } | ConvertTo-Json -Compress
            """;
        var lists = System.Text.Json.Nodes.JsonNode.Parse(RunPs(wordsCode))!.AsObject();
        var adjectives = lists["adjectives"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        var nouns = lists["nouns"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

        Assert.True(adjectives.Length >= 32, $"Expected >= 32 adjectives, got {adjectives.Length}");
        Assert.True(nouns.Length >= 32, $"Expected >= 32 nouns, got {nouns.Length}");
        Assert.Equal(adjectives.Length, adjectives.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(nouns.Length, nouns.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var adj in adjectives)
        {
            Assert.Matches("^[a-z]+$", adj);
            Assert.False(adj.Equals("vmlab", StringComparison.OrdinalIgnoreCase));
            foreach (var noun in nouns)
            {
                Assert.Matches("^[a-z]+$", noun);
                var name = $"{adj}-{noun}";
                Assert.Matches("^[a-z]+-[a-z]+$", name);
                Assert.True(Config.ValidName(name), $"Expected Config.ValidName to accept '{name}'");
                Assert.False(name.StartsWith("vmlab-", StringComparison.OrdinalIgnoreCase), $"Reserved prefix in '{name}'");
                Assert.True(Config.ValidName($"{name}-ffff"), $"Expected Config.ValidName to accept fallback '{name}-ffff'");
            }
        }

        var drawScript = @"
          Set-StrictMode -Version Latest
          function Get-VM { param([string]$Name, $ErrorAction) $null }
          $names = @(1..40 | ForEach-Object { New-RandomVmName })
          $names -join ','"
        ;
        var drawn = Ps.Run("vmlab-core.ps1", "New-RandomVmName", drawScript).Split(',');
        Assert.Equal(40, drawn.Length);
        foreach (var name in drawn)
        {
            Assert.Matches("^[a-z]+-[a-z]+$", name);
            Assert.True(Config.ValidName(name), $"Expected Config.ValidName to accept '{name}'");
            Assert.False(name.StartsWith("vmlab-", StringComparison.OrdinalIgnoreCase), $"Reserved prefix in '{name}'");
        }
        Assert.True(drawn.Distinct(StringComparer.Ordinal).Count() >= 20, "Expected varied random VM names");
    }

    [Fact]
    public void NewRandomVmNameRetriesOnCollisionAndFallsBackWithHexSuffix()
    {
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-randname-").FullName;
        try
        {
            var rNew = Path.Combine(dir, "new.json");
            var baseImg = Path.Combine(dir, "default.vhdx");
            File.WriteAllText(baseImg, "base");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version Latest
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','New-RandomVmName','Get-VmMemoryConfig','Test-StandbyEnabled','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'

                # 1) First 3 candidates collide, 4th is free.
                $script:probes = @()
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  $script:probes += $Name
                  if ($script:probes.Count -le 3) { return [pscustomobject]@{ Name = $Name } }
                  return $null
                }
                $picked = New-RandomVmName
                $retryCount = $script:probes.Count
                $pickedWasLast = ($picked -eq $script:probes[-1])

                # 2) All 20 base attempts + 1st 4-hex fallback collide -> verifies uniqueness and picks 2nd <adj>-<noun>-<4hex>.
                $script:probes = @()
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  $script:probes += $Name
                  if ($script:probes.Count -le 21) { return [pscustomobject]@{ Name = $Name } }
                  return $null
                }
                $fallback = New-RandomVmName
                $fallbackAttempts = $script:probes.Count

                # 3) L1: All 20 base + all 10 4-hex fallback attempts collide -> falls back to <adj>-<noun>-<8hex>.
                $script:probes = @()
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  $script:probes += $Name
                  return [pscustomobject]@{ Name = $Name }
                }
                $fallback8 = New-RandomVmName
                $fallback8Attempts = $script:probes.Count

                # 4) L3: MaxAttempts <= 0 skips base loop and returns verified <adj>-<noun>-<4hex>.
                $script:probes = @()
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  $script:probes += $Name
                  return $null
                }
                $zeroFallback = New-RandomVmName 0
                $zeroAttempts = $script:probes.Count

                # 5) L3: Unnamed 'new' verb with colliding Get-VM probes retries and returns the free friendly name.
                $images = '{{dir}}'; $clones = '{{dir}}'; $data = '{{dir}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $true }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11, 26100.1' } }
                }
                $script:newProbes = 0
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  $script:newProbes++
                  if ($script:newProbes -le 2) { return [pscustomobject]@{ Name = $Name } }
                  return $null
                }
                function Get-CimInstance { param($ClassName) [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                function Get-DefaultSwitchGateway { '172.25.0.1' }
                function Get-ExpectedStandbyNote($img, $gw) { 'vmlab-standby;default;id;172.25.0.1;h;dyn' }
                function Try-ClaimStandby($n, $e, $o) { $true }
                function Progress($m) { }
                function Start-VM { param([string]$Name) }
                function Wait-Desktop { param([switch]$Resuming) }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rNew}}'

                "picked=$picked;retryCount=$retryCount;pickedWasLast=$pickedWasLast;fallback=$fallback;fallbackAttempts=$fallbackAttempts;fallback8=$fallback8;fallback8Attempts=$fallback8Attempts;zeroFallback=$zeroFallback;zeroAttempts=$zeroAttempts;newProbes=$($script:newProbes)"
                """;
            var output = RunPs(code);
            var parts = output.Split(';').Select(p => p.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv[1]);
            Assert.Matches("^[a-z]+-[a-z]+$", parts["picked"]);
            Assert.True(Config.ValidName(parts["picked"]));
            Assert.Equal("4", parts["retryCount"]);
            Assert.Equal("True", parts["pickedWasLast"]);

            Assert.Matches("^[a-z]+-[a-z]+-[0-9a-f]{4}$", parts["fallback"]);
            Assert.True(Config.ValidName(parts["fallback"]));
            Assert.Equal("22", parts["fallbackAttempts"]);

            Assert.Matches("^[a-z]+-[a-z]+-[0-9a-f]{8}$", parts["fallback8"]);
            Assert.True(Config.ValidName(parts["fallback8"]));
            Assert.Equal("30", parts["fallback8Attempts"]);

            Assert.Matches("^[a-z]+-[a-z]+-[0-9a-f]{4}$", parts["zeroFallback"]);
            Assert.True(Config.ValidName(parts["zeroFallback"]));
            Assert.Equal("1", parts["zeroAttempts"]);
            Assert.True(int.Parse(parts["newProbes"]) >= 3);

            var jNew = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rNew))!.AsObject();
            Assert.True(jNew["ok"]!.GetValue<bool>());
            var createdName = jNew["name"]!.GetValue<string>();
            Assert.Matches("^[a-z]+-[a-z]+$", createdName);
            Assert.True(Config.ValidName(createdName));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task ConcurrentUnnamedNewAndRollbackProtectOtherUsersVms()
    {
        // H1 regression test:
        // 1) Rollback in 'new' only deletes the VM created by that request (strictly by VM Id), never another user's VM
        //    even if a pre-existing VM shares the name when New-VHD, collision check, or Start-VM fails.
        // 2) Set-VM targets the exact created VM object (-VM $vmObj), never overwriting another VM's owner Notes.
        // 3) Parallel unnamed 'new' processes serialized by Invoke-WithStandbyLock get distinct names & owners.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-h1-new-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            File.WriteAllText(Path.Combine(imgDir, "default.vhdx"), "base");

            // Part A: Rollback safety (collision rejection, New-VM failure VHD cleanup, Start-VM ID-scoped rollback) + -VM targeting.
            var rFailCollide = Path.Combine(dir, "fail-collide.json");
            var rFailNewVm = Path.Combine(dir, "fail-newvm.json");
            var rFailStart = Path.Combine(dir, "fail-start.json");
            var codeA = $$"""
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version Latest
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','Remove-VmAndDisks','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $false }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } }
                }
                function Progress($m) { }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                function Set-VMMemory { param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer) }
                function Set-VMKeyProtector { param($VMName, [switch]$NewLocalKeyProtector) }
                function Enable-VMTPM { param($VMName) }
                function Set-VMVideo { param($VMName, $HorizontalResolution, $VerticalResolution, $ResolutionType) }
                function Set-InternetOnly($n) { }
                function Enable-VMIntegrationService { param($VMName, $Name) }
                function Wait-Desktop { }
                function Get-VMHardDiskDrive { param($VM, $VMSnapshot, $ErrorAction) @() }
                function Get-VMSnapshot { param($VM, $ErrorAction) @() }

                $aliceId = [guid]::NewGuid()
                $script:vms = @{
                  $aliceId = [pscustomobject]@{ Id = $aliceId; Name = 'swift-otter'; Notes = 'vmlab;S-1-5-21-ALICE'; State = 'Running' }
                }
                $script:setVmUsedObj = $false
                $script:removedIds = @()
                function Get-VM {
                  param([string]$Name, [guid]$Id, $ErrorAction)
                  if ($PSBoundParameters.ContainsKey('Id')) { return $(if ($script:vms.ContainsKey($Id)) { $script:vms[$Id] } else { $null }) }
                  if ($Name) { return @($script:vms.Values | Where-Object { $_.Name -eq $Name }) }
                  return @($script:vms.Values)
                }
                function Stop-VM { param($VM, [switch]$TurnOff, [switch]$Force, $ErrorAction) $VM.State = 'Off' }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:removedIds += $VM.Id; $script:vms.Remove($VM.Id) }

                # Case 1: Candidate collides with Alice's VM under lock -> rejected before New-VHD; Alice's VM survives!
                function New-RandomVmName { 'swift-otter' }
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) throw 'should not run New-VHD on collision' }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-BOB' -Admin 'false' -AllowStandby 'false' -Result '{{rFailCollide}}'
                $aliceAliveAfterCollide = $script:vms.ContainsKey($aliceId)
                $aliceNotesAfterCollide = $script:vms[$aliceId].Notes

                # Case 2 (L4): New-VHD succeeds (creating .vhdx/.mrt/.rct) then New-VM fails -> all 3 files cleaned up, Alice survives!
                $script:newVmFailVhd = ''
                function New-RandomVmName { 'calm-falcon' }
                function New-VHD {
                  param($Path, $ParentPath, [switch]$Differencing)
                  $script:newVmFailVhd = $Path
                  Set-Content -LiteralPath $Path -Value 'vhd'
                  Set-Content -LiteralPath ([IO.Path]::ChangeExtension($Path, '.mrt')) -Value 'mrt'
                  Set-Content -LiteralPath ([IO.Path]::ChangeExtension($Path, '.rct')) -Value 'rct'
                }
                function New-VM { param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName) throw 'new-vm boom' }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-BOB' -Admin 'false' -AllowStandby 'false' -Result '{{rFailNewVm}}'
                $failNewVmFilesGone = (-not (Test-Path -LiteralPath $script:newVmFailVhd)) -and
                                      (-not (Test-Path -LiteralPath ([IO.Path]::ChangeExtension($script:newVmFailVhd, '.mrt')))) -and
                                      (-not (Test-Path -LiteralPath ([IO.Path]::ChangeExtension($script:newVmFailVhd, '.rct'))))

                # Case 3: Bob creates a VM (Id = bobId), Set-VM uses -VM $vmObj, an external duplicate-named VM (extId)
                # appears before Start-VM fails -> rollback removes ONLY bobId (and Bob's VHD), leaving Alice and extId intact.
                $bobId = [guid]::NewGuid()
                $extId = [guid]::NewGuid()
                $script:bobVhd = ''
                function New-RandomVmName { 'bright-fox' }
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) $script:bobVhd = $Path; Set-Content -LiteralPath $Path -Value 'bob' }
                function New-VM {
                  param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName)
                  $v = [pscustomobject]@{ Id = $bobId; Name = $Name; Notes = ''; State = 'Off' }
                  $script:vms[$bobId] = $v
                  return $v
                }
                function Set-VM {
                  param($VM, $Name, $ProcessorCount, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes)
                  if (-not $VM) { throw 'expected -VM object on Set-VM' }
                  $script:setVmUsedObj = $true
                  $VM.Notes = $Notes
                }
                function Start-VM {
                  param($Name)
                  $script:vms[$extId] = [pscustomobject]@{ Id = $extId; Name = $Name; Notes = 'vmlab;S-1-5-21-ALICE'; State = 'Running' }
                  throw 'start boom'
                }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-BOB' -Admin 'false' -AllowStandby 'false' -Result '{{rFailStart}}'
                $aliceAliveAfterStart = $script:vms.ContainsKey($aliceId) -and $script:vms.ContainsKey($extId)
                $aliceNotesAfterStart = $script:vms[$aliceId].Notes
                $bobRemoved = (-not $script:vms.ContainsKey($bobId)) -and ($script:removedIds -contains $bobId)
                $bobVhdCleaned = -not (Test-Path -LiteralPath $script:bobVhd)
                "a1=$aliceAliveAfterCollide;n1=$aliceNotesAfterCollide;f2=$failNewVmFilesGone;a2=$aliceAliveAfterStart;n2=$aliceNotesAfterStart;setObj=$($script:setVmUsedObj);bobRm=$bobRemoved;vhdClean=$bobVhdCleaned"
                """;
            Assert.Equal(
                "a1=True;n1=vmlab;S-1-5-21-ALICE;f2=True;a2=True;n2=vmlab;S-1-5-21-ALICE;setObj=True;bobRm=True;vhdClean=True",
                RunPs(codeA));
            Assert.False(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rFailCollide))!["ok"]!.GetValue<bool>());
            Assert.False(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rFailNewVm))!["ok"]!.GetValue<bool>());
            Assert.False(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rFailStart))!["ok"]!.GetValue<bool>());

            // Part B: Two parallel processes running unnamed 'new' contend on the same candidate name via a shared
            // registry + Local mutex; mutex serialization guarantees distinct names and preserved ownership.
            var registryFile = Path.Combine(dir, "vms.json");
            File.WriteAllText(registryFile, "[]");
            var mutexName = "Local\\vmlab-h1-race-" + Guid.NewGuid().ToString("N");
            var regMutexName = "Local\\vmlab-h1-reg-" + Guid.NewGuid().ToString("N");
            var rA = Path.Combine(dir, "race-a.json");
            var rB = Path.Combine(dir, "race-b.json");

            string MakeParallelNew(string owner, string resultPath) => $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','New-RandomVmName','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
                $script:standbyMutexName = '{{mutexName}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $false }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } }
                }
                function Invoke-WithRegLock([scriptblock]$body) {
                  $rm = New-Object System.Threading.Mutex($false, '{{regMutexName}}')
                  $got = $false
                  try {
                    try { $got = $rm.WaitOne(15000) } catch [System.Threading.AbandonedMutexException] { $got = $true }
                    if (-not $got) { throw 'reg lock timeout' }
                    & $body
                  } finally {
                    if ($got) { try { $rm.ReleaseMutex() } catch { } }
                    $rm.Dispose()
                  }
                }
                function Read-Reg {
                  $raw = Get-Content -LiteralPath '{{registryFile}}' -Raw
                  if (-not $raw -or $raw.Trim() -eq '[]') { return @() }
                  $p = $raw | ConvertFrom-Json
                  if ($p -is [Array]) { return $p }
                  return @($p)
                }
                function Write-Reg($arr) {
                  ConvertTo-Json -InputObject @($arr) -Compress | Set-Content -LiteralPath '{{registryFile}}' -Encoding UTF8
                }
                # Force both workers to try the exact same first candidate ('swift-otter'), falling back to 'calm-falcon'.
                function New-RandomVmName {
                  foreach ($cand in 'swift-otter', 'calm-falcon', 'bright-fox') {
                    if (-not (Get-VM -Name $cand -ErrorAction SilentlyContinue)) { return $cand }
                  }
                  throw 'exhausted'
                }
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  $all = Invoke-WithRegLock { Read-Reg }
                  if ($Name) { return @($all | Where-Object { $_.Name -eq $Name }) }
                  return $all
                }
                function Progress($m) { }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) Start-Sleep -Milliseconds 120; Set-Content -LiteralPath $Path -Value 'vhd' }
                function New-VM {
                  param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName)
                  Start-Sleep -Milliseconds 120
                  $v = [pscustomobject]@{ Id = [guid]::NewGuid().ToString('D'); Name = $Name; Notes = '' }
                  Invoke-WithRegLock {
                    $all = @(Read-Reg) + $v
                    Write-Reg $all
                  }
                  return $v
                }
                function Set-VM {
                  param($VM, $Name, $ProcessorCount, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes)
                  Invoke-WithRegLock {
                    $all = @(Read-Reg)
                    foreach ($item in $all) { if ($item.Id -eq $VM.Id) { $item.Notes = $Notes } }
                    Write-Reg $all
                  }
                }
                function Set-VMMemory { param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer) }
                function Set-VMKeyProtector { param($VMName, [switch]$NewLocalKeyProtector) }
                function Enable-VMTPM { param($VMName) }
                function Set-VMVideo { param($VMName, $HorizontalResolution, $VerticalResolution, $ResolutionType) }
                function Set-InternetOnly($n) { }
                function Enable-VMIntegrationService { param($VMName, $Name) }
                function Start-VM { param($Name) }
                function Wait-Desktop { }
                Invoke-Request -Verb 'new' -Owner '{{owner}}' -Admin 'false' -AllowStandby 'false' -Result '{{resultPath}}'
                """;

            var tA = Task.Run(() => RunPs(MakeParallelNew("S-1-5-21-ALICE", rA)));
            var tB = Task.Run(() => RunPs(MakeParallelNew("S-1-5-21-BOB", rB)));
            await Task.WhenAll(tA, tB);

            var jA = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rA))!.AsObject();
            var jB = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rB))!.AsObject();
            Assert.True(jA["ok"]!.GetValue<bool>(), jA.ToJsonString());
            Assert.True(jB["ok"]!.GetValue<bool>(), jB.ToJsonString());
            var nameA = jA["name"]!.GetValue<string>();
            var nameB = jB["name"]!.GetValue<string>();
            Assert.NotEqual(nameA, nameB);

            var reg = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(registryFile))!.AsArray();
            Assert.Equal(2, reg.Count);
            var byName = reg.ToDictionary(x => x!["Name"]!.GetValue<string>(), x => x!["Notes"]!.GetValue<string>());
            Assert.Equal("vmlab;S-1-5-21-ALICE", byName[nameA]);
            Assert.Equal("vmlab;S-1-5-21-BOB", byName[nameB]);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void UnnamedNewClearsStaleWorkerCacheAndBumpsServiceVmGenOnNameReuse()
    {
        // M1 regression test:
        // 1) Service-side _vmGen bumps on unnamed 'new' reuse so other warm workers invalidate stale cache entries.
        var vmGen = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(1, PipeServer.RecordCreatedVmGen(vmGen, null, "swift-otter"));
        Assert.Equal(1, vmGen["swift-otter"]);
        // Reused after external delete (was gen 1 -> bumped to 2).
        Assert.Equal(2, PipeServer.RecordCreatedVmGen(vmGen, null, "swift-otter"));
        Assert.Equal(2, vmGen["swift-otter"]);
        // Reused after 'vmlab rm' bumped gen to 3 -> bumped to 4.
        vmGen["swift-otter"] = 3;
        Assert.Equal(4, PipeServer.RecordCreatedVmGen(vmGen, null, "swift-otter"));
        Assert.Equal(4, vmGen["swift-otter"]);
        // Named 'new' already bumped _vmGen before RunCoreAsync -> RecordCreatedVmGen does not double-bump.
        Assert.Equal(0, PipeServer.RecordCreatedVmGen(vmGen, "swift-otter", "swift-otter"));
        Assert.Equal(4, vmGen["swift-otter"]);

        // 2) Worker-side unnamed 'new' calls Clear-VmCache before Wait-Desktop on both standby and cold paths.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-m1-cache-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            File.WriteAllText(Path.Combine(imgDir, "default.vhdx"), "base");
            var rCold = Path.Combine(dir, "cold.json");
            var rSb = Path.Combine(dir, "sb.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version Latest
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $true }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } }
                }
                function New-RandomVmName { 'swift-otter' }
                function Remove-PSSession($s) { }
                function Get-VM { param([string]$Name, $ErrorAction) $null }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                function Get-DefaultSwitchGateway { '172.25.0.1' }
                function Get-ExpectedStandbyNote($img, $gw) { 'vmlab-standby;default;id;172.25.0.1;h;dyn' }
                function Progress($m) { }
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) }
                function New-VM { param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName) [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name } }
                function Set-VM { param($VM, $Name, $ProcessorCount, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes) }
                function Set-VMMemory { param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer) }
                function Set-VMKeyProtector { param($VMName, [switch]$NewLocalKeyProtector) }
                function Enable-VMTPM { param($VMName) }
                function Set-VMVideo { param($VMName, $HorizontalResolution, $VerticalResolution, $ResolutionType) }
                function Set-InternetOnly($n) { }
                function Enable-VMIntegrationService { param($VMName, $Name) }
                function Start-VM { param($Name) }

                $script:seenInWait = @()
                function Wait-Desktop {
                  param([switch]$Resuming)
                  $script:seenInWait += "noWinRe=$($noWinRe.ContainsKey('swift-otter')),helper=$($helperReady.ContainsKey('swift-otter')),sess=$($sessions.ContainsKey('swift-otter'))"
                }

                # 1) Cold path with stale cache entries from an earlier deleted 'swift-otter'.
                $noWinRe['swift-otter'] = $true; $helperReady['swift-otter'] = 'old'; $sessions['swift-otter'] = 'old-sess'
                function Try-ClaimStandby($n, $e, $o) { $false }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'false' -Result '{{rCold}}'

                # 2) Standby path with stale cache entries from an earlier deleted 'swift-otter'.
                $noWinRe['swift-otter'] = $true; $helperReady['swift-otter'] = 'old'; $sessions['swift-otter'] = 'old-sess'
                function Try-ClaimStandby($n, $e, $o) { $true }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'true' -Result '{{rSb}}'

                $script:seenInWait -join '|'
                """;
            Assert.Equal(
                "noWinRe=False,helper=False,sess=False|noWinRe=False,helper=False,sess=False",
                RunPs(code));
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rCold))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rSb))!["ok"]!.GetValue<bool>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ColdNewAppliesNetworkIsolationBeforeOwnerNotesAndProgress()
    {
        // Round-2 H1 regression test: cold 'new' registers with non-owned sentinel Notes ('vmlab-creating'),
        // applies Set-InternetOnly (online) or Remove-VMNetworkAdapter (--offline) BEFORE stamping 'vmlab;<owner>'
        // and BEFORE emitting '@progress Creating ...', so disconnecting on progress never exposes an un-isolated VM.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-r2-h1-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            File.WriteAllText(Path.Combine(imgDir, "default.vhdx"), "base");
            var rOnline = Path.Combine(dir, "online.json");
            var rOffline = Path.Combine(dir, "offline.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version Latest
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','Test-UserVmlabVm','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $false }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } }
                }
                function Get-VM { param([string]$Name, $ErrorAction) $null }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) }
                function Set-VMMemory { param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer) }
                function Set-VMKeyProtector { param($VMName, [switch]$NewLocalKeyProtector) }
                function Enable-VMTPM { param($VMName) }
                function Set-VMVideo { param($VMName, $HorizontalResolution, $VerticalResolution, $ResolutionType) }
                function Enable-VMIntegrationService { param($VMName, $Name) }
                function Wait-Desktop { }

                $script:events = New-Object System.Collections.Generic.List[string]
                function New-VM {
                  param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName)
                  $script:events.Add('New-VM')
                  [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name; Notes = ''; State = 'Off' }
                }
                function Set-VM {
                  param($VM, $Name, $ProcessorCount, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes)
                  if ($VM) { $VM.Notes = $Notes }
                  $tag = if ($Notes -eq 'vmlab-creating;S-1-5-21-1') { 'vmlab-creating' } else { $Notes }
                  $script:events.Add("Set-VM:$tag")
                }
                function Set-InternetOnly($n) { $script:events.Add('Set-InternetOnly') }
                function Remove-VMNetworkAdapter { param($VMName) $script:events.Add('Remove-VMNetworkAdapter') }
                function Progress($m) { if ($m -like 'Creating *') { $script:events.Add('Progress') } }
                function Start-VM { param($Name) $script:events.Add('Start-VM') }

                $sentinelVm = [pscustomobject]@{ Name = 'swift-otter'; Notes = 'vmlab-creating;S-1-5-21-1'; State = 'Off' }
                $sentinelOwner = Test-Owner $sentinelVm.Notes 'S-1-5-21-1' 'true' -AllowAdmin
                $sentinelUser = Test-UserVmlabVm $sentinelVm

                function New-RandomVmName { 'swift-otter' }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'false' -Result '{{rOnline}}'
                $evOnline = $script:events -join '>'

                $script:events.Clear()
                function New-RandomVmName { 'calm-falcon' }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-1' -Admin 'false' -Offline 'true' -AllowStandby 'false' -Result '{{rOffline}}'
                $evOffline = $script:events -join '>'

                "so=$sentinelOwner;su=$sentinelUser;on=$evOnline;off=$evOffline"
                """;
            Assert.Equal(
                "so=False;su=False;on=New-VM>Set-VM:vmlab-creating>Set-InternetOnly>Set-VM:vmlab;S-1-5-21-1>Progress>Start-VM;off=New-VM>Set-VM:vmlab-creating>Remove-VMNetworkAdapter>Set-VM:vmlab;S-1-5-21-1>Progress>Start-VM",
                RunPs(code));
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rOnline))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rOffline))!["ok"]!.GetValue<bool>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void RemoveVmAndDisksWithMissingVmIdPreservesReplacementVmDisk()
    {
        // Round-2 H2 + L4 regression test: when -VmId is no longer present in Hyper-V, Remove-VmAndDisks must NOT
        // delete -FallbackVhd (which may belong to a replacement VM that reused '<name>.vhdx').
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-r2-h2-").FullName;
        try
        {
            var bobVhd = Path.Combine(dir, "swift-otter.vhdx");
            var bobMrt = Path.Combine(dir, "swift-otter.mrt");
            var bobRct = Path.Combine(dir, "swift-otter.rct");
            File.WriteAllText(bobVhd, "bob-disk");
            File.WriteAllText(bobMrt, "bob-mrt");
            File.WriteAllText(bobRct, "bob-rct");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version Latest
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','Remove-VmAndDisks') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $clones = '{{dir}}'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}
                $aliceMissingId = [guid]::NewGuid()
                $bobId = [guid]::NewGuid()
                $script:vms = @{
                  $bobId = [pscustomobject]@{ Id = $bobId; Name = 'swift-otter'; Notes = 'vmlab;S-1-5-21-BOB'; State = 'Off' }
                }
                function Get-VM {
                  param([string]$Name, [guid]$Id, $ErrorAction)
                  if ($PSBoundParameters.ContainsKey('Id')) { return $(if ($script:vms.ContainsKey($Id)) { $script:vms[$Id] } else { $null }) }
                  if ($Name) { return @($script:vms.Values | Where-Object { $_.Name -eq $Name }) }
                  return @($script:vms.Values)
                }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) throw 'should not remove replacement VM' }

                # 1) Missing VmId with -IgnoreMissing and -FallbackVhd must leave Bob's VM and disk files untouched.
                Remove-VmAndDisks 'swift-otter' -VmId $aliceMissingId -FallbackVhd '{{bobVhd}}' -IgnoreMissing
                $ok1 = $script:vms.ContainsKey($bobId) -and (Test-Path -LiteralPath '{{bobVhd}}') -and (Test-Path -LiteralPath '{{bobMrt}}') -and (Test-Path -LiteralPath '{{bobRct}}')

                # 2) Missing VmId without -IgnoreMissing throws and still leaves Bob's VM and disk files untouched.
                $threw = $false
                try { Remove-VmAndDisks 'swift-otter' -VmId $aliceMissingId -FallbackVhd '{{bobVhd}}' } catch { $threw = ($_.Exception.Message -eq "no VM named 'swift-otter'") }
                $ok2 = $threw -and $script:vms.ContainsKey($bobId) -and (Test-Path -LiteralPath '{{bobVhd}}')

                "ok1=$ok1;ok2=$ok2"
                """;
            Assert.Equal("ok1=True;ok2=True", RunPs(code));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void StandbyClaimNewCapturesVmIdAndRollsBackByIdOnStartFailure()
    {
        // Round-2 M3 + L2 regression test: real Try-ClaimStandby (-AlreadyLocked) inside unnamed 'new' captures
        // $claimedVmId and rolls back strictly by VM Id if Start-VM fails, leaving other VMs untouched.
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-r2-m3-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            File.WriteAllText(Path.Combine(imgDir, "default.vhdx"), "base");
            var rFail = Path.Combine(dir, "sb-fail.json");
            var rOk = Path.Combine(dir, "sb-ok.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version Latest
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','Remove-VmAndDisks','Test-StandbyEnabled','Get-VmMemoryConfig','Get-ImageFileIdentity','Get-ExpectedStandbyNote','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Try-ClaimStandby','New-RandomVmName','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $script:helperHash = 'h1'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $true }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } }
                }
                Read-Images
                $expectedNote = Get-ExpectedStandbyNote 'default' '172.25.0.1'
                function Get-DefaultSwitchGateway { '172.25.0.1' }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                function Progress($m) { }
                function Get-VMHardDiskDrive { param($VM, $VMSnapshot, $ErrorAction) @() }
                function Get-VMSnapshot { param($VM, $ErrorAction) @() }

                $aliceId = [guid]::NewGuid()
                $sb1Id = [guid]::NewGuid()
                $sb2Id = [guid]::NewGuid()
                $script:vms = @{
                  $aliceId = [pscustomobject]@{ Id = $aliceId; Name = 'alice-vm'; Notes = 'vmlab;S-1-5-21-ALICE'; State = 'Running' }
                  $sb1Id   = [pscustomobject]@{ Id = $sb1Id;   Name = 'vmlab-standby-111111'; Notes = $expectedNote; State = 'Saved' }
                }
                $script:removedIds = @()
                function Get-VM {
                  param([string]$Name, [guid]$Id, $ErrorAction)
                  if ($PSBoundParameters.ContainsKey('Id')) { return $(if ($script:vms.ContainsKey($Id)) { $script:vms[$Id] } else { $null }) }
                  if ($Name) { return @($script:vms.Values | Where-Object { $_.Name -eq $Name }) }
                  return @($script:vms.Values)
                }
                function Set-VM { param($VM, [string]$Notes, $ErrorAction) $VM.Notes = $Notes }
                function Rename-VM { param($VM, [string]$NewName, $ErrorAction) $VM.Name = $NewName }
                function Stop-VM { param($VM, [switch]$TurnOff, [switch]$Force, $ErrorAction) $VM.State = 'Off' }
                function Remove-VM { param($VM, [switch]$Force, $ErrorAction) $script:removedIds += $VM.Id; $script:vms.Remove($VM.Id) }

                # 1) Claim standby sb1Id then fail in Start-VM while another user's same-named VM (extId) exists ->
                #    only sb1Id is removed by ID; extId and Alice's VM both survive (M4).
                $extId = [guid]::NewGuid()
                function Start-VM {
                  param($Name)
                  $script:vms[$extId] = [pscustomobject]@{ Id = $extId; Name = $Name; Notes = 'vmlab;S-1-5-21-ALICE'; State = 'Running' }
                  throw 'resume boom'
                }
                function Wait-Desktop { param([switch]$Resuming) }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-BOB' -Admin 'false' -Result '{{rFail}}'
                $sb1RolledBack = (-not $script:vms.ContainsKey($sb1Id)) -and ($script:removedIds -contains $sb1Id)
                $aliceSafe = $script:vms.ContainsKey($aliceId) -and $script:vms.ContainsKey($extId)

                # 2) Claim standby sb2Id and succeed -> renamed to friendly name with Bob's owner Notes.
                $script:vms[$sb2Id] = [pscustomobject]@{ Id = $sb2Id; Name = 'vmlab-standby-222222'; Notes = $expectedNote; State = 'Saved' }
                function Start-VM { param($Name) }
                Invoke-Request -Verb 'new' -Owner 'S-1-5-21-BOB' -Admin 'false' -Result '{{rOk}}'
                $sb2Name = $script:vms[$sb2Id].Name
                $sb2Notes = $script:vms[$sb2Id].Notes

                "rb=$sb1RolledBack|alice=$aliceSafe|sb2Name=$sb2Name|sb2Notes=$sb2Notes"
                """;
            var parts = RunPs(code).Split('|').Select(p => p.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv[1]);
            Assert.Equal("True", parts["rb"]);
            Assert.Equal("True", parts["alice"]);
            Assert.Matches("^[a-z]+-[a-z]+$", parts["sb2Name"]);
            Assert.Equal("vmlab;S-1-5-21-BOB", parts["sb2Notes"]);

            Assert.False(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rFail))!["ok"]!.GetValue<bool>());
            var jOk = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rOk))!.AsObject();
            Assert.True(jOk["ok"]!.GetValue<bool>());
            Assert.True(jOk["standby"]!.GetValue<bool>());
            Assert.Equal(parts["sb2Name"], jOk["name"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void AbandonedCreatingVmIsUnstartableAndRecoverableAcrossVerbsAndUninstall()
    {
        // Round-4 H1 + M2 + M3 + M4 + M5 regression test:
        // - Abandoned 'vmlab-creating;<Owner>' VMs remain un-startable, reject non-admin other-user 'rm', and are
        //   cleanly recovered by owner/admin 'rm', 'list', 'standby-prune', 'image-rm' (with -ImageFilter & fail-closed),
        //   named 'new' retry WITH standby enabled (both cold fallback & standby claim), and Setup.CreatingVmFilter.
        // - While the standby/registration mutex is held by a live 'new', 'rm' refuses ("still being created") and
        //   'list' leaves the creating VM untouched.
        // - Unrelated VMs with 'vmlab-creating-custom' Notes are never matched or touched (M4).
        var corePath = Path.Combine(ScriptsDir, "vmlab-core.ps1");
        var dir = Directory.CreateTempSubdirectory("vmlab-r4-h1-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            var baseVhd = Path.Combine(imgDir, "default.vhdx");
            File.WriteAllText(baseVhd, "base");

            var mutexName = "Local\\vmlab-r4-test-" + Guid.NewGuid().ToString("N");
            var rStartDead = Path.Combine(dir, "start-dead.json");
            var rRmBob = Path.Combine(dir, "rm-bob.json");
            var rRmHeld = Path.Combine(dir, "rm-held.json");
            var rListHeld = Path.Combine(dir, "list-held.json");
            var rRmAlice = Path.Combine(dir, "rm-alice.json");
            var rRmAdmin = Path.Combine(dir, "rm-admin.json");
            var rList = Path.Combine(dir, "list.json");
            var rPrune = Path.Combine(dir, "prune.json");
            var rNewRetryColdSbOn = Path.Combine(dir, "new-retry-cold-sbon.json");
            var rNewRetryClaimSbOn = Path.Combine(dir, "new-retry-claim-sbon.json");
            var rImgRmFailClosed = Path.Combine(dir, "img-rm-fail.json");
            var rImgRmOk = Path.Combine(dir, "img-rm-ok.json");

            // 1) While another thread holds the registration mutex, 'rm' reports "still being created" and 'list' skips sweep.
            using (var holder = new Mutex(true, mutexName))
            {
                var heldCode = $$"""
                    $ErrorActionPreference = 'Stop'
                    Set-StrictMode -Version Latest
                    $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                    foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','Remove-VmAndDisks','Test-Owner','Test-UserVmlabVm','Test-StandbyVm','Test-StandbyEnabled','Get-VmMemoryInfo','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Test-CreatingVm','Remove-AbandonedCreatingVms','Done','Invoke-Request') {
                      . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                    }
                    $images = '{{imgDir}}'; $clones = '{{cloneDir}}'; $data = '{{dir}}'
                    $script:standbyMutexName = '{{mutexName}}'
                    $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                    function Read-Images { $script:cfg = [pscustomobject]@{ standby = $false }; $script:defaultImage = 'default'; $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } } }
                    function Get-CimInstance($ClassName) { [pscustomobject]@{ TotalVisibleMemorySize = 32MB } }
                    function Image-Of($vmName) { 'default' }
                    $liveId = [guid]::NewGuid()
                    $script:vms = @{
                      $liveId = [pscustomobject]@{ Id = $liveId; Name = 'live-vm'; Notes = 'vmlab-creating;S-1-5-21-ALICE'; State = 'Off'; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 0L }
                    }
                    function Get-VM {
                      param([string]$Name, [guid]$Id, $ErrorAction)
                      if ($PSBoundParameters.ContainsKey('Id')) { return $(if ($script:vms.ContainsKey($Id)) { $script:vms[$Id] } else { $null }) }
                      if ($Name) { return @($script:vms.Values | Where-Object { $_.Name -eq $Name }) }
                      return @($script:vms.Values)
                    }
                    function Remove-VM { param($VM, [switch]$Force, $ErrorAction) throw 'must not remove live creating VM' }
                    Invoke-Request -Verb 'rm' -Name 'live-vm' -Owner 'S-1-5-21-ALICE' -Admin 'true' -Result '{{rRmHeld}}'
                    Invoke-Request -Verb 'list' -Owner 'S-1-5-21-ALICE' -Admin 'false' -Result '{{rListHeld}}'
                    "liveSafe=$($script:vms.ContainsKey($liveId))"
                    """;
                Assert.Equal("liveSafe=True", RunPs(heldCode));
                holder.ReleaseMutex();
            }
            var jRmHeld = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rRmHeld))!.AsObject();
            Assert.False(jRmHeld["ok"]!.GetValue<bool>());
            Assert.Contains("still being created", jRmHeld["error"]!.GetValue<string>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rListHeld))!["ok"]!.GetValue<bool>());

            // 2) Once the mutex is free (abandoned creator), verify all recovery verbs, H1 standby-enabled retry,
            //    M3 image-rm -ImageFilter + fail-closed, and M4 anchored predicate preserving 'vmlab-creating-custom'.
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                Set-StrictMode -Version Latest
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','Remove-VmAndDisks','Test-Owner','Test-UserVmlabVm','Test-StandbyVm','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','Get-VmMemoryInfo','Get-ImageFileIdentity','Get-ExpectedStandbyNote','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Remove-StandbyVms','Try-ClaimStandby','Test-CreatingVm','Remove-AbandonedCreatingVms','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'; $data = '{{dir}}'
                $script:standbyMutexName = '{{mutexName}}'
                $script:helperHash = 'h1'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $true }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'default.vhdx'; windows = 'Windows 11' } }
                }
                Read-Images
                $expectedNote = Get-ExpectedStandbyNote 'default' '172.25.0.1'
                function Progress($m) { }
                function Get-DefaultSwitchGateway { '172.25.0.1' }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB; TotalVisibleMemorySize = 32MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                $script:imgMap = @{}
                function Image-Of($vmName) { if ($script:imgMap.ContainsKey($vmName)) { $script:imgMap[$vmName] } else { 'default' } }
                function Get-VMHardDiskDrive { param($VM, $VMSnapshot, $ErrorAction) @() }
                function Get-VMSnapshot { param($VM, $ErrorAction) @() }
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) }
                function Set-VMMemory { param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer) }
                function Set-VMKeyProtector { param($VMName, [switch]$NewLocalKeyProtector) }
                function Enable-VMTPM { param($VMName) }
                function Set-VMVideo { param($VMName, $HorizontalResolution, $VerticalResolution, $ResolutionType) }
                function Set-InternetOnly($n) { }
                function Enable-VMIntegrationService { param($VMName, $Name) }
                function Start-VM { param($Name) }
                function Wait-Desktop { param([switch]$Resuming) }

                $deadNote = 'vmlab-creating;S-1-5-21-ALICE'
                function MakeVm([guid]$id, [string]$n, [string]$notes, [string]$st = 'Off') {
                  [pscustomobject]@{ Id = $id; Name = $n; Notes = $notes; State = $st; Uptime = [TimeSpan]::Zero; ProcessorCount = 4; DynamicMemoryEnabled = $true; MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 0L }
                }

                $customId = [guid]::NewGuid()
                $deadRmId = [guid]::NewGuid()
                $deadAdminId = [guid]::NewGuid()
                $deadListId = [guid]::NewGuid()
                $deadPruneId = [guid]::NewGuid()
                $deadRetryColdId = [guid]::NewGuid()
                $deadRetryClaimId = [guid]::NewGuid()
                $sbReadyId = [guid]::NewGuid()
                $deadImgDefId = [guid]::NewGuid()
                $deadImgOtherId = [guid]::NewGuid()

                $script:vms = @{
                  $customId    = MakeVm $customId    'custom-vm'  'vmlab-creating-custom'
                  $deadRmId    = MakeVm $deadRmId    'dead-rm'    $deadNote
                  $deadAdminId = MakeVm $deadAdminId 'dead-admin' $deadNote
                }
                $script:failRemoveId = $null
                function Get-VM {
                  param([string]$Name, [guid]$Id, $ErrorAction)
                  if ($PSBoundParameters.ContainsKey('Id')) { return $(if ($script:vms.ContainsKey($Id)) { $script:vms[$Id] } else { $null }) }
                  if ($Name) { return @($script:vms.Values | Where-Object { $_.Name -eq $Name }) }
                  return @($script:vms.Values)
                }
                function New-VM {
                  param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName)
                  $v = MakeVm ([guid]::NewGuid()) $Name ''
                  $script:vms[$v.Id] = $v
                  return $v
                }
                function Set-VM { param($VM, $Name, $ProcessorCount, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes, $ErrorAction) if ($VM) { $VM.Notes = $Notes } }
                function Rename-VM { param($VM, [string]$NewName, $ErrorAction) $VM.Name = $NewName }
                function Stop-VM { param($VM, [switch]$TurnOff, [switch]$Force, $ErrorAction) $VM.State = 'Off' }
                function Remove-VM {
                  param($VM, [switch]$Force, $ErrorAction)
                  if ($null -ne $script:failRemoveId -and $VM.Id -eq $script:failRemoveId) { throw 'hyperv busy' }
                  $script:vms.Remove($VM.Id)
                }

                # 1) Abandoned creating VM cannot be started; Bob (non-admin) cannot rm it; owner Alice & admin CAN rm it.
                Invoke-Request -Verb 'start' -Name 'dead-rm' -Owner 'S-1-5-21-ALICE' -Admin 'true' -Result '{{rStartDead}}'
                Invoke-Request -Verb 'rm' -Name 'dead-rm' -Owner 'S-1-5-21-BOB' -Admin 'false' -Result '{{rRmBob}}'
                $deadAfterBob = $script:vms.ContainsKey($deadRmId)
                Invoke-Request -Verb 'rm' -Name 'dead-rm' -Owner 'S-1-5-21-ALICE' -Admin 'false' -Result '{{rRmAlice}}'
                Invoke-Request -Verb 'rm' -Name 'dead-admin' -Owner 'S-1-5-21-BOB' -Admin 'true' -Result '{{rRmAdmin}}'
                $rmOk = (-not $script:vms.ContainsKey($deadRmId)) -and (-not $script:vms.ContainsKey($deadAdminId))

                # 2) 'list' and 'standby-prune' sweep abandoned creating VMs while leaving 'vmlab-creating-custom' untouched (M4).
                $script:vms[$deadListId] = MakeVm $deadListId 'dead-list' $deadNote
                Invoke-Request -Verb 'list' -Owner 'S-1-5-21-ALICE' -Admin 'false' -Result '{{rList}}'
                $sweptList = (-not $script:vms.ContainsKey($deadListId)) -and $script:vms.ContainsKey($customId)

                $script:vms[$deadPruneId] = MakeVm $deadPruneId 'dead-prune' $deadNote
                Invoke-Request -Verb 'standby-prune' -BuildingOnly 'true' -Result '{{rPrune}}'
                $sweptPrune = (-not $script:vms.ContainsKey($deadPruneId)) -and $script:vms.ContainsKey($customId)

                # 3) Round-4 H1: Retrying named 'new' with standby ENABLED (both 0-standby cold fallback AND ready standby claim).
                $script:vms[$deadRetryColdId] = MakeVm $deadRetryColdId 'retry-sbon-cold' $deadNote
                Invoke-Request -Verb 'new' -Name 'retry-sbon-cold' -Owner 'S-1-5-21-ALICE' -Admin 'false' -AllowStandby 'true' -Result '{{rNewRetryColdSbOn}}'
                $retryColdOk = (-not $script:vms.ContainsKey($deadRetryColdId)) -and (@($script:vms.Values | Where-Object { $_.Name -eq 'retry-sbon-cold' -and $_.Notes -eq 'vmlab;S-1-5-21-ALICE' }).Count -eq 1)

                $script:vms[$deadRetryClaimId] = MakeVm $deadRetryClaimId 'retry-sbon-claim' $deadNote
                $script:vms[$sbReadyId] = MakeVm $sbReadyId 'vmlab-standby-123456' $expectedNote 'Saved'
                Invoke-Request -Verb 'new' -Name 'retry-sbon-claim' -Owner 'S-1-5-21-ALICE' -Admin 'false' -AllowStandby 'true' -Result '{{rNewRetryClaimSbOn}}'
                $retryClaimOk = (-not $script:vms.ContainsKey($deadRetryClaimId)) -and ($script:vms[$sbReadyId].Name -eq 'retry-sbon-claim') -and ($script:vms[$sbReadyId].Notes -eq 'vmlab;S-1-5-21-ALICE')

                # 4) Round-4 M3: 'image-rm' fails closed if removing a creating VM fails, preserves other-image creating VMs,
                #    and deletes default's creating VM + base VHDX when removal succeeds.
                $script:vms.Clear()
                $script:vms[$customId] = MakeVm $customId 'custom-vm' 'vmlab-creating-custom'
                $script:vms[$deadImgDefId] = MakeVm $deadImgDefId 'dead-def' $deadNote
                $script:vms[$deadImgOtherId] = MakeVm $deadImgOtherId 'dead-other' $deadNote
                $script:imgMap['dead-def'] = 'default'
                $script:imgMap['dead-other'] = 'other'
                $script:failRemoveId = $deadImgDefId
                Invoke-Request -Verb 'image-rm' -Image 'default' -Owner 'S-1-5-21-ALICE' -Admin 'true' -Result '{{rImgRmFailClosed}}'
                $failClosedOk = (Test-Path -LiteralPath '{{baseVhd}}') -and $script:vms.ContainsKey($deadImgDefId)

                $script:failRemoveId = $null
                Invoke-Request -Verb 'image-rm' -Image 'default' -Owner 'S-1-5-21-ALICE' -Admin 'true' -Result '{{rImgRmOk}}'
                $imgRmOk = (-not $script:vms.ContainsKey($deadImgDefId)) -and $script:vms.ContainsKey($deadImgOtherId) -and $script:vms.ContainsKey($customId) -and (-not (Test-Path -LiteralPath '{{baseVhd}}'))

                # 5) Setup.CreatingVmFilter is anchored: matches 'vmlab-creating' & 'vmlab-creating;<sid>', excludes 'vmlab-creating-custom'.
                $filterSample = @(
                  [pscustomobject]@{ Name = 'c1'; Notes = $deadNote }
                  [pscustomobject]@{ Name = 'c2'; Notes = 'vmlab-creating' }
                  [pscustomobject]@{ Name = 'bad'; Notes = 'vmlab-creating-custom' }
                  [pscustomobject]@{ Name = 'u1'; Notes = 'vmlab;S-1-5-21-ALICE' }
                )
                $filterMatched = @($filterSample | Where-Object { {{Setup.CreatingVmFilter}} } | ForEach-Object Name) -join ','

                "deadAfterBob=$deadAfterBob|rm=$rmOk|list=$sweptList|prune=$sweptPrune|retryCold=$retryColdOk|retryClaim=$retryClaimOk|failClosed=$failClosedOk|imgRm=$imgRmOk|flt=$filterMatched"
                """;
            Assert.Equal(
                "deadAfterBob=True|rm=True|list=True|prune=True|retryCold=True|retryClaim=True|failClosed=True|imgRm=True|flt=c1,c2",
                RunPs(code));

            Assert.False(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rStartDead))!["ok"]!.GetValue<bool>());
            Assert.False(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rRmBob))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rRmAlice))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rRmAdmin))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rList))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rPrune))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rNewRetryColdSbOn))!["ok"]!.GetValue<bool>());
            var jClaim = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rNewRetryClaimSbOn))!.AsObject();
            Assert.True(jClaim["ok"]!.GetValue<bool>());
            Assert.True(jClaim["standby"]!.GetValue<bool>());
            Assert.False(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rImgRmFailClosed))!["ok"]!.GetValue<bool>());
            Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(rImgRmOk))!["ok"]!.GetValue<bool>());

            // 3) Round-4 M3: ImageBuilder.SwapImage sweeps abandoned creating VMs and fails closed if any remain.
            var swapDir = Directory.CreateTempSubdirectory("vmlab-r4-swap-").FullName;
            try
            {
                var oldVhdx = Path.Combine(swapDir, "default.vhdx");
                var staged = Path.Combine(swapDir, ".default.staged.tmp.vhdx");
                File.WriteAllText(oldVhdx, "old");
                File.WriteAllText(staged, "new");
                var cfg = new Config
                {
                    AllowedSids = ["S-1-5-21-ALICE"],
                    DefaultImage = "default",
                    Images = new(StringComparer.OrdinalIgnoreCase) { ["default"] = new ImageInfo { File = "default.vhdx", Password = "p", Owner = "S-1-5-21-ALICE" } },
                };
                var creatingId = Guid.NewGuid();
                var stuckCreating = new List<(Guid Id, string Name)> { (creatingId, "stuck-creating") };
                var err = Assert.Throws<InvalidOperationException>(() => ImageBuilder.SwapImage(
                    "default", staged, new ImageInfo { File = "default.vhdx", Password = "p2", Owner = "S-1-5-21-ALICE" },
                    allowReplace: true, force: true, callerSid: "S-1-5-21-ALICE", isAdmin: true,
                    imagesDir: swapDir,
                    loadConfig: () => cfg,
                    updateConfig: fn => { fn(cfg); return cfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    getCreatingVms: _ => stuckCreating.ToArray(),
                    removeVm: (_, _) => { /* simulate stuck removal */ }));
                Assert.Contains("stuck-creating", err.Message);
                Assert.True(File.Exists(oldVhdx));

                // When removal succeeds, SwapImage removes creating VM and completes swap.
                File.WriteAllText(staged, "new");
                var removedIds = new List<Guid>();
                ImageBuilder.SwapImage(
                    "default", staged, new ImageInfo { File = "default.vhdx", Password = "p2", Owner = "S-1-5-21-ALICE" },
                    allowReplace: true, force: true, callerSid: "S-1-5-21-ALICE", isAdmin: true,
                    imagesDir: swapDir,
                    loadConfig: () => cfg,
                    updateConfig: fn => { fn(cfg); return cfg; },
                    getVmlabVms: _ => [],
                    getStandbyVms: _ => [],
                    getCreatingVms: _ => stuckCreating.ToArray(),
                    removeVm: (id, _) => { removedIds.Add(id); stuckCreating.RemoveAll(x => x.Id == id); });
                Assert.Contains(creatingId, removedIds);
            }
            finally { try { Directory.Delete(swapDir, true); } catch { } }

            // 4) Round-4 M5: Config.CreateAdminMutex handles !createdNew cleanly on an existing hermetic Local mutex.
            var localName = "Local\\vmlab-acl-test-" + Guid.NewGuid().ToString("N");
            using var existing = new Mutex(false, localName);
            using var reopened = Config.CreateAdminMutex(localName);
            Assert.NotNull(reopened);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
