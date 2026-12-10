using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

// Focused tests for Issue #15: best-effort guest service/shell trimming and C:\vmlab Defender exclusion in build-image.ps1.
public class BuildImage
{
    static string OptimizeGuestSnippet()
    {
        var path = Path.Combine(Ps.Scripts, "build-image.ps1").Replace("'", "''");
        return $"$ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$null); " +
               "$fn = $ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Optimize-VmlabGuest' }, $true); " +
               "if (-not $fn) { throw 'Optimize-VmlabGuest not found' }; " +
               ". ([scriptblock]::Create($fn.Extent.Text)); ";
    }

    [Fact]
    public void BuildImageInvokesOptimizeVmlabGuestAndPreservesSafetyInvariants()
    {
        var path = Path.Combine(Ps.Scripts, "build-image.ps1");
        var escaped = path.Replace("'", "''");
        Assert.Equal("0", Ps.RunCode($"$errs = $null; $null = [Management.Automation.Language.Parser]::ParseFile('{escaped}', [ref]$null, [ref]$errs); $errs.Count"));

        var text = File.ReadAllText(path);

        // Optimize-VmlabGuest is defined and called inside the finalization Invoke-Command block before Stop-VM.
        var invokeIdx = text.IndexOf("Invoke-Command -VMName $vm -Credential $cred -ScriptBlock {", StringComparison.Ordinal);
        var callIdx = text.IndexOf("  Optimize-VmlabGuest", StringComparison.Ordinal);
        var stopIdx = text.IndexOf("Stop-VM $vm -Force", StringComparison.Ordinal);
        Assert.True(invokeIdx >= 0 && callIdx > invokeIdx && stopIdx > callIdx, "Optimize-VmlabGuest must run inside first-boot finalization before Stop-VM.");

        // Tamper Protection blocks disabling Defender real-time protection; never attempt it.
        Assert.DoesNotContain("DisableRealtimeMonitoring", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Set-MpPreference", text, StringComparison.OrdinalIgnoreCase);

        // Inbox AppX packages, MSIX services, and Developer Mode must stay intact.
        Assert.DoesNotContain("Remove-AppxPackage", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Remove-AppxProvisionedPackage", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AllowDevelopmentWithoutDevLicense", text, StringComparison.Ordinal);
    }

    [Fact]
    public void OptimizeVmlabGuestAppliesServicesPoliciesOneDriveAndDefenderExclusion()
    {
        var res = JsonNode.Parse(Ps.RunCode(
            "$ErrorActionPreference = 'Stop'; " + OptimizeGuestSnippet() +
            "$script:disabled = [System.Collections.Generic.List[string]]::new(); " +
            "$script:stopped = [System.Collections.Generic.List[string]]::new(); " +
            "$script:createdKeys = [System.Collections.Generic.List[string]]::new(); " +
            "$script:existingKeys = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase); " +
            "$script:props = [System.Collections.Generic.List[object]]::new(); " +
            "$script:hkcuRemoved = [System.Collections.Generic.List[string]]::new(); " +
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "$script:exclusions = [System.Collections.Generic.List[string]]::new(); " +
            "function Get-Service { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name } }; " +
            "function Set-Service { [CmdletBinding()] param([string]$Name, [string]$StartupType) if ($StartupType -eq 'Disabled') { $script:disabled.Add($Name) } }; " +
            "function Stop-Service { [CmdletBinding()] param([string]$Name, [switch]$Force) if ($Force) { $script:stopped.Add($Name) } }; " +
            "function Test-Path { [CmdletBinding()] param([string]$LiteralPath) if ($LiteralPath -eq 'C:\\Users\\Default\\NTUSER.DAT') { return $true }; return $script:existingKeys.Contains($LiteralPath) }; " +
            "function New-Item { [CmdletBinding()] param([string]$Path, [switch]$Force) $script:createdKeys.Add($Path); $null = $script:existingKeys.Add($Path) }; " +
            "function New-ItemProperty { [CmdletBinding()] param([string]$Path, [string]$Name, $Value, [string]$PropertyType, [switch]$Force) $script:props.Add(@{ path = $Path; name = $Name; value = $Value; type = $PropertyType }) }; " +
            "function Remove-ItemProperty { [CmdletBinding()] param([string]$Path, [string]$Name, [switch]$Force) $script:hkcuRemoved.Add(\"$Path|$Name\") }; " +
            "function reg { $script:regCalls.Add(($args -join ' ')); $global:LASTEXITCODE = 0 }; " +
            "function Add-MpPreference { [CmdletBinding()] param([string]$ExclusionPath) $script:exclusions.Add($ExclusionPath) }; " +
            "Optimize-VmlabGuest; " +
            "@{ disabled = $script:disabled; stopped = $script:stopped; createdKeys = $script:createdKeys; props = $script:props; hkcuRemoved = $script:hkcuRemoved; regCalls = $script:regCalls; exclusions = $script:exclusions } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        var expectedServices = new[] { "WSearch", "SysMain", "DiagTrack", "UsoSvc" };
        Assert.Equal(expectedServices, res["disabled"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(expectedServices, res["stopped"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Existing policy key (Windows Search) must only be created once so New-Item -Force never wipes sibling values.
        var createdKeys = res["createdKeys"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(new[]
        {
            @"HKLM:\SOFTWARE\Policies\Microsoft\Dsh",
            @"HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR",
            @"HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search"
        }, createdKeys);

        var props = res["props"]!.AsArray().Select(n =>
            (n!["path"]!.GetValue<string>(), n["name"]!.GetValue<string>(), n["value"]!.GetValue<int>(), n["type"]!.GetValue<string>())).ToArray();
        Assert.Equal(new[]
        {
            (@"HKLM:\SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0, "DWord"),
            (@"HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0, "DWord"),
            (@"HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search", "DisableWebSearch", 1, "DWord"),
            (@"HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb", 0, "DWord")
        }, props);

        Assert.Equal(new[]
        {
            @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Run|OneDriveSetup",
            @"HKCU:\Software\Microsoft\Windows\CurrentVersion\Run|OneDrive"
        }, res["hkcuRemoved"]!.AsArray().Select(n => n!.GetValue<string>()));

        Assert.Equal(new[]
        {
            @"load HKU\VMLAB_DEF C:\Users\Default\NTUSER.DAT",
            @"delete HKU\VMLAB_DEF\Software\Microsoft\Windows\CurrentVersion\Run /v OneDriveSetup /f",
            @"delete HKU\VMLAB_DEF\Software\Microsoft\Windows\CurrentVersion\Run /v OneDrive /f",
            @"unload HKU\VMLAB_DEF"
        }, res["regCalls"]!.AsArray().Select(n => n!.GetValue<string>()));

        Assert.Equal(new[] { @"C:\vmlab" }, res["exclusions"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void OptimizeVmlabGuestIsBestEffortWhenServicesOrCmdletsFail()
    {
        var res = JsonNode.Parse(Ps.RunCode(
            "$ErrorActionPreference = 'Stop'; " + OptimizeGuestSnippet() +
            "$script:disabled = [System.Collections.Generic.List[string]]::new(); " +
            "$script:stopped = [System.Collections.Generic.List[string]]::new(); " +
            "$script:props = [System.Collections.Generic.List[string]]::new(); " +
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "$script:defenderTried = $false; " +
            // Simulate LTSC/restricted OS: WSearch & SysMain missing, DiagTrack Stop fails, UsoSvc Set fails.
            "function Get-Service { [CmdletBinding()] param([string]$Name) if ($Name -in 'WSearch', 'SysMain') { return $null }; [pscustomobject]@{ Name = $Name } }; " +
            "function Set-Service { [CmdletBinding()] param([string]$Name, [string]$StartupType) if ($Name -eq 'UsoSvc') { throw 'access denied' }; $script:disabled.Add($Name) }; " +
            "function Stop-Service { [CmdletBinding()] param([string]$Name, [switch]$Force) if ($Name -eq 'DiagTrack') { throw 'cannot stop' }; $script:stopped.Add($Name) }; " +
            "function Test-Path { [CmdletBinding()] param([string]$LiteralPath) return ($LiteralPath -eq 'C:\\Users\\Default\\NTUSER.DAT') }; " +
            "function New-Item { [CmdletBinding()] param([string]$Path, [switch]$Force) if ($Path -like '*Dsh') { throw 'policy write denied' } }; " +
            "function New-ItemProperty { [CmdletBinding()] param([string]$Path, [string]$Name, $Value, [string]$PropertyType, [switch]$Force) $script:props.Add($Name) }; " +
            "function Remove-ItemProperty { [CmdletBinding()] param([string]$Path, [string]$Name, [switch]$Force) throw 'value not found' }; " +
            "function reg { $cmd = ($args -join ' '); $script:regCalls.Add($cmd); if ($cmd -like '*OneDriveSetup*') { $global:LASTEXITCODE = 1 } else { $global:LASTEXITCODE = 0 } }; " +
            "function Add-MpPreference { [CmdletBinding()] param([string]$ExclusionPath) $script:defenderTried = $true; throw 'defender unavailable' }; " +
            "Optimize-VmlabGuest; " +
            "@{ disabled = $script:disabled; stopped = $script:stopped; props = $script:props; regCalls = $script:regCalls; defenderTried = $script:defenderTried } | ConvertTo-Json -Compress"))!.AsObject();

        // Missing services are skipped; DiagTrack still gets disabled even if Stop throws; UsoSvc still gets Stop tried even if Set throws.
        Assert.Equal(new[] { "DiagTrack" }, res["disabled"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "UsoSvc" }, res["stopped"]!.AsArray().Select(n => n!.GetValue<string>()));

        // A failing policy key does not stop remaining policies from being applied.
        Assert.Equal(new[] { "AllowGameDVR", "DisableWebSearch", "ConnectedSearchUseWeb" }, res["props"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Even when OneDriveSetup is absent in Default NTUSER.DAT, OneDrive is still checked and the hive is still unloaded.
        var regCalls = res["regCalls"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Contains(regCalls, c => c.Contains("OneDrive /f", StringComparison.Ordinal));
        Assert.Equal(@"unload HKU\VMLAB_DEF", regCalls[^1]);
        Assert.True(res["defenderTried"]!.GetValue<bool>());
    }

    [Fact]
    public void OptimizeVmlabGuestSkipsUnloadWhenDefaultHiveLoadFails()
    {
        var res = JsonNode.Parse(Ps.RunCode(
            "$ErrorActionPreference = 'Stop'; " + OptimizeGuestSnippet() +
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "$script:exclusions = [System.Collections.Generic.List[string]]::new(); " +
            "function Get-Service { [CmdletBinding()] param([string]$Name) $null }; " +
            "function Test-Path { [CmdletBinding()] param([string]$LiteralPath) return ($LiteralPath -eq 'C:\\Users\\Default\\NTUSER.DAT') }; " +
            "function New-Item { [CmdletBinding()] param([string]$Path, [switch]$Force) }; " +
            "function New-ItemProperty { [CmdletBinding()] param([string]$Path, [string]$Name, $Value, [string]$PropertyType, [switch]$Force) }; " +
            "function Remove-ItemProperty { [CmdletBinding()] param([string]$Path, [string]$Name, [switch]$Force) }; " +
            "function reg { $script:regCalls.Add(($args -join ' ')); $global:LASTEXITCODE = 1 }; " +
            "function Add-MpPreference { [CmdletBinding()] param([string]$ExclusionPath) $script:exclusions.Add($ExclusionPath) }; " +
            "Optimize-VmlabGuest; " +
            "@{ regCalls = $script:regCalls; exclusions = $script:exclusions } | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(new[] { @"load HKU\VMLAB_DEF C:\Users\Default\NTUSER.DAT" }, res["regCalls"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { @"C:\vmlab" }, res["exclusions"]!.AsArray().Select(n => n!.GetValue<string>()));
    }
}
