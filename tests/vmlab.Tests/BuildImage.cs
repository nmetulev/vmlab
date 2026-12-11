using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

// Focused tests for Issue #15: offline shell policies / Default-profile OneDrive cleanup and first-boot guest trimming in build-image.ps1.
public class BuildImage
{
    [Fact]
    public void BuildImageAstCallsTrimmingHelpersAndPreservesSafetyInvariants()
    {
        var path = Path.Combine(Ps.Scripts, "build-image.ps1").Replace("'", "''");
        var res = JsonNode.Parse(Ps.RunCode(
            $"$errs = $null; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$errs); " +
            "$cmds = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] }, $true)); " +
            "$params = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandParameterAst] }, $true)); " +
            "$newVm = $cmds | Where-Object { $_.GetCommandName() -eq 'New-VM' } | Select-Object -First 1; " +
            "$policyCall = $cmds | Where-Object { $_.GetCommandName() -eq 'Set-OfflineGuestPolicies' } | Select-Object -First 1; " +
            "$oneDriveCall = $cmds | Where-Object { $_.GetCommandName() -eq 'Remove-OfflineDefaultOneDrive' } | Select-Object -First 1; " +
            "$finalInvoke = $cmds | Where-Object { $_.GetCommandName() -eq 'Invoke-Command' -and $_.Find({ param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Register-ScheduledTask' }, $true) } | Select-Object -First 1; " +
            "$optDef = if ($finalInvoke) { $finalInvoke.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Optimize-VmlabGuest' }, $true) }; " +
            "$optCall = if ($finalInvoke) { $finalInvoke.Find({ param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Optimize-VmlabGuest' }, $true) }; " +
            "$stopVm = if ($finalInvoke) { $cmds | Where-Object { $_.GetCommandName() -eq 'Stop-VM' -and $_.Extent.StartOffset -gt $finalInvoke.Extent.EndOffset } | Select-Object -First 1 }; " +
            "$cmdNames = @($cmds | ForEach-Object { $_.GetCommandName() } | Where-Object { $_ }); " +
            "$paramNames = @($params | ForEach-Object { $_.ParameterName }); " +
            "$devMode = [bool]($cmds | Where-Object { $_.GetCommandName() -in 'reg','reg.exe','Invoke-NativeChecked' -and $_.Extent.Text -match 'AllowDevelopmentWithoutDevLicense' } | Select-Object -First 1); " +
            "@{ " +
            "  parseErrors = $errs.Count; " +
            "  offlinePoliciesBeforeVm = ($null -ne $policyCall -and $null -ne $newVm -and $policyCall.Extent.StartOffset -lt $newVm.Extent.StartOffset); " +
            "  offlineOneDriveBeforeVm = ($null -ne $oneDriveCall -and $null -ne $newVm -and $oneDriveCall.Extent.StartOffset -lt $newVm.Extent.StartOffset); " +
            "  onlineDefinedAndCalledBeforeStop = ($null -ne $optDef -and $null -ne $optCall -and $optCall.Extent.StartOffset -gt $optDef.Extent.EndOffset -and $null -ne $stopVm); " +
            "  hasStopService = ($cmdNames -contains 'Stop-Service'); " +
            "  hasSetMpPreference = ($cmdNames -contains 'Set-MpPreference'); " +
            "  hasDisableRealtime = ($paramNames -contains 'DisableRealtimeMonitoring'); " +
            "  hasRemoveAppx = (($cmdNames -contains 'Remove-AppxPackage') -or ($cmdNames -contains 'Remove-AppxProvisionedPackage')); " +
            "  keepsDevMode = $devMode " +
            "} | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(0, res["parseErrors"]!.GetValue<int>());
        Assert.True(res["offlinePoliciesBeforeVm"]!.GetValue<bool>());
        Assert.True(res["offlineOneDriveBeforeVm"]!.GetValue<bool>());
        Assert.True(res["onlineDefinedAndCalledBeforeStop"]!.GetValue<bool>());
        // H1 regression guard: never run synchronous Stop-Service before Stop-VM.
        Assert.False(res["hasStopService"]!.GetValue<bool>());
        // Tamper Protection blocks disabling Defender real-time protection; never attempt it.
        Assert.False(res["hasSetMpPreference"]!.GetValue<bool>());
        Assert.False(res["hasDisableRealtime"]!.GetValue<bool>());
        // Inbox AppX packages and Developer Mode must stay intact.
        Assert.False(res["hasRemoveAppx"]!.GetValue<bool>());
        Assert.True(res["keepsDevMode"]!.GetValue<bool>());
    }

    [Fact]
    public void OfflinePrepAppliesShellPoliciesAndCleansDefaultProfileOneDrive()
    {
        var policiesRes = JsonNode.Parse(Ps.Run("build-image.ps1", "Set-OfflineGuestPolicies",
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "function reg { $script:regCalls.Add(($args -join ' ')); $global:LASTEXITCODE = 0 }; " +
            "Set-OfflineGuestPolicies 'HKLM\\VMLAB_IMG'; " +
            "@{ regCalls = $script:regCalls } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(new[]
        {
            @"add HKLM\VMLAB_IMG\Policies\Microsoft\Dsh /v AllowNewsAndInterests /t REG_DWORD /d 0 /f",
            @"add HKLM\VMLAB_IMG\Policies\Microsoft\Windows\GameDVR /v AllowGameDVR /t REG_DWORD /d 0 /f",
            @"add HKLM\VMLAB_IMG\Policies\Microsoft\Windows\Windows Search /v DisableWebSearch /t REG_DWORD /d 1 /f",
            @"add HKLM\VMLAB_IMG\Policies\Microsoft\Windows\Windows Search /v ConnectedSearchUseWeb /t REG_DWORD /d 0 /f"
        }, policiesRes["regCalls"]!.AsArray().Select(n => n!.GetValue<string>()));

        // A failing policy write does not prevent remaining offline policies from being written.
        var partialPolicies = JsonNode.Parse(Ps.Run("build-image.ps1", "Set-OfflineGuestPolicies",
            "$script:written = [System.Collections.Generic.List[string]]::new(); " +
            "function reg { $cmd = ($args -join ' '); if ($cmd -like '*AllowNewsAndInterests*') { throw 'denied' }; $script:written.Add($cmd); $global:LASTEXITCODE = 0 }; " +
            "Set-OfflineGuestPolicies 'HKLM\\VMLAB_IMG'; " +
            "@{ count = $script:written.Count } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.Equal(3, partialPolicies["count"]!.GetValue<int>());

        var oneDriveRes = JsonNode.Parse(Ps.Run("build-image.ps1", new[] { "Invoke-RegUnload", "Remove-OfflineDefaultOneDrive" },
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "function Test-Path { [CmdletBinding()] param([string]$LiteralPath) return ($LiteralPath -eq 'X:\\Users\\Default\\NTUSER.DAT') }; " +
            "function reg { $script:regCalls.Add(($args -join ' ')); $global:LASTEXITCODE = 0 }; " +
            "Remove-OfflineDefaultOneDrive 'X:\\'; " +
            "@{ regCalls = $script:regCalls } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(new[]
        {
            @"load HKU\VMLAB_DEF X:\Users\Default\NTUSER.DAT",
            @"delete HKU\VMLAB_DEF\Software\Microsoft\Windows\CurrentVersion\Run /v OneDriveSetup /f",
            @"delete HKU\VMLAB_DEF\Software\Microsoft\Windows\CurrentVersion\Run /v OneDrive /f",
            @"unload HKU\VMLAB_DEF"
        }, oneDriveRes["regCalls"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void OptimizeVmlabGuestDisablesServicesCleansHkcuOneDriveAndExcludesAdminPaths()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Optimize-VmlabGuest",
            "$script:disabled = [System.Collections.Generic.List[string]]::new(); " +
            "$script:stopCalled = $false; " +
            "$script:hkcuRemoved = [System.Collections.Generic.List[string]]::new(); " +
            "$script:exclusions = [System.Collections.Generic.List[string]]::new(); " +
            "function Get-Service { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name } }; " +
            "function Set-Service { [CmdletBinding()] param([string]$Name, [string]$StartupType) if ($StartupType -eq 'Disabled') { $script:disabled.Add($Name) } }; " +
            "function Stop-Service { [CmdletBinding()] param([string]$Name, [switch]$Force) $script:stopCalled = $true }; " +
            "function Remove-ItemProperty { [CmdletBinding()] param([string]$Path, [string]$Name, [switch]$Force) $script:hkcuRemoved.Add(\"$Path|$Name\") }; " +
            "function Add-MpPreference { [CmdletBinding()] param([string[]]$ExclusionPath) foreach ($p in $ExclusionPath) { $script:exclusions.Add($p) } }; " +
            "Optimize-VmlabGuest; " +
            "@{ disabled = $script:disabled; stopCalled = $script:stopCalled; hkcuRemoved = $script:hkcuRemoved; exclusions = $script:exclusions } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal(new[] { "WSearch", "SysMain", "DiagTrack", "UsoSvc" },
            res["disabled"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(res["stopCalled"]!.GetValue<bool>());

        Assert.Equal(new[]
        {
            @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Run|OneDriveSetup",
            @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Run|OneDrive"
        }, res["hkcuRemoved"]!.AsArray().Select(n => n!.GetValue<string>()));

        // M2: Only admin-owned, non-user-writable helper paths are excluded (not C:\vmlab root, outbox, or rec).
        var exclusions = res["exclusions"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(new[]
        {
            @"C:\vmlab\guest-helper.ps1",
            @"C:\vmlab\job-worker.ps1",
            @"C:\vmlab\admin",
            @"C:\vmlab\ui"
        }, exclusions);
        Assert.DoesNotContain(@"C:\vmlab", exclusions, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\vmlab\outbox", exclusions, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\vmlab\rec", exclusions, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void OptimizeVmlabGuestSuppressesNonTerminatingErrorsUnderRemoteContinueMode()
    {
        // M3: Invoke-Command runs with default ErrorActionPreference = 'Continue'; Ps.RunCode asserts empty stderr,
        // so any missing -ErrorAction SilentlyContinue on a failing cmdlet will fail this test.
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Optimize-VmlabGuest",
            "$ErrorActionPreference = 'Continue'; " +
            "$script:disabled = [System.Collections.Generic.List[string]]::new(); " +
            "$script:hkcuTried = [System.Collections.Generic.List[string]]::new(); " +
            "$script:defenderTried = $false; " +
            "function Get-Service { [CmdletBinding()] param([string]$Name) if ($Name -eq 'WSearch') { Write-Error 'service missing'; return $null }; [pscustomobject]@{ Name = $Name } }; " +
            "function Set-Service { [CmdletBinding()] param([string]$Name, [string]$StartupType) if ($Name -eq 'UsoSvc') { Write-Error 'access denied'; return }; $script:disabled.Add($Name) }; " +
            "function Remove-ItemProperty { [CmdletBinding()] param([string]$Path, [string]$Name, [switch]$Force) $script:hkcuTried.Add($Name); Write-Error \"missing $Name\" }; " +
            "function Add-MpPreference { [CmdletBinding()] param([string[]]$ExclusionPath) $script:defenderTried = $true; Write-Error 'defender unavailable' }; " +
            "Optimize-VmlabGuest; " +
            "@{ disabled = $script:disabled; hkcuTried = $script:hkcuTried; defenderTried = $script:defenderTried } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(new[] { "SysMain", "DiagTrack" }, res["disabled"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "OneDriveSetup", "OneDrive" }, res["hkcuTried"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(res["defenderTried"]!.GetValue<bool>());
    }

    [Fact]
    public void OptimizeVmlabGuestIsBestEffortWhenCmdletsThrowUnderStopMode()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Optimize-VmlabGuest",
            "$script:disabled = [System.Collections.Generic.List[string]]::new(); " +
            "$script:hkcuTried = [System.Collections.Generic.List[string]]::new(); " +
            "$script:defenderTried = $false; " +
            "function Get-Service { [CmdletBinding()] param([string]$Name) if ($Name -in 'WSearch', 'SysMain') { return $null }; [pscustomobject]@{ Name = $Name } }; " +
            "function Set-Service { [CmdletBinding()] param([string]$Name, [string]$StartupType) if ($Name -eq 'UsoSvc') { throw 'access denied' }; $script:disabled.Add($Name) }; " +
            "function Remove-ItemProperty { [CmdletBinding()] param([string]$Path, [string]$Name, [switch]$Force) $script:hkcuTried.Add($Name); throw 'value not found' }; " +
            "function Add-MpPreference { [CmdletBinding()] param([string[]]$ExclusionPath) $script:defenderTried = $true; throw 'defender unavailable' }; " +
            "Optimize-VmlabGuest; " +
            "@{ disabled = $script:disabled; hkcuTried = $script:hkcuTried; defenderTried = $script:defenderTried } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(new[] { "DiagTrack" }, res["disabled"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "OneDriveSetup", "OneDrive" }, res["hkcuTried"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(res["defenderTried"]!.GetValue<bool>());
    }

    [Fact]
    public void OfflineDefaultOneDriveHandlesMissingHiveLoadFailureAndUnloadRetries()
    {
        // L2: Missing Default\NTUSER.DAT skips reg entirely.
        var missingRes = JsonNode.Parse(Ps.Run("build-image.ps1", new[] { "Invoke-RegUnload", "Remove-OfflineDefaultOneDrive" },
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "function Test-Path { [CmdletBinding()] param([string]$LiteralPath) $false }; " +
            "function reg { $script:regCalls.Add(($args -join ' ')); $global:LASTEXITCODE = 0 }; " +
            "Remove-OfflineDefaultOneDrive 'X:\\'; " +
            "@{ regCalls = $script:regCalls } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.Empty(missingRes["regCalls"]!.AsArray());

        // Failed reg load skips delete and unload cleanly.
        var loadFailRes = JsonNode.Parse(Ps.Run("build-image.ps1", new[] { "Invoke-RegUnload", "Remove-OfflineDefaultOneDrive" },
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "function Test-Path { [CmdletBinding()] param([string]$LiteralPath) $true }; " +
            "function reg { $script:regCalls.Add(($args -join ' ')); $global:LASTEXITCODE = 1 }; " +
            "Remove-OfflineDefaultOneDrive 'X:\\'; " +
            "@{ regCalls = $script:regCalls } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.Equal(new[] { @"load HKU\VMLAB_DEF X:\Users\Default\NTUSER.DAT" },
            loadFailRes["regCalls"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Transient reg unload failure recovers on the 3rd try with 2 retry sleeps; persistent failure stops after 10 tries.
        var retryRes = JsonNode.Parse(Ps.Run("build-image.ps1", "Invoke-RegUnload",
            "$script:attempts = 0; $script:sleeps = 0; " +
            "function Start-Sleep { param($Seconds) $script:sleeps++ }; " +
            "function reg { $script:attempts++; $global:LASTEXITCODE = if ($script:attempts -lt 3) { 1 } else { 0 } }; " +
            "$recovered = Invoke-RegUnload 'HKU\\VMLAB_DEF'; " +
            "$recAttempts = $script:attempts; $recSleeps = $script:sleeps; " +
            "$script:attempts = 0; $script:sleeps = 0; " +
            "function reg { $script:attempts++; $global:LASTEXITCODE = 1 }; " +
            "$exhausted = Invoke-RegUnload 'HKU\\VMLAB_DEF'; " +
            "@{ recovered = $recovered; recAttempts = $recAttempts; recSleeps = $recSleeps; exhausted = $exhausted; exhAttempts = $script:attempts; exhSleeps = $script:sleeps } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.True(retryRes["recovered"]!.GetValue<bool>());
        Assert.Equal(3, retryRes["recAttempts"]!.GetValue<int>());
        Assert.Equal(2, retryRes["recSleeps"]!.GetValue<int>());
        Assert.False(retryRes["exhausted"]!.GetValue<bool>());
        Assert.Equal(10, retryRes["exhAttempts"]!.GetValue<int>());
        Assert.Equal(9, retryRes["exhSleeps"]!.GetValue<int>());
    }

    [Fact]
    public void BuildImageAstStagesProvisioningAfterOptimizeAndCleansUpInFinally()
    {
        var path = Path.Combine(Ps.Scripts, "build-image.ps1").Replace("'", "''");
        var res = JsonNode.Parse(Ps.RunCode(
            $"$errs = $null; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$errs); " +
            "$cmds = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] }, $true)); " +
            "$paramNames = @($ast.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath }); " +
            "$resolveCall = $cmds | Where-Object { $_.GetCommandName() -eq 'Resolve-ProvisionFile' } | Select-Object -First 1; " +
            "$newVm = $cmds | Where-Object { $_.GetCommandName() -eq 'New-VM' } | Select-Object -First 1; " +
            "$buildTry = $ast.FindAll({ param($a) $a -is [Management.Automation.Language.TryStatementAst] -and $a.Body.Find({ param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Start-VM' }, $true) }, $true) | Select-Object -First 1; " +
            "$finalInvoke = if ($buildTry) { $buildTry.Body.Find({ param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Invoke-Command' -and $n.Find({ param($c) $c -is [Management.Automation.Language.CommandAst] -and $c.GetCommandName() -eq 'Register-ScheduledTask' }, $true) }, $true) }; " +
            "$provIf = if ($buildTry) { $buildTry.Body.Find({ param($n) $n -is [Management.Automation.Language.IfStatementAst] -and $n.Find({ param($c) $c -is [Management.Automation.Language.CommandAst] -and $c.GetCommandName() -eq 'Invoke-BuildVmProvision' }, $true) }, $true) }; " +
            "$stopVm = if ($buildTry -and $finalInvoke) { $buildTry.Body.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Stop-VM' -and $n.Extent.StartOffset -gt $finalInvoke.Extent.EndOffset }, $true) | Select-Object -First 1 }; " +
            "$markSucceeded = if ($buildTry) { $buildTry.Body.Find({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$buildSucceeded' -and $n.Right.Extent.Text -eq '$true' }, $true) }; " +
            "$cleanupInFinally = if ($buildTry -and $buildTry.Finally) { $buildTry.Finally.Find({ param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'Remove-BuildVmAndDisk' }, $true) }; " +
            "@{ " +
            "  parseErrors = $errs.Count; " +
            "  hasProvParam = ($paramNames -contains 'Provision'); " +
            "  hasProvNameParam = ($paramNames -contains 'ProvisionName'); " +
            "  resolveBeforeNewVm = ($null -ne $resolveCall -and $null -ne $newVm -and $resolveCall.Extent.StartOffset -lt $newVm.Extent.StartOffset); " +
            "  noCatchBypassingCtrlC = ($null -ne $buildTry -and $buildTry.CatchClauses.Count -eq 0); " +
            "  provGuardedAfterGuestSetupBeforeStop = ($null -ne $finalInvoke -and $null -ne $provIf -and $null -ne $stopVm -and $provIf.Clauses[0].Item1.Extent.Text -match 'provisionInfo' -and $provIf.Extent.StartOffset -gt $finalInvoke.Extent.EndOffset -and $provIf.Extent.EndOffset -lt $stopVm.Extent.StartOffset); " +
            "  succeededMarkedAfterStop = ($null -ne $stopVm -and $null -ne $markSucceeded -and $markSucceeded.Extent.StartOffset -gt $stopVm.Extent.EndOffset); " +
            "  cleanupInFinallyUsesSucceeded = ($null -ne $cleanupInFinally -and $cleanupInFinally.Extent.Text -match 'buildSucceeded') " +
            "} | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(0, res["parseErrors"]!.GetValue<int>());
        Assert.True(res["hasProvParam"]!.GetValue<bool>());
        Assert.True(res["hasProvNameParam"]!.GetValue<bool>());
        Assert.True(res["resolveBeforeNewVm"]!.GetValue<bool>());
        Assert.True(res["noCatchBypassingCtrlC"]!.GetValue<bool>());
        Assert.True(res["provGuardedAfterGuestSetupBeforeStop"]!.GetValue<bool>());
        Assert.True(res["succeededMarkedAfterStop"]!.GetValue<bool>());
        Assert.True(res["cleanupInFinallyUsesSucceeded"]!.GetValue<bool>());
    }

    [Fact]
    public void ResolveProvisionFileValidatesTypesAndRejectsBadPaths()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-ps-prov-").FullName;
        try
        {
            var ps1 = Path.Combine(dir, "a.ps1");
            var dsc = Path.Combine(dir, "b.dsc.yaml");
            var winget = Path.Combine(dir, "c.winget");
            var yaml = Path.Combine(dir, "d.yaml");
            var badExt = Path.Combine(dir, "e.yml");
            var folderAsPs1 = Path.Combine(dir, "sub.ps1");
            File.WriteAllText(ps1, "exit 0");
            File.WriteAllText(dsc, "properties: {}");
            File.WriteAllText(winget, "properties: {}");
            File.WriteAllText(yaml, "properties: {}");
            File.WriteAllText(badExt, "properties: {}");
            Directory.CreateDirectory(folderAsPs1);

            static string Q(string s) => s.Replace("'", "''");
            var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Resolve-ProvisionFile",
                $"$rPs1 = Resolve-ProvisionFile '{Q(ps1)}'; " +
                $"$rDsc = Resolve-ProvisionFile '{Q(dsc)}'; " +
                $"$rWg  = Resolve-ProvisionFile '{Q(winget)}'; " +
                $"$rYml = Resolve-ProvisionFile '{Q(yaml)}'; " +
                "$errs = @{}; " +
                $"foreach ($case in @(@('empty',''), @('badExt','{Q(badExt)}'), @('bareExt','{Q(Path.Combine(dir, ".ps1"))}'), @('ads','{Q(Path.Combine(dir, "foo.txt:bar.ps1"))}'), @('trailingSlash','{Q(ps1)}\\'), @('missing','{Q(Path.Combine(dir, "nope.ps1"))}'), @('dir','{Q(folderAsPs1)}'), @('unc','\\\\server\\share\\a.ps1'), @('verbatim','\\\\?\\{Q(ps1)}'), @('device','\\\\.\\C:\\a.ps1'))) {{ " +
                "  try { $null = Resolve-ProvisionFile $case[1]; $errs[$case[0]] = '' } catch { $errs[$case[0]] = $_.Exception.Message } " +
                "}; " +
                "@{ ps1 = $rPs1; dsc = $rDsc; wg = $rWg; yaml = $rYml; errs = $errs } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

            Assert.Equal("ps1", res["ps1"]!["Kind"]!.GetValue<string>());
            Assert.Equal(".ps1", res["ps1"]!["Extension"]!.GetValue<string>());
            Assert.Equal("winget", res["dsc"]!["Kind"]!.GetValue<string>());
            Assert.Equal(".dsc.yaml", res["dsc"]!["Extension"]!.GetValue<string>());
            Assert.Equal("winget", res["wg"]!["Kind"]!.GetValue<string>());
            Assert.Equal(".winget", res["wg"]!["Extension"]!.GetValue<string>());
            Assert.Equal("winget", res["yaml"]!["Kind"]!.GetValue<string>());
            Assert.Equal(".yaml", res["yaml"]!["Extension"]!.GetValue<string>());

            Assert.Contains("empty", res["errs"]!["empty"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Unsupported", res["errs"]!["badExt"]!.GetValue<string>());
            Assert.Contains("Unsupported", res["errs"]!["bareExt"]!.GetValue<string>());
            Assert.Contains("Invalid", res["errs"]!["ads"]!.GetValue<string>());
            Assert.Contains("directory", res["errs"]!["trailingSlash"]!.GetValue<string>());
            Assert.Contains("not found", res["errs"]!["missing"]!.GetValue<string>());
            Assert.Contains("directory", res["errs"]!["dir"]!.GetValue<string>());
            Assert.Contains("local file path", res["errs"]!["unc"]!.GetValue<string>());
            Assert.Contains("local file path", res["errs"]!["verbatim"]!.GetValue<string>());
            Assert.Contains("local file path", res["errs"]!["device"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void InvokeGuestProvisionRunsRealPowerShellAndCleansUpOnSuccessAndFailure()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-guest-ps1-").FullName;
        var spaceDir = Path.Combine(dir, "with spaces");
        Directory.CreateDirectory(spaceDir);
        try
        {
            var okFile = Path.Combine(spaceDir, "provision.ps1");
            var exitFailFile = Path.Combine(dir, "fail.ps1");
            var throwFailFile = Path.Combine(dir, "throw.ps1");
            var lockedFile = Path.Combine(dir, "locked.ps1");
            File.WriteAllText(okFile, "Write-Output 'real-ps1-ran'");
            File.WriteAllText(exitFailFile, "Write-Output 'about-to-fail'; exit 5");
            File.WriteAllText(throwFailFile, "throw 'unhandled-boom'");
            File.WriteAllText(lockedFile, "Write-Output 'locked-ran'");

            static string Q(string s) => s.Replace("'", "''");
            string lockedErr;
            // Hold lockedFile open with FileShare.Read so real powershell.exe can run it while Remove-Item fails.
            using (var _ = new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var lockRes = JsonNode.Parse(Ps.Run("build-image.ps1", "Invoke-GuestProvision",
                    "$err = ''; " +
                    $"try {{ $null = Invoke-GuestProvision -Path '{Q(lockedFile)}' -Kind 'ps1' }} catch {{ $err = $_.Exception.Message }}; " +
                    "@{ err = $err } | ConvertTo-Json -Compress"))!.AsObject();
                lockedErr = lockRes["err"]!.GetValue<string>();
            }
            Assert.Contains("Failed to remove staged provision file", lockedErr);

            var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Invoke-GuestProvision",
                $"$okOut = @(Invoke-GuestProvision -Path '{Q(okFile)}' -Kind 'ps1'); " +
                $"$okDeleted = -not (Test-Path -LiteralPath '{Q(okFile)}'); " +
                "$exitErr = ''; " +
                $"try {{ $null = Invoke-GuestProvision -Path '{Q(exitFailFile)}' -Kind 'ps1' }} catch {{ $exitErr = $_.Exception.Message }}; " +
                $"$exitDeleted = -not (Test-Path -LiteralPath '{Q(exitFailFile)}'); " +
                "$throwErr = ''; " +
                $"try {{ $null = Invoke-GuestProvision -Path '{Q(throwFailFile)}' -Kind 'ps1' }} catch {{ $throwErr = $_.Exception.Message }}; " +
                $"$throwDeleted = -not (Test-Path -LiteralPath '{Q(throwFailFile)}'); " +
                "$missingErr = ''; " +
                $"try {{ $null = Invoke-GuestProvision -Path '{Q(Path.Combine(dir, "missing.ps1"))}' -Kind 'ps1' }} catch {{ $missingErr = $_.Exception.Message }}; " +
                "@{ okOut = $okOut; okDeleted = $okDeleted; exitErr = $exitErr; exitDeleted = $exitDeleted; throwErr = $throwErr; throwDeleted = $throwDeleted; missingErr = $missingErr } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

            Assert.Contains("real-ps1-ran", res["okOut"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.True(res["okDeleted"]!.GetValue<bool>());
            Assert.Contains("exit code 5", res["exitErr"]!.GetValue<string>());
            Assert.True(res["exitDeleted"]!.GetValue<bool>());
            Assert.Contains("exit code 1", res["throwErr"]!.GetValue<string>());
            Assert.True(res["throwDeleted"]!.GetValue<bool>());
            Assert.Contains("not found", res["missingErr"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ResolveWingetExeCoversCommandAliasAppxVersionSortAndRegistration()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-winget-resolve-").FullName;
        var emptyEnv = Path.Combine(dir, "empty");
        var localApp = Path.Combine(dir, "localapp");
        var aliasDir = Path.Combine(localApp, "Microsoft", "WindowsApps");
        var pkgOld = Path.Combine(dir, "pkg-1.9");
        var pkgNew = Path.Combine(dir, "pkg-1.24");
        var pkgManifestOnly = Path.Combine(dir, "pkg-manifest");
        Directory.CreateDirectory(emptyEnv);
        Directory.CreateDirectory(aliasDir);
        Directory.CreateDirectory(pkgOld);
        Directory.CreateDirectory(pkgNew);
        Directory.CreateDirectory(pkgManifestOnly);
        try
        {
            var aliasExe = Path.Combine(aliasDir, "winget.exe");
            var oldExe = Path.Combine(pkgOld, "winget.exe");
            var newExe = Path.Combine(pkgNew, "winget.exe");
            var manifestXml = Path.Combine(pkgManifestOnly, "AppxManifest.xml");
            var manifestExe = Path.Combine(pkgManifestOnly, "winget.exe");
            File.WriteAllText(aliasExe, "stub");
            File.WriteAllText(oldExe, "old");
            File.WriteAllText(newExe, "new");
            File.WriteAllText(manifestXml, "<Package />");
            File.WriteAllText(manifestExe, "manifest");

            static string Q(string s) => s.Replace("'", "''");
            var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Resolve-WingetExe",
                // 1. Get-Command returning an ApplicationInfo-like object with .Source
                "function Get-Command { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = 'winget.exe'; Source = 'C:\\bin\\winget.exe' } }; " +
                "$fromCmd = Resolve-WingetExe; " +
                // 2. LOCALAPPDATA alias fallback
                "function Get-Command { [CmdletBinding()] param([string]$Name) $null }; " +
                $"$env:LOCALAPPDATA = '{Q(localApp)}'; " +
                "$fromAlias = Resolve-WingetExe; " +
                // 3. Get-AppxPackage -AllUsers version sort (1.24.0.0 > 1.9.0.0) + RegisterByFamilyName + InstallLocation fallback
                $"$env:LOCALAPPDATA = '{Q(emptyEnv)}'; " +
                "$script:regFamily = $null; $script:regManifest = $null; " +
                "function Get-AppxPackage { [CmdletBinding()] param([switch]$AllUsers, [string]$Name) @( " +
                $"  [pscustomobject]@{{ Version = '1.9.0.0'; PackageFamilyName = 'Old_fam'; InstallLocation = '{Q(pkgOld)}' }}, " +
                $"  [pscustomobject]@{{ Version = '1.24.0.0'; PackageFamilyName = 'Microsoft.DesktopAppInstaller_8wekyb3d8bbwe'; InstallLocation = '{Q(pkgNew)}' }} " +
                ") }; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Register, [switch]$DisableDevelopmentMode) if ($RegisterByFamilyName) { $script:regFamily = $MainPackage }; if ($Register) { $script:regManifest = $Register } }; " +
                "$fromPkg = Resolve-WingetExe; " +
                // 4. AppxManifest.xml fallback when PackageFamilyName is empty
                $"function Get-AppxPackage {{ [CmdletBinding()] param([switch]$AllUsers, [string]$Name) @([pscustomobject]@{{ Version = '1.25.0.0'; PackageFamilyName = ''; InstallLocation = '{Q(pkgManifestOnly)}' }}) }}; " +
                "$fromManifest = Resolve-WingetExe; " +
                // 5. Absent everywhere (e.g. LTSC)
                "function Get-AppxPackage { [CmdletBinding()] param([switch]$AllUsers, [string]$Name) $null }; " +
                "$absent = Resolve-WingetExe; " +
                "@{ fromCmd = $fromCmd; fromAlias = $fromAlias; fromPkg = $fromPkg; regFamily = $script:regFamily; fromManifest = $fromManifest; regManifest = $script:regManifest; absentIsNull = ($null -eq $absent) } | ConvertTo-Json -Compress"))!.AsObject();

            Assert.Equal(@"C:\bin\winget.exe", res["fromCmd"]!.GetValue<string>());
            Assert.Equal(aliasExe, res["fromAlias"]!.GetValue<string>());
            Assert.Equal(newExe, res["fromPkg"]!.GetValue<string>());
            Assert.Equal("Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", res["regFamily"]!.GetValue<string>());
            Assert.Equal(manifestExe, res["fromManifest"]!.GetValue<string>());
            Assert.Equal(manifestXml, res["regManifest"]!.GetValue<string>());
            Assert.True(res["absentIsNull"]!.GetValue<bool>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void InvokeGuestProvisionRunsWingetConfigureHandlesMissingWingetAndCleansUp()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-guest-wg-").FullName;
        try
        {
            var okFile = Path.Combine(dir, "provision.dsc.yaml");
            var failFile = Path.Combine(dir, "fail.winget");
            var missingWgFile = Path.Combine(dir, "missing-winget.yaml");
            File.WriteAllText(okFile, "properties: {}");
            File.WriteAllText(failFile, "properties: {}");
            File.WriteAllText(missingWgFile, "properties: {}");

            static string Q(string s) => s.Replace("'", "''");
            var res = JsonNode.Parse(Ps.Run("build-image.ps1", new[] { "Resolve-WingetExe", "Invoke-GuestProvision" },
                "$script:wgArgs = @(); " +
                "function Resolve-WingetExe { 'winget.exe' }; " +
                "function winget.exe { $script:wgArgs = @($args); Write-Output 'configured'; $global:LASTEXITCODE = 0 }; " +
                $"$okOut = @(Invoke-GuestProvision -Path '{Q(okFile)}' -Kind 'winget'); " +
                $"$okDeleted = -not (Test-Path -LiteralPath '{Q(okFile)}'); " +
                "function winget.exe { $global:LASTEXITCODE = 2 }; " +
                "$failErr = ''; " +
                $"try {{ $null = Invoke-GuestProvision -Path '{Q(failFile)}' -Kind 'winget' }} catch {{ $failErr = $_.Exception.Message }}; " +
                $"$failDeleted = -not (Test-Path -LiteralPath '{Q(failFile)}'); " +
                "function Resolve-WingetExe { $null }; " +
                "$missingErr = ''; " +
                $"try {{ $null = Invoke-GuestProvision -Path '{Q(missingWgFile)}' -Kind 'winget' }} catch {{ $missingErr = $_.Exception.Message }}; " +
                $"$missingDeleted = -not (Test-Path -LiteralPath '{Q(missingWgFile)}'); " +
                "@{ wgArgs = $script:wgArgs; okOut = $okOut; okDeleted = $okDeleted; failErr = $failErr; failDeleted = $failDeleted; missingErr = $missingErr; missingDeleted = $missingDeleted } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

            Assert.Equal(new[] { "configure", "-f", okFile, "--accept-configuration-agreements", "--disable-interactivity" },
                res["wgArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Contains("configured", res["okOut"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.True(res["okDeleted"]!.GetValue<bool>());
            Assert.Contains("exit code 2", res["failErr"]!.GetValue<string>());
            Assert.True(res["failDeleted"]!.GetValue<bool>());
            Assert.Contains("winget.exe", res["missingErr"]!.GetValue<string>());
            Assert.True(res["missingDeleted"]!.GetValue<bool>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void InvokeBuildVmProvisionRehydratesScriptBlockAndCleanupHandlesAllVmStates()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-build-cleanup-").FullName;
        var guestAdmin = Path.Combine(dir, "guest-admin");
        Directory.CreateDirectory(guestAdmin);
        var hostProvision = Path.Combine(dir, "provision.ps1");
        var failedDisk = Path.Combine(dir, "failed.vhdx");
        var keptDisk = Path.Combine(dir, "kept.vhdx");
        var orphanDisk = Path.Combine(dir, "orphan.vhdx");
        try
        {
            File.WriteAllText(hostProvision, "Write-Output 'rehydrated-ok'");
            File.WriteAllText(failedDisk, "half-built");
            File.SetAttributes(failedDisk, FileAttributes.ReadOnly);
            File.WriteAllText(keptDisk, "good-image");
            File.WriteAllText(orphanDisk, "orphan-disk");

            static string Q(string s) => s.Replace("'", "''");
            var res = JsonNode.Parse(Ps.Run("build-image.ps1", new[] { "Say", "Resolve-WingetExe", "Invoke-GuestProvision", "Invoke-BuildVmProvision", "Remove-BuildVmAndDisk" },
                // Execute the actual Invoke-Command ScriptBlock with ArgumentList to verify rehydration, byte write, real ps1 run, and deletion.
                "function Invoke-Command { [CmdletBinding()] param([string]$VMName, [pscredential]$Credential, [object[]]$ArgumentList, [scriptblock]$ScriptBlock) & $ScriptBlock @ArgumentList }; " +
                "$cred = New-Object PSCredential('vmlab-admin', (ConvertTo-SecureString 'pw' -AsPlainText -Force)); " +
                $"$info = [pscustomobject]@{{ Path = '{Q(hostProvision)}'; Extension = '.ps1'; Kind = 'ps1' }}; " +
                $"$provOut = @(Invoke-BuildVmProvision 'vmlab-image-build-123456' $cred $info 'clean-retail.ps1' '{Q(guestAdmin)}'); " +
                $"$stagedLeft = Test-Path -LiteralPath '{Q(Path.Combine(guestAdmin, "provision.ps1"))}'; " +
                // Test Remove-BuildVmAndDisk for Running (Stop + Remove + DeleteDisk), Off (Remove only + keep disk), and Missing VM (still deletes disk).
                "$script:stopped = 0; $script:removed = 0; $script:vmState = 'Running'; " +
                "function Get-VM { [CmdletBinding()] param([guid]$Id) if ($null -eq $script:vmState) { return $null }; [pscustomobject]@{ Id = $Id; State = $script:vmState } }; " +
                "function Stop-VM { [CmdletBinding()] param($VM, [switch]$TurnOff, [switch]$Force) if ($TurnOff -and $Force) { $script:stopped++ } }; " +
                "function Remove-VM { [CmdletBinding()] param($VM, [switch]$Force) if ($Force) { $script:removed++ } }; " +
                $"Remove-BuildVmAndDisk ([guid]::NewGuid()) '{Q(failedDisk)}' $true; " +
                "$script:vmState = 'Off'; " +
                $"Remove-BuildVmAndDisk ([guid]::NewGuid()) '{Q(keptDisk)}' $false; " +
                "$script:vmState = $null; " +
                $"Remove-BuildVmAndDisk ([guid]::NewGuid()) '{Q(orphanDisk)}' $true; " +
                $"@{{ provOut = $provOut; stagedLeft = $stagedLeft; stopped = $script:stopped; removed = $script:removed; failedDiskExists = (Test-Path -LiteralPath '{Q(failedDisk)}'); keptDiskExists = (Test-Path -LiteralPath '{Q(keptDisk)}'); orphanDiskExists = (Test-Path -LiteralPath '{Q(orphanDisk)}') }} | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

            var provOut = res["provOut"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
            Assert.Contains(provOut, s => s.Contains("Provisioning image with clean-retail.ps1"));
            Assert.Contains("rehydrated-ok", provOut);
            Assert.False(res["stagedLeft"]!.GetValue<bool>());
            Assert.Equal(1, res["stopped"]!.GetValue<int>());
            Assert.Equal(2, res["removed"]!.GetValue<int>());
            Assert.False(res["failedDiskExists"]!.GetValue<bool>());
            Assert.True(res["keptDiskExists"]!.GetValue<bool>());
            Assert.False(res["orphanDiskExists"]!.GetValue<bool>());
        }
        finally
        {
            if (File.Exists(failedDisk)) File.SetAttributes(failedDisk, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void BuildImageUsesMountIsoImageWithReadOnlyIsoFlags()
    {
        var path = Path.Combine(Ps.Scripts, "build-image.ps1").Replace("'", "''");
        var res = JsonNode.Parse(Ps.RunCode(
            $"$errs = $null; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$errs); " +
            "$mountDef = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Mount-IsoImage' }, $true); " +
            "$cmds = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] }, $true)); " +
            "$helperCalls = @($cmds | Where-Object { $_.GetCommandName() -eq 'Mount-IsoImage' }); " +
            "$rawMounts = @($cmds | Where-Object { $_.GetCommandName() -eq 'Mount-DiskImage' }); " +
            "$mountInsideHelper = if ($mountDef) { $mountDef.Find({ param($a) $a -is [Management.Automation.Language.CommandAst] -and $a.GetCommandName() -eq 'Mount-DiskImage' }, $true) }; " +
            "@{ " +
            "  parseErrors = $errs.Count; " +
            "  helperCalls = $helperCalls.Count; " +
            "  rawMounts = $rawMounts.Count; " +
            "  rawMountInHelper = ($null -ne $mountInsideHelper); " +
            "  mountText = if ($mountInsideHelper) { $mountInsideHelper.Extent.Text } else { '' } " +
            "} | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(0, res["parseErrors"]!.GetValue<int>());
        Assert.Equal(1, res["helperCalls"]!.GetValue<int>());
        Assert.Equal(1, res["rawMounts"]!.GetValue<int>());
        Assert.True(res["rawMountInHelper"]!.GetValue<bool>());
        var mountText = res["mountText"]!.GetValue<string>();
        Assert.Contains("-StorageType ISO", mountText);
        Assert.Contains("-Access ReadOnly", mountText);
        Assert.Contains("-PassThru", mountText);
    }

    [Fact]
    public void MountIsoImageRetriesTransientTimeoutAndSharingViolationThenSucceeds()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Mount-IsoImage",
            "$script:attempts = 0; $script:dismounts = 0; $script:sleeps = [System.Collections.Generic.List[int]]::new(); " +
            "$script:logs = [System.Collections.Generic.List[string]]::new(); $script:mountFlags = ''; " +
            "function Say($m) { $script:logs.Add($m) }; " +
            "function Start-Sleep { [CmdletBinding()] param([int]$Seconds, [int]$Milliseconds) if ($PSBoundParameters.ContainsKey('Seconds')) { $script:sleeps.Add($Seconds) } }; " +
            "function Get-DiskImage { [CmdletBinding()] param([string]$ImagePath) [pscustomobject]@{ ImagePath = $ImagePath; Attached = $false } }; " +
            "function Dismount-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:dismounts++ }; " +
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { [pscustomobject]@{ DriveLetter = 'E' } } }; " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) " +
            "  $script:attempts++; $script:mountFlags = \"$StorageType|$Access|$($PassThru.IsPresent)\"; " +
            "  if ($script:attempts -eq 1) { " +
            "    $ex = New-Object System.Exception 'The semaphore timeout period has expired.'; " +
            "    $PSCmdlet.ThrowTerminatingError((New-Object System.Management.Automation.ErrorRecord $ex, 'HRESULT 0x80070079,Mount-DiskImage', ([System.Management.Automation.ErrorCategory]::OperationTimeout), $ImagePath)) " +
            "  }; " +
            "  if ($script:attempts -eq 2) { " +
            "    $ex = New-Object System.Exception 'The process cannot access the file because it is being used by another process. (0x80070020)'; " +
            "    $PSCmdlet.ThrowTerminatingError((New-Object System.Management.Automation.ErrorRecord $ex, 'HRESULT 0x80070020,Mount-DiskImage', ([System.Management.Automation.ErrorCategory]::ResourceUnavailable), $ImagePath)) " +
            "  }; " +
            "  [pscustomobject]@{ ImagePath = $ImagePath; Attached = $true } " +
            "}; " +
            "$dl = Mount-IsoImage -ImagePath 'C:\\test.iso'; " +
            "@{ dl = $dl; dlType = $dl.GetType().Name; attempts = $script:attempts; dismounts = $script:dismounts; sleeps = $script:sleeps; logs = $script:logs; flags = $script:mountFlags } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal("E", res["dl"]!.GetValue<string>());
        Assert.Equal("String", res["dlType"]!.GetValue<string>());
        Assert.Equal("ISO|ReadOnly|True", res["flags"]!.GetValue<string>());
        Assert.Equal(3, res["attempts"]!.GetValue<int>());
        Assert.Equal(2, res["dismounts"]!.GetValue<int>());
        Assert.Equal(new[] { 3, 6 }, res["sleeps"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.Equal(2, res["logs"]!.AsArray().Count);
    }

    [Fact]
    public void MountIsoImageRecoversImmediatelyWhenAlreadyAttachedWithDriveLetter()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Mount-IsoImage",
            "$script:attempts = 0; $script:dismounts = 0; $script:sleeps = 0; $script:logs = [System.Collections.Generic.List[string]]::new(); " +
            "function Say($m) { $script:logs.Add($m) }; " +
            "function Start-Sleep { [CmdletBinding()] param([int]$Seconds, [int]$Milliseconds) $script:sleeps++ }; " +
            "function Dismount-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:dismounts++ }; " +
            "function Get-DiskImage { [CmdletBinding()] param([string]$ImagePath) [pscustomobject]@{ ImagePath = $ImagePath; Attached = $true } }; " +
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { [pscustomobject]@{ DriveLetter = 'G' } } }; " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) " +
            "  $script:attempts++; " +
            "  $ex = New-Object System.Exception 'The semaphore timeout period has expired.'; " +
            "  $PSCmdlet.ThrowTerminatingError((New-Object System.Management.Automation.ErrorRecord $ex, 'HRESULT 0x80070079,Mount-DiskImage', ([System.Management.Automation.ErrorCategory]::OperationTimeout), $ImagePath)) " +
            "}; " +
            "$dl = Mount-IsoImage -ImagePath 'C:\\test.iso'; " +
            "@{ dl = $dl; attempts = $script:attempts; dismounts = $script:dismounts; sleeps = $script:sleeps; logs = $script:logs } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal("G", res["dl"]!.GetValue<string>());
        Assert.Equal(1, res["attempts"]!.GetValue<int>());
        Assert.Equal(0, res["dismounts"]!.GetValue<int>());
        Assert.Equal(0, res["sleeps"]!.GetValue<int>());
        Assert.Contains(res["logs"]!.AsArray().Select(n => n!.GetValue<string>()), s => s.Contains("G:"));
    }

    [Fact]
    public void MountIsoImageWaitsForDelayedDriveLetter()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Mount-IsoImage",
            "$script:volPolls = 0; $script:msSleeps = [System.Collections.Generic.List[int]]::new(); $script:dismounts = 0; " +
            "function Say($m) { }; " +
            "function Start-Sleep { [CmdletBinding()] param([int]$Seconds, [int]$Milliseconds) if ($PSBoundParameters.ContainsKey('Milliseconds')) { $script:msSleeps.Add($Milliseconds) } }; " +
            "function Dismount-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:dismounts++ }; " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) [pscustomobject]@{ ImagePath = $ImagePath; Attached = $true } }; " +
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { $script:volPolls++; if ($script:volPolls -lt 3) { return $null }; [pscustomobject]@{ DriveLetter = 'H' } } }; " +
            "$dl = Mount-IsoImage -ImagePath 'C:\\test.iso'; " +
            "@{ dl = $dl; volPolls = $script:volPolls; msSleeps = $script:msSleeps; dismounts = $script:dismounts } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal("H", res["dl"]!.GetValue<string>());
        Assert.Equal(3, res["volPolls"]!.GetValue<int>());
        Assert.Equal(new[] { 500, 500 }, res["msSleeps"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.Equal(0, res["dismounts"]!.GetValue<int>());
    }

    [Fact]
    public void MountIsoImageExhaustsRetriesWithActionableTimeoutErrorAndFailsFastOnNonTransientError()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Mount-IsoImage",
            "$script:attempts = 0; $script:dismounts = 0; $script:sleeps = [System.Collections.Generic.List[int]]::new(); " +
            "function Say($m) { }; " +
            "function Start-Sleep { [CmdletBinding()] param([int]$Seconds, [int]$Milliseconds) if ($PSBoundParameters.ContainsKey('Seconds')) { $script:sleeps.Add($Seconds) } }; " +
            "function Get-DiskImage { [CmdletBinding()] param([string]$ImagePath) [pscustomobject]@{ ImagePath = $ImagePath; Attached = $false } }; " +
            "function Dismount-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:dismounts++ }; " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) " +
            "  $script:attempts++; " +
            "  $ex = New-Object System.Exception 'The semaphore timeout period has expired.'; " +
            "  $PSCmdlet.ThrowTerminatingError((New-Object System.Management.Automation.ErrorRecord $ex, 'HRESULT 0x80070079,Mount-DiskImage', ([System.Management.Automation.ErrorCategory]::OperationTimeout), $ImagePath)) " +
            "}; " +
            "$timeoutErr = ''; " +
            "try { $null = Mount-IsoImage -ImagePath 'C:\\test.iso' } catch { $timeoutErr = $_.Exception.Message }; " +
            "$timeoutAttempts = $script:attempts; $timeoutDismounts = $script:dismounts; $timeoutSleeps = @($script:sleeps); " +
            // Non-transient error must fail fast on attempt 1 without dismount or sleep.
            "$script:attempts = 0; $script:dismounts = 0; $script:sleeps.Clear(); " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) " +
            "  $script:attempts++; " +
            "  $ex = New-Object System.Exception 'Access is denied.'; " +
            "  $PSCmdlet.ThrowTerminatingError((New-Object System.Management.Automation.ErrorRecord $ex, 'HRESULT 0x80070005,Mount-DiskImage', ([System.Management.Automation.ErrorCategory]::PermissionDenied), $ImagePath)) " +
            "}; " +
            "$fatalErr = ''; " +
            "try { $null = Mount-IsoImage -ImagePath 'C:\\test.iso' } catch { $fatalErr = $_.Exception.Message }; " +
            "@{ timeoutErr = $timeoutErr; timeoutAttempts = $timeoutAttempts; timeoutDismounts = $timeoutDismounts; timeoutSleeps = $timeoutSleeps; fatalErr = $fatalErr; fatalAttempts = $script:attempts; fatalDismounts = $script:dismounts; fatalSleeps = @($script:sleeps) } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal(3, res["timeoutAttempts"]!.GetValue<int>());
        Assert.Equal(3, res["timeoutDismounts"]!.GetValue<int>());
        Assert.Equal(new[] { 3, 6 }, res["timeoutSleeps"]!.AsArray().Select(n => n!.GetValue<int>()));
        var timeoutErr = res["timeoutErr"]!.GetValue<string>();
        Assert.Contains("0x80070079", timeoutErr);
        Assert.Contains("Antivirus", timeoutErr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--eval", timeoutErr);

        Assert.Equal(1, res["fatalAttempts"]!.GetValue<int>());
        Assert.Equal(0, res["fatalDismounts"]!.GetValue<int>());
        Assert.Empty(res["fatalSleeps"]!.AsArray());
        Assert.Contains("Access is denied", res["fatalErr"]!.GetValue<string>());
    }
}
