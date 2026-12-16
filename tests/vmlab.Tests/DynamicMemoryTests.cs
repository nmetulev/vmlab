using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class DynamicMemoryTests
{
    [Fact]
    public void CliNewParsesStaticMemoryFlag()
    {
        var def = Cli.ParseNewArgs(["new"]);
        Assert.Equal("new", def["verb"]?.GetValue<string>());
        Assert.Null(def["staticMemory"]);

        var pinned = Cli.ParseNewArgs(["new", "bench", "--static-memory", "--memory", "8", "--cpu", "2", "--offline"]);
        Assert.Equal("bench", pinned["name"]?.GetValue<string>());
        Assert.True(pinned["staticMemory"]?.GetValue<bool>());
        Assert.Equal(8, pinned["memGB"]?.GetValue<int>());
        Assert.Equal(2, pinned["cpu"]?.GetValue<int>());
        Assert.True(pinned["offline"]?.GetValue<bool>());

        var err = Assert.Throws<ArgumentException>(() => Cli.ParseNewArgs(["new", "--bogus"]));
        Assert.Contains("--static-memory", err.Message);
    }

    [Fact]
    public void McpVmNewSchemaAndRequestSupportStaticMemory()
    {
        var vmNew = Mcp.Tools().Select(t => t!.AsObject()).First(t => t["name"]?.GetValue<string>() == "vm_new");
        var prop = vmNew["inputSchema"]?["properties"]?["static_memory"]?.AsObject();
        Assert.NotNull(prop);
        Assert.Equal("boolean", prop!["type"]?.GetValue<string>());

        var defReq = Mcp.BuildNewRequest(new JsonObject());
        Assert.False(defReq["staticMemory"]!.GetValue<bool>());
        Assert.Equal(4, defReq["memGB"]!.GetValue<int>());

        var staticReq = Mcp.BuildNewRequest(JsonNode.Parse("""{"name":"b1","memory_gb":8,"static_memory":true}""")!.AsObject());
        Assert.Equal("b1", staticReq["name"]?.GetValue<string>());
        Assert.Equal(8, staticReq["memGB"]!.GetValue<int>());
        Assert.True(staticReq["staticMemory"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("""{"verb":"new"}""", true)]
    [InlineData("""{"verb":"new","cpu":4,"memGB":4,"image":"default"}""", true)]
    [InlineData("""{"verb":"new","staticMemory":true}""", false)]
    [InlineData("""{"verb":"new","offline":true}""", false)]
    [InlineData("""{"verb":"new","cpu":2,"memGB":4}""", false)]
    [InlineData("""{"verb":"new","cpu":4,"memGB":8}""", false)]
    [InlineData("""{"verb":"new","image":"other"}""", false)]
    public void StandbyEligibilityExcludesStaticMemoryAndCustomConfigs(string json, bool expected)
    {
        var req = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(expected, PipeServer.IsStandbyEligible(req, "default"));
    }

    [Theory]
    [InlineData(4, 2677, true, "2.6/4 GB")]
    [InlineData(4, 4095, true, "4.0/4 GB")]
    [InlineData(4, 0, true, "4 GB")]
    [InlineData(4, 4096, false, "4 GB (static)")]
    [InlineData(8, 0, false, "8 GB (static)")]
    [InlineData(4, null, null, "4 GB")]
    public void CliAndMcpFormatMemoryForDynamicStaticAndLegacyVms(int memGB, int? assignedMb, bool? dynamic, string expectedMem)
    {
        var vm = new JsonObject
        {
            ["name"] = "demo",
            ["state"] = assignedMb > 0 ? "Running" : "Off",
            ["uptime"] = 12,
            ["cpu"] = 4,
            ["memGB"] = memGB,
            ["image"] = "default",
            ["windows"] = "Windows 11 Enterprise, 26100.1742",
        };
        if (assignedMb is not null) vm["memAssignedMB"] = assignedMb.Value;
        if (dynamic is not null) vm["dynamicMemory"] = dynamic.Value;

        Assert.Equal(expectedMem, Cli.Memory(vm));
        Assert.Contains(expectedMem, Cli.FormatListTable(new JsonArray(vm.DeepClone())));
        Assert.Contains($", {expectedMem}, ", Mcp.FormatList(new JsonArray(vm.DeepClone())));
    }

    [Theory]
    [InlineData(1, false, true, 1L << 30, 1L << 30, 1L << 30, 20)]
    [InlineData(2, false, true, 2L << 30, 1L << 30, 2L << 30, 20)]
    [InlineData(4, false, true, 2L << 30, 1L << 30, 4L << 30, 20)]
    [InlineData(8, false, true, 2L << 30, 1L << 30, 8L << 30, 20)]
    [InlineData(4, true, false, 4L << 30, 4L << 30, 4L << 30, 0)]
    public void PowerShellMemoryConfigMatchesSpec(int memGB, bool isStatic, bool expDynamic, long expStartup, long expMin, long expMax, int expBuffer)
    {
        var call = $"$c = Get-VmMemoryConfig {memGB} ${(isStatic ? "true" : "false")}; \"$($c.Dynamic)|$($c.StartupBytes)|$($c.MinimumBytes)|$($c.MaximumBytes)|$($c.Buffer)\"";
        var actual = Ps.Run("vmlab-core.ps1", "Get-VmMemoryConfig", call);
        Assert.Equal($"{expDynamic}|{expStartup}|{expMin}|{expMax}|{expBuffer}", actual);
    }

    [Fact]
    public void PowerShellListMemoryInfoReportsMaxAndAssignedInsteadOfStartup()
    {
        var call = @"
          $dynRun = [pscustomobject]@{ DynamicMemoryEnabled = $true;  MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = [int64]2677 * 1MB }
          $dynOff = [pscustomobject]@{ DynamicMemoryEnabled = $true;  MemoryStartup = 2GB; MemoryMaximum = 4GB; MemoryAssigned = 0L }
          $staRun = [pscustomobject]@{ DynamicMemoryEnabled = $false; MemoryStartup = 4GB; MemoryMaximum = 1TB; MemoryAssigned = 4GB }
          $a = Get-VmMemoryInfo $dynRun
          $b = Get-VmMemoryInfo $dynOff
          $c = Get-VmMemoryInfo $staRun
          ""$($a.memGB)/$($a.memAssignedMB)/$($a.dynamicMemory);$($b.memGB)/$($b.memAssignedMB)/$($b.dynamicMemory);$($c.memGB)/$($c.memAssignedMB)/$($c.dynamicMemory)""
        ";
        Assert.Equal("4/2677/True;4/0/True;4/4096/False", Ps.Run("vmlab-core.ps1", "Get-VmMemoryInfo", call));
    }

    [Fact]
    public void StandbyPrepareConfiguresDynamicMemoryBeforeCleanCheckpointAndStaticNewBypassesStandby()
    {
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var dir = Directory.CreateTempSubdirectory("vmlab-dynmem-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            File.WriteAllText(Path.Combine(imgDir, "master.vhdx"), "fake-base");
            var rStandby = Path.Combine(dir, "standby.json");
            var rStatic = Path.Combine(dir, "static.json");
            var rDyn = Path.Combine(dir, "dyn.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','Test-StandbyEnabled','Get-ImageFileIdentity','Get-ExpectedStandbyNote','Get-VmMemoryConfig','Set-VmMemoryMode','Get-HostTotalMemoryGB','Test-StandbyBlockedByLowRam','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-Request') {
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
                function Progress($m) { }
                function Get-CimInstance($ClassName) { [pscustomobject]@{ FreePhysicalMemory = 16MB } }
                function Get-FreeDiskGB($p) { 50.0 }
                function Get-DefaultSwitchGateway { '172.25.0.1' }
                function New-VHD { param($Path, $ParentPath, [switch]$Differencing) }
                function Set-VMKeyProtector { param($VMName, [switch]$NewLocalKeyProtector) }
                function Enable-VMTPM { param($VMName) }
                function Set-VMVideo { param($VMName, $HorizontalResolution, $VerticalResolution, $ResolutionType) }
                function Set-InternetOnly($n) { }
                function Enable-VMIntegrationService { param($VMName, $Name) }
                function Wait-Desktop { }
                function Invoke-Vm { param([switch]$AllowRetry, [scriptblock]$ScriptBlock) }
                function Save-VM { param($Name) }

                $script:events = New-Object System.Collections.Generic.List[string]
                $script:standbyVm = $null
                $script:claimCalls = 0
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  if ($Name -and $script:standbyVm -and $script:standbyVm.Name -eq $Name) { return $script:standbyVm }
                  if (-not $Name -and $script:standbyVm) { return @($script:standbyVm) }
                  @()
                }
                function New-VM {
                  param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName)
                  $script:events.Add("New-VM:$($Name):$MemoryStartupBytes")
                  $obj = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name; Notes = ''; State = $(if ($Name -like 'vmlab-standby-*') { 'Saved' } else { 'Off' }) }
                  if ($Name -like 'vmlab-standby-*') { $script:standbyVm = $obj }
                  return $obj
                }
                function Set-VM {
                  param($VM, $Name, $ProcessorCount, [switch]$StaticMemory, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes)
                  $n = if ($VM) { $VM.Name } else { $Name }
                  if ($StaticMemory) { $script:events.Add("Set-VM-Static:$n") }
                  if ($Notes -and $VM) { $VM.Notes = $Notes; $script:events.Add("Notes:$Notes") }
                }
                function Set-VMMemory {
                  param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer)
                  $script:events.Add("Set-VMMemory:$VMName`:$DynamicMemoryEnabled`:$StartupBytes`:$MinimumBytes`:$MaximumBytes`:$Buffer")
                }
                function Start-VM { param($Name) $script:events.Add("Start-VM:$Name") }
                function Checkpoint-VM { param($Name, $SnapshotName) $script:events.Add("Checkpoint-VM:$Name`:$SnapshotName") }
                function Try-ClaimStandby($n, $e, $o) { $script:claimCalls++; $false }

                # 1) standby-prepare must configure Dynamic Memory BEFORE Start-VM and Checkpoint-VM vmlab-clean.
                Invoke-Request -Verb 'standby-prepare' -Result '{{rStandby}}'
                $sbEvents = $script:events -join '|'
                $script:events.Clear()

                # 2) new with -StaticMemory 'true' must bypass Try-ClaimStandby and configure -StaticMemory (4 GB startup).
                Invoke-Request -Verb 'new' -Name 'pin1' -Owner 'S-1-5-21-1' -Admin 'false' -StaticMemory 'true' -Result '{{rStatic}}'
                $stEvents = $script:events -join '|'
                $script:events.Clear()

                # 3) cold dynamic new (8 GB) must configure Dynamic Memory with 2 GB startup, 1 GB min, 8 GB max, 20% buffer.
                Invoke-Request -Verb 'new' -Name 'dyn8' -Owner 'S-1-5-21-1' -Admin 'false' -MemGB 8 -AllowStandby 'false' -Result '{{rDyn}}'
                $dynEvents = $script:events -join '|'

                "claimCalls=$($script:claimCalls)`nSB=$sbEvents`nST=$stEvents`nDYN=$dynEvents"
                """;
            var output = Ps.RunCode(code);
            var lines = output.Split('\n').Select(l => l.Trim()).ToArray();
            var sbLine = lines.First(l => l.StartsWith("SB="));
            var stLine = lines.First(l => l.StartsWith("ST="));
            var dynLine = lines.First(l => l.StartsWith("DYN="));

            Assert.Contains("claimCalls=0", lines);

            var sbRes = JsonNode.Parse(File.ReadAllText(rStandby))!.AsObject();
            Assert.True(sbRes["ok"]!.GetValue<bool>(), sbRes.ToJsonString());
            Assert.True(sbRes["ready"]!.GetValue<bool>(), sbRes.ToJsonString());

            // Standby: New-VM 2GB -> Set-VMMemory (True, 2GB, 1GB, 4GB, 20) -> Start-VM -> Checkpoint-VM vmlab-clean -> Notes ending with ;dyn
            var memIdx = sbLine.IndexOf("Set-VMMemory:", StringComparison.Ordinal);
            var startIdx = sbLine.IndexOf("Start-VM:", StringComparison.Ordinal);
            var ckptIdx = sbLine.IndexOf("Checkpoint-VM:", StringComparison.Ordinal);
            Assert.True(memIdx > 0 && startIdx > memIdx && ckptIdx > startIdx, sbLine);
            Assert.Contains($":True:{2L << 30}:{1L << 30}:{4L << 30}:20", sbLine);
            Assert.Contains(":vmlab-clean", sbLine);
            Assert.Contains(";dyn", sbLine);
            Assert.DoesNotContain("Set-VM-Static:", sbLine);

            // Static new: 4 GB startup, Set-VM -StaticMemory, no Set-VMMemory
            Assert.Contains($"New-VM:pin1:{4L << 30}", stLine);
            Assert.Contains("Set-VM-Static:pin1", stLine);
            Assert.DoesNotContain("Set-VMMemory:", stLine);
            var staticRes = JsonNode.Parse(File.ReadAllText(rStatic))!.AsObject();
            Assert.True(staticRes["ok"]!.GetValue<bool>());
            Assert.False(staticRes["dynamicMemory"]!.GetValue<bool>());

            // Cold 8 GB dynamic new: 2 GB startup, 1 GB min, 8 GB max, 20% buffer
            Assert.Contains($"New-VM:dyn8:{2L << 30}", dynLine);
            Assert.Contains($"Set-VMMemory:dyn8:True:{2L << 30}:{1L << 30}:{8L << 30}:20", dynLine);
            Assert.DoesNotContain("Set-VM-Static:", dynLine);
            var dynRes = JsonNode.Parse(File.ReadAllText(rDyn))!.AsObject();
            Assert.True(dynRes["ok"]!.GetValue<bool>());
            Assert.True(dynRes["dynamicMemory"]!.GetValue<bool>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
