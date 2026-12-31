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
            "  keepsDevMode = $devMode; " +
            "  callsInvokeImageBcdboot = ($cmdNames -contains 'Invoke-ImageBcdboot'); " +
            "  hasNoReparseCheck = ($cmdNames -contains 'Assert-NoReparseUnderRoot'); " +
            "  acceptsLegacyVhd = ([IO.File]::ReadAllText('" + path + "').Contains('\\.vhdx?$')) " +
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
        // H2 + C3 + M2 guards: uses Invoke-ImageBcdboot helper, checks reparse points, rejects .vhd.
        Assert.True(res["callsInvokeImageBcdboot"]!.GetValue<bool>());
        Assert.True(res["hasNoReparseCheck"]!.GetValue<bool>());
        Assert.False(res["acceptsLegacyVhd"]!.GetValue<bool>());
    }

    [Fact]
    public void AssertNoReparseUnderRootAllowsNormalTreeRejectsJunctionsAndHasValidWofStructLayout()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-reparse-img-").FullName;
        var outside = Directory.CreateTempSubdirectory("vmlab-reparse-out-").FullName;
        var junc = Path.Combine(dir, "vmlab");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "Windows", "Panther"));
            var normalFile = Path.Combine(dir, "Windows", "Panther", "unattend.xml");
            File.WriteAllText(normalFile, "<xml/>");
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junc}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false })!)
            {
                p.WaitForExit();
                Assert.Equal(0, p.ExitCode);
            }
            var qDir = dir.Replace("'", "''");
            var qNormal = normalFile.Replace("'", "''");
            var scriptPath = Path.Combine(Ps.Scripts, "build-image.ps1").Replace("'", "''");
            var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Assert-NoReparseUnderRoot",
                $"Assert-NoReparseUnderRoot '{qDir}' @('Windows\\Panther\\unattend.xml', 'NonExistent\\file.txt'); " +
                $"$err = try {{ Assert-NoReparseUnderRoot '{qDir}' @('vmlab\\guest-helper.ps1'); '' }} catch {{ $_.Exception.Message }}; " +
                // M3: Neither normal files nor directory junctions should trigger csc.exe / Add-Type compilation.
                "$compiledEarly = $null -ne ('VmlabReparseProbe' -as [type]); " +
                // H1: Compile the exact C# TypeDefinition embedded in Assert-NoReparseUnderRoot and verify Win32 Pack=4 layout.
                $"$fnText = [Management.Automation.Language.Parser]::ParseFile('{scriptPath}', [ref]$null, [ref]$null).Find({{ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq 'Assert-NoReparseUnderRoot' }}, $true).Extent.Text; " +
                "$m = [regex]::Match($fnText, '(?s)Add-Type -TypeDefinition @\"\\r?\\n(.*?)\\r?\\n\"@'); " +
                "if (-not $m.Success) { throw 'VmlabReparseProbe Add-Type block not found' }; " +
                "Add-Type -TypeDefinition $m.Groups[1].Value; " +
                "$t = [VmlabReparseProbe+WIN32_FIND_DATAW]; " +
                "$off = [Runtime.InteropServices.Marshal]::OffsetOf([type]$t, 'dwReserved0').ToInt32(); " +
                "$sz  = [Runtime.InteropServices.Marshal]::SizeOf([type]$t); " +
                $"$wofNormal = [VmlabReparseProbe]::IsCompactOsWofFile('{qNormal}'); " +
                "@{ ok = $true; err = $err; compiledEarly = $compiledEarly; offset = $off; size = $sz; wofNormal = $wofNormal } | ConvertTo-Json -Compress"))!.AsObject();
            Assert.True(res["ok"]!.GetValue<bool>());
            Assert.Contains("reparse point", res["err"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
            Assert.False(res["compiledEarly"]!.GetValue<bool>());
            Assert.Equal(36, res["offset"]!.GetValue<int>());
            Assert.Equal(592, res["size"]!.GetValue<int>());
            Assert.False(res["wofNormal"]!.GetValue<bool>());
        }
        finally
        {
            if (Directory.Exists(junc)) Directory.Delete(junc);
            Directory.Delete(dir, true);
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void InvokeImageBcdbootHandlesHostStderrFallbackAndErrorsUnderStopMode()
    {
        // H2 + M5 regression test: under PS 5.1 $ErrorActionPreference = 'Stop', native stderr from host bcdboot.exe
        // must NOT abort before -AllowImageFallback runs. Test all 4 branches with real native .cmd binaries.
        var dir = Directory.CreateTempSubdirectory("vmlab-bcd-").FullName;
        try
        {
            var hostOk = Path.Combine(dir, "host-ok.cmd");
            var hostFail = Path.Combine(dir, "host-fail.cmd");
            var imgOk = Path.Combine(dir, "img-ok.cmd");
            var imgFail = Path.Combine(dir, "img-fail.cmd");
            var imgRanMarker = Path.Combine(dir, "img-ran.txt");

            File.WriteAllText(hostOk, "@echo host-warn 1>&2\r\n@exit /b 0\r\n");
            File.WriteAllText(hostFail, "@echo Failure when attempting to copy boot files. 1>&2\r\n@exit /b 193\r\n");
            File.WriteAllText(imgOk, $"@echo ran>>\"{imgRanMarker}\"\r\n@exit /b 0\r\n");
            File.WriteAllText(imgFail, "@echo img-err 1>&2\r\n@exit /b 5\r\n");

            var qHostOk = hostOk.Replace("'", "''");
            var qHostFail = hostFail.Replace("'", "''");
            var qImgOk = imgOk.Replace("'", "''");
            var qImgFail = imgFail.Replace("'", "''");

            var res = JsonNode.Parse(Ps.Run("build-image.ps1", new[] { "Assert-NoReparseUnderRoot", "Invoke-ImageBcdboot" },
                "$ErrorActionPreference = 'Stop'; " +
                // 1) Host succeeds (with stderr) -> never invokes image bcdboot.
                $"Invoke-ImageBcdboot -WinDrive 'W' -EfiDrive 'S' -AllowImageFallback -HostBcd '{qHostOk}' -ImageBcd '{qImgOk}'; " +
                $"$ranOnHostOk = Test-Path -LiteralPath '{imgRanMarker.Replace("'", "''")}'; " +
                // 2) Host fails with stderr + exit 193 and AllowImageFallback is false -> throws host error, never runs image bcdboot.
                $"$noFbErr = try {{ Invoke-ImageBcdboot -WinDrive 'W' -EfiDrive 'S' -HostBcd '{qHostFail}' -ImageBcd '{qImgOk}'; '' }} catch {{ $_.Exception.Message }}; " +
                $"$ranOnNoFb = Test-Path -LiteralPath '{imgRanMarker.Replace("'", "''")}'; " +
                // 3) Host fails with stderr + exit 193 and AllowImageFallback is true -> falls through and succeeds via image bcdboot.
                $"Invoke-ImageBcdboot -WinDrive 'W' -EfiDrive 'S' -AllowImageFallback -HostBcd '{qHostFail}' -ImageBcd '{qImgOk}'; " +
                $"$ranOnFb = Test-Path -LiteralPath '{imgRanMarker.Replace("'", "''")}'; " +
                // 4) Both host and image fail -> throws combined diagnostic.
                $"$bothErr = try {{ Invoke-ImageBcdboot -WinDrive 'W' -EfiDrive 'S' -AllowImageFallback -HostBcd '{qHostFail}' -ImageBcd '{qImgFail}'; '' }} catch {{ $_.Exception.Message }}; " +
                "@{ ranOnHostOk = $ranOnHostOk; noFbErr = $noFbErr; ranOnNoFb = $ranOnNoFb; ranOnFb = $ranOnFb; bothErr = $bothErr } | ConvertTo-Json -Compress"))!.AsObject();

            Assert.False(res["ranOnHostOk"]!.GetValue<bool>());
            Assert.Contains("host bcdboot failed (193)", res["noFbErr"]!.GetValue<string>());
            Assert.False(res["ranOnNoFb"]!.GetValue<bool>());
            Assert.True(res["ranOnFb"]!.GetValue<bool>());
            Assert.Contains("image bcdboot failed (5)", res["bothErr"]!.GetValue<string>());
            Assert.Contains("after host bcdboot failed (193)", res["bothErr"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void DirectStagedVhdxInOutSamePathIsNotDeletedBeforeMount()
    {
        // C1 regression test: when ImageBuilder stages a .vhdx directly to $Out and invokes build-image.ps1
        // with -Image $vhdx -Out $vhdx, build-image.ps1 must keep $vhdx intact (clearing ReadOnly) instead of deleting it.
        var dir = Directory.CreateTempSubdirectory("vmlab-c1-vhdx-").FullName;
        try
        {
            var vhdx = Path.Combine(dir, ".staged.tmp.vhdx");
            var pwFile = Path.Combine(dir, "password.txt");
            File.WriteAllText(vhdx, "staged-vhdx-bytes");
            File.SetAttributes(vhdx, FileAttributes.ReadOnly);
            File.WriteAllText(pwFile, "Vm!TestPassword123");

            var scriptPath = Path.Combine(Ps.Scripts, "build-image.ps1").Replace("'", "''");
            var qVhdx = vhdx.Replace("'", "''");
            var qPw = pwFile.Replace("'", "''");
            var res = JsonNode.Parse(Ps.RunCode(
                "$global:probeMounted = ''; $global:probeExisted = $false; $global:probeContent = ''; " +
                "function Mount-VHD { param([string]$Path, [switch]$Passthru) " +
                "  $global:probeMounted = $Path; $global:probeExisted = Test-Path -LiteralPath $Path; " +
                "  if ($global:probeExisted) { $global:probeContent = [IO.File]::ReadAllText($Path) }; " +
                "  throw 'STOP_AFTER_MOUNT_PROBE' " +
                "}; " +
                $"$err = try {{ & '{scriptPath}' -Image '{qVhdx}' -Out '{qVhdx}' -PasswordFile '{qPw}' | Out-Null; '' }} catch {{ $_.Exception.Message }}; " +
                "@{ err = $err; mountedPath = $global:probeMounted; existedAtMount = $global:probeExisted; contentAtMount = $global:probeContent } | ConvertTo-Json -Compress"))!.AsObject();

            Assert.Equal("STOP_AFTER_MOUNT_PROBE", res["err"]!.GetValue<string>());
            Assert.True(res["existedAtMount"]!.GetValue<bool>());
            Assert.Equal("staged-vhdx-bytes", res["contentAtMount"]!.GetValue<string>());
            Assert.True(File.Exists(vhdx));
            Assert.False(File.GetAttributes(vhdx).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            foreach (var f in Directory.GetFiles(dir)) try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void OfflinePrepAppliesShellPoliciesAndCleansDefaultProfileOneDrive()
    {
        var policiesRes = JsonNode.Parse(Ps.Run("build-image.ps1", "Set-OfflineGuestPolicies",
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "function reg { $script:regCalls.Add(($args -join ' ')); $global:LASTEXITCODE = 0 }; " +
            "Set-OfflineGuestPolicies 'HKLM\\VMLAB_IMG' -RegExe 'reg'; " +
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
            "Set-OfflineGuestPolicies 'HKLM\\VMLAB_IMG' -RegExe 'reg'; " +
            "@{ count = $script:written.Count } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.Equal(3, partialPolicies["count"]!.GetValue<int>());

        var oneDriveRes = JsonNode.Parse(Ps.Run("build-image.ps1", new[] { "Invoke-RegUnload", "Remove-OfflineDefaultOneDrive" },
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "function Test-Path { [CmdletBinding()] param([string]$LiteralPath) return ($LiteralPath -eq 'X:\\Users\\Default\\NTUSER.DAT') }; " +
            "function reg { $script:regCalls.Add(($args -join ' ')); $global:LASTEXITCODE = 0 }; " +
            "Remove-OfflineDefaultOneDrive 'X:\\' -RegExe 'reg'; " +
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
            "Remove-OfflineDefaultOneDrive 'X:\\' -RegExe 'reg'; " +
            "@{ regCalls = $script:regCalls } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.Empty(missingRes["regCalls"]!.AsArray());

        // Failed reg load skips delete and unload cleanly.
        var loadFailRes = JsonNode.Parse(Ps.Run("build-image.ps1", new[] { "Invoke-RegUnload", "Remove-OfflineDefaultOneDrive" },
            "$script:regCalls = [System.Collections.Generic.List[string]]::new(); " +
            "function Test-Path { [CmdletBinding()] param([string]$LiteralPath) $true }; " +
            "function reg { $script:regCalls.Add(($args -join ' ')); $global:LASTEXITCODE = 1 }; " +
            "Remove-OfflineDefaultOneDrive 'X:\\' -RegExe 'reg'; " +
            "@{ regCalls = $script:regCalls } | ConvertTo-Json -Compress"))!.AsObject();
        Assert.Equal(new[] { @"load HKU\VMLAB_DEF X:\Users\Default\NTUSER.DAT" },
            loadFailRes["regCalls"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Transient reg unload failure recovers on the 3rd try with 2 retry sleeps; persistent failure stops after 10 tries.
        var retryRes = JsonNode.Parse(Ps.Run("build-image.ps1", "Invoke-RegUnload",
            "$script:attempts = 0; $script:sleeps = 0; " +
            "function Start-Sleep { param($Seconds) $script:sleeps++ }; " +
            "function reg { $script:attempts++; $global:LASTEXITCODE = if ($script:attempts -lt 3) { 1 } else { 0 } }; " +
            "$recovered = Invoke-RegUnload 'HKU\\VMLAB_DEF' -RegExe 'reg'; " +
            "$recAttempts = $script:attempts; $recSleeps = $script:sleeps; " +
            "$script:attempts = 0; $script:sleeps = 0; " +
            "function reg { $script:attempts++; $global:LASTEXITCODE = 1 }; " +
            "$exhausted = Invoke-RegUnload 'HKU\\VMLAB_DEF' -RegExe 'reg'; " +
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
            var res = JsonNode.Parse(Ps.Run("provision.ps1", "Resolve-ProvisionFile",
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
                var lockRes = JsonNode.Parse(Ps.Run("provision.ps1", "Invoke-GuestProvision",
                    "$err = ''; " +
                    $"try {{ $null = Invoke-GuestProvision -Path '{Q(lockedFile)}' -Kind 'ps1' }} catch {{ $err = $_.Exception.Message }}; " +
                    "@{ err = $err } | ConvertTo-Json -Compress"))!.AsObject();
                lockedErr = lockRes["err"]!.GetValue<string>();
            }
            Assert.Contains("Failed to remove staged provision file", lockedErr);

            var res = JsonNode.Parse(Ps.Run("provision.ps1", "Invoke-GuestProvision",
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
            var res = JsonNode.Parse(Ps.Run("provision.ps1", "Resolve-WingetExe",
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
    public void EnsureWingetSourceHandlesRegisteredStagedDownloadAndCleanup()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-wg-src-").FullName;
        try
        {
            const string msPublisher = "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US";
            const string validManifest =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
                "<Identity Name=\"Microsoft.Winget.Source\" ProcessorArchitecture=\"neutral\" Publisher=\"" + msPublisher + "\" Version=\"2026.1230.2434.2\" />" +
                "</Package>";
            const string wrongNameManifest =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
                "<Identity Name=\"Contoso.Other\" ProcessorArchitecture=\"neutral\" Publisher=\"" + msPublisher + "\" Version=\"1.0.0.0\" />" +
                "</Package>";
            const string wrongPubManifest =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
                "<Identity Name=\"Microsoft.Winget.Source\" ProcessorArchitecture=\"neutral\" Publisher=\"CN=Evil Corp\" Version=\"2026.1230.2434.2\" />" +
                "</Package>";
            const string dtdManifest =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<!DOCTYPE foo [<!ENTITY xxe \"bad\">]>" +
                "<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
                "<Identity Name=\"Microsoft.Winget.Source\" ProcessorArchitecture=\"neutral\" Publisher=\"" + msPublisher + "\" Version=\"2026.1230.2434.2\" />" +
                "</Package>";

            static string CreateTestMsix(string path, string? manifestXml)
            {
                using var z = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
                if (manifestXml is not null)
                {
                    var e = z.CreateEntry("AppxManifest.xml");
                    using var sw = new StreamWriter(e.Open(), new System.Text.UTF8Encoding(false));
                    sw.Write(manifestXml);
                }
                return path;
            }

            var validMsix = CreateTestMsix(Path.Combine(dir, "valid.msix"), validManifest);
            var wrongNameMsix = CreateTestMsix(Path.Combine(dir, "wrong-name.msix"), wrongNameManifest);
            var wrongPubMsix = CreateTestMsix(Path.Combine(dir, "wrong-pub.msix"), wrongPubManifest);
            var dtdMsix = CreateTestMsix(Path.Combine(dir, "dtd.msix"), dtdManifest);
            var missingManifestMsix = CreateTestMsix(Path.Combine(dir, "missing-manifest.msix"), null);
            var emptyManifestMsix = CreateTestMsix(Path.Combine(dir, "empty-manifest.msix"), "");
            var oversizedManifestMsix = CreateTestMsix(Path.Combine(dir, "oversized-manifest.msix"),
                validManifest + "<!-- " + new string('A', 270000) + " -->");

            static string Q(string s) => s.Replace("'", "''");
            var res = JsonNode.Parse(Ps.Run("provision.ps1", "Ensure-WingetSource",
                "$fam = 'Microsoft.Winget.Source_8wekyb3d8bbwe'; " +
                $"$msPub = '{Q(msPublisher)}'; " +
                "$now = [DateTime]::new(2026, 12, 30, 12, 0, 0, [DateTimeKind]::Utc); " +
                "$online = { $true }; $offline = { $false }; " +
                "$noPolicy = 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\VmlabNonExistentPolicy'; " +
                "function script:New-CopyDownloader([string]$src) { return { param($u, $dst) [IO.File]::Copy($src, $dst, $true) }.GetNewClosure() }; " +
                "function Get-AuthenticodeSignature { [CmdletBinding()] param([string]$LiteralPath) [pscustomobject]@{ Status = 'Valid'; SignerCertificate = [pscustomobject]@{ Subject = $msPub } } }; " +

                // 1. Already registered, matching PackageFamilyName, fresh version -> no Add-AppxPackage or download.
                "$script:calls = New-Object System.Collections.Generic.List[string]; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name; PackageFamilyName = $fam; Version = '2026.1228.1.0' } }; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) $script:calls.Add('unexpected') }; " +
                "$dlCalled = $false; " +
                "Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -DownloadFile { param($u,$d) $script:dlCalled = $true }; " +
                "$b1Calls = @($script:calls); $b1Dl = $dlCalled; " +

                // 1b. Wrong PackageFamilyName on registered fast path does NOT short-circuit.
                "$script:calls.Clear(); $script:b1bStaged = $false; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name; PackageFamilyName = 'Microsoft.Winget.Source_evilpub'; Version = '2026.1230.1.0' } }; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) if ($Stage) { $script:b1bStaged = $true } }; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -DownloadFile (New-CopyDownloader '{Q(validMsix)}'); " +

                // 2. Already staged machine-wide (fresh + matching family) -> RegisterByFamilyName succeeds, no -Stage/download.
                "$script:calls.Clear(); $script:registered = $false; $script:b2Dl = $false; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) if ($script:registered) { [pscustomobject]@{ Name = $Name; PackageFamilyName = $fam; Version = '2026.1229.1.0' } } else { $null } }; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) if ($RegisterByFamilyName) { $script:calls.Add('reg:' + $MainPackage); $script:registered = $true }; if ($Stage) { $script:calls.Add('stage:' + $Path) } }; " +
                "Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -DownloadFile { param($u,$d) $script:b2Dl = $true }; " +
                "$b2Calls = @($script:calls); " +

                // 3. Not registered and initial RegisterByFamilyName throws (L3) -> downloads, verifies Authenticode+Manifest, stages, registers, deletes temp file.
                "$script:calls.Clear(); $script:stagedPath = ''; $script:regAttempt = 0; $b3Diag = @{}; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) $null }; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) " +
                "  if ($Stage) { $script:stagedPath = $Path; $script:calls.Add('stage') } " +
                "  elseif ($RegisterByFamilyName) { $script:regAttempt++; $script:calls.Add('reg:' + $MainPackage); if ($script:regAttempt -eq 1) { throw 'not staged yet' } } }; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $b3Diag -DownloadFile (New-CopyDownloader '{Q(validMsix)}'); " +
                "$b3Calls = @($script:calls); $b3TempExists = Test-Path -LiteralPath $script:stagedPath; $b3Err = $b3Diag.error; " +

                // 4. Error during -Stage -> asserts $b4Calls (L3), captures diagnostic, deletes temp file.
                "$script:calls.Clear(); $script:errStagedPath = ''; $b4Diag = @{}; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) " +
                "  if ($Stage) { $script:errStagedPath = $Path; throw 'stage failed' } " +
                "  elseif ($RegisterByFamilyName) { $script:calls.Add('reg') } }; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $b4Diag -DownloadFile (New-CopyDownloader '{Q(validMsix)}'); " +
                "$b4Calls = @($script:calls); $b4TempExists = Test-Path -LiteralPath $script:errStagedPath; $b4Err = $b4Diag.error; " +

                // 5. Post-Stage RegisterByFamilyName failure (L3) -> swallowed, diagnostic captured, temp file cleaned.
                "$script:calls.Clear(); $script:b5Path = ''; $script:b5RegCount = 0; $b5Diag = @{}; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) " +
                "  if ($Stage) { $script:b5Path = $Path; $script:calls.Add('stage') } " +
                "  elseif ($RegisterByFamilyName) { $script:b5RegCount++; $script:calls.Add('reg'); if ($script:b5RegCount -eq 2) { throw 'post-stage reg failed' } } }; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $b5Diag -DownloadFile (New-CopyDownloader '{Q(validMsix)}'); " +
                "$b5Calls = @($script:calls); $b5TempExists = Test-Path -LiteralPath $script:b5Path; $b5Err = $b5Diag.error; " +

                // 6. H1 negative tests: invalid signature, wrong signer subject, wrong Identity Name, wrong Publisher, DTD -> NEVER call -Stage.
                "$script:negStageCalls = 0; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) if ($Stage) { $script:negStageCalls++ } }; " +
                "function Get-AuthenticodeSignature { [CmdletBinding()] param([string]$LiteralPath) [pscustomobject]@{ Status = 'NotSigned'; SignerCertificate = $null } }; " +
                "$dNotSigned = @{}; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dNotSigned -DownloadFile (New-CopyDownloader '{Q(validMsix)}'); " +
                "function Get-AuthenticodeSignature { [CmdletBinding()] param([string]$LiteralPath) [pscustomobject]@{ Status = 'Valid'; SignerCertificate = [pscustomobject]@{ Subject = 'CN=Other Vendor' } } }; " +
                "$dWrongSubj = @{}; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dWrongSubj -DownloadFile (New-CopyDownloader '{Q(validMsix)}'); " +
                "function Get-AuthenticodeSignature { [CmdletBinding()] param([string]$LiteralPath) [pscustomobject]@{ Status = 'Valid'; SignerCertificate = [pscustomobject]@{ Subject = $msPub } } }; " +
                "$dWrongName = @{}; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dWrongName -DownloadFile (New-CopyDownloader '{Q(wrongNameMsix)}'); " +
                "$dWrongPub = @{}; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dWrongPub -DownloadFile (New-CopyDownloader '{Q(wrongPubMsix)}'); " +
                "$dDtd = @{}; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dDtd -DownloadFile (New-CopyDownloader '{Q(dtdMsix)}'); " +
                "$dMissingMan = @{}; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dMissingMan -DownloadFile (New-CopyDownloader '{Q(missingManifestMsix)}'); " +
                "$dEmptyMan = @{}; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dEmptyMan -DownloadFile (New-CopyDownloader '{Q(emptyManifestMsix)}'); " +
                "$dOverMan = @{}; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dOverMan -DownloadFile (New-CopyDownloader '{Q(oversizedManifestMsix)}'); " +
                "$negTempLeft = @(Get-ChildItem ([IO.Path]::GetTempPath()) -Filter 'vmlab-winget-source-*.msix' -ErrorAction SilentlyContinue).Count; " +

                // 7. H2 security & reliability: non-HTTPS, non-Microsoft host, lookalike host, oversized file, offline VM, SystemDefault TLS preserved.
                "$origTls = [Net.ServicePointManager]::SecurityProtocol; " +
                "$dHttp = @{}; Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dHttp -SourceUrl 'http://cdn.winget.microsoft.com/cache/source.msix'; " +
                "$dHost = @{}; Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dHost -SourceUrl 'https://evil.example.com/source.msix'; " +
                "$dLookalike = @{}; Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dLookalike -SourceUrl 'https://evilmicrosoft.com/source.msix'; " +
                "$dBig = @{}; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -MaxBytes 10 -Diagnostics $dBig -DownloadFile (New-CopyDownloader '{Q(validMsix)}'); " +
                "$dOff = @{}; $script:offDl = $false; " +
                "Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $offline -Diagnostics $dOff -DownloadFile { param($u,$d) $script:offDl = $true }; " +
                "$tlsUnchanged = ([Net.ServicePointManager]::SecurityProtocol -eq $origTls); " +

                // 8. M1 + H1 freshness: stale December version refreshes; Jan-Sep 3-digit MDD fresh versions short-circuit and stale Jan version refreshes.
                "$script:staleStaged = $false; $dStale = @{}; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name; PackageFamilyName = $fam; Version = '2026.1201.1.0' } }; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) if ($Stage) { $script:staleStaged = $true } }; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow $now -HasNetwork $online -Diagnostics $dStale -DownloadFile (New-CopyDownloader '{Q(validMsix)}'); " +
                "$script:janFreshDl = $false; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name; PackageFamilyName = $fam; Version = '2026.105.1.0' } }; " +
                "Ensure-WingetSource -PolicyPath $noPolicy -UtcNow ([DateTime]::new(2026, 1, 8, 12, 0, 0, [DateTimeKind]::Utc)) -HasNetwork $online -DownloadFile { param($u,$d) $script:janFreshDl = $true }; " +
                "$script:aprFreshDl = $false; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name; PackageFamilyName = $fam; Version = '2026.417.1.0' } }; " +
                "Ensure-WingetSource -PolicyPath $noPolicy -UtcNow ([DateTime]::new(2026, 4, 20, 12, 0, 0, [DateTimeKind]::Utc)) -HasNetwork $online -DownloadFile { param($u,$d) $script:aprFreshDl = $true }; " +
                "$script:janStaleStaged = $false; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) [pscustomobject]@{ Name = $Name; PackageFamilyName = $fam; Version = '2026.105.1.0' } }; " +
                "function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) if ($Stage) { $script:janStaleStaged = $true } }; " +
                $"Ensure-WingetSource -PolicyPath $noPolicy -UtcNow ([DateTime]::new(2026, 1, 20, 12, 0, 0, [DateTimeKind]::Utc)) -HasNetwork $online -DownloadFile (New-CopyDownloader '{Q(validMsix)}'); " +

                // 9. M2 policy EnableDefaultSource=0 skips AppX and network completely.
                "$script:polCalls = 0; " +
                "function Test-Path { [CmdletBinding()] param([string]$LiteralPath) if ($LiteralPath -eq 'HKLM:\\MockAppInstallerPolicy') { return $true }; Microsoft.PowerShell.Management\\Test-Path -LiteralPath $LiteralPath }; " +
                "function Get-ItemProperty { [CmdletBinding()] param([string]$LiteralPath) if ($LiteralPath -eq 'HKLM:\\MockAppInstallerPolicy') { return [pscustomobject]@{ EnableDefaultSource = 0 } }; Microsoft.PowerShell.Management\\Get-ItemProperty -LiteralPath $LiteralPath }; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) $script:polCalls++; $null }; " +
                "Ensure-WingetSource -PolicyPath 'HKLM:\\MockAppInstallerPolicy' -UtcNow $now -HasNetwork $online -DownloadFile { param($u,$d) $script:polCalls++ }; " +

                "@{ b1 = $b1Calls; b1Dl = $b1Dl; b1bStaged = $script:b1bStaged; b2 = $b2Calls; b2Dl = $script:b2Dl; " +
                "b3 = $b3Calls; b3TempExists = $b3TempExists; b3Err = $b3Err; " +
                "b4 = $b4Calls; b4TempExists = $b4TempExists; b4PathSet = [bool]$script:errStagedPath; b4Err = $b4Err; " +
                "b5 = $b5Calls; b5TempExists = $b5TempExists; b5Err = $b5Err; " +
                "negStageCalls = $script:negStageCalls; negTempLeft = $negTempLeft; dNotSigned = $dNotSigned.error; dWrongSubj = $dWrongSubj.error; dWrongName = $dWrongName.error; dWrongPub = $dWrongPub.error; dDtd = $dDtd.error; " +
                "dMissingMan = $dMissingMan.error; dEmptyMan = $dEmptyMan.error; dOverMan = $dOverMan.error; " +
                "dHttp = $dHttp.error; dHost = $dHost.error; dLookalike = $dLookalike.error; dBig = $dBig.error; dOff = $dOff.error; offDl = $script:offDl; tlsUnchanged = $tlsUnchanged; " +
                "staleStaged = $script:staleStaged; dStale = $dStale.error; janFreshDl = $script:janFreshDl; aprFreshDl = $script:aprFreshDl; janStaleStaged = $script:janStaleStaged; polCalls = $script:polCalls } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

            Assert.Empty(res["b1"]!.AsArray());
            Assert.False(res["b1Dl"]!.GetValue<bool>());
            Assert.True(res["b1bStaged"]!.GetValue<bool>());
            Assert.Equal(["reg:Microsoft.Winget.Source_8wekyb3d8bbwe"], res["b2"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.False(res["b2Dl"]!.GetValue<bool>());
            Assert.Equal(["reg:Microsoft.Winget.Source_8wekyb3d8bbwe", "stage", "reg:Microsoft.Winget.Source_8wekyb3d8bbwe"],
                res["b3"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.False(res["b3TempExists"]!.GetValue<bool>());
            Assert.Null(res["b3Err"]);
            Assert.Equal(["reg"], res["b4"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.True(res["b4PathSet"]!.GetValue<bool>());
            Assert.False(res["b4TempExists"]!.GetValue<bool>());
            Assert.Contains("stage failed", res["b4Err"]!.GetValue<string>());
            Assert.Equal(["reg", "stage", "reg"], res["b5"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.False(res["b5TempExists"]!.GetValue<bool>());
            Assert.Contains("post-stage reg failed", res["b5Err"]!.GetValue<string>());
            Assert.Equal(0, res["negStageCalls"]!.GetValue<int>());
            Assert.Equal(0, res["negTempLeft"]!.GetValue<int>());
            Assert.Contains("Authenticode", res["dNotSigned"]!.GetValue<string>());
            Assert.Contains("Authenticode", res["dWrongSubj"]!.GetValue<string>());
            Assert.Contains("identity mismatch", res["dWrongName"]!.GetValue<string>());
            Assert.Contains("identity mismatch", res["dWrongPub"]!.GetValue<string>());
            Assert.Contains("DTD", res["dDtd"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("missing AppxManifest.xml", res["dMissingMan"]!.GetValue<string>());
            Assert.Contains("invalid size", res["dEmptyMan"]!.GetValue<string>());
            Assert.Contains("invalid size", res["dOverMan"]!.GetValue<string>());
            Assert.Contains("non-HTTPS", res["dHttp"]!.GetValue<string>());
            Assert.Contains("non-Microsoft", res["dHost"]!.GetValue<string>());
            Assert.Contains("non-Microsoft", res["dLookalike"]!.GetValue<string>());
            Assert.Contains("maximum size", res["dBig"]!.GetValue<string>());
            Assert.Contains("no active network", res["dOff"]!.GetValue<string>());
            Assert.False(res["offDl"]!.GetValue<bool>());
            Assert.True(res["tlsUnchanged"]!.GetValue<bool>());
            Assert.True(res["staleStaged"]!.GetValue<bool>(), $"dStale={res["dStale"]}");
            Assert.False(res["janFreshDl"]!.GetValue<bool>());
            Assert.False(res["aprFreshDl"]!.GetValue<bool>());
            Assert.True(res["janStaleStaged"]!.GetValue<bool>());
            Assert.Equal(0, res["polCalls"]!.GetValue<int>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void EnsureWingetSourceHttpWebRequestLoopEnforcesRedirectsCapsDeadlineAndTls()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-wg-http-").FullName;
        try
        {
            const string msPublisher = "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US";
            const string validManifest =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\">" +
                "<Identity Name=\"Microsoft.Winget.Source\" ProcessorArchitecture=\"neutral\" Publisher=\"" + msPublisher + "\" Version=\"2026.105.1.0\" />" +
                "</Package>";
            var validMsix = Path.Combine(dir, "valid.msix");
            using (var z = System.IO.Compression.ZipFile.Open(validMsix, System.IO.Compression.ZipArchiveMode.Create))
            {
                var e = z.CreateEntry("AppxManifest.xml");
                using var sw = new StreamWriter(e.Open(), new System.Text.UTF8Encoding(false));
                sw.Write(validManifest);
            }

            static string Q(string s) => s.Replace("'", "''");
            var res = JsonNode.Parse(Ps.Run("provision.ps1", "Ensure-WingetSource",
                $"$msPub = '{Q(msPublisher)}'; " +
                $"$validBytes = [IO.File]::ReadAllBytes('{Q(validMsix)}'); " +
                "$noPolicy = 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\VmlabNonExistentPolicy'; " +
                "$online = { $true }; " +
                "function Get-AppxPackage { [CmdletBinding()] param([string]$Name) $null }; " +
                "function Get-AuthenticodeSignature { [CmdletBinding()] param([string]$LiteralPath) [pscustomobject]@{ Status = 'Valid'; SignerCertificate = [pscustomobject]@{ Subject = $msPub } } }; " +
                "function New-FakeResp([int]$code, [string]$loc = '', [long]$len = -1, [byte[]]$body = $null) { " +
                "  $o = [pscustomobject]@{ StatusCode = $code; Headers = @{ Location = $loc }; ContentLength = $len; _body = $body; Closed = $false }; " +
                "  $o | Add-Member -MemberType ScriptMethod -Name GetResponseStream -Value { New-Object IO.MemoryStream (, $this._body) }; " +
                "  $o | Add-Member -MemberType ScriptMethod -Name Close -Value { $this.Closed = $true }; " +
                "  return $o " +
                "}; " +

                // 1. Valid .microsoft.com 302 redirect -> 200 OK -> stages + registers + preserves SystemDefault (0) TLS.
                "$script:savedTls = [Net.ServicePointManager]::SecurityProtocol; " +
                "try { " +
                "  [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::SystemDefault; " +
                "  $script:redirSeen = New-Object System.Collections.Generic.List[string]; $script:tlsInsideSysDef = $null; $script:okStages = 0; $dOk = @{}; " +
                "  function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) if ($Stage) { $script:okStages++ } }; " +
                "  Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -Diagnostics $dOk -SendRequest { param($u, $t) " +
                "    $script:redirSeen.Add($u.AbsoluteUri); $script:tlsInsideSysDef = [int][Net.ServicePointManager]::SecurityProtocol; " +
                "    if ($u.Host -eq 'cdn.winget.microsoft.com') { return (New-FakeResp 302 'https://dl.microsoft.com/cache/source.msix') } " +
                "    return (New-FakeResp 200 '' $validBytes.Length $validBytes) " +
                "  }; " +
                "  $sysDefAfter = [int][Net.ServicePointManager]::SecurityProtocol; " +

                // 2. Legacy Tls (192) upgrades to Tls12 (3072) during request and restores Tls (192) in finally.
                "  [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls; " +
                "  $script:tlsInsideLegacy = $null; $dLegacy = @{}; " +
                "  Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -Diagnostics $dLegacy -SendRequest { param($u, $t) " +
                "    $script:tlsInsideLegacy = [int][Net.ServicePointManager]::SecurityProtocol; " +
                "    return (New-FakeResp 200 '' $validBytes.Length $validBytes) " +
                "  }; " +
                "  $legacyAfter = [int][Net.ServicePointManager]::SecurityProtocol; " +

                // 3. Failure cases inside the HttpWebRequest loop -> 0 -Stage calls and descriptive diagnostics.
                "  [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::SystemDefault; " +
                "  $script:errStages = 0; " +
                "  function Add-AppxPackage { [CmdletBinding()] param([switch]$RegisterByFamilyName, [string]$MainPackage, [string]$Path, [switch]$Stage) if ($Stage) { $script:errStages++ } }; " +

                "  $dRedirHttp = @{}; Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -Diagnostics $dRedirHttp -SendRequest { param($u,$t) New-FakeResp 302 'http://cdn.winget.microsoft.com/cache/source.msix' }; " +
                "  $dRedirHost = @{}; Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -Diagnostics $dRedirHost -SendRequest { param($u,$t) New-FakeResp 302 'https://evilmicrosoft.com/source.msix' }; " +
                "  $dTooMany = @{}; $script:hopN = 0; Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -Diagnostics $dTooMany -SendRequest { param($u,$t) $script:hopN++; New-FakeResp 302 ('https://h' + $script:hopN + '.microsoft.com/s.msix') }; " +
                "  $dNoLoc = @{}; Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -Diagnostics $dNoLoc -SendRequest { param($u,$t) New-FakeResp 302 '' }; " +
                "  $dHttp404 = @{}; Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -Diagnostics $dHttp404 -SendRequest { param($u,$t) New-FakeResp 404 }; " +
                "  $dHdrBig = @{}; Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -MaxBytes 100 -Diagnostics $dHdrBig -SendRequest { param($u,$t) New-FakeResp 200 '' 999 ([byte[]]::new(10)) }; " +
                "  $dStreamBig = @{}; Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -MaxBytes 100 -Diagnostics $dStreamBig -SendRequest { param($u,$t) New-FakeResp 200 '' -1 ([byte[]]::new(200)) }; " +
                "  $dDeadline = @{}; Ensure-WingetSource -PolicyPath $noPolicy -HasNetwork $online -DeadlineSec 0 -Diagnostics $dDeadline -SendRequest { param($u,$t) New-FakeResp 200 '' $validBytes.Length $validBytes }; " +
                "  $tempLeft = @(Get-ChildItem ([IO.Path]::GetTempPath()) -Filter 'vmlab-winget-source-*.msix' -ErrorAction SilentlyContinue).Count; " +
                "} finally { [Net.ServicePointManager]::SecurityProtocol = $script:savedTls }; " +

                "@{ redirSeen = @($script:redirSeen); okStages = $script:okStages; dOk = $dOk.error; " +
                "tlsInsideSysDef = $script:tlsInsideSysDef; sysDefAfter = $sysDefAfter; " +
                "tlsInsideLegacy = $script:tlsInsideLegacy; legacyAfter = $legacyAfter; dLegacy = $dLegacy.error; " +
                "errStages = $script:errStages; tempLeft = $tempLeft; " +
                "dRedirHttp = $dRedirHttp.error; dRedirHost = $dRedirHost.error; dTooMany = $dTooMany.error; dNoLoc = $dNoLoc.error; " +
                "dHttp404 = $dHttp404.error; dHdrBig = $dHdrBig.error; dStreamBig = $dStreamBig.error; dDeadline = $dDeadline.error } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

            Assert.Equal(["https://cdn.winget.microsoft.com/cache/source.msix", "https://dl.microsoft.com/cache/source.msix"],
                res["redirSeen"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal(2, res["okStages"]!.GetValue<int>());
            Assert.Null(res["dOk"]);
            Assert.Equal(0, res["tlsInsideSysDef"]!.GetValue<int>());
            Assert.Equal(0, res["sysDefAfter"]!.GetValue<int>());
            Assert.Equal((int)System.Net.SecurityProtocolType.Tls12, res["tlsInsideLegacy"]!.GetValue<int>());
            Assert.Equal((int)System.Net.SecurityProtocolType.Tls, res["legacyAfter"]!.GetValue<int>());
            Assert.Null(res["dLegacy"]);
            Assert.Equal(0, res["errStages"]!.GetValue<int>());
            Assert.Equal(0, res["tempLeft"]!.GetValue<int>());
            Assert.Contains("non-HTTPS", res["dRedirHttp"]!.GetValue<string>());
            Assert.Contains("non-Microsoft", res["dRedirHost"]!.GetValue<string>());
            Assert.Contains("maximum redirect hops", res["dTooMany"]!.GetValue<string>());
            Assert.Contains("missing Location", res["dNoLoc"]!.GetValue<string>());
            Assert.Contains("HTTP 404", res["dHttp404"]!.GetValue<string>());
            Assert.Contains("maximum size", res["dHdrBig"]!.GetValue<string>());
            Assert.Contains("maximum size", res["dStreamBig"]!.GetValue<string>());
            Assert.Contains("deadline", res["dDeadline"]!.GetValue<string>());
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
            var failThrowFile = Path.Combine(dir, "fail-throw.winget");
            var missingWgFile = Path.Combine(dir, "missing-winget.yaml");
            File.WriteAllText(okFile, "properties: {}");
            File.WriteAllText(failFile, "properties: {}");
            File.WriteAllText(failThrowFile, "properties: {}");
            File.WriteAllText(missingWgFile, "properties: {}");

            static string Q(string s) => s.Replace("'", "''");
            var res = JsonNode.Parse(Ps.Run("provision.ps1", new[] { "Resolve-WingetExe", "Ensure-WingetSource", "Invoke-GuestProvision" },
                "$script:wgArgs = @(); $script:ensureSrcCount = 0; " +
                "function Resolve-WingetExe { 'winget.exe' }; " +
                "function Ensure-WingetSource { param([hashtable]$Diagnostics) $script:ensureSrcCount++; if ($Diagnostics) { $Diagnostics['error'] = 'cdn unreachable' } }; " +
                "function winget.exe { $script:wgArgs = @($args); Write-Output 'configured'; $global:LASTEXITCODE = 0 }; " +
                $"$okOut = @(Invoke-GuestProvision -Path '{Q(okFile)}' -Kind 'winget'); " +
                $"$okDeleted = -not (Test-Path -LiteralPath '{Q(okFile)}'); " +
                "function winget.exe { $global:LASTEXITCODE = 2 }; " +
                $"$failRes = Invoke-GuestProvision -Path '{Q(failFile)}' -Kind 'winget' -ReturnResult; " +
                $"$failDeleted = -not (Test-Path -LiteralPath '{Q(failFile)}'); " +
                "$throwOut = New-Object System.Collections.Generic.List[string]; $throwErr = ''; " +
                $"try {{ Invoke-GuestProvision -Path '{Q(failThrowFile)}' -Kind 'winget' | ForEach-Object {{ $throwOut.Add(\"$_\") }} }} catch {{ $throwErr = $_.Exception.Message }}; " +
                "function Resolve-WingetExe { $null }; " +
                "$missingErr = ''; " +
                $"try {{ $null = Invoke-GuestProvision -Path '{Q(missingWgFile)}' -Kind 'winget' }} catch {{ $missingErr = $_.Exception.Message }}; " +
                $"$missingDeleted = -not (Test-Path -LiteralPath '{Q(missingWgFile)}'); " +
                "@{ wgArgs = $script:wgArgs; ensureSrcCount = $script:ensureSrcCount; okOut = $okOut; okDeleted = $okDeleted; failErr = $failRes.error; failOut = $failRes.output; failDeleted = $failDeleted; throwOut = @($throwOut); throwErr = $throwErr; missingErr = $missingErr; missingDeleted = $missingDeleted } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

            Assert.Equal(new[] { "configure", "-f", okFile, "--accept-configuration-agreements", "--disable-interactivity" },
                res["wgArgs"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal(3, res["ensureSrcCount"]!.GetValue<int>());
            var okOutArr = res["okOut"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
            Assert.Contains("configured", okOutArr);
            Assert.DoesNotContain(okOutArr, s => s.Contains("cdn unreachable"));
            Assert.True(res["okDeleted"]!.GetValue<bool>());
            Assert.Contains("exit code 2", res["failErr"]!.GetValue<string>());
            Assert.Contains("WinGet source bootstrap warning: cdn unreachable", res["failOut"]!.GetValue<string>());
            Assert.True(res["failDeleted"]!.GetValue<bool>());
            Assert.Contains("WinGet source bootstrap warning: cdn unreachable", res["throwOut"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Contains("exit code 2", res["throwErr"]!.GetValue<string>());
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
        var hostDsc = Path.Combine(dir, "dev-box.dsc.yaml");
        var failedDisk = Path.Combine(dir, "failed.vhdx");
        var keptDisk = Path.Combine(dir, "kept.vhdx");
        var orphanDisk = Path.Combine(dir, "orphan.vhdx");
        try
        {
            File.WriteAllText(hostProvision, "Write-Output 'rehydrated-ok'");
            File.WriteAllText(hostDsc, "properties: {}");
            File.WriteAllText(failedDisk, "half-built");
            File.SetAttributes(failedDisk, FileAttributes.ReadOnly);
            File.WriteAllText(keptDisk, "good-image");
            File.WriteAllText(orphanDisk, "orphan-disk");

            static string Q(string s) => s.Replace("'", "''");
            var provScript = Q(Path.Combine(Ps.Scripts, "provision.ps1"));
            var res = JsonNode.Parse(Ps.Run("build-image.ps1", new[] { "Say", "Invoke-BuildVmProvision", "Remove-BuildVmAndDisk" },
                $". '{provScript}'; " +
                "$script:origEnsureFn = (Get-Item Function:\\Ensure-WingetSource).ScriptBlock; " +
                "$script:expectedEnsureBody = [string]$script:origEnsureFn; " +
                "$script:wingetOrder = New-Object System.Collections.Generic.List[string]; " +
                "$script:argLenOk = $false; $script:ensureMatchOk = $false; " +
                // Execute the actual Invoke-Command ScriptBlock with ArgumentList to verify rehydration, byte write, real ps1 + winget runs, and deletion.
                "function Invoke-Command { [CmdletBinding()] param([string]$VMName, [pscredential]$Credential, [object[]]$ArgumentList, [scriptblock]$ScriptBlock) " +
                "  $argsCopy = @($ArgumentList); " +
                "  $script:argLenOk = ($argsCopy.Length -eq 6); " +
                "  $script:ensureMatchOk = (-not [string]::IsNullOrWhiteSpace($argsCopy[5])) -and ($argsCopy[5] -ceq $script:expectedEnsureBody); " +
                "  if ($argsCopy[3] -eq 'winget') { " +
                "    $argsCopy[0] = \"return 'mock-build-winget'\"; " +
                "    $argsCopy[5] = \"param([hashtable]`$Diagnostics) `$script:wingetOrder.Add('Ensure-WingetSource')\"; " +
                "  }; " +
                "  Remove-Item Function:\\Ensure-WingetSource -ErrorAction SilentlyContinue; " +
                "  try { & $ScriptBlock @argsCopy } finally { Set-Item Function:\\global:Ensure-WingetSource -Value $script:origEnsureFn } " +
                "}; " +
                "function mock-build-winget { $script:wingetOrder.Add('winget:' + ($args -join ' ')); Write-Output 'dsc-rehydrated-ok'; $global:LASTEXITCODE = 0 }; " +
                "$cred = New-Object PSCredential('vmlab-admin', (ConvertTo-SecureString 'pw' -AsPlainText -Force)); " +
                $"$info = [pscustomobject]@{{ Path = '{Q(hostProvision)}'; Extension = '.ps1'; Kind = 'ps1' }}; " +
                $"$provOut = @(Invoke-BuildVmProvision 'vmlab-image-build-123456' $cred $info 'clean-retail.ps1' '{Q(guestAdmin)}'); " +
                $"$stagedLeft = Test-Path -LiteralPath '{Q(Path.Combine(guestAdmin, "provision.ps1"))}'; " +
                $"$dscInfo = [pscustomobject]@{{ Path = '{Q(hostDsc)}'; Extension = '.dsc.yaml'; Kind = 'winget' }}; " +
                $"$dscOut = @(Invoke-BuildVmProvision 'vmlab-image-build-123456' $cred $dscInfo 'dev-box.dsc.yaml' '{Q(guestAdmin)}'); " +
                $"$dscStagedLeft = Test-Path -LiteralPath '{Q(Path.Combine(guestAdmin, "provision.dsc.yaml"))}'; " +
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
                $"@{{ provOut = $provOut; stagedLeft = $stagedLeft; dscOut = $dscOut; dscStagedLeft = $dscStagedLeft; argLenOk = $script:argLenOk; ensureMatchOk = $script:ensureMatchOk; wingetOrder = @($script:wingetOrder); stopped = $script:stopped; removed = $script:removed; failedDiskExists = (Test-Path -LiteralPath '{Q(failedDisk)}'); keptDiskExists = (Test-Path -LiteralPath '{Q(keptDisk)}'); orphanDiskExists = (Test-Path -LiteralPath '{Q(orphanDisk)}') }} | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

            var provOut = res["provOut"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
            Assert.Contains(provOut, s => s.Contains("Provisioning image with clean-retail.ps1"));
            Assert.Contains("rehydrated-ok", provOut);
            Assert.False(res["stagedLeft"]!.GetValue<bool>());
            var dscOut = res["dscOut"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
            Assert.Contains(dscOut, s => s.Contains("Provisioning image with dev-box.dsc.yaml"));
            Assert.Contains("dsc-rehydrated-ok", dscOut);
            Assert.False(res["dscStagedLeft"]!.GetValue<bool>());
            Assert.True(res["argLenOk"]!.GetValue<bool>());
            Assert.True(res["ensureMatchOk"]!.GetValue<bool>());
            var wingetOrder = res["wingetOrder"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
            Assert.Equal(2, wingetOrder.Length);
            Assert.Equal("Ensure-WingetSource", wingetOrder[0]);
            Assert.StartsWith("winget:configure -f ", wingetOrder[1]);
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
            "$isoTry = $ast.Find({ param($n) $n -is [Management.Automation.Language.TryStatementAst] -and $n.Body.Extent.Text -match 'Mount-IsoImage' }, $true); " +
            "$finallyText = if ($isoTry -and $isoTry.Finally) { $isoTry.Finally.Extent.Text } else { '' }; " +
            "@{ " +
            "  parseErrors = $errs.Count; " +
            "  helperCalls = $helperCalls.Count; " +
            "  rawMounts = $rawMounts.Count; " +
            "  rawMountInHelper = ($null -ne $mountInsideHelper); " +
            "  mountText = if ($mountInsideHelper) { $mountInsideHelper.Extent.Text } else { '' }; " +
            "  finallyGuardsDismount = ($finallyText -match 'ShouldDismount' -and $finallyText -match 'Dismount-DiskImage') " +
            "} | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(0, res["parseErrors"]!.GetValue<int>());
        Assert.Equal(1, res["helperCalls"]!.GetValue<int>());
        Assert.Equal(1, res["rawMounts"]!.GetValue<int>());
        Assert.True(res["rawMountInHelper"]!.GetValue<bool>());
        Assert.True(res["finallyGuardsDismount"]!.GetValue<bool>());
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
            "function Say($m) { Write-Output $m }; " +
            "function Out-Host { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$InputObject) process { if ($null -ne $InputObject) { $script:logs.Add(\"$InputObject\") } } }; " +
            "function Start-Sleep { [CmdletBinding()] param([int]$Seconds, [int]$Milliseconds) if ($PSBoundParameters.ContainsKey('Seconds')) { $script:sleeps.Add($Seconds) } }; " +
            "function Get-DiskImage { [CmdletBinding()] param([string]$ImagePath) [pscustomobject]@{ ImagePath = $ImagePath; Attached = $false } }; " +
            "function Dismount-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:dismounts++ }; " +
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { [pscustomobject]@{ DriveLetter = [char]'E' } } }; " +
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
            "$m = Mount-IsoImage -ImagePath 'C:\\test.iso'; " +
            "@{ isSingle = ($m -is [pscustomobject]); dl = $m.DriveLetter; dlType = $m.DriveLetter.GetType().Name; shouldDismount = $m.ShouldDismount; attempts = $script:attempts; dismounts = $script:dismounts; sleeps = $script:sleeps; logs = $script:logs; flags = $script:mountFlags } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.True(res["isSingle"]!.GetValue<bool>());
        Assert.Equal("E", res["dl"]!.GetValue<string>());
        Assert.Equal("String", res["dlType"]!.GetValue<string>());
        Assert.True(res["shouldDismount"]!.GetValue<bool>());
        Assert.Equal("ISO|ReadOnly|True", res["flags"]!.GetValue<string>());
        Assert.Equal(3, res["attempts"]!.GetValue<int>());
        Assert.Equal(2, res["dismounts"]!.GetValue<int>());
        Assert.Equal(new[] { 3, 6 }, res["sleeps"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.Equal(2, res["logs"]!.AsArray().Count);
    }

    [Fact]
    public void MountIsoImageRecoversWhenAttachedAfterTimeoutAndRetriesWhenAttachedWithoutDriveLetter()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Mount-IsoImage",
            "$script:logs = [System.Collections.Generic.List[string]]::new(); " +
            "function Say($m) { Write-Output $m }; " +
            "function Out-Host { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$InputObject) process { if ($null -ne $InputObject) { $script:logs.Add(\"$InputObject\") } } }; " +
            // Case 1: Not pre-mounted, Mount-DiskImage throws 0x80070079, but ISO attached with [char]'G'.
            "$script:attempts = 0; $script:dismounts = 0; $script:sleeps = 0; $script:getCalls = 0; " +
            "function Start-Sleep { [CmdletBinding()] param([int]$Seconds, [int]$Milliseconds) $script:sleeps++ }; " +
            "function Dismount-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:dismounts++ }; " +
            "function Get-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:getCalls++; [pscustomobject]@{ ImagePath = $ImagePath; Attached = ($script:getCalls -gt 1) } }; " +
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { [pscustomobject]@{ DriveLetter = [char]'G' } } }; " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) " +
            "  $script:attempts++; " +
            "  $ex = New-Object System.Exception 'The semaphore timeout period has expired.'; " +
            "  $PSCmdlet.ThrowTerminatingError((New-Object System.Management.Automation.ErrorRecord $ex, 'HRESULT 0x80070079,Mount-DiskImage', ([System.Management.Automation.ErrorCategory]::OperationTimeout), $ImagePath)) " +
            "}; " +
            "$m1 = Mount-IsoImage -ImagePath 'C:\\test.iso'; " +
            "$c1 = @{ dl = $m1.DriveLetter; shouldDismount = $m1.ShouldDismount; attempts = $script:attempts; dismounts = $script:dismounts; sleeps = $script:sleeps; logs = @($script:logs) }; " +
            // Case 2: Attached after timeout but Get-Volume only yields [char]0 -> dismounts, retries, and succeeds on attempt 2.
            "$script:attempts = 0; $script:dismounts = 0; $script:secSleeps = [System.Collections.Generic.List[int]]::new(); $script:getCalls = 0; " +
            "function Start-Sleep { [CmdletBinding()] param([int]$Seconds, [int]$Milliseconds) if ($PSBoundParameters.ContainsKey('Seconds')) { $script:secSleeps.Add($Seconds) } }; " +
            "function Get-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:getCalls++; [pscustomobject]@{ ImagePath = $ImagePath; Attached = ($script:getCalls -gt 1) } }; " +
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { if ($script:attempts -lt 2) { return [pscustomobject]@{ DriveLetter = [char]0 } }; [pscustomobject]@{ DriveLetter = [char]'K' } } }; " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) " +
            "  $script:attempts++; " +
            "  if ($script:attempts -eq 1) { " +
            "    $ex = New-Object System.Exception 'The semaphore timeout period has expired.'; " +
            "    $PSCmdlet.ThrowTerminatingError((New-Object System.Management.Automation.ErrorRecord $ex, 'HRESULT 0x80070079,Mount-DiskImage', ([System.Management.Automation.ErrorCategory]::OperationTimeout), $ImagePath)) " +
            "  }; " +
            "  [pscustomobject]@{ ImagePath = $ImagePath; Attached = $true } " +
            "}; " +
            "$m2 = Mount-IsoImage -ImagePath 'C:\\test.iso' -VolumeWaitSeconds 1; " +
            "$c2 = @{ dl = $m2.DriveLetter; shouldDismount = $m2.ShouldDismount; attempts = $script:attempts; dismounts = $script:dismounts; secSleeps = @($script:secSleeps) }; " +
            "@{ c1 = $c1; c2 = $c2 } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        var c1 = res["c1"]!.AsObject();
        Assert.Equal("G", c1["dl"]!.GetValue<string>());
        Assert.True(c1["shouldDismount"]!.GetValue<bool>());
        Assert.Equal(1, c1["attempts"]!.GetValue<int>());
        Assert.Equal(0, c1["dismounts"]!.GetValue<int>());
        Assert.Equal(0, c1["sleeps"]!.GetValue<int>());
        Assert.Contains(c1["logs"]!.AsArray().Select(n => n!.GetValue<string>()), s => s.Contains("G:"));

        var c2 = res["c2"]!.AsObject();
        Assert.Equal("K", c2["dl"]!.GetValue<string>());
        Assert.True(c2["shouldDismount"]!.GetValue<bool>());
        Assert.Equal(2, c2["attempts"]!.GetValue<int>());
        Assert.Equal(1, c2["dismounts"]!.GetValue<int>());
        Assert.Equal(new[] { 3 }, c2["secSleeps"]!.AsArray().Select(n => n!.GetValue<int>()));
    }

    [Fact]
    public void MountIsoImagePreservesPreExistingMountsWithoutEjecting()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Mount-IsoImage",
            "$script:logs = [System.Collections.Generic.List[string]]::new(); $script:mounts = 0; $script:dismounts = 0; " +
            "function Say($m) { Write-Output $m }; " +
            "function Out-Host { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$InputObject) process { if ($null -ne $InputObject) { $script:logs.Add(\"$InputObject\") } } }; " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) $script:mounts++; throw 'should not mount' }; " +
            "function Dismount-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:dismounts++ }; " +
            "function Get-DiskImage { [CmdletBinding()] param([string]$ImagePath) [pscustomobject]@{ ImagePath = $ImagePath; Attached = $true } }; " +
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { [pscustomobject]@{ DriveLetter = [char]'Z' } } }; " +
            "$reused = Mount-IsoImage -ImagePath 'C:\\already.iso'; " +
            // Pre-mounted without a drive letter must fail without ejecting another app's mount.
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { [pscustomobject]@{ DriveLetter = [char]0 } } }; " +
            "$noLetterErr = ''; " +
            "try { $null = Mount-IsoImage -ImagePath 'C:\\already.iso' } catch { $noLetterErr = $_.Exception.Message }; " +
            "@{ dl = $reused.DriveLetter; shouldDismount = $reused.ShouldDismount; mounts = $script:mounts; dismounts = $script:dismounts; noLetterErr = $noLetterErr; logs = $script:logs } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal("Z", res["dl"]!.GetValue<string>());
        Assert.False(res["shouldDismount"]!.GetValue<bool>());
        Assert.Equal(0, res["mounts"]!.GetValue<int>());
        Assert.Equal(0, res["dismounts"]!.GetValue<int>());
        Assert.Contains("already mounted without a drive letter", res["noLetterErr"]!.GetValue<string>());
        Assert.Contains(res["logs"]!.AsArray().Select(n => n!.GetValue<string>()), s => s.Contains("Z:"));
    }

    [Fact]
    public void MountIsoImageWaitsForDelayedDriveLetterAndRetriesWhenUnassigned()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Mount-IsoImage",
            "function Say($m) { Write-Output $m }; " +
            "function Out-Host { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$InputObject) process { } }; " +
            "function Get-DiskImage { [CmdletBinding()] param([string]$ImagePath) [pscustomobject]@{ ImagePath = $ImagePath; Attached = $false } }; " +
            "$script:volPolls = 0; $script:msSleeps = [System.Collections.Generic.List[int]]::new(); $script:dismounts = 0; " +
            "function Start-Sleep { [CmdletBinding()] param([int]$Seconds, [int]$Milliseconds) if ($PSBoundParameters.ContainsKey('Milliseconds')) { $script:msSleeps.Add($Milliseconds) } }; " +
            "function Dismount-DiskImage { [CmdletBinding()] param([string]$ImagePath) $script:dismounts++ }; " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) [pscustomobject]@{ ImagePath = $ImagePath; Attached = $true } }; " +
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { $script:volPolls++; if ($script:volPolls -lt 3) { return [pscustomobject]@{ DriveLetter = [char]0 } }; [pscustomobject]@{ DriveLetter = [char]'H' } } }; " +
            "$m = Mount-IsoImage -ImagePath 'C:\\test.iso'; " +
            "$delayed = @{ dl = $m.DriveLetter; shouldDismount = $m.ShouldDismount; volPolls = $script:volPolls; msSleeps = @($script:msSleeps); dismounts = $script:dismounts }; " +
            // Persistent missing drive letter retries 3 times, dismounts each time, and throws a clear error.
            "$script:attempts = 0; $script:dismounts = 0; $script:secSleeps = [System.Collections.Generic.List[int]]::new(); " +
            "function Start-Sleep { [CmdletBinding()] param([int]$Seconds, [int]$Milliseconds) if ($PSBoundParameters.ContainsKey('Seconds')) { $script:secSleeps.Add($Seconds) } }; " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) $script:attempts++; [pscustomobject]@{ ImagePath = $ImagePath; Attached = $true } }; " +
            "function Get-Volume { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$DiskImage) process { [pscustomobject]@{ DriveLetter = [char]0 } } }; " +
            "$unassignedErr = ''; " +
            "try { $null = Mount-IsoImage -ImagePath 'C:\\test.iso' -VolumeWaitSeconds 1 } catch { $unassignedErr = $_.Exception.Message }; " +
            "@{ delayed = $delayed; unassigned = @{ err = $unassignedErr; attempts = $script:attempts; dismounts = $script:dismounts; secSleeps = @($script:secSleeps) } } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        var delayed = res["delayed"]!.AsObject();
        Assert.Equal("H", delayed["dl"]!.GetValue<string>());
        Assert.True(delayed["shouldDismount"]!.GetValue<bool>());
        Assert.Equal(3, delayed["volPolls"]!.GetValue<int>());
        Assert.Equal(new[] { 500, 500 }, delayed["msSleeps"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.Equal(0, delayed["dismounts"]!.GetValue<int>());

        var unassigned = res["unassigned"]!.AsObject();
        Assert.Equal(3, unassigned["attempts"]!.GetValue<int>());
        Assert.Equal(3, unassigned["dismounts"]!.GetValue<int>());
        Assert.Equal(new[] { 3, 6 }, unassigned["secSleeps"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.Contains("did not assign a drive letter", unassigned["err"]!.GetValue<string>());
    }

    [Fact]
    public void MountIsoImageExhaustsRetriesWithActionableErrorsAndFailsFastOnNonTransientError()
    {
        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Mount-IsoImage",
            "function Say($m) { Write-Output $m }; " +
            "function Out-Host { [CmdletBinding()] param([Parameter(ValueFromPipeline)]$InputObject) process { } }; " +
            "$script:attempts = 0; $script:dismounts = 0; $script:sleeps = [System.Collections.Generic.List[int]]::new(); " +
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
            // Non-timeout transient error (0x80070015 device not ready) exhausts retries with generic message.
            "$script:attempts = 0; $script:dismounts = 0; $script:sleeps.Clear(); " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) " +
            "  $script:attempts++; " +
            "  $ex = New-Object System.Exception 'The device is not ready.'; " +
            "  $PSCmdlet.ThrowTerminatingError((New-Object System.Management.Automation.ErrorRecord $ex, 'HRESULT 0x80070015,Mount-DiskImage', ([System.Management.Automation.ErrorCategory]::DeviceError), $ImagePath)) " +
            "}; " +
            "$notReadyErr = ''; " +
            "try { $null = Mount-IsoImage -ImagePath 'C:\\test.iso' } catch { $notReadyErr = $_.Exception.Message }; " +
            "$notReadyAttempts = $script:attempts; $notReadyDismounts = $script:dismounts; $notReadySleeps = @($script:sleeps); " +
            // Non-transient error must fail fast on attempt 1 without dismount or sleep.
            "$script:attempts = 0; $script:dismounts = 0; $script:sleeps.Clear(); " +
            "function Mount-DiskImage { [CmdletBinding()] param([string]$ImagePath, [string]$StorageType, [string]$Access, [switch]$PassThru) " +
            "  $script:attempts++; " +
            "  $ex = New-Object System.Exception 'Access is denied.'; " +
            "  $PSCmdlet.ThrowTerminatingError((New-Object System.Management.Automation.ErrorRecord $ex, 'HRESULT 0x80070005,Mount-DiskImage', ([System.Management.Automation.ErrorCategory]::PermissionDenied), $ImagePath)) " +
            "}; " +
            "$fatalErr = ''; " +
            "try { $null = Mount-IsoImage -ImagePath 'C:\\test.iso' } catch { $fatalErr = $_.Exception.Message }; " +
            "@{ timeoutErr = $timeoutErr; timeoutAttempts = $timeoutAttempts; timeoutDismounts = $timeoutDismounts; timeoutSleeps = $timeoutSleeps; notReadyErr = $notReadyErr; notReadyAttempts = $notReadyAttempts; notReadyDismounts = $notReadyDismounts; notReadySleeps = $notReadySleeps; fatalErr = $fatalErr; fatalAttempts = $script:attempts; fatalDismounts = $script:dismounts; fatalSleeps = @($script:sleeps) } | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        Assert.Equal(3, res["timeoutAttempts"]!.GetValue<int>());
        Assert.Equal(3, res["timeoutDismounts"]!.GetValue<int>());
        Assert.Equal(new[] { 3, 6 }, res["timeoutSleeps"]!.AsArray().Select(n => n!.GetValue<int>()));
        var timeoutErr = res["timeoutErr"]!.GetValue<string>();
        Assert.Contains("0x80070079", timeoutErr);
        Assert.Contains("Antivirus", timeoutErr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--eval", timeoutErr);

        Assert.Equal(3, res["notReadyAttempts"]!.GetValue<int>());
        Assert.Equal(3, res["notReadyDismounts"]!.GetValue<int>());
        Assert.Equal(new[] { 3, 6 }, res["notReadySleeps"]!.AsArray().Select(n => n!.GetValue<int>()));
        var notReadyErr = res["notReadyErr"]!.GetValue<string>();
        Assert.Contains("The device is not ready", notReadyErr);
        Assert.DoesNotContain("0x80070079", notReadyErr);

        Assert.Equal(1, res["fatalAttempts"]!.GetValue<int>());
        Assert.Equal(0, res["fatalDismounts"]!.GetValue<int>());
        Assert.Empty(res["fatalSleeps"]!.AsArray());
        Assert.Contains("Access is denied", res["fatalErr"]!.GetValue<string>());
    }

    [Fact]
    public void InvokeWithWindowsImageRoutesWimEsdDirectlyAndGuardsIsoDismount()
    {
        var path = Path.Combine(Ps.Scripts, "build-image.ps1").Replace("'", "''");
        var astRes = JsonNode.Parse(Ps.RunCode(
            $"$errs = $null; $ast = [Management.Automation.Language.Parser]::ParseFile('{path}', [ref]$null, [ref]$errs); " +
            "$cmds = @($ast.FindAll({ param($a) $a -is [Management.Automation.Language.CommandAst] }, $true)); " +
            "$resolveCmd = $cmds | Where-Object { $_.GetCommandName() -eq 'Resolve-Path' } | Select-Object -First 1; " +
            "$invokeCall = $cmds | Where-Object { $_.GetCommandName() -eq 'Invoke-WithWindowsImage' } | Select-Object -First 1; " +
            "$expandCmd = $cmds | Where-Object { $_.GetCommandName() -eq 'Expand-WindowsImage' } | Select-Object -First 1; " +
            "$deleteAfter = $cmds | Where-Object { $_.GetCommandName() -eq 'Remove-Item' -and $_.Extent.Text -match '\\$wim' } | Select-Object -First 1; " +
            "@{ " +
            "  parseErrors = $errs.Count; " +
            "  usesLiteralResolvePath = ($null -ne $resolveCmd -and $resolveCmd.Extent.Text -match '-LiteralPath'); " +
            "  callsHelper = ($null -ne $invokeCall); " +
            "  deletesWimAfterExpand = ($null -ne $expandCmd -and $null -ne $deleteAfter -and $deleteAfter.Extent.StartOffset -gt $expandCmd.Extent.EndOffset) " +
            "} | ConvertTo-Json -Compress"))!.AsObject();

        Assert.Equal(0, astRes["parseErrors"]!.GetValue<int>());
        Assert.True(astRes["usesLiteralResolvePath"]!.GetValue<bool>());
        Assert.True(astRes["callsHelper"]!.GetValue<bool>());
        Assert.True(astRes["deletesWimAfterExpand"]!.GetValue<bool>());

        var res = JsonNode.Parse(Ps.Run("build-image.ps1", "Invoke-WithWindowsImage",
            "function RunCase([string]$img, [bool]$delFlag, [bool]$hasWim, [bool]$shouldDismount, [bool]$throwInAction) { " +
            "  $script:mountIso = 0; $script:mountDisk = 0; $script:dismount = 0; $script:seenWim = $null; $script:seenDel = $null; $err = ''; " +
            "  function Mount-IsoImage([string]$ImagePath) { $script:mountIso++; [pscustomobject]@{ DriveLetter = 'Z'; ShouldDismount = $shouldDismount } }; " +
            "  function Mount-DiskImage { $script:mountDisk++ }; " +
            "  function Dismount-DiskImage([string]$ImagePath) { $script:dismount++ }; " +
            "  function Test-Path { [CmdletBinding()] param([string]$LiteralPath) return ($hasWim -and $LiteralPath -like '*install.wim') }; " +
            "  try { " +
            "    Invoke-WithWindowsImage -ImagePath $img -DeleteExtractedSource:$delFlag -Action { param($w, $d) $script:seenWim = $w; $script:seenDel = $d; if ($throwInAction) { throw 'boom' } } " +
            "  } catch { $err = $_.Exception.Message }; " +
            "  @{ mountIso = $script:mountIso; mountDisk = $script:mountDisk; dismount = $script:dismount; wim = $script:seenWim; del = $script:seenDel; err = $err } " +
            "}; " +
            "@{ " +
            "  wimDirect = RunCase 'C:\\tmp\\install.wim' $false $true $true $false; " +
            "  wimDelete = RunCase 'C:\\tmp\\install.wim' $true  $true $true $false; " +
            "  esdDelete = RunCase 'C:\\tmp\\install.esd' $true  $true $true $false; " +
            "  isoWim    = RunCase 'C:\\tmp\\win11.iso'   $true  $true $true $false; " +
            "  isoEsd    = RunCase 'C:\\tmp\\win11.iso'   $false $false $false $false; " +
            "  isoThrows = RunCase 'C:\\tmp\\win11.iso'   $false $true $true $true; " +
            "  badExt    = RunCase 'C:\\tmp\\win11.img'   $false $true $true $false " +
            "} | ConvertTo-Json -Depth 4 -Compress"))!.AsObject();

        // Direct .wim / .esd never calls Mount-IsoImage, Mount-DiskImage, or Dismount-DiskImage.
        var wimDirect = res["wimDirect"]!.AsObject();
        Assert.Equal(0, wimDirect["mountIso"]!.GetValue<int>());
        Assert.Equal(0, wimDirect["mountDisk"]!.GetValue<int>());
        Assert.Equal(0, wimDirect["dismount"]!.GetValue<int>());
        Assert.Equal(@"C:\tmp\install.wim", wimDirect["wim"]!.GetValue<string>());
        Assert.False(wimDirect["del"]!.GetValue<bool>());

        var wimDelete = res["wimDelete"]!.AsObject();
        Assert.Equal(0, wimDelete["mountIso"]!.GetValue<int>());
        Assert.True(wimDelete["del"]!.GetValue<bool>());

        var esdDelete = res["esdDelete"]!.AsObject();
        Assert.Equal(0, esdDelete["mountIso"]!.GetValue<int>());
        Assert.Equal(@"C:\tmp\install.esd", esdDelete["wim"]!.GetValue<string>());
        Assert.True(esdDelete["del"]!.GetValue<bool>());

        // .iso mounts, dismounts when ShouldDismount is true, and never sets deleteAfterExpand.
        var isoWim = res["isoWim"]!.AsObject();
        Assert.Equal(1, isoWim["mountIso"]!.GetValue<int>());
        Assert.Equal(1, isoWim["dismount"]!.GetValue<int>());
        Assert.Equal(@"Z:\sources\install.wim", isoWim["wim"]!.GetValue<string>());
        Assert.False(isoWim["del"]!.GetValue<bool>());

        // .iso falls back to install.esd and skips dismount when reusing an existing mount (ShouldDismount = false).
        var isoEsd = res["isoEsd"]!.AsObject();
        Assert.Equal(1, isoEsd["mountIso"]!.GetValue<int>());
        Assert.Equal(0, isoEsd["dismount"]!.GetValue<int>());
        Assert.Equal(@"Z:\sources\install.esd", isoEsd["wim"]!.GetValue<string>());

        // Throwing inside action still triggers finally dismount.
        var isoThrows = res["isoThrows"]!.AsObject();
        Assert.Equal(1, isoThrows["dismount"]!.GetValue<int>());
        Assert.Equal("boom", isoThrows["err"]!.GetValue<string>());

        // Unsupported extension fails cleanly without mounting.
        var badExt = res["badExt"]!.AsObject();
        Assert.Equal(0, badExt["mountIso"]!.GetValue<int>());
        Assert.Contains(".wim", badExt["err"]!.GetValue<string>());
    }
}
