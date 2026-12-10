using System.Diagnostics;
using Xunit;

namespace Vmlab.Tests;

// Runs functions straight out of the shipped PowerShell scripts, in Windows PowerShell like the service does.
static class Ps
{
    internal static readonly string Scripts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "scripts"));

    public static string Run(string script, string function, string call) =>
        Run(script, new[] { function }, call);

    public static string Run(string script, string[] functions, string call)
    {
        var path = Path.Combine(Scripts, script).Replace("'", "''");
        var defs = string.Join(" ", functions.Select(f =>
            $". ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq '{f}' }}, $true).Extent.Text));"));
        var code = $"$ErrorActionPreference = 'Stop'; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$null); {defs} {call}";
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
                foreach ($fn in 'Clear-VmCache','Test-Owner','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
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
                foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','Remove-VmAndDisks','Test-StandbyEnabled','Get-VmMemoryConfig','Set-VmMemoryMode','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'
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
            foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Remove-StandbyVmById','Remove-StandbyVms') {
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
                foreach ($fn in 'Clear-VmCache','Get-VmCloneFiles','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Remove-StandbyVmById','Remove-StandbyVms','Image-Of','Done','Invoke-Request') {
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
            . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Session' }, $true).Extent.Text))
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
}
