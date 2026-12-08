using System.Diagnostics;
using Xunit;

namespace Vmlab.Tests;

// Runs functions straight out of the shipped PowerShell scripts, in Windows PowerShell like the service does.
static class Ps
{
    static readonly string Scripts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "scripts"));

    public static string Run(string script, string function, string call)
    {
        var code = $"$ErrorActionPreference = 'Stop'; $ast = [Management.Automation.Language.Parser]::ParseFile('{Path.Combine(Scripts, script)}', [ref]$null, [ref]$null); " +
                   $". ([scriptblock]::Create($ast.Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq '{function}' }}, $true).Extent.Text)); {call}";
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

            string MakeCaller(string targetName, string owner) => $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Try-ClaimStandby' }, $true).Extent.Text))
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

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Get-ImageFileIdentity','Get-ExpectedStandbyNote','Try-ClaimStandby') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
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
    public void CancelOnlyTargetsItsOwnJobAndNeverKillsRecorder()
    {
        // Scenario 14.6: vmlab-core.ps1 cancel uses per-job cancel flags and PID files, and its legacy WMI filter
        // only matches powershell.exe legacy inbox jobs — never vmlab-ui.exe __record processes.
        var coreText = File.ReadAllText(Path.Combine(ScriptsDir, "vmlab-core.ps1"));
        var cancelIdx = coreText.IndexOf("'cancel' {", StringComparison.Ordinal);
        Assert.True(cancelIdx > 0);
        var nextVerbIdx = coreText.IndexOf("'cp-in' {", cancelIdx, StringComparison.Ordinal);
        var cancelCode = string.Join("\n", coreText[cancelIdx..nextVerbIdx].Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
        Assert.Contains("cancel-$jid.flag", cancelCode);
        Assert.Contains("pid-$jid.txt", cancelCode);
        Assert.Contains("Name='powershell.exe'", cancelCode);
        Assert.DoesNotContain("vmlab-ui.exe", cancelCode);
    }
}
