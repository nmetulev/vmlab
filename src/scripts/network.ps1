# Network rules that keep a VM on the internet only. Hyper-V enforces them on the host, so code in the VM can't undo
# them. Used for every VM (vmlab-core.ps1) and for the VM that builds the base image (build-image.ps1).
# Hyper-V applies the matching rule with the highest weight: the allow rules (100+) win over the deny rules (1-99).
function Get-DefaultSwitchGateway {
  (Get-NetIPAddress -InterfaceAlias 'vEthernet (Default Switch)' -AddressFamily IPv4).IPAddress
}

function Set-InternetOnly($vmName) {
  $gw = Get-DefaultSwitchGateway
  if (-not $gw) { throw 'could not find the Hyper-V Default Switch gateway IP' }
  # Clear existing extended ACLs so repeated calls stay idempotent and never duplicate rules.
  Get-VMNetworkAdapterExtendedAcl -VMName $vmName -ErrorAction SilentlyContinue |
    Remove-VMNetworkAdapterExtendedAcl -ErrorAction SilentlyContinue
  # The VM can't act as a DHCP server or IPv6 router for other VMs.
  Set-VMNetworkAdapter -VMName $vmName -DhcpGuard On -RouterGuard On
  # Blocked both ways: private, shared (CGNAT), link-local, loopback, 'this network', multicast, reserved and broadcast
  # IPv4, the Azure host address (168.63.129.16, used when this PC is itself an Azure VM), and all IPv6.
  $deny = '10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16', '100.64.0.0/10', '169.254.0.0/16', '0.0.0.0/8', '127.0.0.0/8',
          '224.0.0.0/4', '240.0.0.0/4', '168.63.129.16/32', '::/0'
  $w = 1
  foreach ($r in $deny) {
    foreach ($d in 'Outbound', 'Inbound') { Add-VMNetworkAdapterExtendedAcl -VMName $vmName -Action Deny -Direction $d -RemoteIPAddress $r -Weight ($w++) }
  }
  # Allowed: DNS and DHCP with the Default Switch gateway. DHCP starts with a broadcast to 255.255.255.255.
  $w = 100
  foreach ($p in @(@('UDP', 53), @('TCP', 53), @('UDP', 67))) {
    foreach ($d in 'Outbound', 'Inbound') {
      Add-VMNetworkAdapterExtendedAcl -VMName $vmName -Action Allow -Direction $d -RemoteIPAddress "$gw/32" -Protocol $p[0] -RemotePort $p[1] -Weight ($w++)
    }
  }
  Add-VMNetworkAdapterExtendedAcl -VMName $vmName -Action Allow -Direction Outbound -RemoteIPAddress '255.255.255.255/32' -Protocol UDP -RemotePort 67 -Weight ($w++)
}
