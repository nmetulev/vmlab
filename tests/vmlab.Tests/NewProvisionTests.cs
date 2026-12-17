using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class NewProvisionTests
{
    [Fact]
    public void CliNewParsesProvisionFlagAndFormatsSummary()
    {
        var dir = Directory.CreateTempSubdirectory("vmlab-cli-prov-").FullName;
        try
        {
            foreach (var (fileName, expectedExt) in new[]
            {
                ("dev-box.dsc.yaml", ".dsc.yaml"),
                ("dev.winget", ".winget"),
                ("config.yaml", ".yaml"),
                ("setup.ps1", ".ps1"),
            })
            {
                var p = Path.Combine(dir, fileName);
                File.WriteAllText(p, "# test provision");
                var req = Cli.ParseNewArgs(["new", "--provision", p]);
                Assert.Equal("new", req["verb"]?.GetValue<string>());
                Assert.Equal(fileName, req["provisionName"]?.GetValue<string>());
                Assert.Equal(expectedExt, req["provisionExt"]?.GetValue<string>());
                Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("# test provision")), req["provisionContentBase64"]?.GetValue<string>());
            }

            // Combined with all other 'new' options using injectable reader.
            string? receivedPath = null;
            var combined = Cli.ParseNewArgs(
                ["new", "dev1", "--image", "win11", "--cpu", "6", "--memory", "8", "--static-memory", "--offline", "--no-secure-boot", "--provision", @".\dev-box.dsc.yaml"],
                readProvision: path =>
                {
                    receivedPath = path;
                    return new ImageBuilder.ProvisionPayload("dev-box.dsc.yaml", ".dsc.yaml", "cHJvcGVydGllczoge30=");
                });
            Assert.Equal(@".\dev-box.dsc.yaml", receivedPath);
            Assert.Equal("dev1", combined["name"]?.GetValue<string>());
            Assert.Equal("win11", combined["image"]?.GetValue<string>());
            Assert.Equal(6, combined["cpu"]?.GetValue<int>());
            Assert.Equal(8, combined["memGB"]?.GetValue<int>());
            Assert.True(combined["staticMemory"]?.GetValue<bool>());
            Assert.True(combined["offline"]?.GetValue<bool>());
            Assert.True(combined["noSecureBoot"]?.GetValue<bool>());
            Assert.Equal("dev-box.dsc.yaml", combined["provisionName"]?.GetValue<string>());
            Assert.Equal(".dsc.yaml", combined["provisionExt"]?.GetValue<string>());
            Assert.Equal("cHJvcGVydGllczoge30=", combined["provisionContentBase64"]?.GetValue<string>());

            // Missing value, flag-as-value, unsupported extension, and usage string.
            Assert.Throws<ArgumentException>(() => Cli.ParseNewArgs(["new", "--provision"]));
            Assert.Throws<ArgumentException>(() => Cli.ParseNewArgs(["new", "--provision", "--offline"]));
            var badExt = Path.Combine(dir, "notes.txt");
            File.WriteAllText(badExt, "nope");
            Assert.Throws<ArgumentException>(() => Cli.ParseNewArgs(["new", "--provision", badExt]));
            var err = Assert.Throws<ArgumentException>(() => Cli.ParseNewArgs(["new", "--bogus"]));
            Assert.Contains("--provision <file>", err.Message);

            // Ready summary includes provisioned file only when present.
            var provMsg = Cli.NewReadyMessage(new JsonObject
            {
                ["name"] = "dev1", ["sec"] = 48.2, ["image"] = "default", ["windows"] = "Windows 11",
                ["cpu"] = 4, ["memGB"] = 4, ["dynamicMemory"] = true, ["secureBoot"] = true,
                ["provision"] = "dev-box.dsc.yaml",
            });
            Assert.EndsWith(", provisioned with 'dev-box.dsc.yaml'", provMsg);

            var plainMsg = Cli.NewReadyMessage(new JsonObject
            {
                ["name"] = "dev2", ["sec"] = 10.1, ["image"] = "default", ["windows"] = "Windows 11",
                ["cpu"] = 4, ["memGB"] = 4, ["dynamicMemory"] = true, ["secureBoot"] = true,
            });
            Assert.DoesNotContain("provisioned", plainMsg);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void HelpNewDocumentsProvisionAndResetBehavior()
    {
        var help = Help.ForCommand("new");
        Assert.NotNull(help);
        Assert.Contains("--provision <file>", help);
        Assert.Contains(".dsc.yaml", help);
        Assert.Contains(".ps1", help);
        Assert.Contains("vmlab-admin", help);
        Assert.Contains("vmlab reset", help);
        Assert.Contains("vmlab image save", help);
    }

    [Fact]
    public void McpVmNewSchemaRequestRootConfinementAndFormattingSupportProvision()
    {
        var vmNew = Mcp.Tools().Select(t => t!.AsObject()).First(t => t["name"]?.GetValue<string>() == "vm_new");
        var prop = vmNew["inputSchema"]?["properties"]?["provision"]?.AsObject();
        Assert.NotNull(prop);
        Assert.Equal("string", prop!["type"]?.GetValue<string>());
        Assert.Contains(".dsc.yaml", prop["description"]?.GetValue<string>());

        var root = Directory.CreateTempSubdirectory("vmlab-mcp-prov-root-").FullName;
        var outside = Directory.CreateTempSubdirectory("vmlab-mcp-prov-out-").FullName;
        var junc = Path.Combine(root, "linked");
        try
        {
            var localDsc = Path.Combine(root, "dev-box.dsc.yaml");
            var outsidePs1 = Path.Combine(outside, "secret.ps1");
            File.WriteAllText(localDsc, "properties: {}");
            File.WriteAllText(outsidePs1, "Write-Output 'escape'");
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junc}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false })!)
            {
                p.WaitForExit();
                Assert.Equal(0, p.ExitCode);
            }

            // Omitting provision produces no provision payload fields.
            var plainReq = Mcp.BuildNewRequest(new JsonObject { ["name"] = "plain1" }, root: root);
            Assert.Null(plainReq["provisionName"]);
            Assert.Null(plainReq["provisionExt"]);
            Assert.Null(plainReq["provisionContentBase64"]);

            // Relative path inside root reads and attaches validated payload.
            var okReq = Mcp.BuildNewRequest(
                JsonNode.Parse("""{"name":"dev1","provision":"dev-box.dsc.yaml"}""")!.AsObject(),
                root: root);
            Assert.Equal("dev-box.dsc.yaml", okReq["provisionName"]?.GetValue<string>());
            Assert.Equal(".dsc.yaml", okReq["provisionExt"]?.GetValue<string>());
            Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("properties: {}")), okReq["provisionContentBase64"]?.GetValue<string>());

            // Paths outside --root and links inside --root are rejected BEFORE readProvision runs.
            bool readerCalled = false;
            ImageBuilder.ProvisionPayload FailIfCalled(string _)
            {
                readerCalled = true;
                throw new InvalidOperationException("readProvision must not run for blocked paths");
            }

            var exTraversal = Assert.Throws<ArgumentException>(() =>
                Mcp.BuildNewRequest(new JsonObject { ["provision"] = @"..\escape.ps1" }, root: root, readProvision: FailIfCalled));
            Assert.Contains("inside", exTraversal.Message, StringComparison.OrdinalIgnoreCase);

            var exOutside = Assert.Throws<ArgumentException>(() =>
                Mcp.BuildNewRequest(new JsonObject { ["provision"] = outsidePs1 }, root: root, readProvision: FailIfCalled));
            Assert.Contains("inside", exOutside.Message, StringComparison.OrdinalIgnoreCase);

            var exLink = Assert.Throws<ArgumentException>(() =>
                Mcp.BuildNewRequest(new JsonObject { ["provision"] = @"linked\secret.ps1" }, root: root, readProvision: FailIfCalled));
            Assert.Contains("link", exLink.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(readerCalled);

            // Empty/non-string provision values are rejected.
            Assert.Throws<ArgumentException>(() => Mcp.BuildNewRequest(new JsonObject { ["provision"] = "" }, root: root));
            Assert.Throws<ArgumentException>(() => Mcp.BuildNewRequest(new JsonObject { ["provision"] = "   " }, root: root));
            Assert.Throws<ArgumentException>(() => Mcp.BuildNewRequest(new JsonObject { ["provision"] = 123 }, root: root));
            Assert.Throws<ArgumentException>(() => Mcp.BuildNewRequest(new JsonObject { ["provision"] = new JsonArray() }, root: root));

            // MCP vm_new response formatting.
            var (provText, provErr) = Mcp.Format("vm_new", new JsonObject(), new JsonObject
            {
                ["ok"] = true, ["name"] = "dev1", ["sec"] = 48.0, ["image"] = "default",
                ["windows"] = "Windows 11", ["cpu"] = 4, ["memGB"] = 4, ["dynamicMemory"] = true,
                ["secureBoot"] = true, ["provision"] = "dev-box.dsc.yaml",
            });
            Assert.False(provErr);
            Assert.Contains(", provisioned with 'dev-box.dsc.yaml'.", provText);

            var (plainText, plainErr) = Mcp.Format("vm_new", new JsonObject(), new JsonObject
            {
                ["ok"] = true, ["name"] = "plain1", ["sec"] = 10.0, ["image"] = "default",
                ["windows"] = "Windows 11", ["cpu"] = 4, ["memGB"] = 4, ["dynamicMemory"] = true,
                ["secureBoot"] = true,
            });
            Assert.False(plainErr);
            Assert.DoesNotContain("provisioned", plainText);
        }
        finally
        {
            if (Directory.Exists(junc)) Directory.Delete(junc);
            try { Directory.Delete(root, true); } catch { }
            try { Directory.Delete(outside, true); } catch { }
        }
    }

    [Fact]
    public void ServiceStagesValidatesNewProvisionAndKeepsStandbyEligible()
    {
        var reqWithProvision = new JsonObject
        {
            ["verb"] = "new",
            ["provisionName"] = "dev-box.dsc.yaml",
            ["provisionExt"] = ".dsc.yaml",
            ["provisionContentBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("properties: {}")),
        };

        // Standby eligibility stays true for default 'new --provision' requests, and false when non-default flags are set.
        Assert.True(PipeServer.IsStandbyEligible(reqWithProvision, "default"));
        var offlineProvision = reqWithProvision.DeepClone().AsObject();
        offlineProvision["offline"] = true;
        Assert.False(PipeServer.IsStandbyEligible(offlineProvision, "default"));

        var stage = Directory.CreateTempSubdirectory("vmlab-svc-prov-").FullName;
        try
        {
            // No provision fields -> no-op.
            var plainArgs = new List<string>();
            Assert.Null(PipeServer.StageNewProvision(new JsonObject { ["verb"] = "new" }, stage, plainArgs));
            Assert.Empty(plainArgs);

            // Valid provision payload -> stages file inside stageDir and adds -Provision / -ProvisionName.
            var args = new List<string>();
            var staged = PipeServer.StageNewProvision(reqWithProvision, stage, args);
            Assert.NotNull(staged);
            Assert.Equal(Path.Combine(stage, "provision.dsc.yaml"), staged);
            Assert.True(File.Exists(staged));
            Assert.Equal("properties: {}", File.ReadAllText(staged!));
            Assert.Equal(["-Provision", staged, "-ProvisionName", "dev-box.dsc.yaml"], args);

            // Partial or malformed payloads are rejected.
            Assert.Throws<ArgumentException>(() => PipeServer.StageNewProvision(
                new JsonObject { ["verb"] = "new", ["provisionName"] = "dev.ps1" }, stage, []));
            Assert.Throws<ArgumentException>(() => PipeServer.StageNewProvision(
                new JsonObject { ["verb"] = "new", ["provisionName"] = "dev.ps1", ["provisionExt"] = ".ps1" }, stage, []));
            Assert.Throws<ArgumentException>(() => PipeServer.StageNewProvision(
                new JsonObject { ["verb"] = "new", ["provisionName"] = @"..\evil.ps1", ["provisionExt"] = ".ps1", ["provisionContentBase64"] = "dGVzdA==" }, stage, []));
            Assert.Throws<ArgumentException>(() => PipeServer.StageNewProvision(
                new JsonObject { ["verb"] = "new", ["provisionName"] = "evil.bat", ["provisionExt"] = ".bat", ["provisionContentBase64"] = "dGVzdA==" }, stage, []));
            Assert.Throws<ArgumentException>(() => PipeServer.StageNewProvision(
                new JsonObject { ["verb"] = "new", ["provisionName"] = "evil.ps1", ["provisionExt"] = ".ps1", ["provisionContentBase64"] = "not-base64!!!" }, stage, []));

            // TryReadCreatedVmName accepts valid user VM names and rejects missing/invalid/standby names.
            var nameFile = Path.Combine(stage, "vm-name.txt");
            Assert.Null(PipeServer.TryReadCreatedVmName(nameFile));
            File.WriteAllText(nameFile, "swift-seal\n");
            Assert.Equal("swift-seal", PipeServer.TryReadCreatedVmName(nameFile));
            File.WriteAllText(nameFile, "vmlab-standby-abc123");
            Assert.Null(PipeServer.TryReadCreatedVmName(nameFile));
            File.WriteAllText(nameFile, "bad name!");
            Assert.Null(PipeServer.TryReadCreatedVmName(nameFile));
        }
        finally { try { Directory.Delete(stage, true); } catch { } }
    }

    [Fact]
    public void PowerShellNewProvisionRunsOnStandbyAndColdVmsAndDeletesVmOnFailure()
    {
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var provScriptPath = Path.Combine(Ps.Scripts, "provision.ps1").Replace("'", "''");
        var dir = Directory.CreateTempSubdirectory("vmlab-new-prov-").FullName;
        try
        {
            var imgDir = Path.Combine(dir, "images");
            var cloneDir = Path.Combine(dir, "clones");
            var guestAdmin = Path.Combine(dir, "guest-admin");
            Directory.CreateDirectory(imgDir);
            Directory.CreateDirectory(cloneDir);
            Directory.CreateDirectory(guestAdmin);
            File.WriteAllText(Path.Combine(imgDir, "master.vhdx"), "fake-base");

            var okDsc = Path.Combine(dir, "provision.dsc.yaml");
            var failDsc = Path.Combine(dir, "fail.dsc.yaml");
            var okPs1 = Path.Combine(dir, "provision.ps1");
            var failPs1 = Path.Combine(dir, "fail.ps1");
            File.WriteAllText(okDsc, "properties: {}");
            File.WriteAllText(failDsc, "properties: { fail: true }");
            File.WriteAllText(okPs1, "Write-Output 'cold-ps1-ok'");
            File.WriteAllText(failPs1, "Write-Output 'missing-package-xyz'; exit 7");

            var rSbOk = Path.Combine(dir, "sb-ok.json");
            var rColdOk = Path.Combine(dir, "cold-ok.json");
            var rSbFail = Path.Combine(dir, "sb-fail.json");
            var rColdFail = Path.Combine(dir, "cold-fail.json");
            var vmNameSb = Path.Combine(dir, "vm-sb.txt");
            var vmNameCold = Path.Combine(dir, "vm-cold.txt");

            static string Q(string s) => s.Replace("'", "''");
            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $coreErrs = $null
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$coreErrs)
                $provErrs = $null
                $null = [Management.Automation.Language.Parser]::ParseFile('{{provScriptPath}}', [ref]$null, [ref]$provErrs)
                if ($coreErrs.Count -ne 0 -or $provErrs.Count -ne 0) { throw "parse errors: core=$($coreErrs.Count) prov=$($provErrs.Count)" }

                . '{{provScriptPath}}'
                foreach ($fn in 'Clear-VmCache','Test-Owner','Test-StandbyEnabled','Get-ImageFileIdentity','Get-ExpectedStandbyNote','Get-VmMemoryConfig','Set-VmMemoryMode','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Done','Invoke-VmProvision','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }

                $images = '{{Q(imgDir)}}'; $clones = '{{Q(cloneDir)}}'; $PSScriptRoot = '{{Q(dir)}}'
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
                function Set-VM { param($VM, $Name, $ProcessorCount, [switch]$StaticMemory, $CheckpointType, $AutomaticCheckpointsEnabled, $AutomaticStopAction, $AutomaticStartAction, $Notes) }
                function Set-VMMemory { param($VMName, [bool]$DynamicMemoryEnabled, $StartupBytes, $MinimumBytes, $MaximumBytes, $Buffer) }
                function Start-VM { param($Name) $script:events.Add("Start-VM:$Name") }
                function Wait-Desktop { param([switch]$Resuming) $script:events.Add("Wait-Desktop:$($Resuming.IsPresent)") }

                $script:events = New-Object System.Collections.Generic.List[string]
                $script:progress = New-Object System.Collections.Generic.List[string]
                $script:allowClaim = $false
                $script:claimedVms = @{}
                $script:wingetShouldFail = $false
                function Progress($m) { $script:progress.Add("$m") }
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  if ($Name -and $script:claimedVms.ContainsKey($Name)) { return @($script:claimedVms[$Name]) }
                  @()
                }
                function New-VM {
                  param($Name, $Generation, $MemoryStartupBytes, $VHDPath, $SwitchName)
                  $script:events.Add("New-VM:$Name")
                  [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $Name; Notes = ''; State = 'Off' }
                }
                function Try-ClaimStandby {
                  param($targetName, $expectedNote, $owner, [switch]$AlreadyLocked)
                  if (-not $script:allowClaim) { return $false }
                  $script:claimedVms[$targetName] = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = $targetName; Notes = "vmlab;$owner"; State = 'Saved' }
                  $true
                }
                function Remove-VmAndDisks {
                  param([string]$VmName, [Nullable[guid]]$VmId, [string]$FallbackVhd, [switch]$IgnoreMissing)
                  $script:events.Add("Remove-VmAndDisks:$VmName`:$([bool]$VmId)`:$([bool]$FallbackVhd)")
                  $script:claimedVms.Remove($VmName)
                }

                # Mock GuestClientInit to redirect C:\vmlab\admin writes into our temp test folder and verify Protect/Write/Protect/Delete ordering.
                $script:guestAdminDir = '{{Q(guestAdmin)}}'
                $script:GuestClientInit = "if (-not ('VmlabAdminNet' -as [type])) { Add-Type -TypeDefinition 'public static class VmlabAdminNet { public static bool DeleteFileNoReparse(string p) { if (System.IO.File.Exists(p)) { System.IO.File.Delete(p); return true; } return false; } }' }; function Protect-VmlabTree { `$script:events.Add('Protect-VmlabTree') }; function Write-FileFlushed([string]`$p, [byte[]]`$b) { `$script:events.Add('Write-FileFlushed:' + (Split-Path `$p -Leaf)); [IO.File]::WriteAllBytes(`$p, `$b) }; function Protect-AdminFile([string]`$p) { `$script:events.Add('Protect-AdminFile:' + (Split-Path `$p -Leaf)) }"
                function Invoke-Vm {
                  param([scriptblock]$ScriptBlock, [object[]]$ArgumentList, [switch]$AllowRetry)
                  $script:events.Add("Invoke-Vm:AllowRetry=$($AllowRetry.IsPresent)")
                  # Redirect C:\vmlab\admin\... to temp $guestAdminDir while still executing the real guest scriptblock.
                  $remapped = @($ArgumentList)
                  if ($remapped.Length -ge 4 -and $remapped[3] -like 'C:\vmlab\admin\*') {
                    $remapped[3] = Join-Path $script:guestAdminDir (Split-Path $remapped[3] -Leaf)
                  }
                  # Override Resolve-WingetExe inside the scriptblock body for mocked winget configure.
                  $remapped[1] = "return 'mock-winget'"
                  & $ScriptBlock @remapped
                }
                function mock-winget {
                  $script:events.Add("winget:$($args -join ' ')")
                  if ($script:wingetShouldFail) {
                    Write-Output 'DSC resource Git.Git failed to apply'
                    $global:LASTEXITCODE = 42
                  } else {
                    Write-Output 'Configuration successfully applied'
                    $global:LASTEXITCODE = 0
                  }
                }

                # 1) Standby-claimed VM with .dsc.yaml succeeds, runs provisioning after Wait-Desktop, cleans guest file.
                $script:allowClaim = $true
                $script:wingetShouldFail = $false
                Invoke-Request -Verb 'new' -Name 'sb-prov-ok' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'true' -Provision '{{Q(okDsc)}}' -ProvisionName 'dev-box.dsc.yaml' -VmNameFile '{{Q(vmNameSb)}}' -Result '{{Q(rSbOk)}}'
                $sbOkEvents = $script:events -join '|'
                $sbOkProg = $script:progress -join '|'
                $sbOkLeft = @(Get-ChildItem -LiteralPath $script:guestAdminDir).Count
                $script:events.Clear(); $script:progress.Clear(); $script:claimedVms.Clear()

                # 2) Cold-created VM with .ps1 succeeds, runs real powershell.exe, cleans guest file.
                $script:allowClaim = $false
                Invoke-Request -Verb 'new' -Name 'cold-prov-ok' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'false' -Provision '{{Q(okPs1)}}' -ProvisionName 'setup.ps1' -VmNameFile '{{Q(vmNameCold)}}' -Result '{{Q(rColdOk)}}'
                $coldOkEvents = $script:events -join '|'
                $coldOkProg = $script:progress -join '|'
                $coldOkLeft = @(Get-ChildItem -LiteralPath $script:guestAdminDir).Count
                $script:events.Clear(); $script:progress.Clear()

                # 3) Standby-claimed VM where winget configure fails -> deletes claimed VM and cleans guest file.
                $script:allowClaim = $true
                $script:wingetShouldFail = $true
                Invoke-Request -Verb 'new' -Name 'sb-prov-fail' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'true' -Provision '{{Q(failDsc)}}' -ProvisionName 'broken.dsc.yaml' -Result '{{Q(rSbFail)}}'
                $sbFailEvents = $script:events -join '|'
                $sbFailLeft = @(Get-ChildItem -LiteralPath $script:guestAdminDir).Count
                $script:events.Clear(); $script:progress.Clear(); $script:claimedVms.Clear()

                # 4) Cold-created VM where .ps1 exits non-zero -> deletes VM + VHD and cleans guest file.
                $script:allowClaim = $false
                Invoke-Request -Verb 'new' -Name 'cold-prov-fail' -Owner 'S-1-5-21-1' -Admin 'false' -AllowStandby 'false' -Provision '{{Q(failPs1)}}' -ProvisionName 'broken.ps1' -Result '{{Q(rColdFail)}}'
                $coldFailEvents = $script:events -join '|'
                $coldFailLeft = @(Get-ChildItem -LiteralPath $script:guestAdminDir).Count

                @{
                  sbOkEvents = $sbOkEvents
                  sbOkProg = $sbOkProg
                  sbOkLeft = $sbOkLeft
                  coldOkEvents = $coldOkEvents
                  coldOkProg = $coldOkProg
                  coldOkLeft = $coldOkLeft
                  sbFailEvents = $sbFailEvents
                  sbFailLeft = $sbFailLeft
                  coldFailEvents = $coldFailEvents
                  coldFailLeft = $coldFailLeft
                } | ConvertTo-Json -Depth 4 -Compress
                """;

            var outJson = JsonNode.Parse(Ps.RunCode(code))!.AsObject();

            // 1) Standby success
            var sbOkEvents = outJson["sbOkEvents"]!.GetValue<string>();
            Assert.Contains("Wait-Desktop:True", sbOkEvents);
            Assert.Contains("Invoke-Vm:AllowRetry=False", sbOkEvents);
            Assert.Contains("Protect-VmlabTree|Write-FileFlushed:provision.dsc.yaml|Protect-AdminFile:provision.dsc.yaml", sbOkEvents);
            Assert.Contains("--accept-configuration-agreements --disable-interactivity", sbOkEvents);
            Assert.DoesNotContain("Remove-VmAndDisks", sbOkEvents);
            Assert.True(sbOkEvents.IndexOf("Wait-Desktop:True", StringComparison.Ordinal) < sbOkEvents.IndexOf("Invoke-Vm:AllowRetry=False", StringComparison.Ordinal));
            Assert.Contains("Provisioning sb-prov-ok with dev-box.dsc.yaml", outJson["sbOkProg"]!.GetValue<string>());
            Assert.Equal(0, outJson["sbOkLeft"]!.GetValue<int>());
            Assert.Equal("sb-prov-ok", File.ReadAllText(vmNameSb).Trim());
            var sbOkRes = JsonNode.Parse(File.ReadAllText(rSbOk))!.AsObject();
            Assert.True(sbOkRes["ok"]!.GetValue<bool>(), sbOkRes.ToJsonString());
            Assert.True(sbOkRes["standby"]!.GetValue<bool>());
            Assert.Equal("dev-box.dsc.yaml", sbOkRes["provision"]?.GetValue<string>());

            // 2) Cold success
            var coldOkEvents = outJson["coldOkEvents"]!.GetValue<string>();
            Assert.Contains("New-VM:cold-prov-ok", coldOkEvents);
            Assert.Contains("Wait-Desktop:False", coldOkEvents);
            Assert.Contains("Invoke-Vm:AllowRetry=False", coldOkEvents);
            Assert.Contains("Protect-VmlabTree|Write-FileFlushed:provision.ps1|Protect-AdminFile:provision.ps1", coldOkEvents);
            Assert.DoesNotContain("Remove-VmAndDisks", coldOkEvents);
            Assert.True(coldOkEvents.IndexOf("Wait-Desktop:False", StringComparison.Ordinal) < coldOkEvents.IndexOf("Invoke-Vm:AllowRetry=False", StringComparison.Ordinal));
            Assert.Contains("Provisioning cold-prov-ok with setup.ps1", outJson["coldOkProg"]!.GetValue<string>());
            Assert.Equal(0, outJson["coldOkLeft"]!.GetValue<int>());
            Assert.Equal("cold-prov-ok", File.ReadAllText(vmNameCold).Trim());
            var coldOkRes = JsonNode.Parse(File.ReadAllText(rColdOk))!.AsObject();
            Assert.True(coldOkRes["ok"]!.GetValue<bool>(), coldOkRes.ToJsonString());
            Assert.False(coldOkRes["standby"]!.GetValue<bool>());
            Assert.Equal("setup.ps1", coldOkRes["provision"]?.GetValue<string>());

            // 3) Standby failure cleans up VM and surfaces failure output tail
            var sbFailEvents = outJson["sbFailEvents"]!.GetValue<string>();
            Assert.Contains("Remove-VmAndDisks:sb-prov-fail:True:False", sbFailEvents);
            Assert.Equal(0, outJson["sbFailLeft"]!.GetValue<int>());
            var sbFailRes = JsonNode.Parse(File.ReadAllText(rSbFail))!.AsObject();
            Assert.False(sbFailRes["ok"]!.GetValue<bool>());
            Assert.Contains("exit code 42", sbFailRes["error"]!.GetValue<string>());
            Assert.Contains("DSC resource Git.Git failed to apply", sbFailRes["error"]!.GetValue<string>());

            // 4) Cold failure cleans up VM + VHD and surfaces failure output tail
            var coldFailEvents = outJson["coldFailEvents"]!.GetValue<string>();
            Assert.Contains("Remove-VmAndDisks:cold-prov-fail:True:True", coldFailEvents);
            Assert.Equal(0, outJson["coldFailLeft"]!.GetValue<int>());
            var coldFailRes = JsonNode.Parse(File.ReadAllText(rColdFail))!.AsObject();
            Assert.False(coldFailRes["ok"]!.GetValue<bool>());
            Assert.Contains("exit code 7", coldFailRes["error"]!.GetValue<string>());
            Assert.Contains("missing-package-xyz", coldFailRes["error"]!.GetValue<string>());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
