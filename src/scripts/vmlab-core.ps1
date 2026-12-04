# vmlab VM operations. Run by the vmlab service (as SYSTEM) once per request; writes a JSON result file.
# Host files are never touched here except vmlab's own folder: the service stages copies under C:\ProgramData\vmlab\tmp.
param([Parameter(Mandatory)][string]$Verb, [string]$Name, [string]$Script, [string]$Src, [string]$Dst,
      [int]$Timeout = 600, [int]$Cpu = 4, [int]$MemGB = 4, [Parameter(Mandatory)][string]$Result)
$ErrorActionPreference = 'Stop'
$data   = Join-Path $env:ProgramData 'vmlab'
$cfg    = Get-Content (Join-Path $data 'config.json') -Raw | ConvertFrom-Json
$master = Join-Path $data 'images\master.vhdx'
$clones = Join-Path $data 'clones'
$cred   = New-Object PSCredential('vmlab', (ConvertTo-SecureString $cfg.password -AsPlainText -Force))
$sw = [Diagnostics.Stopwatch]::StartNew()
function Done($obj) { $obj.ok = $true; $obj.sec = [math]::Round($sw.Elapsed.TotalSeconds, 1); $obj | ConvertTo-Json -Depth 4 | Set-Content $Result -Encoding UTF8; exit 0 }
function Session { New-PSSession -VMName $Name -Credential $cred }

# Internet only: block the VM from private/LAN/corp address ranges (enforced by Hyper-V on the host, so code in the VM
# can't undo it). Only DNS and DHCP to the Default Switch gateway stay allowed. Also isolates VMs from each other.
function Set-InternetOnly($vmName) {
  $gw = (Get-NetIPAddress -InterfaceAlias 'vEthernet (Default Switch)' -AddressFamily IPv4).IPAddress
  $w = 1
  foreach ($r in '10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16', '169.254.0.0/16', '100.64.0.0/10', 'fc00::/7', 'fe80::/10') {
    Add-VMNetworkAdapterExtendedAcl -VMName $vmName -Action Deny -Direction Outbound -RemoteIPAddress $r -Weight ($w++)
  }
  $w = 100
  foreach ($p in @(@('UDP', 53), @('TCP', 53), @('UDP', 67))) {
    Add-VMNetworkAdapterExtendedAcl -VMName $vmName -Action Allow -Direction Outbound -RemoteIPAddress "$gw/32" -Protocol $p[0] -RemotePort $p[1] -Weight ($w++)
  }
}

try {
  # Only VMs that vmlab created (Notes = 'vmlab') can be touched; other VMs on this PC are off limits.
  if ($Verb -notin 'new', 'list') {
    $vm = Get-VM -Name $Name -ErrorAction SilentlyContinue
    if (-not $vm -or $vm.Notes -ne 'vmlab') { throw "no vmlab VM named '$Name'" }
  }
  switch ($Verb) {
    'new' {
      if (-not $Name) { $Name = 'vm-' + [guid]::NewGuid().ToString('N').Substring(0, 6) }
      if (Get-VM -Name $Name -ErrorAction SilentlyContinue) { throw "a VM named '$Name' already exists" }
      New-Item -ItemType Directory -Force $clones | Out-Null
      $vhd = Join-Path $clones "$Name.vhdx"
      New-VHD -Path $vhd -ParentPath $master -Differencing | Out-Null
      New-VM -Name $Name -Generation 2 -MemoryStartupBytes ([int64]$MemGB * 1GB) -VHDPath $vhd -SwitchName 'Default Switch' | Out-Null
      Set-VM -Name $Name -ProcessorCount $Cpu -StaticMemory -AutomaticCheckpointsEnabled $false -Notes 'vmlab'
      try { Set-VMKeyProtector -VMName $Name -NewLocalKeyProtector; Enable-VMTPM -VMName $Name } catch { }
      try { Set-VMVideo -VMName $Name -HorizontalResolution 1920 -VerticalResolution 1080 -ResolutionType Single } catch { }
      Set-InternetOnly $Name
      Start-VM -Name $Name
      $ready = $false
      while (-not $ready -and $sw.Elapsed.TotalSeconds -lt 300) {
        Start-Sleep 3
        try { $ready = Invoke-Command -VMName $Name -Credential $cred -ErrorAction Stop -ScriptBlock { (Test-Path C:\vmlab\outbox\alive.txt) -and (((Get-Date) - (Get-Item C:\vmlab\outbox\alive.txt).LastWriteTime).TotalSeconds -lt 10) } } catch { }
      }
      if (-not $ready) { Stop-VM $Name -TurnOff -Force; Remove-VM $Name -Force; Remove-Item $vhd -Force; throw "VM '$Name' did not reach its desktop within 5 minutes" }
      Done @{ name = $Name }
    }
    'exec' {
      $id = 'job-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
      $body = "# timeout=$Timeout`r`n" + (Get-Content $Script -Raw)
      $s = Session
      Invoke-Command -Session $s -ArgumentList $id, $body -ScriptBlock { param($id, $b) Set-Content "C:\vmlab\inbox\$id.tmp" $b -Encoding UTF8; Move-Item "C:\vmlab\inbox\$id.tmp" "C:\vmlab\inbox\$id.ps1" }
      $r = Invoke-Command -Session $s -ArgumentList $id, ($Timeout + 30) -ScriptBlock {
        param($id, $limit) $t0 = Get-Date
        while (-not (Test-Path "C:\vmlab\outbox\$id.exit") -and ((Get-Date) - $t0).TotalSeconds -lt $limit) { Start-Sleep -Milliseconds 300 }
        $read = { param($f) if (Test-Path $f) { "$(Get-Content $f -Raw)" } else { '' } }
        @{ stdout = & $read "C:\vmlab\outbox\$id.out"; stderr = & $read "C:\vmlab\outbox\$id.err"; exit = (& $read "C:\vmlab\outbox\$id.exit").Trim() }
      }
      Remove-PSSession $s
      $out = "$($r.stdout)"; if ($out.Length -gt 200000) { $out = '...(truncated)...' + $out.Substring($out.Length - 200000) }
      Done @{ exit = $(if ($r.exit) { $r.exit } else { 'no result (VM busy?)' }); stdout = $out; stderr = "$($r.stderr)" }
    }
    'exec-admin' {
      $o = Invoke-Command -VMName $Name -Credential $cred -FilePath $Script 2>&1 | Out-String
      Done @{ exit = '0'; stdout = $o; stderr = '' }
    }
    'cp-in' {
      $s = Session
      Invoke-Command -Session $s -ArgumentList $Dst -ScriptBlock { param($d) $p = Split-Path $d; if ($p -and -not (Test-Path $p)) { New-Item -ItemType Directory -Force $p | Out-Null } }
      Copy-Item -ToSession $s -Path $Src -Destination $Dst -Recurse -Force
      Remove-PSSession $s; Done @{}
    }
    'cp-out' {
      $s = Session
      New-Item -ItemType Directory -Force (Split-Path $Dst) | Out-Null
      Copy-Item -FromSession $s -Path $Src -Destination $Dst -Recurse -Force
      Remove-PSSession $s; Done @{}
    }
    'shot' {
      Add-Type -AssemblyName System.Drawing
      $svc  = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_VirtualSystemManagementService
      $sys  = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_ComputerSystem -Filter "ElementName='$Name'"
      $vssd = Get-CimAssociatedInstance -InputObject $sys -ResultClassName Msvm_VirtualSystemSettingData | Where-Object VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized'
      $W = 1920; $H = 1080
      $bytes = [byte[]](Invoke-CimMethod -InputObject $svc -MethodName GetVirtualSystemThumbnailImage -Arguments @{ TargetSystem = $vssd; WidthPixels = [uint16]$W; HeightPixels = [uint16]$H }).ImageData
      $bmp  = New-Object System.Drawing.Bitmap $W, $H, ([System.Drawing.Imaging.PixelFormat]::Format16bppRgb565)
      $d = $bmp.LockBits((New-Object System.Drawing.Rectangle 0, 0, $W, $H), 'WriteOnly', $bmp.PixelFormat)
      [System.Runtime.InteropServices.Marshal]::Copy($bytes, 0, $d.Scan0, [Math]::Min($bytes.Length, $d.Stride * $H))
      $bmp.UnlockBits($d); New-Item -ItemType Directory -Force (Split-Path $Dst) | Out-Null; $bmp.Save($Dst); $bmp.Dispose()
      Done @{}
    }
    'rm' {
      Stop-VM -Name $Name -TurnOff -Force -ErrorAction SilentlyContinue
      Remove-VM -Name $Name -Force
      Remove-Item (Join-Path $clones "$Name.vhdx") -Force -ErrorAction SilentlyContinue
      Done @{}
    }
    'list' { Done @{ vms = @(Get-VM | Where-Object Notes -eq 'vmlab' | ForEach-Object { @{ name = $_.Name; state = "$($_.State)"; uptime = [int]$_.Uptime.TotalMinutes } }) } }
    default { throw "unknown verb $Verb" }
  }
} catch {
  @{ ok = $false; error = $_.Exception.Message } | ConvertTo-Json | Set-Content $Result -Encoding UTF8
  exit 1
}
