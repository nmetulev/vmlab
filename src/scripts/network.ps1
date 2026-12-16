# Network rules that keep a VM on the internet only. Hyper-V enforces them on the host, so code in the VM can't undo
# them. Used for every VM (vmlab-core.ps1) and for the VM that builds the base image (build-image.ps1).
# Hyper-V applies the matching rule with the highest weight: the allow rules (100+) win over the deny rules (1-99).
function Get-DefaultSwitchGateway {
  $addrs = @(Get-NetIPAddress -InterfaceAlias 'vEthernet (Default Switch)' -AddressFamily IPv4 -ErrorAction SilentlyContinue |
    Where-Object { $_ -and $_.IPAddress })
  if ($addrs.Count -eq 0) { return $null }
  $preferred = @($addrs | Where-Object { $_.IPAddress -notlike '169.254.*' })
  if ($preferred.Count -gt 0) {
    return ($preferred | Select-Object -First 1 -ExpandProperty IPAddress)
  }
  $addrs | Select-Object -First 1 -ExpandProperty IPAddress
}

function Get-InternetOnlyRules([string]$gw) {
  $rules = New-Object System.Collections.Generic.List[hashtable]
  # Blocked both ways: private, shared (CGNAT), link-local, loopback, 'this network', multicast, reserved and broadcast
  # IPv4, the Azure host address (168.63.129.16, used when this PC is itself an Azure VM), and all IPv6.
  $deny = '10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16', '100.64.0.0/10', '169.254.0.0/16', '0.0.0.0/8', '127.0.0.0/8',
          '224.0.0.0/4', '240.0.0.0/4', '168.63.129.16/32', '::/0'
  $w = 1
  foreach ($r in $deny) {
    foreach ($d in 'Outbound', 'Inbound') {
      $rules.Add(@{ Action = 'Deny'; Direction = $d; RemoteIPAddress = $r; Protocol = $null; RemotePort = $null; Weight = ($w++) })
    }
  }
  # Allowed: DNS and DHCP with the Default Switch gateway. DHCP starts with a broadcast to 255.255.255.255.
  $w = 100
  foreach ($p in @(@('UDP', 53), @('TCP', 53), @('UDP', 67))) {
    foreach ($d in 'Outbound', 'Inbound') {
      $rules.Add(@{ Action = 'Allow'; Direction = $d; RemoteIPAddress = "$gw/32"; Protocol = $p[0]; RemotePort = "$($p[1])"; Weight = ($w++) })
    }
  }
  $rules.Add(@{ Action = 'Allow'; Direction = 'Outbound'; RemoteIPAddress = '255.255.255.255/32'; Protocol = 'UDP'; RemotePort = '67'; Weight = ($w++) })
  $rules
}

function Format-ExtendedAclKey($action, $direction, $remoteIp, $localIp, $protocol, $remotePort, $localPort, $weight) {
  $proto = if ($null -eq $protocol) { '' } else { "$protocol".Trim().ToUpperInvariant() }
  $proto = switch ($proto) {
    ''    { 'ANY' }
    '6'   { 'TCP' }
    '17'  { 'UDP' }
    default { $proto }
  }
  $lip = if ($null -eq $localIp -or -not "$localIp".Trim()) { 'ANY' } else { "$localIp".Trim().ToUpperInvariant() }
  $rport = if ($null -eq $remotePort -or -not "$remotePort".Trim()) { 'ANY' } else { "$remotePort".Trim().ToUpperInvariant() }
  $lport = if ($null -eq $localPort -or -not "$localPort".Trim()) { 'ANY' } else { "$localPort".Trim().ToUpperInvariant() }
  "$("$action".Trim().ToUpperInvariant())|$("$direction".Trim().ToUpperInvariant())|$("$remoteIp".Trim().ToUpperInvariant())|$lip|$proto|$rport|$lport|$([int]$weight)"
}

function Test-InternetOnly($vmName, $nic) {
  if (-not $nic) { return $false }
  if ("$($nic.DhcpGuard)" -ne 'On' -or "$($nic.RouterGuard)" -ne 'On') { return $false }
  $gw = Get-DefaultSwitchGateway
  if (-not $gw) { return $false }
  $expected = Get-InternetOnlyRules $gw
  $existing = @(Get-VMNetworkAdapterExtendedAcl -VMName $vmName -ErrorAction Stop | Where-Object { $_ })
  if ($existing.Count -ne $expected.Count) { return $false }
  $keys = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  foreach ($a in $existing) {
    $isStateful = ($null -ne $a.PSObject.Properties['Stateful']) -and [bool]$a.Stateful
    $isoId = if ($null -ne $a.PSObject.Properties['IsolationID'] -and $null -ne $a.IsolationID) { [int]$a.IsolationID } else { 0 }
    $idleTimeout = if ($null -ne $a.PSObject.Properties['IdleSessionTimeout'] -and $null -ne $a.IdleSessionTimeout) { [int]$a.IdleSessionTimeout } else { 0 }
    if ($isStateful -or $isoId -ne 0 -or $idleTimeout -ne 0) { return $false }
    $null = $keys.Add((Format-ExtendedAclKey $a.Action $a.Direction $a.RemoteIPAddress $a.LocalIPAddress $a.Protocol $a.RemotePort $a.LocalPort $a.Weight))
  }
  if ($keys.Count -ne $expected.Count) { return $false }
  foreach ($r in $expected) {
    $k = Format-ExtendedAclKey $r.Action $r.Direction $r.RemoteIPAddress 'ANY' $r.Protocol $r.RemotePort 'ANY' $r.Weight
    if (-not $keys.Contains($k)) { return $false }
  }
  $true
}

function Set-InternetOnly($vmName) {
  $gw = Get-DefaultSwitchGateway
  if (-not $gw) { throw 'could not find the Hyper-V Default Switch gateway IP' }
  # Clear existing extended ACLs so repeated calls stay idempotent and never duplicate rules.
  $existing = @(Get-VMNetworkAdapterExtendedAcl -VMName $vmName -ErrorAction Stop | Where-Object { $_ })
  if ($existing.Count -gt 0) {
    $existing | Remove-VMNetworkAdapterExtendedAcl -ErrorAction Stop
  }
  # The VM can't act as a DHCP server or IPv6 router for other VMs.
  Set-VMNetworkAdapter -VMName $vmName -DhcpGuard On -RouterGuard On -ErrorAction Stop
  foreach ($r in (Get-InternetOnlyRules $gw)) {
    $p = @{
      VMName          = $vmName
      Action          = $r.Action
      Direction       = $r.Direction
      RemoteIPAddress = $r.RemoteIPAddress
      Weight          = $r.Weight
      ErrorAction     = 'Stop'
    }
    if ($r.Protocol) { $p.Protocol = $r.Protocol }
    if ($r.RemotePort) { $p.RemotePort = [int]$r.RemotePort }
    Add-VMNetworkAdapterExtendedAcl @p
  }
}
