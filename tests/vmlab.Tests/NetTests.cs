using System.Text.Json.Nodes;
using Xunit;

namespace Vmlab.Tests;

public class NetTests
{
    [Fact]
    public void ParseNetArgsHandlesQueryOnOffAndRejectsInvalidInput()
    {
        var query = Cli.ParseNetArgs(["net", "vm1"]);
        Assert.Equal("net", query["verb"]?.GetValue<string>());
        Assert.Equal("vm1", query["name"]?.GetValue<string>());
        Assert.Null(query["state"]);

        var on = Cli.ParseNetArgs(["net", "vm1", "on"]);
        Assert.Equal("net", on["verb"]?.GetValue<string>());
        Assert.Equal("vm1", on["name"]?.GetValue<string>());
        Assert.Equal("on", on["state"]?.GetValue<string>());

        var off = Cli.ParseNetArgs(["net", "vm1", "off"]);
        Assert.Equal("off", off["state"]?.GetValue<string>());

        var upperOn = Cli.ParseNetArgs(["net", "vm1", "ON"]);
        Assert.Equal("on", upperOn["state"]?.GetValue<string>());

        var upperOff = Cli.ParseNetArgs(["net", "vm1", "OFF"]);
        Assert.Equal("off", upperOff["state"]?.GetValue<string>());

        foreach (var bad in new[]
        {
            new[] { "net" },
            new[] { "net", "vm1", "maybe" },
            new[] { "net", "vm1", "on", "extra" },
            new[] { "net", "--flag" },
            new[] { "net", "vm1", "--flag" },
        })
        {
            var ex = Assert.Throws<ArgumentException>(() => Cli.ParseNetArgs(bad));
            Assert.Contains("usage: vmlab net <vm> [on|off]", ex.Message);
        }

        Assert.Equal("vm1 network is on (internet only)", Cli.FormatNetState("vm1", "on"));
        Assert.Equal("vm1 network is off", Cli.FormatNetState("vm1", "off"));
    }

    [Fact]
    public void HelpIncludesNetCommandWithUsageOptionsAndExamples()
    {
        var help = Help.ForCommand("net");
        Assert.NotNull(help);
        Assert.Contains("vmlab net <vm> [on|off]", help!);
        Assert.Contains("Usage:", help);
        Assert.Contains("Options:", help);
        Assert.Contains("Examples:", help);
        Assert.Contains("--offline", help);
        Assert.DoesNotContain("\u2014", help);
    }

    [Fact]
    public void ServiceVerbsLockAndValidateNetState()
    {
        Assert.Contains("net", PipeServer.Verbs);
        Assert.True(PipeServer.ShouldAcquireVmLock("net", "vm1"));

        Assert.Null(PipeServer.ValidateNetState(new JsonObject { ["verb"] = "net", ["name"] = "vm1" }));
        Assert.Equal("on", PipeServer.ValidateNetState(new JsonObject { ["verb"] = "net", ["name"] = "vm1", ["state"] = "on" }));
        Assert.Equal("off", PipeServer.ValidateNetState(new JsonObject { ["verb"] = "net", ["name"] = "vm1", ["state"] = "off" }));

        foreach (var bad in new JsonObject[]
        {
            new() { ["verb"] = "net", ["name"] = "vm1", ["state"] = "ON" },
            new() { ["verb"] = "net", ["name"] = "vm1", ["state"] = "bogus" },
            new() { ["verb"] = "net", ["name"] = "vm1", ["state"] = "" },
            new() { ["verb"] = "net", ["name"] = "vm1", ["state"] = 123 },
            new() { ["verb"] = "net", ["name"] = "vm1", ["state"] = true },
        })
        {
            var ex = Assert.Throws<ArgumentException>(() => PipeServer.ValidateNetState(bad));
            Assert.Contains("'on' or 'off'", ex.Message);
        }
    }

    [Fact]
    public void McpIncludesVmNetSchemaRequestFormattingAndErrorRewrite()
    {
        var net = Mcp.Tools().Select(t => t!.AsObject()).FirstOrDefault(t => t["name"]?.GetValue<string>() == "vm_net");
        Assert.NotNull(net);
        Assert.Equal(false, net!["annotations"]?["readOnlyHint"]?.GetValue<bool>());
        Assert.Equal(false, net["annotations"]?["destructiveHint"]?.GetValue<bool>());

        var required = net["inputSchema"]?["required"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? [];
        Assert.Equal(["vm"], required);

        var stateSchema = net["inputSchema"]?["properties"]?["state"]?.AsObject();
        Assert.NotNull(stateSchema);
        Assert.Equal("string", stateSchema!["type"]?.GetValue<string>());
        Assert.Equal(["on", "off"], stateSchema["enum"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? []);

        Assert.Equal("vm1", Mcp.VmScheduler.Key("vm_net", new JsonObject { ["vm"] = "vm1" }));

        var qReq = Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1" });
        Assert.Equal("net", qReq["verb"]?.GetValue<string>());
        Assert.Equal("vm1", qReq["name"]?.GetValue<string>());
        Assert.Null(qReq["state"]);

        var offReq = Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1", ["state"] = "off" });
        Assert.Equal("off", offReq["state"]?.GetValue<string>());

        Assert.Throws<ArgumentException>(() => Mcp.BuildNetRequest(new JsonObject()));
        Assert.Throws<ArgumentException>(() => Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1", ["state"] = "invalid" }));
        Assert.Throws<ArgumentException>(() => Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1", ["state"] = 42 }));

        var (onText, onErr) = Mcp.Format("vm_net", new JsonObject { ["vm"] = "demo" }, new JsonObject { ["ok"] = true, ["name"] = "demo", ["state"] = "on" });
        Assert.False(onErr);
        Assert.Equal("demo network is on (internet only).", onText);

        var (offText, offErr) = Mcp.Format("vm_net", new JsonObject { ["vm"] = "demo" }, new JsonObject { ["ok"] = true, ["name"] = "demo", ["state"] = "off" });
        Assert.False(offErr);
        Assert.Equal("demo network is off.", offText);

        var rewritten = Mcp.FormatError("demo was created with --offline. Stop it first with 'vmlab stop demo', then run 'vmlab net demo on'.");
        Assert.Contains("vm_stop demo", rewritten);
        Assert.Contains("vm_net demo on", rewritten);
        Assert.DoesNotContain("vmlab stop", rewritten);
        Assert.DoesNotContain("vmlab net", rewritten);
    }

    [Fact]
    public void SetInternetOnlyIsIdempotentAndFailsClosedWithoutGateway()
    {
        var netPath = Path.Combine(Ps.Scripts, "network.ps1").Replace("'", "''");
        var code = $$"""
            $ErrorActionPreference = 'Stop'
            . '{{netPath}}'

            $script:gw = '172.25.0.1'
            $script:acls = New-Object System.Collections.Generic.List[object]
            $script:guardCalls = New-Object System.Collections.Generic.List[string]
            $script:removedCount = 0

            function Get-DefaultSwitchGateway { $script:gw }
            function Get-VMNetworkAdapterExtendedAcl {
              param($VMName, $ErrorAction)
              @($script:acls.ToArray())
            }
            function Remove-VMNetworkAdapterExtendedAcl {
              [CmdletBinding()]
              param([Parameter(ValueFromPipeline)]$InputObject)
              process {
                if ($null -ne $InputObject) {
                  $null = $script:acls.Remove($InputObject)
                  $script:removedCount++
                }
              }
            }
            function Set-VMNetworkAdapter {
              param($VMName, $DhcpGuard, $RouterGuard)
              $script:guardCalls.Add("$VMName`:$DhcpGuard`:$RouterGuard")
            }
            function Add-VMNetworkAdapterExtendedAcl {
              param($VMName, $Action, $Direction, $RemoteIPAddress, $Protocol, $RemotePort, $Weight)
              $script:acls.Add([pscustomobject]@{
                VMName = $VMName; Action = $Action; Direction = $Direction;
                RemoteIPAddress = $RemoteIPAddress; Protocol = $Protocol; RemotePort = $RemotePort; Weight = $Weight
              })
            }

            Set-InternetOnly 'vm1'
            $firstCount = $script:acls.Count

            # Repeated call removes previous ACLs and ends with the exact same count (no duplicates).
            Set-InternetOnly 'vm1'
            $secondCount = $script:acls.Count
            $removedAfterSecond = $script:removedCount

            # Missing gateway throws BEFORE removing existing ACLs.
            $script:gw = $null
            $gwFailed = $false
            try { Set-InternetOnly 'vm1' } catch { $gwFailed = $true }
            $countAfterFailedGw = $script:acls.Count

            "first=$firstCount;second=$secondCount;removed=$removedAfterSecond;guards=$($script:guardCalls -join ',');gwFailed=$gwFailed;afterGwFail=$countAfterFailedGw"
            """;

        var output = Ps.RunCode(code);
        Assert.Contains("first=29;second=29;removed=29;", output);
        Assert.Contains("guards=vm1:On:On,vm1:On:On;", output);
        Assert.Contains("gwFailed=True;afterGwFail=29", output);
    }

    [Fact]
    public void CoreNetVerbHandlesQueryOffOnOfflineSavedAndAclFailureRollback()
    {
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var dir = Directory.CreateTempSubdirectory("vmlab-net-").FullName;
        try
        {
            var r = new Dictionary<string, string>();
            foreach (var key in new[] { "qOn", "qOff", "qNoNic", "unowned", "offLive", "offAlready", "offSaved", "onFromDisc", "onAlready", "onSaved", "onOfflineRun", "onOfflineOff", "failOfflineOff", "failDisc", "failAlready" })
                r[key] = Path.Combine(dir, $"{key}.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Test-Owner','Test-UserVmlabVm','Wait-VmSettled','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }

                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $data = $null
                function Read-Images {
                  $script:cfg = [pscustomobject]@{ standby = $false; allowedSids = @('S-1-5-21-1') }
                  $script:defaultImage = 'default'
                  $script:imageInfo = @{}
                }

                $script:vms = @{
                  online     = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'online';     Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(5) }
                  disc       = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'disc';       Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(5) }
                  savedConn  = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'savedConn';  Notes = 'vmlab;S-1-5-21-1'; State = 'Saved';   Uptime = [TimeSpan]::Zero }
                  offRun     = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'offRun';     Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(2) }
                  offStopped = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'offStopped'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off';     Uptime = [TimeSpan]::Zero }
                  otherUser  = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'otherUser';  Notes = 'vmlab;S-1-5-21-9'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(1) }
                }
                $script:nics = @{
                  online     = @([pscustomobject]@{ VMName = 'online';     SwitchName = 'Default Switch' })
                  disc       = @([pscustomobject]@{ VMName = 'disc';       SwitchName = $null })
                  savedConn  = @([pscustomobject]@{ VMName = 'savedConn';  SwitchName = 'Default Switch' })
                  offRun     = @()
                  offStopped = @()
                  otherUser  = @([pscustomobject]@{ VMName = 'otherUser';  SwitchName = 'Default Switch' })
                }

                $script:events = New-Object System.Collections.Generic.List[string]
                $script:failAcl = $false

                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  if ($Name) { return $script:vms[$Name] }
                  @($script:vms.Values)
                }
                function Get-VMNetworkAdapter {
                  param([string]$VMName, $ErrorAction)
                  @($script:nics[$VMName])
                }
                function Disconnect-VMNetworkAdapter {
                  param($VMNetworkAdapter, $ErrorAction)
                  $script:events.Add("Disconnect:$($VMNetworkAdapter.VMName)")
                  $VMNetworkAdapter.SwitchName = $null
                }
                function Connect-VMNetworkAdapter {
                  param($VMNetworkAdapter, [string]$SwitchName, $ErrorAction)
                  $script:events.Add("Connect:$($VMNetworkAdapter.VMName):$SwitchName")
                  $VMNetworkAdapter.SwitchName = $SwitchName
                }
                function Add-VMNetworkAdapter {
                  param([string]$VMName, [string]$SwitchName, $ErrorAction)
                  $script:events.Add("Add:$VMName`:$SwitchName")
                  $n = [pscustomobject]@{ VMName = $VMName; SwitchName = $SwitchName }
                  $script:nics[$VMName] = @($n)
                  $n
                }
                function Remove-VMNetworkAdapter {
                  param([string]$VMName, $ErrorAction)
                  $script:events.Add("Remove:$VMName")
                  $script:nics[$VMName] = @()
                }
                function Set-InternetOnly([string]$vmName) {
                  $script:events.Add("Acl:$vmName")
                  if ($script:failAcl) { throw 'simulated ACL failure' }
                }

                # 1. Query states
                Invoke-Request -Verb 'net' -Name 'online'    -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["qOn"]}}'
                Invoke-Request -Verb 'net' -Name 'disc'      -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["qOff"]}}'
                Invoke-Request -Verb 'net' -Name 'offRun'    -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["qNoNic"]}}'
                Invoke-Request -Verb 'net' -Name 'otherUser' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["unowned"]}}'

                # 2. Off on online VM, then idempotent off when already disconnected, then off on Saved VM
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'online' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["offLive"]}}'
                $evOffLive = $script:events -join '|'

                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'online' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["offAlready"]}}'
                $evOffAlready = $script:events -join '|'

                Invoke-Request -Verb 'net' -Name 'savedConn' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["offSaved"]}}'

                # 3. On on disconnected Running VM (must apply ACL BEFORE Connect!), then idempotent on when already connected, then on on Saved VM
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'disc' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onFromDisc"]}}'
                $evOnFromDisc = $script:events -join '|'

                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'disc' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onAlready"]}}'
                $evOnAlready = $script:events -join '|'

                Invoke-Request -Verb 'net' -Name 'savedConn' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onSaved"]}}'

                # 4. On on --offline VM: running fails with stop guidance; stopped adds adapter + applies ACLs
                Invoke-Request -Verb 'net' -Name 'offRun' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onOfflineRun"]}}'

                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'offStopped' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onOfflineOff"]}}'
                $evOnOfflineOff = $script:events -join '|'

                # 5. ACL failure safety: never leave an unprotected adapter or connection
                $script:failAcl = $true

                # 5a. --offline Off VM rolls back added adapter
                $script:nics['offStopped'] = @()
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'offStopped' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["failOfflineOff"]}}'
                $evFailOfflineOff = "$($script:events -join '|')#nics=$($script:nics['offStopped'].Count)"

                # 5b. Disconnected Running VM never calls Connect-VMNetworkAdapter when ACL fails
                $script:nics['disc'][0].SwitchName = $null
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'disc' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["failDisc"]}}'
                $evFailDisc = "$($script:events -join '|')#sw=$($script:nics['disc'][0].SwitchName)"

                # 5c. Already-connected Running VM disconnects when ACL refresh fails
                $script:nics['online'][0].SwitchName = 'Default Switch'
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'online' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["failAlready"]}}'
                $evFailAlready = "$($script:events -join '|')#sw=$($script:nics['online'][0].SwitchName)"

                @(
                  "offLive=$evOffLive"
                  "offAlready=$evOffAlready"
                  "onFromDisc=$evOnFromDisc"
                  "onAlready=$evOnAlready"
                  "onOfflineOff=$evOnOfflineOff"
                  "failOfflineOff=$evFailOfflineOff"
                  "failDisc=$evFailDisc"
                  "failAlready=$evFailAlready"
                ) -join "`n"
                """;

            var output = Ps.RunCode(code);
            var lines = output.Split('\n').Select(l => l.Trim()).ToDictionary(l => l.Split('=', 2)[0], l => l.Split('=', 2)[1]);

            JsonObject Read(string k) => JsonNode.Parse(File.ReadAllText(r[k]))!.AsObject();

            Assert.True(Read("qOn")["ok"]!.GetValue<bool>());
            Assert.Equal("on", Read("qOn")["state"]?.GetValue<string>());
            Assert.Equal("off", Read("qOff")["state"]?.GetValue<string>());
            Assert.Equal("off", Read("qNoNic")["state"]?.GetValue<string>());

            Assert.False(Read("unowned")["ok"]!.GetValue<bool>());
            Assert.Contains("no VM named 'otherUser'", Read("unowned")["error"]?.GetValue<string>());

            Assert.True(Read("offLive")["ok"]!.GetValue<bool>());
            Assert.Equal("off", Read("offLive")["state"]?.GetValue<string>());
            Assert.Equal("Disconnect:online", lines["offLive"]);

            Assert.True(Read("offAlready")["ok"]!.GetValue<bool>());
            Assert.Equal("off", Read("offAlready")["state"]?.GetValue<string>());
            Assert.Equal("", lines["offAlready"]);

            Assert.False(Read("offSaved")["ok"]!.GetValue<bool>());
            Assert.Contains("Start or stop savedConn first", Read("offSaved")["error"]?.GetValue<string>());

            // Critical security ordering: Set-InternetOnly MUST happen before Connect-VMNetworkAdapter.
            Assert.True(Read("onFromDisc")["ok"]!.GetValue<bool>());
            Assert.Equal("on", Read("onFromDisc")["state"]?.GetValue<string>());
            Assert.Equal("Acl:disc|Connect:disc:Default Switch", lines["onFromDisc"]);

            Assert.True(Read("onAlready")["ok"]!.GetValue<bool>());
            Assert.Equal("on", Read("onAlready")["state"]?.GetValue<string>());
            Assert.Equal("Acl:disc", lines["onAlready"]);

            Assert.False(Read("onSaved")["ok"]!.GetValue<bool>());
            Assert.Contains("Start or stop savedConn first", Read("onSaved")["error"]?.GetValue<string>());

            Assert.False(Read("onOfflineRun")["ok"]!.GetValue<bool>());
            Assert.Contains("created with --offline", Read("onOfflineRun")["error"]?.GetValue<string>());
            Assert.Contains("vmlab stop offRun", Read("onOfflineRun")["error"]?.GetValue<string>());

            Assert.True(Read("onOfflineOff")["ok"]!.GetValue<bool>());
            Assert.Equal("on", Read("onOfflineOff")["state"]?.GetValue<string>());
            Assert.Equal("Add:offStopped:Default Switch|Acl:offStopped", lines["onOfflineOff"]);

            // Fail-closed rollback checks:
            Assert.False(Read("failOfflineOff")["ok"]!.GetValue<bool>());
            Assert.Equal("Add:offStopped:Default Switch|Acl:offStopped|Remove:offStopped#nics=0", lines["failOfflineOff"]);

            Assert.False(Read("failDisc")["ok"]!.GetValue<bool>());
            Assert.DoesNotContain("Connect:", lines["failDisc"]);
            Assert.EndsWith("#sw=", lines["failDisc"]);

            Assert.False(Read("failAlready")["ok"]!.GetValue<bool>());
            Assert.Equal("Acl:online|Disconnect:online#sw=", lines["failAlready"]);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
