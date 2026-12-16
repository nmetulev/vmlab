using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class SecureBootTests
{
    [Fact]
    public void CliNewParsesNoSecureBootFlagAndFormatsSummary()
    {
        var def = Cli.ParseNewArgs(["new"]);
        Assert.Null(def["noSecureBoot"]);

        var alone = Cli.ParseNewArgs(["new", "--no-secure-boot"]);
        Assert.Equal("new", alone["verb"]?.GetValue<string>());
        Assert.Null(alone["name"]);
        Assert.True(alone["noSecureBoot"]?.GetValue<bool>());

        var combined = Cli.ParseNewArgs(["new", "drv1", "--no-secure-boot", "--static-memory", "--memory", "8", "--cpu", "2", "--offline", "--image", "win11"]);
        Assert.Equal("drv1", combined["name"]?.GetValue<string>());
        Assert.True(combined["noSecureBoot"]?.GetValue<bool>());
        Assert.True(combined["staticMemory"]?.GetValue<bool>());
        Assert.Equal(8, combined["memGB"]?.GetValue<int>());
        Assert.Equal(2, combined["cpu"]?.GetValue<int>());
        Assert.True(combined["offline"]?.GetValue<bool>());
        Assert.Equal("win11", combined["image"]?.GetValue<string>());

        var err = Assert.Throws<ArgumentException>(() => Cli.ParseNewArgs(["new", "--bogus"]));
        Assert.Contains("--no-secure-boot", err.Message);

        var offMsg = Cli.NewReadyMessage(new JsonObject
        {
            ["name"] = "drv1", ["sec"] = 42.1, ["image"] = "default", ["windows"] = "Windows 11",
            ["cpu"] = 4, ["memGB"] = 4, ["dynamicMemory"] = true, ["secureBoot"] = false,
        });
        Assert.EndsWith(", no secure boot", offMsg);

        var staticOffMsg = Cli.NewReadyMessage(new JsonObject
        {
            ["name"] = "drv2", ["sec"] = 45.0, ["image"] = "default", ["windows"] = "Windows 11",
            ["cpu"] = 4, ["memGB"] = 8, ["dynamicMemory"] = false, ["secureBoot"] = false,
        });
        Assert.EndsWith("8 GB (static), no secure boot", staticOffMsg);

        var onMsg = Cli.NewReadyMessage(new JsonObject
        {
            ["name"] = "norm1", ["sec"] = 10.0, ["image"] = "default", ["windows"] = "Windows 11",
            ["cpu"] = 4, ["memGB"] = 4, ["dynamicMemory"] = true, ["secureBoot"] = true,
        });
        Assert.DoesNotContain("no secure boot", onMsg);
    }

    [Fact]
    public void HelpNewDocumentsNoSecureBoot()
    {
        var help = Help.ForCommand("new");
        Assert.NotNull(help);
        Assert.Contains("--no-secure-boot", help);
        Assert.Contains("Secure Boot", help);
        Assert.Contains("reset", help);
    }

    [Fact]
    public void McpVmNewSchemaRequestAndFormattingSupportNoSecureBoot()
    {
        var vmNew = Mcp.Tools().Select(t => t!.AsObject()).First(t => t["name"]?.GetValue<string>() == "vm_new");
        var prop = vmNew["inputSchema"]?["properties"]?["no_secure_boot"]?.AsObject();
        Assert.NotNull(prop);
        Assert.Equal("boolean", prop!["type"]?.GetValue<string>());

        var defReq = Mcp.BuildNewRequest(new JsonObject());
        Assert.False(defReq["noSecureBoot"]!.GetValue<bool>());

        var noSbReq = Mcp.BuildNewRequest(JsonNode.Parse("""{"name":"drv1","no_secure_boot":true}""")!.AsObject());
        Assert.Equal("drv1", noSbReq["name"]?.GetValue<string>());
        Assert.True(noSbReq["noSecureBoot"]!.GetValue<bool>());

        var (offText, offErr) = Mcp.Format("vm_new", new JsonObject(), new JsonObject
        {
            ["ok"] = true, ["name"] = "drv1", ["sec"] = 42.0, ["image"] = "default",
            ["windows"] = "Windows 11", ["cpu"] = 4, ["memGB"] = 4, ["dynamicMemory"] = true, ["secureBoot"] = false,
        });
        Assert.False(offErr);
        Assert.Contains(", no secure boot.", offText);

        var (staticOffText, staticOffErr) = Mcp.Format("vm_new", new JsonObject(), new JsonObject
        {
            ["ok"] = true, ["name"] = "drv2", ["sec"] = 45.0, ["image"] = "default",
            ["windows"] = "Windows 11", ["cpu"] = 4, ["memGB"] = 8, ["dynamicMemory"] = false, ["secureBoot"] = false,
        });
        Assert.False(staticOffErr);
        Assert.Contains("8 GB (static), no secure boot.", staticOffText);

        var (onText, onErr) = Mcp.Format("vm_new", new JsonObject(), new JsonObject
        {
            ["ok"] = true, ["name"] = "norm1", ["sec"] = 10.0, ["image"] = "default",
            ["windows"] = "Windows 11", ["cpu"] = 4, ["memGB"] = 4, ["dynamicMemory"] = true, ["secureBoot"] = true,
        });
        Assert.False(onErr);
        Assert.DoesNotContain("no secure boot", onText);
    }

    [Theory]
    [InlineData("""{"verb":"new"}""", true)]
    [InlineData("""{"verb":"new","noSecureBoot":false}""", true)]
    [InlineData("""{"verb":"new","noSecureBoot":true}""", false)]
    public void StandbyEligibilityExcludesNoSecureBoot(string json, bool expected)
    {
        var req = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(expected, PipeServer.IsStandbyEligible(req, "default"));
    }

    [Fact]
    public void PowerShellNewWithNoSecureBootBypassesStandbyAndDisablesSecureBootBeforeStart()
    {
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var dir = Directory.CreateTempSubdirectory("vmlab-secboot-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            File.WriteAllText(Path.Combine(imgDir, "master.vhdx"), "fake-base");
            var rNoSb = Path.Combine(dir, "nosb.json");
            var rStaticNoSb = Path.Combine(dir, "static-nosb.json");
            var rDef = Path.Combine(dir, "def.json");
            var rFalse = Path.Combine(dir, "false.json");
            var rStandby = Path.Combine(dir, "standby.json");
            var rFail = Path.Combine(dir, "fail.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','Test-StandbyEnabled','Get-ImageFileIdentity','Get-ExpectedStandbyNote','Get-VmMemoryConfig','Set-VmMemoryMode','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }
                $images = '{{imgDir}}'; $clones = '{{cloneDir}}'; $PSScriptRoot = '{{dir}}'
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $script:cleanCheckpoint = 'vmlab-clean'
                $script:helperHash = 'h1'
                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $true; allowedSids = @('S-1-5-21-1') }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{ default = [pscustomobject]@{ file = 'master.vhdx'; windows = 'Windows 11' } }
                }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                function Get-DefaultSwitchGateway { '172.25.0.1' }
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) }
                function Set-VMKeyProtector { param($VMName, [switch]$NewLocalKeyProtector) }
                function Enable-VMTPM { param($VMName) }
                function Set-VMVideo { param($VMName, $HorizontalResolution, $VerticalResolution, $ResolutionType) }
                function Set-InternetOnly($n) { }
                function Enable-VMIntegrationService { param($VMName, $Name) }
                function Wait-Desktop { param([switch]$Resuming) }
                function Invoke-Vm { param([switch]$AllowRetry, [scriptblock]$ScriptBlock) }
                function Get-VM { param([string]$Name, $ErrorAction) @() }

                $script:events = New-Object System.Collections.Generic.List[string]
                $script:progress = New-Object System.Collections.Generic.List[string]
                $script:claimCalls = 0
                $script:allowClaim = $false
                function Progress($m) { $script:progress.Add("$m") }
                function New-VM {
                  param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName)
                  $script:events.Add("New-VM:$Name")
                  [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name; Notes = ''; State = 'Off' }
                }
                function Set-VM {
                  param($VM, $Name, $ProcessorCount, [switch]$StaticMemory, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes)
                  $n = if ($VM) { $VM.Name } else { $Name }
                  if ($Notes) { $script:events.Add("Notes:$n`:$Notes") }
                }
                function Set-VMMemory {
                  param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer)
                }
                function Set-VMFirmware {
                  param($VMName, $EnableSecureBoot)
                  $script:events.Add("Set-VMFirmware:$VMName`:$EnableSecureBoot")
                  if ($VMName -eq 'fail1') { throw 'simulated firmware error' }
                }
                function Start-VM { param($Name) $script:events.Add("Start-VM:$Name") }
                function Remove-VmAndDisks {
                  param([string]$VmName, [Nullable[guid]]$VmId, [string]$FallbackVhd, [switch]$IgnoreMissing)
                  $script:events.Add("Remove-VmAndDisks:$VmName`:$([bool]$VmId)`:$([bool]$FallbackVhd)")
                }
                function Try-ClaimStandby {
                  param($targetName, $expectedNote, $owner, [switch]$AlreadyLocked)
                  $script:claimCalls++
                  $script:allowClaim
                }

                # 1) -NoSecureBoot 'true' must bypass standby even with default CPU/RAM/image and disable Secure Boot before owner Notes and Start-VM.
                Invoke-Request -Verb 'new' -Name 'drv1' -Owner 'S-1-5-21-1' -Admin 'false' -NoSecureBoot 'true' -Result '{{rNoSb}}'
                $noSbEvents = $script:events -join '|'
                $noSbProg = $script:progress -join '|'
                $script:events.Clear(); $script:progress.Clear()

                # 2) Combined -StaticMemory 'true' and -NoSecureBoot 'true' emits both in Progress text.
                Invoke-Request -Verb 'new' -Name 'drv2' -Owner 'S-1-5-21-1' -Admin 'false' -StaticMemory 'true' -NoSecureBoot 'true' -Result '{{rStaticNoSb}}'
                $staticNoSbProg = $script:progress -join '|'
                $script:events.Clear(); $script:progress.Clear()

                # 3) Omitted -NoSecureBoot (cold) must not call Set-VMFirmware.
                Invoke-Request -Verb 'new' -Name 'norm1' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'false' -Result '{{rDef}}'
                $defEvents = $script:events -join '|'
                $script:events.Clear(); $script:progress.Clear()

                # 4) Explicit -NoSecureBoot 'false' (cold) must not call Set-VMFirmware.
                Invoke-Request -Verb 'new' -Name 'norm2' -Owner 'S-1-5-21-1' -Admin 'false' -NoSecureBoot 'false' -AllowStandby 'false' -Result '{{rFalse}}'
                $falseEvents = $script:events -join '|'
                $script:events.Clear(); $script:progress.Clear()

                $noSbClaimCalls = $script:claimCalls

                # 5) Positive standby claim: AllowStandby 'true' with -NoSecureBoot omitted claims standby and never calls Set-VMFirmware.
                $script:allowClaim = $true
                Invoke-Request -Verb 'new' -Name 'sb1' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'true' -Result '{{rStandby}}'
                $sbEvents = $script:events -join '|'
                $sbClaimCalls = $script:claimCalls - $noSbClaimCalls
                $script:allowClaim = $false
                $script:events.Clear(); $script:progress.Clear()

                # 6) Fault injection: Set-VMFirmware failure rolls back VM + disk, skips owner Notes and Start-VM, and returns ok=false.
                Invoke-Request -Verb 'new' -Name 'fail1' -Owner 'S-1-5-21-1' -Admin 'false' -NoSecureBoot 'true' -Result '{{rFail}}'
                $failEvents = $script:events -join '|'

                "noSbClaimCalls=$noSbClaimCalls`nsbClaimCalls=$sbClaimCalls`nNOSB=$noSbEvents`nNOSB_PROG=$noSbProg`nSTATIC_NOSB_PROG=$staticNoSbProg`nDEF=$defEvents`nFALSE=$falseEvents`nSB=$sbEvents`nFAIL=$failEvents"
                """;
            var output = Ps.RunCode(code);
            var lines = output.Split('\n').Select(l => l.Trim()).ToArray();
            var noSbLine = lines.First(l => l.StartsWith("NOSB="));
            var noSbProgLine = lines.First(l => l.StartsWith("NOSB_PROG="));
            var staticNoSbProgLine = lines.First(l => l.StartsWith("STATIC_NOSB_PROG="));
            var defLine = lines.First(l => l.StartsWith("DEF="));
            var falseLine = lines.First(l => l.StartsWith("FALSE="));
            var sbLine = lines.First(l => l.StartsWith("SB="));
            var failLine = lines.First(l => l.StartsWith("FAIL="));

            Assert.Contains("noSbClaimCalls=0", lines);
            Assert.Contains("sbClaimCalls=1", lines);

            // Ordering: New-VM -> Set-VMFirmware Off -> owner Set-VM -Notes -> Start-VM
            var newIdx = noSbLine.IndexOf("New-VM:drv1", StringComparison.Ordinal);
            var fwIdx = noSbLine.IndexOf("Set-VMFirmware:drv1:Off", StringComparison.Ordinal);
            var ownerNotesIdx = noSbLine.IndexOf("Notes:drv1:vmlab;S-1-5-21-1", StringComparison.Ordinal);
            var startIdx = noSbLine.IndexOf("Start-VM:drv1", StringComparison.Ordinal);
            Assert.True(newIdx > 0 && fwIdx > newIdx && ownerNotesIdx > fwIdx && startIdx > ownerNotesIdx, noSbLine);
            Assert.Contains("4 GB, no secure boot)", noSbProgLine);
            Assert.Contains("4 GB static, no secure boot)", staticNoSbProgLine);

            var noSbRes = JsonNode.Parse(File.ReadAllText(rNoSb))!.AsObject();
            Assert.True(noSbRes["ok"]!.GetValue<bool>(), noSbRes.ToJsonString());
            Assert.False(noSbRes["secureBoot"]!.GetValue<bool>());
            Assert.False(noSbRes["standby"]!.GetValue<bool>());

            var staticNoSbRes = JsonNode.Parse(File.ReadAllText(rStaticNoSb))!.AsObject();
            Assert.True(staticNoSbRes["ok"]!.GetValue<bool>(), staticNoSbRes.ToJsonString());
            Assert.False(staticNoSbRes["dynamicMemory"]!.GetValue<bool>());
            Assert.False(staticNoSbRes["secureBoot"]!.GetValue<bool>());

            Assert.DoesNotContain("Set-VMFirmware:", defLine);
            var defRes = JsonNode.Parse(File.ReadAllText(rDef))!.AsObject();
            Assert.True(defRes["ok"]!.GetValue<bool>(), defRes.ToJsonString());
            Assert.True(defRes["secureBoot"]!.GetValue<bool>());

            Assert.DoesNotContain("Set-VMFirmware:", falseLine);
            var falseRes = JsonNode.Parse(File.ReadAllText(rFalse))!.AsObject();
            Assert.True(falseRes["ok"]!.GetValue<bool>(), falseRes.ToJsonString());
            Assert.True(falseRes["secureBoot"]!.GetValue<bool>());

            // Positive standby claim: no Set-VMFirmware, standby=true, secureBoot=true
            Assert.DoesNotContain("Set-VMFirmware:", sbLine);
            Assert.DoesNotContain("New-VM:", sbLine);
            Assert.Contains("Start-VM:sb1", sbLine);
            var sbRes = JsonNode.Parse(File.ReadAllText(rStandby))!.AsObject();
            Assert.True(sbRes["ok"]!.GetValue<bool>(), sbRes.ToJsonString());
            Assert.True(sbRes["standby"]!.GetValue<bool>());
            Assert.True(sbRes["secureBoot"]!.GetValue<bool>());

            // Fault injection rollback: ok=false, Start-VM skipped, owner Notes skipped, Remove-VmAndDisks called
            Assert.Contains("Set-VMFirmware:fail1:Off", failLine);
            Assert.DoesNotContain("Notes:fail1:vmlab;S-1-5-21-1", failLine);
            Assert.DoesNotContain("Start-VM:fail1", failLine);
            Assert.Contains("Remove-VmAndDisks:fail1:True:True", failLine);
            var failRes = JsonNode.Parse(File.ReadAllText(rFail))!.AsObject();
            Assert.False(failRes["ok"]!.GetValue<bool>());
            Assert.Contains("simulated firmware error", failRes["error"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
