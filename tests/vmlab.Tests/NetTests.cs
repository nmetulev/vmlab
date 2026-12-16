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
            new[] { "net", "vm1", "on", "--json" },
        })
        {
            var ex = Assert.Throws<ArgumentException>(() => Cli.ParseNetArgs(bad));
            Assert.Contains("usage: vmlab net <vm> [on|off]", ex.Message);
        }

        var flagAfterState = Assert.Throws<ArgumentException>(() => Cli.ParseNetArgs(["net", "vm1", "on", "--json"]));
        Assert.Contains("unknown option '--json'", flagAfterState.Message);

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
        Assert.Contains("cannot enable networking", help);
        Assert.DoesNotContain("\u2014", help);
    }

    [Fact]
    public void ServiceVerbsLockCallerDisconnectAndValidateNetState()
    {
        Assert.Contains("net", PipeServer.Verbs);
        Assert.True(PipeServer.ShouldAcquireVmLock("net", "vm1"));
        Assert.True(PipeServer.ShouldIgnoreCallerDisconnect("net"));
        Assert.True(PipeServer.ShouldIgnoreCallerDisconnect("reset"));
        Assert.False(PipeServer.ShouldIgnoreCallerDisconnect("exec"));
        Assert.False(PipeServer.ShouldIgnoreCallerDisconnect("stop"));

        Assert.Null(PipeServer.ValidateNetState(new JsonObject { ["verb"] = "net", ["name"] = "vm1" }));
        Assert.Null(PipeServer.ValidateNetState(new JsonObject { ["verb"] = "net", ["name"] = "vm1", ["state"] = null }));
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
        Assert.Equal(true, net["annotations"]?["openWorldHint"]?.GetValue<bool>());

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

        var nullStateReq = Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1", ["state"] = null });
        Assert.Null(nullStateReq["state"]);

        var onReq = Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1", ["state"] = "on" });
        Assert.Equal("on", onReq["state"]?.GetValue<string>());

        var offReq = Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1", ["state"] = "off" });
        Assert.Equal("off", offReq["state"]?.GetValue<string>());

        Assert.Throws<ArgumentException>(() => Mcp.BuildNetRequest(new JsonObject()));
        Assert.Throws<ArgumentException>(() => Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1", ["state"] = "ON" }));
        Assert.Throws<ArgumentException>(() => Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1", ["state"] = "invalid" }));
        Assert.Throws<ArgumentException>(() => Mcp.BuildNetRequest(new JsonObject { ["vm"] = "vm1", ["state"] = 42 }));

        var (onText, onErr) = Mcp.Format("vm_net", new JsonObject { ["vm"] = "demo" }, new JsonObject { ["ok"] = true, ["name"] = "demo", ["state"] = "on" });
        Assert.False(onErr);
        Assert.Equal("demo network is on (internet only).", onText);

        var (offText, offErr) = Mcp.Format("vm_net", new JsonObject { ["vm"] = "demo" }, new JsonObject { ["ok"] = true, ["name"] = "demo", ["state"] = "off" });
        Assert.False(offErr);
        Assert.Equal("demo network is off.", offText);

        var rewritten = Mcp.FormatError("demo was created with --offline. Create a standard VM with 'vmlab new' and use 'vmlab net <vm> off'. Wake with 'vmlab start demo'.");
        Assert.Contains("vm_new", rewritten);
        Assert.Contains("vm_net <vm> off", rewritten);
        Assert.Contains("vm_start demo", rewritten);
        Assert.DoesNotContain("vmlab new", rewritten);
        Assert.DoesNotContain("vmlab net", rewritten);
        Assert.DoesNotContain("vmlab start", rewritten);
    }

    [Fact]
    public void SetInternetOnlyIsIdempotentEnforcesUniqueWeightsAndFailsClosed()
    {
        var netPath = Path.Combine(Ps.Scripts, "network.ps1").Replace("'", "''");
        var code = $$"""
            $ErrorActionPreference = 'Stop'
            . '{{netPath}}'

            $script:gw = '172.25.0.1'
            $script:acls = New-Object System.Collections.Generic.List[object]
            $script:nic = [pscustomobject]@{ VMName = 'vm1'; DhcpGuard = 'Off'; RouterGuard = 'Off' }
            $script:removedCount = 0
            $script:failGet = $false
            $script:failRemove = $false
            $script:failAddAt = 0
            $script:addCalls = 0

            function Get-DefaultSwitchGateway { $script:gw }
            function Get-VMNetworkAdapterExtendedAcl {
              [CmdletBinding()]
              param($VMName)
              if ($script:failGet) { throw 'WMI get ACL error' }
              @($script:acls.ToArray())
            }
            function Remove-VMNetworkAdapterExtendedAcl {
              [CmdletBinding()]
              param([Parameter(ValueFromPipeline)]$InputObject)
              process {
                if ($script:failRemove) { throw 'WMI remove ACL error' }
                if ($null -ne $InputObject) {
                  $null = $script:acls.Remove($InputObject)
                  $script:removedCount++
                }
              }
            }
            function Set-VMNetworkAdapter {
              [CmdletBinding()]
              param($VMName, $DhcpGuard, $RouterGuard)
              $script:nic.DhcpGuard = $DhcpGuard
              $script:nic.RouterGuard = $RouterGuard
            }
            function Add-VMNetworkAdapterExtendedAcl {
              [CmdletBinding()]
              param($VMName, $Action, $Direction, $RemoteIPAddress, $Protocol, $RemotePort, $Weight)
              $script:addCalls++
              if ($script:failAddAt -gt 0 -and $script:addCalls -eq $script:failAddAt) { throw 'WMI mid-loop add error' }
              # Hyper-V rejects duplicate (Direction, Weight) rules on the same adapter.
              foreach ($existing in $script:acls) {
                if ($existing.Direction -eq $Direction -and $existing.Weight -eq $Weight) {
                  throw "duplicate ACL Direction=$Direction Weight=$Weight"
                }
              }
              # Emulate Hyper-V storing numeric protocol codes ('6'/'17') and 'ANY' defaults.
              $protoVal = switch ("$Protocol") { 'TCP' { '6' } 'UDP' { '17' } default { 'ANY' } }
              $portVal = if ($null -ne $RemotePort) { "$RemotePort" } else { 'ANY' }
              $script:acls.Add([pscustomobject]@{
                VMName = $VMName; Action = $Action; Direction = $Direction;
                RemoteIPAddress = $RemoteIPAddress; LocalIPAddress = 'ANY';
                Protocol = $protoVal; RemotePort = $portVal; LocalPort = 'ANY'; Weight = $Weight;
                Stateful = $false; IsolationID = 0; IdleSessionTimeout = 0
              })
            }

            Set-InternetOnly 'vm1'
            $firstCount = $script:acls.Count
            $testIntact = Test-InternetOnly 'vm1' $script:nic

            # Repeated call removes previous ACLs and succeeds without duplicate (Direction, Weight) collisions.
            Set-InternetOnly 'vm1'
            $secondCount = $script:acls.Count
            $removedAfterSecond = $script:removedCount

            # Test-InternetOnly detects gateway drift, stale extra rule, disabled guard, or non-default Stateful/IsolationID/IdleSessionTimeout (M1).
            $script:gw = '172.25.0.99'
            $testGwDrift = Test-InternetOnly 'vm1' $script:nic
            $script:gw = '172.25.0.1'

            $script:acls[0].IsolationID = 5000
            $testIsoDrift = Test-InternetOnly 'vm1' $script:nic
            $script:acls[0].IsolationID = 0

            $script:acls[22].Stateful = $true
            $testStatefulDrift = Test-InternetOnly 'vm1' $script:nic
            $script:acls[22].Stateful = $false

            $script:acls[22].IdleSessionTimeout = 300
            $testTimeoutDrift = Test-InternetOnly 'vm1' $script:nic
            $script:acls[22].IdleSessionTimeout = 0

            $script:acls.Add([pscustomobject]@{
              VMName = 'vm1'; Action = 'Allow'; Direction = 'Outbound';
              RemoteIPAddress = '10.0.0.0/8'; LocalIPAddress = 'ANY';
              Protocol = 'ANY'; RemotePort = 'ANY'; LocalPort = 'ANY'; Weight = 500;
              Stateful = $false; IsolationID = 0; IdleSessionTimeout = 0
            })
            $testExtraRule = Test-InternetOnly 'vm1' $script:nic
            $null = $script:acls.RemoveAt($script:acls.Count - 1)

            $script:nic.DhcpGuard = 'Off'
            $testGuardOff = Test-InternetOnly 'vm1' $script:nic
            $script:nic.DhcpGuard = 'On'

            # Missing gateway throws BEFORE removing existing ACLs.
            $script:gw = $null
            $gwFailed = $false
            try { Set-InternetOnly 'vm1' } catch { $gwFailed = $true }
            $countAfterFailedGw = $script:acls.Count
            $script:gw = '172.25.0.1'

            # Get/Remove WMI errors propagate (-ErrorAction Stop, never swallowed).
            $script:failGet = $true
            $getFailed = $false
            try { Set-InternetOnly 'vm1' } catch { $getFailed = $true }
            $script:failGet = $false

            $script:failRemove = $true
            $rmFailed = $false
            try { Set-InternetOnly 'vm1' } catch { $rmFailed = $true }
            $script:failRemove = $false

            # Mid-loop Add failure propagates immediately.
            $script:addCalls = 0
            $script:failAddAt = 5
            $midFailed = $false
            try { Set-InternetOnly 'vm1' } catch { $midFailed = $true }
            $countAfterMidFail = $script:acls.Count

            @(
              "first=$firstCount;second=$secondCount;removed=$removedAfterSecond"
              "intact=$testIntact;gwDrift=$testGwDrift;iso=$testIsoDrift;stateful=$testStatefulDrift;timeout=$testTimeoutDrift;extra=$testExtraRule;guardOff=$testGuardOff"
              "gwFailed=$gwFailed;afterGwFail=$countAfterFailedGw;getFailed=$getFailed;rmFailed=$rmFailed;midFailed=$midFailed;afterMidFail=$countAfterMidFail"
            ) -join "`n"
            """;

        var output = Ps.RunCode(code);
        Assert.Contains("first=29;second=29;removed=29", output);
        Assert.Contains("intact=True;gwDrift=False;iso=False;stateful=False;timeout=False;extra=False;guardOff=False", output);
        Assert.Contains("gwFailed=True;afterGwFail=29;getFailed=True;rmFailed=True;midFailed=True;afterMidFail=4", output);
    }

    [Fact]
    public void GetDefaultSwitchGatewayHandlesMissingAndMultipleIpv4Addresses()
    {
        var netPath = Path.Combine(Ps.Scripts, "network.ps1").Replace("'", "''");
        var code = $$"""
            $ErrorActionPreference = 'Stop'
            . '{{netPath}}'

            $script:mode = 'missing'
            function Get-NetIPAddress {
              [CmdletBinding()]
              param($InterfaceAlias, $AddressFamily)
              switch ($script:mode) {
                'missing'   { Write-Error 'No MSFT_NetIPAddress objects found' }
                'multi'     { @([pscustomobject]@{ IPAddress = '169.254.10.2' }, [pscustomobject]@{ IPAddress = '172.25.0.1' }, [pscustomobject]@{ IPAddress = '172.25.0.2' }) }
                'apipaOnly' { @([pscustomobject]@{ IPAddress = '169.254.10.2' }, [pscustomobject]@{ IPAddress = '169.254.10.3' }) }
              }
            }

            $missingGw = Get-DefaultSwitchGateway
            $missingErr = ''
            try { Set-InternetOnly 'vm1' } catch { $missingErr = $_.Exception.Message }

            $script:mode = 'multi'
            $multiGw = Get-DefaultSwitchGateway
            $multiIsString = $multiGw -is [string]

            $script:mode = 'apipaOnly'
            $apipaGw = Get-DefaultSwitchGateway
            $apipaIsString = $apipaGw -is [string]

            "missingIsNull=$($null -eq $missingGw);missingErr=$missingErr;multi=$multiGw;multiStr=$multiIsString;apipa=$apipaGw;apipaStr=$apipaIsString"
            """;

        var output = Ps.RunCode(code);
        Assert.Contains("missingIsNull=True;missingErr=could not find the Hyper-V Default Switch gateway IP;", output);
        Assert.Contains("multi=172.25.0.1;multiStr=True;apipa=169.254.10.2;apipaStr=True", output);
    }

    [Fact]
    public void CoreNetVerbEnforcesZeroWindowInvariantMultiNicSafetyStatesAndOwnership()
    {
        var netPath = Path.Combine(Ps.Scripts, "network.ps1").Replace("'", "''");
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var dir = Directory.CreateTempSubdirectory("vmlab-net-").FullName;
        try
        {
            var r = new Dictionary<string, string>();
            foreach (var key in new[]
            {
                "qOn", "qOff", "qNoNic", "invalidState", "wmiGetNicFail",
                "unownedQuery", "unownedOff", "adminOff", "nonVmlabAdmin",
                "offLive", "offAlready", "offSaved",
                "onFromDisc", "onIdempotentIntact", "onDriftedLive", "onSaved",
                "onOfflineRun", "onOfflineOff", "offOfflineRun",
                "pausedOff", "pausedOn", "stoppedOff", "stoppedOn",
                "disallowedState", "settledPollOff",
                "multiNicQuerySecOnly", "multiNicOff", "multiNicOn", "multiNicAclFail", "multiNicConnectFail",
            })
                r[key] = Path.Combine(dir, $"{key}.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{netPath}}'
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

                $script:gw = '172.25.0.1'
                $script:vms = @{
                  online     = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'online';     Notes = 'vmlab;S-1-5-21-1'; State = 'Running';  Uptime = [TimeSpan]::FromMinutes(5) }
                  disc       = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'disc';       Notes = 'vmlab;S-1-5-21-1'; State = 'Running';  Uptime = [TimeSpan]::FromMinutes(5) }
                  savedConn  = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'savedConn';  Notes = 'vmlab;S-1-5-21-1'; State = 'Saved';    Uptime = [TimeSpan]::Zero }
                  offRun     = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'offRun';     Notes = 'vmlab;S-1-5-21-1'; State = 'Running';  Uptime = [TimeSpan]::FromMinutes(2) }
                  offStopped = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'offStopped'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off';      Uptime = [TimeSpan]::Zero }
                  pausedVm   = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'pausedVm';   Notes = 'vmlab;S-1-5-21-1'; State = 'Paused';   Uptime = [TimeSpan]::FromMinutes(3) }
                  stoppedNic = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'stoppedNic'; Notes = 'vmlab;S-1-5-21-1'; State = 'Off';      Uptime = [TimeSpan]::Zero }
                  badState   = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'badState';   Notes = 'vmlab;S-1-5-21-1'; State = 'Other';    Uptime = [TimeSpan]::Zero }
                  settling   = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'settling';   Notes = 'vmlab;S-1-5-21-1'; State = 'Starting'; Uptime = [TimeSpan]::Zero }
                  multi      = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'multi';      Notes = 'vmlab;S-1-5-21-1'; State = 'Running';  Uptime = [TimeSpan]::FromMinutes(4) }
                  otherUser  = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'otherUser';  Notes = 'vmlab;S-1-5-21-9'; State = 'Running';  Uptime = [TimeSpan]::FromMinutes(1) }
                  foreignVm  = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'foreignVm';  Notes = 'user-created';     State = 'Running';  Uptime = [TimeSpan]::FromMinutes(1) }
                }
                $script:nics = @{
                  online     = @([pscustomobject]@{ VMName = 'online';     Id = 'n1'; SwitchName = 'Default Switch'; DhcpGuard = 'On';  RouterGuard = 'On' })
                  disc       = @([pscustomobject]@{ VMName = 'disc';       Id = 'n1'; SwitchName = $null;            DhcpGuard = 'Off'; RouterGuard = 'Off' })
                  savedConn  = @([pscustomobject]@{ VMName = 'savedConn';  Id = 'n1'; SwitchName = 'Default Switch'; DhcpGuard = 'On';  RouterGuard = 'On' })
                  offRun     = @()
                  offStopped = @()
                  pausedVm   = @([pscustomobject]@{ VMName = 'pausedVm';   Id = 'n1'; SwitchName = 'Default Switch'; DhcpGuard = 'On';  RouterGuard = 'On' })
                  stoppedNic = @([pscustomobject]@{ VMName = 'stoppedNic'; Id = 'n1'; SwitchName = 'Default Switch'; DhcpGuard = 'On';  RouterGuard = 'On' })
                  badState   = @([pscustomobject]@{ VMName = 'badState';   Id = 'n1'; SwitchName = 'Default Switch'; DhcpGuard = 'On';  RouterGuard = 'On' })
                  settling   = @([pscustomobject]@{ VMName = 'settling';   Id = 'n1'; SwitchName = 'Default Switch'; DhcpGuard = 'On';  RouterGuard = 'On' })
                  multi      = @(
                    [pscustomobject]@{ VMName = 'multi'; Id = 'n1'; SwitchName = 'Default Switch'; DhcpGuard = 'On'; RouterGuard = 'On' }
                    [pscustomobject]@{ VMName = 'multi'; Id = 'n2'; SwitchName = 'Corp Switch';    DhcpGuard = 'Off'; RouterGuard = 'Off' }
                  )
                  otherUser  = @([pscustomobject]@{ VMName = 'otherUser';  Id = 'n1'; SwitchName = 'Default Switch'; DhcpGuard = 'On';  RouterGuard = 'On' })
                  foreignVm  = @([pscustomobject]@{ VMName = 'foreignVm';  Id = 'n1'; SwitchName = 'Default Switch'; DhcpGuard = 'On';  RouterGuard = 'On' })
                }
                $script:aclsByVm = @{}
                foreach ($k in $script:vms.Keys) { $script:aclsByVm[$k] = New-Object System.Collections.Generic.List[object] }

                $script:events = New-Object System.Collections.Generic.List[string]
                $script:violations = New-Object System.Collections.Generic.List[string]
                $script:failGetNic = $false
                $script:failAddAt = 0
                $script:addCounter = 0
                $script:failConnect = $false
                $script:settlingPolls = 0

                function Assert-AllNicsDisconnected([string]$vmName, [string]$op) {
                  foreach ($n in @($script:nics[$vmName])) {
                    if ($n.SwitchName) {
                      $script:violations.Add("$op while $vmName/$($n.Id) connected to $($n.SwitchName)")
                    }
                  }
                }

                function Get-DefaultSwitchGateway { $script:gw }
                function Get-VM {
                  param([string]$Name, $ErrorAction)
                  if ($Name -eq 'settling') {
                    $script:settlingPolls++
                    # Poll 1 is Invoke-Request ownership check; Poll 2 is first Wait-VmSettled read ('Starting'); Poll 3 settles to 'Running'.
                    if ($script:settlingPolls -ge 3) { $script:vms['settling'].State = 'Running' }
                  }
                  if ($Name) { return $script:vms[$Name] }
                  @($script:vms.Values)
                }
                function Get-VMNetworkAdapter {
                  [CmdletBinding()]
                  param([string]$VMName)
                  if ($script:failGetNic) { throw 'simulated WMI Get-VMNetworkAdapter error' }
                  @($script:nics[$VMName])
                }
                function Get-VMNetworkAdapterExtendedAcl {
                  [CmdletBinding()]
                  param([string]$VMName)
                  @($script:aclsByVm[$VMName].ToArray())
                }
                function Remove-VMNetworkAdapterExtendedAcl {
                  [CmdletBinding()]
                  param([Parameter(ValueFromPipeline)]$InputObject)
                  process {
                    if ($null -ne $InputObject) {
                      Assert-AllNicsDisconnected $InputObject.VMName 'RemoveAcl'
                      $null = $script:aclsByVm[$InputObject.VMName].Remove($InputObject)
                    }
                  }
                }
                function Set-VMNetworkAdapter {
                  [CmdletBinding()]
                  param([string]$VMName, $DhcpGuard, $RouterGuard)
                  $script:events.Add("Guard:$VMName")
                  foreach ($n in @($script:nics[$VMName])) {
                    $n.DhcpGuard = $DhcpGuard
                    $n.RouterGuard = $RouterGuard
                  }
                }
                function Add-VMNetworkAdapterExtendedAcl {
                  [CmdletBinding()]
                  param([string]$VMName, $Action, $Direction, $RemoteIPAddress, $Protocol, $RemotePort, $Weight)
                  Assert-AllNicsDisconnected $VMName 'AddAcl'
                  $script:addCounter++
                  if ($script:failAddAt -gt 0 -and $script:addCounter -eq $script:failAddAt) {
                    throw 'simulated mid-loop ACL failure'
                  }
                  foreach ($ex in $script:aclsByVm[$VMName]) {
                    if ($ex.Direction -eq $Direction -and $ex.Weight -eq $Weight) {
                      throw "duplicate ACL $Direction/$Weight on $VMName"
                    }
                  }
                  $script:aclsByVm[$VMName].Add([pscustomobject]@{
                    VMName = $VMName; Action = $Action; Direction = $Direction;
                    RemoteIPAddress = $RemoteIPAddress; LocalIPAddress = 'ANY';
                    Protocol = $(if ($Protocol) { "$Protocol" } else { 'ANY' });
                    RemotePort = $(if ($null -ne $RemotePort) { "$RemotePort" } else { 'ANY' });
                    LocalPort = 'ANY'; Weight = $Weight
                  })
                }
                function Disconnect-VMNetworkAdapter {
                  [CmdletBinding()]
                  param($VMNetworkAdapter)
                  $script:events.Add("Disconnect:$($VMNetworkAdapter.VMName)/$($VMNetworkAdapter.Id)")
                  $VMNetworkAdapter.SwitchName = $null
                }
                function Connect-VMNetworkAdapter {
                  [CmdletBinding()]
                  param($VMNetworkAdapter, [string]$SwitchName)
                  $script:events.Add("Connect:$($VMNetworkAdapter.VMName)/$($VMNetworkAdapter.Id):$SwitchName")
                  $VMNetworkAdapter.SwitchName = $SwitchName
                  if ($script:failConnect) { throw 'simulated Connect failure' }
                }

                # 1. Queries, invalid -NetState guard, WMI Get-VMNetworkAdapter failure (M3), and ownership checks
                Invoke-Request -Verb 'net' -Name 'online'    -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["qOn"]}}'
                Invoke-Request -Verb 'net' -Name 'disc'      -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["qOff"]}}'
                Invoke-Request -Verb 'net' -Name 'offRun'    -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["qNoNic"]}}'
                Invoke-Request -Verb 'net' -Name 'online'    -NetState 'bogus' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["invalidState"]}}'

                $script:failGetNic = $true
                Invoke-Request -Verb 'net' -Name 'online' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["wmiGetNicFail"]}}'
                $script:failGetNic = $false

                Invoke-Request -Verb 'net' -Name 'otherUser' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["unownedQuery"]}}'
                Invoke-Request -Verb 'net' -Name 'otherUser' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["unownedOff"]}}'
                Invoke-Request -Verb 'net' -Name 'otherUser' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'true'  -Result '{{r["adminOff"]}}'
                Invoke-Request -Verb 'net' -Name 'foreignVm' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'true'  -Result '{{r["nonVmlabAdmin"]}}'

                # 2. Off on online VM, idempotent off, and off on Saved VM (M5)
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'online' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["offLive"]}}'
                $evOffLive = $script:events -join '|'

                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'online' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["offAlready"]}}'
                $evOffAlready = $script:events -join '|'

                Invoke-Request -Verb 'net' -Name 'savedConn' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["offSaved"]}}'

                # 3. H2: On from disconnected -> intact idempotent no-op -> drifted gateway live rebuild (disconnect first!)
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'disc' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onFromDisc"]}}'
                $evOnFromDisc = $script:events -join '|'

                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'disc' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onIdempotentIntact"]}}'
                $evOnIntact = $script:events -join '|'

                # Gateway changes while VM is connected: net on must disconnect FIRST, rebuild ACLs offline, then reconnect.
                $script:gw = '172.25.0.2'
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'disc' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onDriftedLive"]}}'
                $evOnDrifted = $script:events -join '|'
                $script:gw = '172.25.0.1'

                Invoke-Request -Verb 'net' -Name 'savedConn' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onSaved"]}}'

                # 4. H1 + M4: --offline VM rejects net on (both Running and Off), accepts idempotent net off
                Invoke-Request -Verb 'net' -Name 'offRun'     -NetState 'on'  -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onOfflineRun"]}}'
                Invoke-Request -Verb 'net' -Name 'offStopped' -NetState 'on'  -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["onOfflineOff"]}}'
                Invoke-Request -Verb 'net' -Name 'offRun'     -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["offOfflineRun"]}}'

                # 5. M7: Paused, Off-with-NIC, disallowed state, and Wait-VmSettled polling
                Invoke-Request -Verb 'net' -Name 'pausedVm'   -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["pausedOff"]}}'
                Invoke-Request -Verb 'net' -Name 'pausedVm'   -NetState 'on'  -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["pausedOn"]}}'
                Invoke-Request -Verb 'net' -Name 'stoppedNic' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["stoppedOff"]}}'
                Invoke-Request -Verb 'net' -Name 'stoppedNic' -NetState 'on'  -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["stoppedOn"]}}'
                Invoke-Request -Verb 'net' -Name 'badState'   -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["disallowedState"]}}'
                Invoke-Request -Verb 'net' -Name 'settling'   -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["settledPollOff"]}}'

                # 6. M6 + L1 + L2: Multi-NIC secondary-only query, multi-NIC off, multi-NIC on, and active rollback verification
                $script:nics['multi'][0].SwitchName = $null
                $script:nics['multi'][1].SwitchName = 'Corp Switch'
                Invoke-Request -Verb 'net' -Name 'multi' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["multiNicQuerySecOnly"]}}'

                $script:nics['multi'][0].SwitchName = 'Default Switch'
                $script:nics['multi'][1].SwitchName = 'Corp Switch'
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'multi' -NetState 'off' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["multiNicOff"]}}'
                $evMultiOff = "$($script:events -join '|')#n1=$($script:nics['multi'][0].SwitchName)#n2=$($script:nics['multi'][1].SwitchName)"

                $script:nics['multi'][0].SwitchName = 'Default Switch'
                $script:nics['multi'][1].SwitchName = 'Corp Switch'
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'multi' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["multiNicOn"]}}'
                $evMultiOn = "$($script:events -join '|')#n1=$($script:nics['multi'][0].SwitchName)#n2=$($script:nics['multi'][1].SwitchName)"

                # Mid-loop ACL failure on multi-NIC VM runs catch rollback across all NICs and leaves both disconnected
                $script:nics['multi'][0].SwitchName = 'Default Switch'
                $script:nics['multi'][1].SwitchName = 'Corp Switch'
                $script:addCounter = 0
                $script:failAddAt = 10
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'multi' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["multiNicAclFail"]}}'
                $script:failAddAt = 0
                $evMultiAclFail = "$($script:events -join '|')#n1=$($script:nics['multi'][0].SwitchName)#n2=$($script:nics['multi'][1].SwitchName)"

                # Connect failure after setting SwitchName forces catch rollback to actively disconnect the primary NIC and all NICs
                $script:nics['multi'][0].SwitchName = 'Default Switch'
                $script:nics['multi'][1].SwitchName = 'Corp Switch'
                $script:failConnect = $true
                $script:events.Clear()
                Invoke-Request -Verb 'net' -Name 'multi' -NetState 'on' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{r["multiNicConnectFail"]}}'
                $script:failConnect = $false
                $evMultiConnectFail = "$($script:events -join '|')#n1=$($script:nics['multi'][0].SwitchName)#n2=$($script:nics['multi'][1].SwitchName)"

                @(
                  "violations=$($script:violations -join ';')"
                  "settlingPolls=$($script:settlingPolls)"
                  "offLive=$evOffLive"
                  "offAlready=$evOffAlready"
                  "onFromDisc=$evOnFromDisc"
                  "onIntact=$evOnIntact"
                  "onDrifted=$evOnDrifted"
                  "multiOff=$evMultiOff"
                  "multiOn=$evMultiOn"
                  "multiAclFail=$evMultiAclFail"
                  "multiConnectFail=$evMultiConnectFail"
                ) -join "`n"
                """;

            var output = Ps.RunCode(code);
            var lines = output.Split('\n').Select(l => l.Trim()).ToDictionary(l => l.Split('=', 2)[0], l => l.Split('=', 2)[1]);

            JsonObject Read(string k) => JsonNode.Parse(File.ReadAllText(r[k]))!.AsObject();

            // Strict H2 invariant: ZERO ACL Remove/Add calls while ANY NIC is connected.
            Assert.Equal("", lines["violations"]);

            // Queries, invalid state guard, WMI failure
            Assert.True(Read("qOn")["ok"]!.GetValue<bool>());
            Assert.Equal("on", Read("qOn")["state"]?.GetValue<string>());
            Assert.Equal("off", Read("qOff")["state"]?.GetValue<string>());
            Assert.Equal("off", Read("qNoNic")["state"]?.GetValue<string>());
            Assert.False(Read("invalidState")["ok"]!.GetValue<bool>());
            Assert.Contains("invalid network state", Read("invalidState")["error"]?.GetValue<string>());
            Assert.False(Read("wmiGetNicFail")["ok"]!.GetValue<bool>());
            Assert.Contains("simulated WMI Get-VMNetworkAdapter error", Read("wmiGetNicFail")["error"]?.GetValue<string>());

            // Ownership: non-owner denied (query + mutate), admin allowed on vmlab VM, admin denied on non-vmlab VM
            Assert.False(Read("unownedQuery")["ok"]!.GetValue<bool>());
            Assert.False(Read("unownedOff")["ok"]!.GetValue<bool>());
            Assert.True(Read("adminOff")["ok"]!.GetValue<bool>());
            Assert.Equal("off", Read("adminOff")["state"]?.GetValue<string>());
            Assert.False(Read("nonVmlabAdmin")["ok"]!.GetValue<bool>());

            // Live off, idempotent off, Saved off (M5: never directs to vmlab stop)
            Assert.True(Read("offLive")["ok"]!.GetValue<bool>());
            Assert.Equal("off", Read("offLive")["state"]?.GetValue<string>());
            Assert.Equal("Disconnect:online/n1", lines["offLive"]);

            Assert.True(Read("offAlready")["ok"]!.GetValue<bool>());
            Assert.Equal("off", Read("offAlready")["state"]?.GetValue<string>());
            Assert.Equal("", lines["offAlready"]);

            Assert.False(Read("offSaved")["ok"]!.GetValue<bool>());
            Assert.Contains("vmlab start savedConn", Read("offSaved")["error"]?.GetValue<string>());
            Assert.DoesNotContain("vmlab stop", Read("offSaved")["error"]?.GetValue<string>());

            // H2: Disconnected -> on applies ACLs before Connect; already-intact on is a no-op; drifted gateway disconnects first
            Assert.True(Read("onFromDisc")["ok"]!.GetValue<bool>());
            Assert.Equal("on", Read("onFromDisc")["state"]?.GetValue<string>());
            Assert.Equal("Guard:disc|Connect:disc/n1:Default Switch", lines["onFromDisc"]);

            Assert.True(Read("onIdempotentIntact")["ok"]!.GetValue<bool>());
            Assert.Equal("on", Read("onIdempotentIntact")["state"]?.GetValue<string>());
            Assert.Equal("", lines["onIntact"]);

            Assert.True(Read("onDriftedLive")["ok"]!.GetValue<bool>());
            Assert.Equal("on", Read("onDriftedLive")["state"]?.GetValue<string>());
            Assert.Equal("Disconnect:disc/n1|Guard:disc|Connect:disc/n1:Default Switch", lines["onDrifted"]);

            Assert.False(Read("onSaved")["ok"]!.GetValue<bool>());
            Assert.Contains("vmlab start savedConn", Read("onSaved")["error"]?.GetValue<string>());
            Assert.DoesNotContain("vmlab stop", Read("onSaved")["error"]?.GetValue<string>());

            // H1 + M4: --offline VMs reject net on (running or stopped) with clear guidance, accept idempotent net off
            foreach (var k in new[] { "onOfflineRun", "onOfflineOff" })
            {
                Assert.False(Read(k)["ok"]!.GetValue<bool>());
                Assert.Contains("created with --offline and has no network adapter", Read(k)["error"]?.GetValue<string>());
                Assert.Contains("vmlab new", Read(k)["error"]?.GetValue<string>());
                Assert.Contains("vmlab net <vm> off", Read(k)["error"]?.GetValue<string>());
            }
            Assert.True(Read("offOfflineRun")["ok"]!.GetValue<bool>());
            Assert.Equal("off", Read("offOfflineRun")["state"]?.GetValue<string>());

            // M7: Paused, Off-with-NIC, disallowed state, Wait-VmSettled polling
            Assert.True(Read("pausedOff")["ok"]!.GetValue<bool>());
            Assert.True(Read("pausedOn")["ok"]!.GetValue<bool>());
            Assert.True(Read("stoppedOff")["ok"]!.GetValue<bool>());
            Assert.True(Read("stoppedOn")["ok"]!.GetValue<bool>());
            Assert.False(Read("disallowedState")["ok"]!.GetValue<bool>());
            Assert.Contains("in state 'Other'", Read("disallowedState")["error"]?.GetValue<string>());
            Assert.True(Read("settledPollOff")["ok"]!.GetValue<bool>());
            Assert.True(int.Parse(lines["settlingPolls"]) >= 3);

            // M3 + M6 + L1 + L2: Multi-NIC secondary-only query, net off, single-try net on, and verified catch rollback
            Assert.True(Read("multiNicQuerySecOnly")["ok"]!.GetValue<bool>());
            Assert.Equal("on", Read("multiNicQuerySecOnly")["state"]?.GetValue<string>());

            Assert.True(Read("multiNicOff")["ok"]!.GetValue<bool>());
            Assert.Equal("off", Read("multiNicOff")["state"]?.GetValue<string>());
            Assert.Equal("Disconnect:multi/n1|Disconnect:multi/n2#n1=#n2=", lines["multiOff"]);

            Assert.True(Read("multiNicOn")["ok"]!.GetValue<bool>());
            Assert.Equal("Disconnect:multi/n1|Disconnect:multi/n2|Guard:multi|Connect:multi/n1:Default Switch#n1=Default Switch#n2=", lines["multiOn"]);

            Assert.False(Read("multiNicAclFail")["ok"]!.GetValue<bool>());
            Assert.Contains("simulated mid-loop ACL failure", Read("multiNicAclFail")["error"]?.GetValue<string>());
            Assert.Equal("Disconnect:multi/n1|Disconnect:multi/n2|Guard:multi|Disconnect:multi/n1|Disconnect:multi/n2#n1=#n2=", lines["multiAclFail"]);

            Assert.False(Read("multiNicConnectFail")["ok"]!.GetValue<bool>());
            Assert.Contains("simulated Connect failure", Read("multiNicConnectFail")["error"]?.GetValue<string>());
            Assert.Equal("Disconnect:multi/n1|Disconnect:multi/n2|Guard:multi|Connect:multi/n1:Default Switch|Disconnect:multi/n1|Disconnect:multi/n2#n1=#n2=", lines["multiConnectFail"]);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ResetPreservesPreResetNetworkStateAcrossSnapshotPaths()
    {
        var netPath = Path.Combine(Ps.Scripts, "network.ps1").Replace("'", "''");
        var corePath = Path.Combine(Ps.Scripts, "vmlab-core.ps1").Replace("'", "''");
        var dir = Directory.CreateTempSubdirectory("vmlab-net-reset-").FullName;
        try
        {
            var rOffSaved = Path.Combine(dir, "off-saved.json");
            var rOffOff = Path.Combine(dir, "off-off.json");
            var rOnFromDiscSnap = Path.Combine(dir, "on-from-disc-snap.json");
            var rOnIntact = Path.Combine(dir, "on-intact.json");

            var code = $$"""
                $ErrorActionPreference = 'Stop'
                . '{{netPath}}'
                $ast = [Management.Automation.Language.Parser]::ParseFile('{{corePath}}', [ref]$null, [ref]$null)
                foreach ($fn in 'Clear-VmCache','Sync-VmNetworkState','Test-Owner','Test-UserVmlabVm','New-AdminMutexSecurity','New-StandbyMutex','Invoke-WithStandbyLock','Wait-VmSettled','Done','Invoke-Request') {
                  . ([scriptblock]::Create($ast.Find({ param($a) $a -is [Management.Automation.Language.FunctionDefinitionAst] -and $a.Name -eq $fn }, $true).Extent.Text))
                }

                $sessions = @{}; $vmSessionMeta = @{}; $vssds = @{}; $uiDeployed = @{}; $gsiEnabled = @{}; $helperReady = @{}; $noWinRe = @{}; $vmGens = @{}
                $data = $null
                $script:standbyMutexName = 'Local\vmlab-test-{{Guid.NewGuid():N}}'
                $script:cleanCheckpoint = 'vmlab-clean'
                function Read-Images { $script:cfg = [pscustomobject]@{}; $script:defaultImage = 'default'; $script:imageInfo = @{} }
                function Progress($m) { }
                function Get-DefaultSwitchGateway { '172.25.0.1' }

                $script:vmObj = [pscustomobject]@{ Id = [guid]::NewGuid(); Name = 'demo'; Notes = 'vmlab;S-1-5-21-1'; State = 'Running'; Uptime = [TimeSpan]::FromMinutes(2) }
                $script:nicObj = [pscustomobject]@{ VMName = 'demo'; SwitchName = 'Default Switch'; DhcpGuard = 'On'; RouterGuard = 'On' }
                $script:acls = New-Object System.Collections.Generic.List[object]
                $script:events = New-Object System.Collections.Generic.List[string]
                $script:violations = New-Object System.Collections.Generic.List[string]
                $script:snapRestoresState = 'Saved'
                $script:snapRestoresSwitch = 'Default Switch'
                $script:aclMutations = 0

                function Get-VM { param([string]$Name, [guid]$Id, $ErrorAction) $script:vmObj }
                function Get-VMSnapshot { param([string]$VMName, [string]$Name, $ErrorAction) [pscustomobject]@{ Name = $Name } }
                function Get-VMNetworkAdapter { [CmdletBinding()] param([string]$VMName) @($script:nicObj) }
                function Get-VMNetworkAdapterExtendedAcl { [CmdletBinding()] param([string]$VMName) @($script:acls.ToArray()) }
                function Remove-VMNetworkAdapterExtendedAcl {
                  [CmdletBinding()]
                  param([Parameter(ValueFromPipeline)]$InputObject)
                  process {
                    if ($null -ne $InputObject) {
                      if ($script:nicObj.SwitchName) { $script:violations.Add("RemoveAcl while connected") }
                      $script:aclMutations++
                      $null = $script:acls.Remove($InputObject)
                    }
                  }
                }
                function Set-VMNetworkAdapter {
                  [CmdletBinding()]
                  param([string]$VMName, $DhcpGuard, $RouterGuard)
                  $script:nicObj.DhcpGuard = $DhcpGuard
                  $script:nicObj.RouterGuard = $RouterGuard
                }
                function Add-VMNetworkAdapterExtendedAcl {
                  [CmdletBinding()]
                  param([string]$VMName, $Action, $Direction, $RemoteIPAddress, $Protocol, $RemotePort, $Weight)
                  if ($script:nicObj.SwitchName) { $script:violations.Add("AddAcl while connected") }
                  $script:aclMutations++
                  $script:acls.Add([pscustomobject]@{
                    VMName = $VMName; Action = $Action; Direction = $Direction;
                    RemoteIPAddress = $RemoteIPAddress; LocalIPAddress = 'ANY';
                    Protocol = $(if ($Protocol) { "$Protocol" } else { 'ANY' });
                    RemotePort = $(if ($null -ne $RemotePort) { "$RemotePort" } else { 'ANY' });
                    LocalPort = 'ANY'; Weight = $Weight; Stateful = $false; IsolationID = 0; IdleSessionTimeout = 0
                  })
                }
                function Disconnect-VMNetworkAdapter {
                  [CmdletBinding()]
                  param($VMNetworkAdapter)
                  if ($script:vmObj.State -eq 'Saved') { throw 'cannot disconnect while Saved' }
                  $script:events.Add("Disconnect:$($script:vmObj.State)")
                  $VMNetworkAdapter.SwitchName = $null
                }
                function Connect-VMNetworkAdapter {
                  [CmdletBinding()]
                  param($VMNetworkAdapter, [string]$SwitchName)
                  if ($script:vmObj.State -eq 'Saved') { throw 'cannot connect while Saved' }
                  $script:events.Add("Connect:$($script:vmObj.State):$SwitchName")
                  $VMNetworkAdapter.SwitchName = $SwitchName
                }
                function Restore-VMSnapshot {
                  param($VMSnapshot, [switch]$Confirm)
                  $script:events.Add('Restore')
                  $script:vmObj.State = $script:snapRestoresState
                  $script:nicObj.SwitchName = $script:snapRestoresSwitch
                }
                function Set-VM { param($VM, [string]$Name, [string]$Notes) if ($Notes) { $script:vmObj.Notes = $Notes } }
                function Ensure-VmRunning([string]$vmName) {
                  $script:events.Add("EnsureRunning(sw=$($script:nicObj.SwitchName))")
                  $script:vmObj.State = 'Running'
                }
                function Wait-Desktop { param([switch]$AllowRetryStart) $script:events.Add("WaitDesktop(sw=$($script:nicObj.SwitchName),acls=$($script:acls.Count))") }

                # Case A: Standby VM (snapshot restores Saved + connected) after 'net off' -> reset keeps network off before Wait-Desktop.
                $script:nicObj.SwitchName = $null
                $script:snapRestoresState = 'Saved'
                $script:snapRestoresSwitch = 'Default Switch'
                $script:events.Clear()
                Invoke-Request -Verb 'reset' -Name 'demo' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rOffSaved}}'
                $evOffSaved = "$($script:events -join '|')#sw=$($script:nicObj.SwitchName)"

                # Case B: Snapshot restores Off + connected after 'net off' -> disconnects BEFORE Ensure-VmRunning boots the VM.
                $script:nicObj.SwitchName = $null
                $script:snapRestoresState = 'Off'
                $script:snapRestoresSwitch = 'Default Switch'
                $script:events.Clear()
                Invoke-Request -Verb 'reset' -Name 'demo' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rOffOff}}'
                $evOffOff = "$($script:events -join '|')#sw=$($script:nicObj.SwitchName)"

                # Case C: VM is 'net on', snapshot was taken while disconnected -> reset applies Set-InternetOnly offline and reconnects before Wait-Desktop.
                $script:nicObj.SwitchName = 'Default Switch'
                $script:nicObj.DhcpGuard = 'Off'
                $script:nicObj.RouterGuard = 'Off'
                $script:acls.Clear()
                $script:snapRestoresState = 'Saved'
                $script:snapRestoresSwitch = $null
                $script:events.Clear()
                Invoke-Request -Verb 'reset' -Name 'demo' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rOnFromDiscSnap}}'
                $evOnFromDiscSnap = "$($script:events -join '|')#sw=$($script:nicObj.SwitchName)#acls=$($script:acls.Count)"

                # Case D: VM is 'net on', snapshot restores connected with intact 29 ACLs -> zero ACL mutations on fast-path.
                $script:aclMutations = 0
                $script:snapRestoresState = 'Saved'
                $script:snapRestoresSwitch = 'Default Switch'
                $script:events.Clear()
                Invoke-Request -Verb 'reset' -Name 'demo' -Owner 'S-1-5-21-1' -Admin 'false' -Result '{{rOnIntact}}'
                $evOnIntact = "$($script:events -join '|')#mut=$($script:aclMutations)#sw=$($script:nicObj.SwitchName)"

                @(
                  "violations=$($script:violations -join ';')"
                  "offSaved=$evOffSaved"
                  "offOff=$evOffOff"
                  "onFromDiscSnap=$evOnFromDiscSnap"
                  "onIntact=$evOnIntact"
                ) -join "`n"
                """;

            var output = Ps.RunCode(code);
            var lines = output.Split('\n').Select(l => l.Trim()).ToDictionary(l => l.Split('=', 2)[0], l => l.Split('=', 2)[1]);

            Assert.Equal("", lines["violations"]);
            Assert.True(JsonNode.Parse(File.ReadAllText(rOffSaved))!["ok"]!.GetValue<bool>());
            Assert.Equal("Restore|EnsureRunning(sw=Default Switch)|Disconnect:Running|WaitDesktop(sw=,acls=0)#sw=", lines["offSaved"]);

            Assert.True(JsonNode.Parse(File.ReadAllText(rOffOff))!["ok"]!.GetValue<bool>());
            Assert.Equal("Restore|Disconnect:Off|EnsureRunning(sw=)|WaitDesktop(sw=,acls=0)#sw=", lines["offOff"]);

            Assert.True(JsonNode.Parse(File.ReadAllText(rOnFromDiscSnap))!["ok"]!.GetValue<bool>());
            Assert.Equal("Restore|EnsureRunning(sw=)|Connect:Running:Default Switch|WaitDesktop(sw=Default Switch,acls=29)#sw=Default Switch#acls=29", lines["onFromDiscSnap"]);

            Assert.True(JsonNode.Parse(File.ReadAllText(rOnIntact))!["ok"]!.GetValue<bool>());
            Assert.Equal("Restore|EnsureRunning(sw=Default Switch)|WaitDesktop(sw=Default Switch,acls=29)#mut=0#sw=Default Switch", lines["onIntact"]);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
