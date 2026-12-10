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
}
