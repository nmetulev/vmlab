# vmlab VM operations, run by the vmlab service (as SYSTEM). It stays running as a worker: each line on stdin is one
# request (JSON); the result goes to the request's JSON result file, then '@done' on stdout. Staying warm saves loading
# PowerShell and the Hyper-V module (~1.2 s) and opening a PowerShell Direct session (~0.3 s) on every command.
# Host files are never touched here except vmlab's own folder: the service stages copies under C:\ProgramData\vmlab\tmp.
$ErrorActionPreference = 'Stop'
$data   = Join-Path $env:ProgramData 'vmlab'
$images = Join-Path $data 'images'
$clones = Join-Path $data 'clones'
$sessions = @{}
$vmSessionMeta = @{}
$vssds = @{}
$uiDeployed = @{}
$gsiEnabled = @{}
$helperReady = @{}
$noWinRe = @{}
$vmGens = @{}
$script:cimSvc = $null
$script:cleanCheckpoint = 'vmlab-clean'
$script:standbyMutexName = 'Global\vmlab-standby-claim'

$script:helperPath = Join-Path $PSScriptRoot 'guest-helper.ps1'
$script:workerPath = Join-Path $PSScriptRoot 'job-worker.ps1'
$script:helperExe  = 'C:\Windows\System32\conhost.exe'
$script:helperArgs = '--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\vmlab\guest-helper.ps1'
$script:helperBytes = if (Test-Path -LiteralPath $script:helperPath) { [IO.File]::ReadAllBytes($script:helperPath) } else { $null }
$script:workerBytes = if (Test-Path -LiteralPath $script:workerPath) { [IO.File]::ReadAllBytes($script:workerPath) } else { $null }
$script:helperFileHash = if ($script:helperBytes) { (Get-FileHash -LiteralPath $script:helperPath -Algorithm SHA256).Hash.Substring(0, 16) } else { '' }
$script:workerHash = if ($script:workerBytes) { (Get-FileHash -LiteralPath $script:workerPath -Algorithm SHA256).Hash.Substring(0, 16) } else { '' }
# Combine guest-helper.ps1 and job-worker.ps1 hashes so worker-only upgrades restart the helper and refresh its warm spare.
$script:helperHash = if ($script:helperFileHash -and $script:workerHash) { "$($script:helperFileHash)-$($script:workerHash)" } else { $script:helperFileHash }

. (Join-Path $PSScriptRoot 'network.ps1')
. (Join-Path $PSScriptRoot 'provision.ps1')

function Clear-VmCache([string]$vmName) {
  if ($sessions[$vmName]) { Remove-PSSession $sessions[$vmName] -ErrorAction SilentlyContinue; $sessions.Remove($vmName) }
  $vmSessionMeta.Remove($vmName)
  $vssds.Remove($vmName)
  $uiDeployed.Remove($vmName)
  $gsiEnabled.Remove($vmName)
  $helperReady.Remove($vmName)
  $noWinRe.Remove($vmName)
}

# The base images & settings (config.json, read fresh per request since images or settings can change).
function Read-Images {
  $c = Get-Content (Join-Path $data 'config.json') -Raw | ConvertFrom-Json
  $script:cfg = $c
  $script:defaultImage = if ($c.defaultImage) { $c.defaultImage } else { 'default' }
  $script:imageInfo = @{}
  if ($c.images) { foreach ($p in $c.images.PSObject.Properties) { $script:imageInfo[$p.Name] = $p.Value } }
  elseif ($c.password) { $script:imageInfo['default'] = [pscustomobject]@{ file = 'master.vhdx'; password = $c.password } }  # from vmlab 0.4
}

function Test-IsArm64 {
  if ($null -eq $script:isArm64Host) {
    $script:isArm64Host = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne [System.Runtime.InteropServices.Architecture]::X64
  }
  $script:isArm64Host
}

function Normalize-GuestExit([object]$raw) {
  if ($null -eq $raw) { return 'unknown' }
  $s = "$raw"
  if ($s -ceq 'timeout' -or $s -ceq 'cancelled' -or $s -ceq 'no result (VM busy?)') { return $s }
  $n = 0
  if ($s -cmatch '\A-?[0-9]+\z' -and [int]::TryParse($s, [Globalization.NumberStyles]::AllowLeadingSign, [Globalization.CultureInfo]::InvariantCulture, [ref]$n)) {
    return $n.ToString([Globalization.CultureInfo]::InvariantCulture)
  }
  return 'unknown'
}

function Format-NoImagesError([Nullable[bool]]$IsArm64 = $null) {
  $arm64 = if ($null -ne $IsArm64) { [bool]$IsArm64 } else { Test-IsArm64 }
  if ($arm64) {
    "no base images yet. Open an Administrator terminal and create one from a Windows Arm64 ISO or VHDX:`n  vmlab image add --source <windows-arm64.iso>"
  } else {
    "no base images yet. Create a free 90-day Windows 11 evaluation image:`n  vmlab image add --eval`nOr build from a local Windows ISO or VHDX (run as admin):`n  vmlab image add --source <windows.iso>"
  }
}

function Format-UnknownImageError([string]$imgName, [Nullable[bool]]$IsArm64 = $null) {
  $arm64 = if ($null -ne $IsArm64) { [bool]$IsArm64 } else { Test-IsArm64 }
  $avail = @($imageInfo.Keys | Sort-Object)
  if ($avail.Count -eq 0) { return (Format-NoImagesError $arm64) }
  $nf = if ($imgName -ieq 'default') { '' } else { " --name $imgName" }
  if ($arm64) {
    "no image named '$imgName'. Available images: $($avail -join ', ').`nRun 'vmlab image list' to see details, or create one (as admin):`n  vmlab image add --source <windows-arm64.iso>$nf"
  } else {
    "no image named '$imgName'. Available images: $($avail -join ', ').`nRun 'vmlab image list' to see details, or create one:`n  vmlab image add --eval$nf`n  vmlab image add --source <windows.iso>$nf"
  }
}

function Format-MissingImageError([string]$imgName, [string]$basePath, [Nullable[bool]]$IsArm64 = $null) {
  $arm64 = if ($null -ne $IsArm64) { [bool]$IsArm64 } else { Test-IsArm64 }
  $nf = if ($imgName -ieq 'default') { '' } else { " --name $imgName" }
  $isDef = $imgName -ieq $defaultImage
  $hasOtherEntries = @($imageInfo.Keys | Where-Object { $_ -ine $imgName }).Count -gt 0
  $lines = New-Object System.Collections.Generic.List[string]
  $lines.Add("base image '$imgName' is missing its disk file ($basePath).")
  if ($arm64) {
    $lines.Add('Rebuild it (as admin):')
    $lines.Add("  vmlab image add --source <windows-arm64.iso>$nf")
  } else {
    $lines.Add('Rebuild it:')
    $lines.Add("  vmlab image add --eval$nf")
    $lines.Add("  vmlab image add --source <windows.iso>$nf")
  }
  $others = @($imageInfo.Keys | Sort-Object | Where-Object { $_ -ine $imgName -and (Test-Path -LiteralPath (Join-Path $images $imageInfo[$_].file)) })
  if ($others.Count -gt 0) {
    $first = $others[0]
    if ($isDef) {
      $lines.Add("Or switch to another image (available: $($others -join ', ')):")
      $lines.Add("  vmlab new --image $first")
      $lines.Add("  vmlab image default $first")
      $lines.Add("  vmlab image rm $imgName")
    } else {
      $lines.Add("Or use another image (available: $($others -join ', ')):")
      $lines.Add("  vmlab new --image $first")
      $lines.Add("  vmlab image default $first")
      $lines.Add('Or remove the broken entry:')
      $lines.Add("  vmlab image rm $imgName")
    }
  } elseif (-not $isDef -or -not $hasOtherEntries) {
    $lines.Add('Or remove the broken entry:')
    $lines.Add("  vmlab image rm $imgName")
  }
  $lines -join "`n"
}

function Test-StandbyEnabled {
  if ($null -ne $script:cfg.PSObject.Properties['standby'] -and $null -ne $script:cfg.standby) {
    return [bool]$script:cfg.standby
  }
  return (@($script:cfg.allowedSids).Count -le 1)
}

# The image a VM was made from: walks the differencing VHD/AVHDX chain up to $images comparing canonical full paths
# so VMs named after another image (with checkpoints) never collide on filename alone.
function Image-Of($vmName) {
  $d = @(Get-VMHardDiskDrive -VMName $vmName -ErrorAction SilentlyContinue)[0]
  if (-not $d -or -not $d.Path) { return $null }
  $cur = $d.Path
  for ($depth = 0; $depth -lt 64 -and $cur; $depth++) {
    $parent = try { (Get-VHD -Path $cur -ErrorAction SilentlyContinue).ParentPath } catch { $null }
    if (-not $parent) { break }
    $parentFull = try { [IO.Path]::GetFullPath($parent) } catch { $parent }
    foreach ($k in $imageInfo.Keys) {
      $imgFull = try { [IO.Path]::GetFullPath((Join-Path $images $imageInfo[$k].file)) } catch { Join-Path $images $imageInfo[$k].file }
      if ([StringComparer]::OrdinalIgnoreCase.Equals($parentFull, $imgFull)) { return $k }
    }
    $cur = $parent
  }
  $null
}

function New-AdminMutexSecurity {
  $ms = New-Object System.Security.AccessControl.MutexSecurity
  foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
    $ms.AddAccessRule((New-Object System.Security.AccessControl.MutexAccessRule(
      (New-Object System.Security.Principal.SecurityIdentifier $sid),
      [System.Security.AccessControl.MutexRights]::FullControl,
      [System.Security.AccessControl.AccessControlType]::Allow)))
  }
  $ms
}

function New-StandbyMutex([string]$mutexName) {
  if ($mutexName -like 'Global\*') {
    $ms = New-AdminMutexSecurity
    $createdNew = $false
    if ('System.Threading.MutexAcl' -as [type]) {
      return [System.Threading.MutexAcl]::Create($false, $mutexName, [ref]$createdNew, $ms)
    }
    return (New-Object System.Threading.Mutex($false, $mutexName, [ref]$createdNew, $ms))
  }
  New-Object System.Threading.Mutex($false, $mutexName)
}

function Invoke-WithStandbyLock([scriptblock]$Body, [int]$TimeoutMs = 30000) {
  $mName = if ($script:standbyMutexName) { $script:standbyMutexName } else { 'Global\vmlab-standby-claim' }
  $mtx = New-StandbyMutex $mName
  $locked = $false
  try {
    try { $locked = $mtx.WaitOne($TimeoutMs) } catch [System.Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw 'timed out waiting for another VM operation to finish; try again in a moment' }
    & $Body
  } finally {
    if ($locked) { try { $mtx.ReleaseMutex() } catch { } }
    $mtx.Dispose()
  }
}

function Get-ImageFileIdentity([string]$imageName) {
  if (-not $imageInfo[$imageName]) { return $null }
  $p = Join-Path $images $imageInfo[$imageName].file
  if (-not (Test-Path -LiteralPath $p)) { return $null }
  $fi = Get-Item -LiteralPath $p
  "$($fi.Length)-$($fi.LastWriteTimeUtc.Ticks)"
}

# Standby VM Notes key: binds standby strictly to image name + file identity + current Default Switch gateway + helper version + memory mode.
function Get-ExpectedStandbyNote([string]$imageName, [string]$gw) {
  $fid = Get-ImageFileIdentity $imageName
  if (-not $fid -or -not $gw) { return $null }
  "vmlab-standby;$imageName;$fid;$gw;$($script:helperHash);dyn"
}

# Computes Hyper-V memory settings for a VM: Dynamic Memory by default (min 1 GB, startup 2 GB, max MemGB, 20% buffer,
# clamped for small VMs), or pinned Static Memory when requested.
function Get-VmMemoryConfig([int]$MemGB, [bool]$Static = $false) {
  $memBytes = [int64]$MemGB * 1GB
  if ($Static) {
    return @{
      Dynamic      = $false
      StartupBytes = $memBytes
      MinimumBytes = $memBytes
      MaximumBytes = $memBytes
      Buffer       = 0
    }
  }
  @{
    Dynamic      = $true
    StartupBytes = [int64][Math]::Min([int64]2GB, $memBytes)
    MinimumBytes = [int64][Math]::Min([int64]1GB, $memBytes)
    MaximumBytes = $memBytes
    Buffer       = 20
  }
}

# Applies the computed memory settings to a newly created (Off) VM before first boot and before capturing vmlab-clean.
function Set-VmMemoryMode([string]$vmName, [hashtable]$memCfg) {
  if ($memCfg.Dynamic) {
    Set-VMMemory -VMName $vmName -DynamicMemoryEnabled $true -StartupBytes $memCfg.StartupBytes -MinimumBytes $memCfg.MinimumBytes -MaximumBytes $memCfg.MaximumBytes -Buffer $memCfg.Buffer
  } else {
    Set-VM -Name $vmName -StaticMemory
  }
}

# Computes accurate memory fields for 'list': max configured GB (MemoryMaximum when Dynamic Memory is enabled,
# MemoryStartup when static) plus currently assigned RAM in MB when the VM has memory assigned.
function Get-VmMemoryInfo($vm) {
  $dyn = [bool]$vm.DynamicMemoryEnabled
  $capBytes = if ($dyn -and [int64]$vm.MemoryMaximum -gt 0) { [int64]$vm.MemoryMaximum } else { [int64]$vm.MemoryStartup }
  $assignedBytes = [int64]$vm.MemoryAssigned
  @{
    memGB         = [int][Math]::Round($capBytes / 1GB)
    memAssignedMB = if ($assignedBytes -gt 0) { [int][Math]::Round($assignedBytes / 1MB) } else { 0 }
    dynamicMemory = $dyn
  }
}

# Estimates host disk space Save-VM will write: currently assigned RAM when reported (handles Dynamic Memory VMs that
# grew above MemoryStartup), else MemoryMaximum for Dynamic Memory, else MemoryStartup (default 4 GB).
function Get-VmSaveMemoryBytes($vm) {
  if ($vm -and $vm.PSObject.Properties['MemoryAssigned'] -and [int64]$vm.MemoryAssigned -gt 0) {
    return [double]$vm.MemoryAssigned
  }
  if ($vm -and $vm.PSObject.Properties['DynamicMemoryEnabled'] -and [bool]$vm.DynamicMemoryEnabled -and
      $vm.PSObject.Properties['MemoryMaximum'] -and [int64]$vm.MemoryMaximum -gt 0) {
    return [double]$vm.MemoryMaximum
  }
  if ($vm -and $vm.PSObject.Properties['MemoryStartup'] -and [int64]$vm.MemoryStartup -gt 0) {
    return [double]$vm.MemoryStartup
  }
  [double](4GB)
}

# Collects every VHDX/AVHDX/MRT/RCT file under $clones proven to belong to a VM object (including checkpoints and
# renamed standby disks), stopping strictly before $images so base images are never touched.
function Get-VmCloneFiles($vmOrName) {
  $clonesPrefix = [IO.Path]::GetFullPath($clones).TrimEnd('\') + '\'
  $paths = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  $seeds = New-Object System.Collections.Generic.List[string]
  $vmObj = if ($vmOrName -is [string]) { Get-VM -Name $vmOrName -ErrorAction SilentlyContinue } else { $vmOrName }
  if (-not $vmObj) { return @() }
  try {
    foreach ($d in @(Get-VMHardDiskDrive -VM $vmObj -ErrorAction SilentlyContinue)) { if ($d.Path) { $seeds.Add($d.Path) } }
    foreach ($sn in @(Get-VMSnapshot -VM $vmObj -ErrorAction SilentlyContinue)) {
      foreach ($d in @(Get-VMHardDiskDrive -VMSnapshot $sn -ErrorAction SilentlyContinue)) { if ($d.Path) { $seeds.Add($d.Path) } }
    }
  } catch { }
  foreach ($seed in $seeds) {
    $cur = $seed
    for ($depth = 0; $depth -lt 64 -and $cur; $depth++) {
      $curFull = try { [IO.Path]::GetFullPath($cur) } catch { $null }
      if (-not $curFull -or -not $curFull.StartsWith($clonesPrefix, [StringComparison]::OrdinalIgnoreCase)) { break }
      $null = $paths.Add($curFull)
      $null = $paths.Add([IO.Path]::ChangeExtension($curFull, '.mrt'))
      $null = $paths.Add([IO.Path]::ChangeExtension($curFull, '.rct'))
      $cur = try { (Get-VHD -Path $curFull -ErrorAction SilentlyContinue).ParentPath } catch { $null }
    }
  }
  @($paths)
}

function Remove-VmAndDisks([string]$vmName, [string]$FallbackVhd = '', [switch]$IgnoreMissing, [Nullable[guid]]$VmId = $null) {
  if ($vmName) { Clear-VmCache $vmName }
  $v = if ($null -ne $VmId) { Get-VM -Id $VmId -ErrorAction SilentlyContinue }
       elseif ($vmName) { Get-VM -Name $vmName -ErrorAction SilentlyContinue }
       else { $null }
  if ($v) {
    $vmIdVal = $v.Id
    $files = Get-VmCloneFiles $v
    $transitional = @('Stopping', 'Saving', 'Pausing', 'Reset', 'Starting', 'Resuming', 'FastSaving', 'ForceShutdown', 'ForceReboot')
    $t = [Diagnostics.Stopwatch]::StartNew()
    while ($t.Elapsed.TotalSeconds -lt 30 -and $v -and $v.State.ToString() -in $transitional) {
      Start-Sleep -Milliseconds 200
      $v = if ($null -ne $vmIdVal) { Get-VM -Id $vmIdVal -ErrorAction SilentlyContinue } else { Get-VM -Name $vmName -ErrorAction SilentlyContinue }
    }
    if ($v) {
      if ($v.State -ne 'Off') { Stop-VM -VM $v -TurnOff -Force -ErrorAction Stop }
      Remove-VM -VM $v -Force -ErrorAction Stop
      if ($null -ne $vmIdVal -and (Get-VM -Id $vmIdVal -ErrorAction SilentlyContinue)) { throw "failed to remove VM '$vmName'" }
      foreach ($f in $files) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue }
    }
  } elseif (-not $IgnoreMissing) {
    throw "no VM named '$vmName'"
  }
  # Only delete FallbackVhd when no specific VmId was requested OR that VmId was actually found and removed;
  # if VmId is already gone, a replacement VM may now own a reused <name>.vhdx path.
  if ($FallbackVhd -and ($null -eq $VmId -or $null -ne $v)) {
    foreach ($f in $FallbackVhd, ([IO.Path]::ChangeExtension($FallbackVhd, '.mrt')), ([IO.Path]::ChangeExtension($FallbackVhd, '.rct'))) {
      Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
    }
  }
}

# Matches standby VMs left stranded mid-claim between Set-VM -Notes and Rename-VM in Try-ClaimStandby.
# Requires Saved state + vmlab-clean checkpoint so legacy pre-standby user VMs named vmlab-standby-* are never affected.
function Test-StrandedStandbyClaim($vm) {
  if (-not $vm -or $vm.Name -notlike 'vmlab-standby-*' -or $vm.Notes -notmatch '^vmlab(-provisioning)?(;|$)') { return $false }
  if ($vm.State.ToString() -ne 'Saved') { return $false }
  $snapName = if ($script:cleanCheckpoint) { $script:cleanCheckpoint } else { 'vmlab-clean' }
  return [bool](Get-VMSnapshot -VM $vm -Name $snapName -ErrorAction SilentlyContinue)
}

function Test-StandbyVm($vm) {
  if (-not $vm -or $vm.Name -notlike 'vmlab-standby-*') { return $false }
  if ($vm.Notes -like 'vmlab-standby*') { return $true }
  if (Get-Command Test-StrandedStandbyClaim -ErrorAction SilentlyContinue) { return (Test-StrandedStandbyClaim $vm) }
  return $false
}

function Test-UserVmlabVm($vm) {
  if (-not $vm -or $vm.Notes -notmatch '^vmlab(;|$)') { return $false }
  if (Get-Command Test-StrandedStandbyClaim -ErrorAction SilentlyContinue) { return -not (Test-StrandedStandbyClaim $vm) }
  return $vm.Name -notlike 'vmlab-standby-*'
}

# True while Hyper-V is transitioning VM power state or running a snapshot/disk-merge operation in vmms.exe.
function Test-VmBusy($vm) {
  if (-not $vm) { return $false }
  if ($vm.State.ToString() -in 'Stopping', 'Saving', 'Pausing', 'Reset', 'Starting', 'Resuming', 'FastSaving', 'ForceShutdown', 'ForceReboot') { return $true }
  $ops = @($vm.OperationalStatus | Where-Object { $_ } | ForEach-Object { $_.ToString() })
  foreach ($op in $ops) {
    if ($op -in 'ApplyingSnapshot', 'CreatingSnapshot', 'DeletingSnapshot', 'MergingDisks') { return $true }
  }
  return $false
}

# Removes a standby VM strictly by VM Id after confirming both standby Name prefix and standby/stranded-claim state,
# waiting out transitional Hyper-V states and confirming VM removal before disk deletion.
function Remove-StandbyVmById([guid]$vmId) {
  $v = Get-VM -Id $vmId -ErrorAction SilentlyContinue
  if (-not (Test-StandbyVm $v)) { return }
  Clear-VmCache $v.Name
  $files = Get-VmCloneFiles $v
  $t = [Diagnostics.Stopwatch]::StartNew()
  while ($t.Elapsed.TotalSeconds -lt 30 -and $v -and $v.State.ToString() -in 'Stopping', 'Saving', 'Pausing', 'Reset', 'Starting', 'Resuming', 'FastSaving', 'ForceShutdown', 'ForceReboot') {
    Start-Sleep -Milliseconds 200
    $v = Get-VM -Id $vmId -ErrorAction SilentlyContinue
  }
  if (-not (Test-StandbyVm $v)) { return }
  if ($v.State -ne 'Off') { Stop-VM -VM $v -TurnOff -Force -ErrorAction Stop }
  Remove-VM -VM $v -Force -ErrorAction Stop
  if (Get-VM -Id $vmId -ErrorAction SilentlyContinue) { throw "failed to remove standby VM '$($v.Name)'" }
  foreach ($f in $files) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue }
}

function Remove-StandbyVms([string]$imageFilter = '', [switch]$ThrowOnError, [switch]$BuildingOnly) {
  Invoke-WithStandbyLock {
    foreach ($cand in @(Get-VM | Where-Object { Test-StandbyVm $_ })) {
      if ($BuildingOnly -and $cand.Notes -notlike 'vmlab-standby-building*') { continue }
      $match = if (-not $imageFilter) { $true }
               elseif ($cand.Notes -like 'vmlab-standby*') { $cand.Notes -like "vmlab-standby;$imageFilter;*" -or $cand.Notes -eq "vmlab-standby-building;$imageFilter" }
               else { (Image-Of $cand.Name) -eq $imageFilter }
      if ($match) {
        if ($ThrowOnError) { Remove-StandbyVmById $cand.Id }
        else { try { Remove-StandbyVmById $cand.Id } catch { } }
      }
    }
  }
}

# Removes standby VMs left stranded mid-claim. Must be called inside Invoke-WithStandbyLock.
function Remove-StrandedStandbyClaims([object[]]$Vms = $null) {
  if (-not (Get-Command Remove-StandbyVmById -ErrorAction SilentlyContinue)) { return }
  $all = if ($null -ne $Vms) { $Vms } else { @(Get-VM) }
  foreach ($cand in @($all | Where-Object { Test-StrandedStandbyClaim $_ })) {
    try { Remove-StandbyVmById $cand.Id } catch { }
  }
}

# Anchored predicate for cold-creation sentinel Notes ('vmlab-creating' or 'vmlab-creating;<Owner>').
function Test-CreatingVm($vm) {
  return [bool]($vm -and $vm.Notes -match '^vmlab-creating(;|$)')
}

# Anchored predicate for VMs booting/provisioning during 'vmlab new --provision' or 'vmlab up'.
# Unlike 'vmlab-creating' (swept outside Invoke-WithStandbyLock), 'vmlab-provisioning' stays active through
# Wait-Desktop and Invoke-VmProvision, reports 'Provisioning' in 'list', and promotes to 'vmlab;<Owner>' when ready.
function Test-ProvisioningVm($vm) {
  if (-not $vm -or $vm.Notes -notmatch '^vmlab-provisioning(;|$)') { return $false }
  if (Get-Command Test-StrandedStandbyClaim -ErrorAction SilentlyContinue) { return -not (Test-StrandedStandbyClaim $vm) }
  return $vm.Name -notlike 'vmlab-standby-*'
}

# Sweeps abandoned 'vmlab-creating' VMs left behind if a worker was killed mid-creation.
# Because off-VM setup runs inside Invoke-WithStandbyLock, any matching VM seen while holding the lock is abandoned.
function Remove-AbandonedCreatingVms([string]$ImageFilter = '', [string]$NameFilter = '', [switch]$AlreadyLocked, [switch]$ThrowOnError) {
  $body = {
    foreach ($cand in @(Get-VM | Where-Object { Test-CreatingVm $_ })) {
      if ($NameFilter -and $cand.Name -ine $NameFilter) { continue }
      if ($ImageFilter -and (Image-Of $cand.Name) -ne $ImageFilter) { continue }
      if ($ThrowOnError) { Remove-VmAndDisks $cand.Name -VmId $cand.Id -IgnoreMissing }
      else { try { Remove-VmAndDisks $cand.Name -VmId $cand.Id -IgnoreMissing } catch { } }
    }
  }
  if ($AlreadyLocked) { & $body } else { Invoke-WithStandbyLock $body }
}

# Recovers any user VM left with hidden standby Notes after an abrupt worker kill mid-Restore-VMSnapshot during reset.
# Defaults to a non-blocking mutex probe (TimeoutMs = 0) so an active reset never stalls unrelated verbs or worker
# startup: a crashed worker leaves the mutex free or abandoned (acquired immediately), whereas a held mutex proves a
# live reset is actively running.
function Repair-InterruptedReset([int]$TimeoutMs = 0, [int]$TransitionWaitSec = 15, [switch]$AlreadyLocked) {
  if (-not $data -or -not (Test-Path -LiteralPath $data)) { return }
  if (@([IO.Directory]::GetFiles($data, 'reset-*.notes')).Count -eq 0) { return }
  $mtx = $null; $locked = $false
  try {
    if (-not $AlreadyLocked) {
      $mName = if ($script:standbyMutexName) { $script:standbyMutexName } else { 'Global\vmlab-standby-claim' }
      $mtx = New-StandbyMutex $mName
      try { $locked = $mtx.WaitOne($TimeoutMs) } catch [System.Threading.AbandonedMutexException] { $locked = $true }
      if (-not $locked) { return }
    }
    foreach ($f in @([IO.Directory]::GetFiles($data, 'reset-*.notes'))) {
      try {
        if (([IO.File]::GetAttributes($f) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
        $leaf = [IO.Path]::GetFileName($f)
        if ($leaf -notmatch '^reset-([0-9a-fA-F-]{36})\.notes$') {
          Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
          continue
        }
        $vmId = [guid]$Matches[1]
        # Let transient I/O errors jump to catch so the journal is retained for retry.
        $rawContent = Get-Content -LiteralPath $f -Raw -ErrorAction Stop
        $savedNotes = if ($null -ne $rawContent) { $rawContent.Trim() } else { '' }
        if ($savedNotes -notmatch '^vmlab(;|$)') {
          Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
          continue
        }
        $v = $null; $vmLookupOk = $false
        try {
          $v = Get-VM -Id $vmId -ErrorAction Stop
          $vmLookupOk = $true
        } catch {
          if ($_.CategoryInfo.Category -eq 'ObjectNotFound' -or $_.FullyQualifiedErrorId -like 'ObjectNotFound,*' -or $_.Exception.Message -match 'unable to find|cannot find|no .*found|does not exist') {
            $vmLookupOk = $true
          }
        }
        if (-not $vmLookupOk) { continue }
        if (-not $v -or $v.Name -like 'vmlab-standby-*') {
          Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
          continue
        }
        # Wait out transitional Hyper-V power states AND snapshot operations (e.g., async ApplyingSnapshot in vmms.exe).
        $tw = [Diagnostics.Stopwatch]::StartNew()
        while ($tw.Elapsed.TotalSeconds -lt $TransitionWaitSec -and $v -and (Test-VmBusy $v)) {
          Start-Sleep -Milliseconds 200
          $v = Get-VM -Id $vmId -ErrorAction Stop
        }
        if (-not $v) {
          Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
          continue
        }
        if (Test-VmBusy $v) { continue }
        if ($v.Notes -eq $savedNotes) {
          Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
        } elseif ($v.Notes -like 'vmlab-standby*') {
          Set-VM -VM $v -Notes $savedNotes -ErrorAction Stop
          $vNow = Get-VM -Id $vmId -ErrorAction Stop
          if ($vNow -and $vNow.Notes -eq $savedNotes) {
            Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
          }
        } else {
          # VM Notes were changed to a different non-standby value (e.g., reassigned by an admin); do not overwrite.
          Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue
        }
      } catch { }
    }
  } finally {
    if ($locked -and $mtx) { try { $mtx.ReleaseMutex() } catch { } }
    if ($mtx) { $mtx.Dispose() }
  }
}

# The VM's admin account name (older single-account images omit adminUser and use 'vmlab').
function Admin-User($info) {
  if ($info -and $info.PSObject.Properties['adminUser'] -and -not [string]::IsNullOrWhiteSpace("$($info.adminUser)")) { "$($info.adminUser)".Trim() } else { 'vmlab' }
}
# The VM's admin account credentials (each image has its own password).
function Cred($vmName) {
  $i = Image-Of $vmName
  if (-not $i) { throw "can't tell which image $vmName was made from, so vmlab can't sign in to it" }
  New-Object PSCredential((Admin-User $imageInfo[$i]), (ConvertTo-SecureString $imageInfo[$i].password -AsPlainText -Force))
}

function Done($obj) { $obj.ok = $true; $obj.sec = [math]::Round($sw.Elapsed.TotalSeconds, 1); $obj | ConvertTo-Json -Depth 4 | Set-Content $Result -Encoding UTF8 }

function Get-FreeDiskGB([string]$path) {
  (New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($path))).AvailableFreeSpace / 1GB
}

function Get-HostFileBudget([string]$hostFile) {
  (New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($hostFile))).AvailableFreeSpace - 5GB
}

function Get-HostTotalMemoryGB($osInfo = $null) {
  $os = if ($osInfo) { $osInfo } else { Get-CimInstance Win32_OperatingSystem }
  if ($os -and $os.PSObject.Properties['TotalVisibleMemorySize'] -and $os.TotalVisibleMemorySize -gt 0) {
    return [double]($os.TotalVisibleMemorySize / 1MB)
  }
  $cs = try { Get-CimInstance Win32_ComputerSystem } catch { $null }
  if ($cs -and $cs.PSObject.Properties['TotalPhysicalMemory'] -and $cs.TotalPhysicalMemory -gt 0) {
    return [double]($cs.TotalPhysicalMemory / 1GB)
  }
  0.0
}

# On hosts with <= 16 GB total physical RAM, skip background standby replenishment while any user VM holds RAM
# (anything other than Off or Saved) to avoid doubling peak RAM during standby creation.
function Test-StandbyBlockedByLowRam([double]$totalRamGB, $allVms = $null) {
  if ($totalRamGB -le 0 -or $totalRamGB -gt 16) { return $false }
  if ($null -eq $allVms) { $allVms = @(Get-VM) }
  $hasProvFn = [bool](Get-Command Test-ProvisioningVm -ErrorAction SilentlyContinue)
  return @($allVms | Where-Object {
    ($_.Notes -eq 'vmlab' -or $_.Notes -like 'vmlab;*' -or ($hasProvFn -and (Test-ProvisioningVm $_)) -or $_.Notes -match '^vmlab-provisioning(;|$)') -and
    $_.State.ToString() -notin 'Off', 'Saved'
  }).Count -gt 0
}

function Wait-VmSettled([string]$vmName, [int]$waitSec = 30) {
  $transitional = 'Stopping', 'Saving', 'Pausing', 'Reset', 'Starting', 'Resuming', 'FastSaving', 'ForceShutdown', 'ForceReboot'
  $hasBusy = [bool](Get-Command Test-VmBusy -ErrorAction SilentlyContinue)
  $t = [Diagnostics.Stopwatch]::StartNew()
  $v = Get-VM -Name $vmName
  $st = $v.State.ToString()
  while ($t.Elapsed.TotalSeconds -lt $waitSec -and ($st -in $transitional -or ($hasBusy -and (Test-VmBusy $v)))) {
    Start-Sleep -Milliseconds 200
    $v = Get-VM -Name $vmName
    $st = $v.State.ToString()
  }
  $st
}

function Assert-VmRunning([string]$vmName, $vmObj = $null) {
  $v = if ($vmObj) { $vmObj } else { Get-VM -Name $vmName }
  $st = $v.State.ToString()
  if ($st -eq 'Running') { return $v }
  if ($st -eq 'Saved') { throw "VM '$vmName' is sleeping; run 'vmlab start $vmName' to wake it" }
  if ($st -eq 'Off') { throw "$vmName is off (VMs don't start again after this PC restarts). Start it: vmlab start $vmName" }
  throw "VM '$vmName' is not running (state: $st). Start it: vmlab start $vmName"
}

# One PowerShell Direct session per VM, reused while it stays open. Probes idle sessions (>5 min) so WinRM IdleTimeout
# reconnects transparently before running user commands.
function Session([Nullable[guid]]$VmId = $null) {
  $s = $sessions[$Name]
  if ($s -and $s.State -eq 'Opened') {
    $meta = $vmSessionMeta[$Name]
    $idMatches = ($null -eq $VmId) -or ($meta -and $meta.Id -eq $VmId -and $null -ne (Get-VM -Id $VmId -ErrorAction SilentlyContinue))
    if ($idMatches) {
      $idleSec = if ($meta -and $meta.LastUsed) { ([DateTime]::UtcNow - $meta.LastUsed).TotalSeconds } else { 0 }
      if ($idleSec -lt 300) { return $s }
      try {
        $null = Invoke-Command -Session $s -ScriptBlock { $true } -ErrorAction Stop
        $meta.LastUsed = [DateTime]::UtcNow
        return $s
      } catch { }
    }
  }
  if ($s) { Remove-PSSession $s -ErrorAction SilentlyContinue; $sessions.Remove($Name) }
  if ($null -ne $VmId) {
    $vObj = Get-VM -Id $VmId -ErrorAction SilentlyContinue
    if (-not $vObj) { throw "VM '$Name' ($VmId) no longer exists" }
    $v = Assert-VmRunning $Name $vObj
    $s = New-PSSession -VMId $VmId -Credential (Cred $Name)
  } else {
    $v = Assert-VmRunning $Name
    $s = New-PSSession -VMName $Name -Credential (Cred $Name)
  }
  $sessions[$Name] = $s
  $vmSessionMeta[$Name] = @{ Id = $v.Id; Boot = (Get-Date) - $v.Uptime; LastUsed = [DateTime]::UtcNow }
  $s
}

# Runs a scriptblock inside the VM over PowerShell Direct.
# Only idempotent probes/reads pass -AllowRetry; user-script verbs NEVER retry so a script that ends the session runs once.
function Invoke-Vm([scriptblock]$ScriptBlock, [object[]]$ArgumentList, [switch]$AllowRetry, [Nullable[guid]]$VmId = $null) {
  $max = if ($AllowRetry) { 2 } else { 1 }
  for ($attempt = 0; $attempt -lt $max; $attempt++) {
    $s = Session -VmId $VmId
    try {
      $res = if ($null -ne $ArgumentList) { Invoke-Command -Session $s -ArgumentList $ArgumentList -ScriptBlock $ScriptBlock -ErrorAction Stop }
             else { Invoke-Command -Session $s -ScriptBlock $ScriptBlock -ErrorAction Stop }
      if ($vmSessionMeta[$Name]) { $vmSessionMeta[$Name].LastUsed = [DateTime]::UtcNow }
      return $res
    } catch {
      $broken = ($s.State -ne 'Opened') -or ($_.Exception -is [System.Management.Automation.Remoting.PSRemotingTransportException])
      if ($broken) {
        Remove-PSSession $s -ErrorAction SilentlyContinue; $sessions.Remove($Name); $vmSessionMeta.Remove($Name)
        if ($AllowRetry -and $attempt -eq 0) { continue }
        if (-not $AllowRetry) { throw "the script ended the VM session ($($_.Exception.Message))" }
      }
      throw
    }
  }
}

# Copy-VMFile needs the VM's Guest Service Interface (on for VMs from vmlab 0.3 and later; older ones get it now).
function Enable-Gsi {
  if ($gsiEnabled[$Name]) { return }
  $gsi = Get-VMIntegrationService -VMName $Name -Name 'Guest Service Interface'
  if (-not $gsi.Enabled) {
    Enable-VMIntegrationService -VMName $Name -Name 'Guest Service Interface'
    for ($i = 0; $i -lt 10 -and (Get-VMIntegrationService -VMName $Name -Name 'Guest Service Interface').PrimaryStatusDescription -ne 'OK'; $i++) { Start-Sleep -Milliseconds 500 }
  }
  $gsiEnabled[$Name] = $true
}

# vmlab-ui.exe in the VM (it also records the screen), copied in on first use and cached per worker/VM.
function Ui-Exe {
  $exe = Join-Path $PSScriptRoot 'vmlab-ui.exe'
  if (-not (Test-Path -LiteralPath $exe)) { throw 'this vmlab build has no UI tools (vmlab-ui.exe is missing). Release builds include them; see build.ps1.' }
  if (-not $script:uiHash) { $script:uiHash = (Get-FileHash -LiteralPath $exe).Hash.Substring(0, 16) }
  $vmExe = "C:\vmlab\ui\$($script:uiHash)\vmlab-ui.exe"
  if ($uiDeployed[$Name] -ne $vmExe) {
    if (-not (Invoke-Vm -AllowRetry -ArgumentList @($vmExe) -ScriptBlock { param($p) Test-Path -LiteralPath $p })) {
      Enable-Gsi
      Copy-VMFile -Name $Name -SourcePath $exe -DestinationPath $vmExe -FileSource Host -CreateFullPath -Force
    }
    $uiDeployed[$Name] = $vmExe
  }
  $vmExe
}

# Copies a file out of the VM as plain bytes into $hostFile (a staging file the service named), keeping 5 GB free.
# Uses 4 MB chunks (stays well below PSRP CLIXML's ~13 MB cliff to prevent 0x05 errors), bounded retry, and optional
# adaptive per-chunk GZip with strict host-side decompressed bounds against zip-bombs.
function Pull-File([string]$vmPath, [string]$hostFile, [switch]$TryCompress, [switch]$NoReparsePoint) {
  $chunkSize = 4MB
  $budget = Get-HostFileBudget $hostFile
  $f = [IO.File]::Create($hostFile)
  try {
    $pos = 0L; $written = 0L
    $init = if ($NoReparsePoint) { $script:GuestClientInit } else { '' }
    while ($true) {
      $res = $null
      for ($try = 0; $try -lt 3; $try++) {
        try {
          $s = Session
          $res = Invoke-Command -Session $s -ArgumentList $vmPath, $pos, $chunkSize, ([bool]$TryCompress), $init -ErrorAction Stop -ScriptBlock {
            param($p, $o, $sz, $tryGz, $guestInit)
            if ($guestInit) {
              . ([scriptblock]::Create($guestInit))
              $fs = [VmlabAdminNet]::OpenFileNoReparse($p, $false)
            } else {
              $fs = [IO.File]::OpenRead($p)
            }
            try {
              $b = New-Object byte[] $sz
              $fs.Position = $o
              $n = 0
              while ($n -lt $b.Length) {
                $r = $fs.Read($b, $n, $b.Length - $n)
                if ($r -eq 0) { break }
                $n += $r
              }
              if ($n -eq 0) { return @{ d = [byte[]]@(); n = 0; gz = $false } }
              if ($n -lt $b.Length) { [Array]::Resize([ref]$b, $n) }
              $gz = $false
              if ($tryGz -and $n -ge 65536) {
                $probeLen = [Math]::Min($n, 16384)
                $pms = New-Object IO.MemoryStream
                $pgz = New-Object IO.Compression.GZipStream($pms, [IO.Compression.CompressionLevel]::Fastest, $true)
                $pgz.Write($b, 0, $probeLen); $pgz.Dispose()
                if ($pms.Length -lt [int]($probeLen * 0.85)) {
                  $ms = New-Object IO.MemoryStream
                  $gs = New-Object IO.Compression.GZipStream($ms, [IO.Compression.CompressionLevel]::Fastest, $true)
                  $gs.Write($b, 0, $n); $gs.Dispose()
                  if ($ms.Length -lt $n) { $b = $ms.ToArray(); $gz = $true }
                  $ms.Dispose()
                }
                $pms.Dispose()
              }
              @{ d = $b; n = $n; gz = $gz }
            } finally { $fs.Dispose() }
          }
          break
        } catch {
          if ($try -eq 2 -or $_.Exception.Message -like '*refusing to trust reparse point*') { throw }
          if ($sessions[$Name]) { Remove-PSSession $sessions[$Name] -ErrorAction SilentlyContinue; $sessions.Remove($Name); $vmSessionMeta.Remove($Name) }
          Start-Sleep -Milliseconds 150
        }
      }
      if ($null -eq $res -or $res.d -isnot [byte[]] -or $res.d.Length -gt $chunkSize) { throw 'the VM sent something other than file data' }
      $rawLen = [int]$res.n
      if ($rawLen -eq 0 -and $res.d.Length -eq 0) { break }
      if ($rawLen -le 0 -or $rawLen -gt $chunkSize) { throw 'the VM sent something other than file data' }
      if ($res.gz) {
        $ms = New-Object IO.MemoryStream(,$res.d)
        $gs = New-Object IO.Compression.GZipStream($ms, [IO.Compression.CompressionMode]::Decompress)
        try {
          $buf = New-Object byte[] 65536; $chunkOut = 0
          while (($r = $gs.Read($buf, 0, $buf.Length)) -gt 0) {
            $chunkOut += $r
            if ($chunkOut -gt $chunkSize) { throw 'the VM sent something other than file data' }
            $written += $r
            if ($written -gt $budget) { throw "not enough free disk space on this PC to copy $vmPath" }
            $f.Write($buf, 0, $r)
          }
          if ($chunkOut -ne $rawLen) { throw 'the VM sent something other than file data' }
        } finally { $gs.Dispose(); $ms.Dispose() }
      } else {
        if ($res.d.Length -ne $rawLen) { throw 'the VM sent something other than file data' }
        $written += $res.d.Length
        if ($written -gt $budget) { throw "not enough free disk space on this PC to copy $vmPath" }
        $f.Write($res.d, 0, $res.d.Length)
      }
      $pos += $rawLen
      if ($rawLen -lt $chunkSize) { break }
    }
  } finally { $f.Dispose() }
}

# Ensures a VM is running, waiting briefly if it is mid-transition (e.g. immediately after Stop-VM -TurnOff or Start-VM).
function Ensure-VmRunning([string]$vmName, [int]$waitSec = 30) {
  $t = [Diagnostics.Stopwatch]::StartNew()
  while ($t.Elapsed.TotalSeconds -lt $waitSec) {
    $st = (Get-VM -Name $vmName).State.ToString()
    if ($st -notin 'Stopping', 'Saving', 'Pausing', 'Reset', 'Starting', 'Resuming', 'FastSaving', 'ForceShutdown', 'ForceReboot') { break }
    Start-Sleep -Milliseconds 200
  }
  $st = (Get-VM -Name $vmName).State.ToString()
  if ($st -eq 'Paused') { Resume-VM -Name $vmName }
  elseif ($st -ne 'Running') { Start-VM -Name $vmName }
}

# Disables Windows Automatic Repair (WinRE) on existing base images so repeated hard TurnOff shutdowns never
# trap 'vmlab start' in WinRE. Uses bcdedit /export -> /store /set -> /import inside hardened C:\vmlab\admin\
# so the EFI BCD hive is committed synchronously to disk and survives an immediate Stop-VM -TurnOff -Force.
function Ensure-NoWinRE {
  if ($noWinRe[$Name]) { return }
  try {
    $ok = Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit) -ScriptBlock {
      param([string]$init)
      $cur = (& bcdedit.exe /enum '{current}' 2>$null) -join "`n"
      if ($cur -match 'recoveryenabled\s+No' -and $cur -match 'bootstatuspolicy\s+IgnoreAllFailures') { return $true }
      . ([scriptblock]::Create($init))
      Protect-VmlabTree
      $tmp = "C:\vmlab\admin\bcd-$([guid]::NewGuid().ToString('N').Substring(0,8)).tmp"
      try {
        & bcdedit.exe /export $tmp 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { return $false }
        & bcdedit.exe /store $tmp /set '{default}' recoveryenabled No 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { return $false }
        & bcdedit.exe /store $tmp /set '{default}' bootstatuspolicy ignoreallfailures 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { return $false }
        & bcdedit.exe /import $tmp 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) { return $false }
        try { Write-VolumeCache -DriveLetter C -ErrorAction SilentlyContinue } catch { }
        return $true
      } finally {
        Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
      }
    }
    if ($ok) { $noWinRe[$Name] = $true }
  } catch { }
}

# Guest-side helper snippet injected into the PS Direct session to verify pipe server PID (anti-squatting),
# enforce bounded pipe I/O, and run isolated on-demand child processes for exec --admin.
$script:GuestClientInit = @'
if (-not ('VmlabAdminNet' -as [type])) {
  Add-Type -AssemblyName System.Web.Extensions
  Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

public static class VmlabAdminNet {
    const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000u;
    const uint SECURITY_SQOS_PRESENT = 0x00100000u;
    const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400u;
    const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010u;
    const uint FILE_TYPE_DISK = 1u;
    const int ERROR_ACCESS_DENIED = 5;
    const int ERROR_ALREADY_EXISTS = 183;
    const int FileDispositionInfo = 4;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetNamedPipeServerProcessId(SafePipeHandle h, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CancelIoEx(SafeHandle hFile, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint GetFileType(SafeFileHandle hFile);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct BY_HANDLE_FILE_INFORMATION {
        public uint dwFileAttributes;
        public long ftCreationTime, ftLastAccessTime, ftLastWriteTime;
        public uint dwVolumeSerialNumber, nFileSizeHigh, nFileSizeLow, nNumberOfLinks, nFileIndexHigh, nFileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FILE_DISPOSITION_INFO {
        public byte DeleteFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle hFile, int FileInformationClass, ref FILE_DISPOSITION_INFO lpFileInformation, uint dwBufferSize);

    static string NormalizePath(string p, bool expandShort) {
        string full = Path.GetFullPath(p);
        if (full.StartsWith(@"\\?\")) full = full.Substring(4);
        if (expandShort) {
            var sb = new StringBuilder(1024);
            uint n = GetLongPathNameW(full, sb, (uint)sb.Capacity);
            if (n >= sb.Capacity) {
                sb = new StringBuilder((int)n + 1);
                n = GetLongPathNameW(full, sb, (uint)sb.Capacity);
            }
            if (n > 0 && n < sb.Capacity) full = sb.ToString();
        }
        return full.TrimEnd('\\');
    }

    static string VerifyHandleNoReparse(SafeFileHandle h, string expectedPath) {
        if (GetFileType(h) != FILE_TYPE_DISK)
            throw new IOException("refusing to trust non-disk file at " + expectedPath);
        BY_HANDLE_FILE_INFORMATION info;
        if (!GetFileInformationByHandle(h, out info))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if ((info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            throw new IOException("refusing to trust reparse point at " + expectedPath);
        var sb = new StringBuilder(1024);
        uint len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
        if (len >= sb.Capacity) {
            sb = new StringBuilder((int)len + 1);
            len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
        }
        if (len == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        string actual = NormalizePath(sb.ToString(), false);
        string expected = NormalizePath(expectedPath, true);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("refusing to trust reparse point at " + expectedPath + " (resolved to " + actual + ")");
        return actual;
    }

    public static FileStream OpenFileNoReparse(string path, bool write) {
        // Open with FILE_FLAG_OPEN_REPARSE_POINT | SECURITY_SQOS_PRESENT + OPEN_ALWAYS (never truncating before
        // verification), then verify the handle is a non-reparse disk file at the exact expected path. Request DELETE
        // on write opens so a newly created mismatched file is deleted by handle (no post-close path race).
        uint flags  = FILE_FLAG_OPEN_REPARSE_POINT | SECURITY_SQOS_PRESENT;
        uint access = write ? 0x40010000u : 0x80000000u;
        uint share  = write ? 0u : 0x1u;
        uint disp   = write ? 4u : 3u;
        SafeFileHandle h = CreateFileW(path, access, share, IntPtr.Zero, disp, flags, IntPtr.Zero);
        int openErr = Marshal.GetLastWin32Error();
        if (h.IsInvalid && write && openErr == ERROR_ACCESS_DENIED) {
            h = CreateFileW(path, 0x40000000u, share, IntPtr.Zero, 3u, flags, IntPtr.Zero);
            openErr = Marshal.GetLastWin32Error();
            if (!h.IsInvalid) openErr = ERROR_ALREADY_EXISTS;
        }
        if (h.IsInvalid) throw new System.ComponentModel.Win32Exception(openErr);
        bool createdNew = write && openErr != ERROR_ALREADY_EXISTS;
        try {
            VerifyHandleNoReparse(h, path);
            var fs = new FileStream(h, write ? FileAccess.Write : FileAccess.Read);
            if (write) fs.SetLength(0);
            return fs;
        } catch {
            if (createdNew) {
                var dispInfo = new FILE_DISPOSITION_INFO { DeleteFile = 1 };
                SetFileInformationByHandle(h, FileDispositionInfo, ref dispInfo, (uint)Marshal.SizeOf(typeof(FILE_DISPOSITION_INFO)));
            }
            h.Dispose();
            throw;
        }
    }

    public static bool DeleteFileNoReparse(string path) {
        // Delete only a verified non-reparse, non-directory disk file at the exact expected path via its opened handle.
        uint flags = FILE_FLAG_OPEN_REPARSE_POINT | SECURITY_SQOS_PRESENT;
        SafeFileHandle h = CreateFileW(path, 0x00010000u, 0x7u, IntPtr.Zero, 3u, flags, IntPtr.Zero);
        if (h.IsInvalid) return false;
        try {
            BY_HANDLE_FILE_INFORMATION info;
            if (!GetFileInformationByHandle(h, out info)) return false;
            if ((info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0) return false;
            VerifyHandleNoReparse(h, path);
            var dispInfo = new FILE_DISPOSITION_INFO { DeleteFile = 1 };
            return SetFileInformationByHandle(h, FileDispositionInfo, ref dispInfo, (uint)Marshal.SizeOf(typeof(FILE_DISPOSITION_INFO)));
        } catch {
            return false;
        } finally {
            h.Dispose();
        }
    }

    public static string ReadTextBoundedNoReparse(string path, int maxBytes) {
        using (var fs = OpenFileNoReparse(path, false)) {
            if (fs.Length > maxBytes) throw new InvalidDataException("file exceeds size limit (" + maxBytes + " bytes): " + path);
            var buf = new byte[(int)fs.Length];
            int off = 0;
            while (off < buf.Length) {
                int n = fs.Read(buf, off, buf.Length - off);
                if (n == 0) break;
                off += n;
            }
            return Encoding.UTF8.GetString(buf, 0, off).TrimStart('\uFEFF');
        }
    }

    public static string ReadLineBounded(PipeStream pipe, int maxBytes, int timeoutMs) {
        var ms = new MemoryStream();
        var buf = new byte[4096];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true) {
            int rem = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (rem <= 0) {
                try { CancelIoEx(pipe.SafePipeHandle, IntPtr.Zero); } catch { }
                throw new TimeoutException("pipe read timed out");
            }
            var t = pipe.ReadAsync(buf, 0, buf.Length);
            if (!t.Wait(rem)) {
                try { CancelIoEx(pipe.SafePipeHandle, IntPtr.Zero); } catch { }
                try { t.Wait(200); } catch { }
                throw new TimeoutException("pipe read timed out");
            }
            int n = t.Result;
            if (n == 0) break;
            int nl = Array.IndexOf(buf, (byte)'\n', 0, n);
            int take = nl >= 0 ? nl : n;
            if (ms.Length + take > maxBytes) throw new InvalidDataException("pipe message too large");
            ms.Write(buf, 0, take);
            if (nl >= 0) break;
        }
        if (ms.Length == 0) return null;
        var arr = ms.ToArray();
        int len = arr.Length;
        if (len > 0 && arr[len - 1] == (byte)'\r') len--;
        return Encoding.UTF8.GetString(arr, 0, len);
    }

    public static void WriteLineBounded(PipeStream pipe, string line, int timeoutMs) {
        var data = Encoding.UTF8.GetBytes(line + "\n");
        var t = pipe.WriteAsync(data, 0, data.Length);
        if (!t.Wait(timeoutMs)) {
            try { CancelIoEx(pipe.SafePipeHandle, IntPtr.Zero); } catch { }
            try { t.Wait(200); } catch { }
            throw new TimeoutException("pipe write timed out");
        }
        t.GetAwaiter().GetResult();
    }

    public sealed class TailCapture : IDisposable {
        readonly StreamReader _reader;
        readonly SafeHandle _handle;
        readonly int _maxChars;
        readonly object _lock = new object();
        readonly StringBuilder _sb = new StringBuilder();
        bool _truncated;
        readonly Task _task;

        public TailCapture(StreamReader reader, int maxChars) {
            _reader = reader;
            _maxChars = maxChars;
            var fs = reader.BaseStream as FileStream;
            _handle = fs != null ? fs.SafeFileHandle : null;
            _task = Task.Run(() => {
                var buf = new char[8192];
                try {
                    int n;
                    while ((n = _reader.Read(buf, 0, buf.Length)) > 0) {
                        lock (_lock) {
                            _sb.Append(buf, 0, n);
                            if (_sb.Length > _maxChars * 2) {
                                _sb.Remove(0, _sb.Length - _maxChars);
                                _truncated = true;
                            }
                        }
                    }
                } catch { }
            });
        }

        public string Finish(int waitMs) {
            if (!_task.Wait(waitMs)) {
                if (_handle != null && !_handle.IsInvalid && !_handle.IsClosed) {
                    try { CancelIoEx(_handle, IntPtr.Zero); } catch { }
                }
                try { _task.Wait(200); } catch { }
            }
            lock (_lock) {
                if (_sb.Length > _maxChars) {
                    _sb.Remove(0, _sb.Length - _maxChars);
                    _truncated = true;
                }
                return _truncated ? "...(only the last 256 KB of output is shown)...\n" + _sb.ToString() : _sb.ToString();
            }
        }

        public void Dispose() {
            if (!_task.IsCompleted && _handle != null && !_handle.IsInvalid && !_handle.IsClosed) {
                try { CancelIoEx(_handle, IntPtr.Zero); } catch { }
            }
        }
    }
}
"@
}
if (-not $script:vmlabJs) {
  $script:vmlabJs = New-Object System.Web.Script.Serialization.JavaScriptSerializer
  $script:vmlabJs.MaxJsonLength = 16777216
}
function Assert-NoReparsePoint([string]$path) {
  if (Test-Path -LiteralPath $path) {
    $attr = [IO.File]::GetAttributes($path)
    if (($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
      throw "refusing to trust reparse point at $path"
    }
  }
}
function Assert-NoReparsePointInPath([string]$path) {
  $full = [IO.Path]::GetFullPath($path)
  $root = [IO.Path]::GetPathRoot($full).TrimEnd('\', '/')
  $cur = $full.TrimEnd('\', '/')
  while ($cur -and $cur.Length -gt $root.Length) {
    Assert-NoReparsePoint $cur
    $parent = [IO.Path]::GetDirectoryName($cur)
    if (-not $parent -or $parent -eq $cur) { break }
    $cur = $parent.TrimEnd('\', '/')
  }
}
function Ensure-GuestDir([string]$path) {
  # Uses [IO.Directory]::CreateDirectory (not New-Item -ItemType Directory, which throws on drive roots like 'C:\' in PS 5.1).
  if (-not $path) { return }
  Assert-NoReparsePointInPath $path
  $null = [IO.Directory]::CreateDirectory($path)
  Assert-NoReparsePointInPath $path
}
function Get-RecordingToken([string]$resultText) {
  try {
    $parsed = $resultText | ConvertFrom-Json
    if ($null -ne $parsed -and $parsed.PSObject.Properties['recordingId'] -and -not [string]::IsNullOrWhiteSpace("$($parsed.recordingId)")) {
      $id = "$($parsed.recordingId)".Trim()
      if ($id -cmatch '^[A-Za-z0-9._-]{1,128}$') { return $id }
    }
  } catch { }
  $sha = [System.Security.Cryptography.SHA256]::Create()
  try {
    $hash = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($resultText))
    return 'sha256:' + ([BitConverter]::ToString($hash).Replace('-', '').ToLowerInvariant())
  } finally {
    $sha.Dispose()
  }
}
function Clear-RecordingFiles([string]$dir = 'C:\vmlab\rec') {
  # Delete only known flat non-reparse-point recording files by verified handle (never path-based delete on Users-writable dirs).
  # Delete result.json first; if it exists and cannot be deleted (e.g. locked), abort so recording.mp4 stays intact for retry.
  if (-not (Test-Path -LiteralPath $dir)) { return $true }
  if (([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return $false }
  $resultFile = Join-Path $dir 'result.json'
  if (Test-Path -LiteralPath $resultFile -PathType Leaf) {
    if (-not [VmlabAdminNet]::DeleteFileNoReparse($resultFile)) { return $false }
  }
  foreach ($f in 'result.json.tmp', 'recording.mp4', 'started', 'stop') {
    $null = [VmlabAdminNet]::DeleteFileNoReparse((Join-Path $dir $f))
  }
  return $true
}
function Clear-RecordingIfMatch([string]$expectedId, [string]$dir = 'C:\vmlab\rec', [string]$stopFile = 'C:\vmlab\cancel\record.stop') {
  if ([string]::IsNullOrWhiteSpace($expectedId)) { return $false }
  if (-not (Test-Path -LiteralPath $dir)) { return $false }
  if (([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { return $false }
  $resultFile = Join-Path $dir 'result.json'
  if (-not (Test-Path -LiteralPath $resultFile -PathType Leaf)) { return $false }
  try {
    $raw = [VmlabAdminNet]::ReadTextBoundedNoReparse($resultFile, 65536)
  } catch {
    return $false
  }
  $actualId = Get-RecordingToken $raw
  if (-not [StringComparer]::Ordinal.Equals($actualId, $expectedId)) { return $false }
  if (-not (Clear-RecordingFiles $dir)) { return $false }
  if ($stopFile) { $null = [VmlabAdminNet]::DeleteFileNoReparse($stopFile) }
  return $true
}
function Set-ProtectedDirAcl([string]$path, [string]$usersRights) {
  $adminSid = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'
  $sysSid   = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'
  $inherit  = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
  $noProp   = [System.Security.AccessControl.PropagationFlags]::None
  $allow    = [System.Security.AccessControl.AccessControlType]::Allow
  Assert-NoReparsePoint $path
  if (-not (Test-Path -LiteralPath $path)) { New-Item -ItemType Directory -Force $path | Out-Null }
  Assert-NoReparsePoint $path
  $acl = New-Object System.Security.AccessControl.DirectorySecurity
  $acl.SetOwner($adminSid)
  $acl.SetAccessRuleProtection($true, $false)
  $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sysSid,   [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, $noProp, $allow)))
  $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid, [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, $noProp, $allow)))
  if ($usersRights -eq 'ModifyChildren') {
    # Allow Users to traverse and create children in the folder without WriteAttributes/Delete on the folder itself
    # (blocking in-place FSCTL_SET_REPARSE_POINT mount-point conversion), while granting Modify on subfolders and files.
    $usrSid = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-545'
    $dirRights = [System.Security.AccessControl.FileSystemRights]::ReadAndExecute -bor [System.Security.AccessControl.FileSystemRights]::WriteData -bor [System.Security.AccessControl.FileSystemRights]::AppendData
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usrSid, $dirRights, [System.Security.AccessControl.InheritanceFlags]::None, $noProp, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usrSid, [System.Security.AccessControl.FileSystemRights]::Modify, $inherit, [System.Security.AccessControl.PropagationFlags]::InheritOnly, $allow)))
  } elseif ($usersRights) {
    $usrSid = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-545'
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usrSid, [System.Security.AccessControl.FileSystemRights]::$usersRights, $inherit, $noProp, $allow)))
  }
  Set-Acl -LiteralPath $path -AclObject $acl
}
function Protect-VmlabTree {
  # Always verify non-reparse-point and enforce Administrators ownership + protected ACLs (never cache a boolean):
  #   C:\vmlab         -> Users ReadAndExecute (strips inherited Authenticated Users:Modify from C:\)
  #   C:\vmlab\admin   -> SYSTEM + Administrators FullControl only
  #   C:\vmlab\cancel  -> Users ReadAndExecute (guest-helper reads cancel flags; cannot plant symlinks)
  #   C:\vmlab\outbox  -> Users create/traverse on folder (no WriteAttributes/Delete) + Modify on children
  #   C:\vmlab\rec     -> Users create/traverse on folder (no WriteAttributes/Delete) + Modify on children
  Set-ProtectedDirAcl 'C:\vmlab'        'ReadAndExecute'
  Set-ProtectedDirAcl 'C:\vmlab\admin'  ''
  Set-ProtectedDirAcl 'C:\vmlab\cancel' 'ReadAndExecute'
  Set-ProtectedDirAcl 'C:\vmlab\outbox' 'ModifyChildren'
  Set-ProtectedDirAcl 'C:\vmlab\rec'    'ModifyChildren'
}
function Protect-VmlabAdminDir { Protect-VmlabTree }
function Write-FileFlushed([string]$path, [byte[]]$bytes) {
  Assert-NoReparsePoint $path
  $fs = New-Object System.IO.FileStream($path, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
  try { $fs.Write($bytes, 0, $bytes.Length); $fs.Flush($true) } finally { $fs.Dispose() }
}
function Protect-HelperFile([string]$path) {
  Assert-NoReparsePoint $path
  $adminSid = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'
  $acl = New-Object System.Security.AccessControl.FileSecurity
  $acl.SetOwner($adminSid)
  $acl.SetAccessRuleProtection($true, $false)
  foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier $sid), [System.Security.AccessControl.FileSystemRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow)))
  }
  $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-545'), [System.Security.AccessControl.FileSystemRights]::ReadAndExecute, [System.Security.AccessControl.AccessControlType]::Allow)))
  Set-Acl -LiteralPath $path -AclObject $acl
}
function Protect-AdminFile([string]$path) {
  Assert-NoReparsePoint $path
  $adminSid = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'
  $acl = New-Object System.Security.AccessControl.FileSecurity
  $acl.SetOwner($adminSid)
  $acl.SetAccessRuleProtection($true, $false)
  foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier $sid), [System.Security.AccessControl.FileSystemRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow)))
  }
  Set-Acl -LiteralPath $path -AclObject $acl
}
function Test-AliveFileFresh([string]$path, [datetime]$nowUtc, [datetime]$bootUtc = [datetime]::MinValue, [double]$maxAgeSec = 10) {
  if (-not (Test-Path -LiteralPath $path)) { return $false }
  $item = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
  if (-not $item) { return $false }
  $lw = $item.LastWriteTimeUtc
  if ($bootUtc -gt [datetime]::MinValue -and $lw -lt $bootUtc) { return $false }
  $age = ($nowUtc - $lw).TotalSeconds
  return ($age -ge 0 -and $age -lt $maxAgeSec)
}
function Verify-HelperPid([uint32]$serverPid) {
  if ($serverPid -eq 0) { return $false }
  $pidFile = 'C:\vmlab\admin\helper.pid'
  $savedPid = 0; $savedTicks = 0L
  if (Test-Path -LiteralPath $pidFile) {
    $raw = (Get-Content -LiteralPath $pidFile -Raw -ErrorAction SilentlyContinue)
    if ($raw) {
      $parts = $raw.Trim().Split(';')
      if ($parts[0] -match '^\d+$') { $savedPid = [int]$parts[0] }
      if ($parts.Length -ge 2 -and $parts[1] -match '^\d+$') { $savedTicks = [long]$parts[1] }
    }
  }
  if ($savedPid -gt 0) {
    $savedProc = try { [System.Diagnostics.Process]::GetProcessById($savedPid) } catch { $null }
    $savedAlive = $false
    if ($savedProc) {
      try {
        if (-not $savedProc.HasExited) {
          $savedAlive = ($savedTicks -eq 0L) -or ($savedProc.StartTime.ToUniversalTime().Ticks -eq $savedTicks)
        }
      } catch { }
      finally { $savedProc.Dispose() }
    }
    if ($savedPid -eq [int]$serverPid) {
      if ($savedAlive) { return $true }
    } elseif ($savedAlive) {
      return $false
    }
  }
  $proc = Get-CimInstance Win32_Process -Filter "ProcessId=$serverPid" -ErrorAction SilentlyContinue
  if (-not $proc -or $proc.SessionId -le 0) { return $false }
  $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
  if (-not $proc.ExecutablePath -or $proc.ExecutablePath -ine $psExe) { return $false }
  $exeRx = '(?:"?(?:' + [regex]::Escape($psExe) + '|powershell(?:\.exe)?)"?)'
  $cmdRx = '(?i)^' + $exeRx + '\s+-NoProfile(?:\s+-WindowStyle\s+Hidden)?\s+-ExecutionPolicy\s+Bypass\s+-File\s+"?C:\\vmlab\\guest-helper\.ps1"?$'
  if (-not $proc.CommandLine -or $proc.CommandLine.Trim() -notmatch $cmdRx) { return $false }
  $ticks = 0L
  $dp = try { [System.Diagnostics.Process]::GetProcessById([int]$serverPid) } catch { $null }
  if ($dp) { try { $ticks = $dp.StartTime.ToUniversalTime().Ticks } catch { } finally { $dp.Dispose() } }
  Protect-VmlabAdminDir
  Set-Content -LiteralPath $pidFile -Value "$serverPid;$ticks" -Encoding ASCII
  return $true
}
function Test-HelperHeadlessHost([int]$helperPid) {
  if ($helperPid -le 0) { return $false }
  $p = Get-CimInstance Win32_Process -Filter "ProcessId=$helperPid" -ErrorAction SilentlyContinue
  if (-not $p) { return $false }
  $par = Get-CimInstance Win32_Process -Filter "ProcessId=$($p.ParentProcessId)" -ErrorAction SilentlyContinue
  return ($null -ne $par) -and ($par.Name -ieq 'conhost.exe') -and ($par.CommandLine -match '--headless')
}
function Sync-GuestHelperTask([string]$helperExe, [string]$helperArgs) {
  $task = Get-ScheduledTask -TaskName 'vmlab-guest' -ErrorAction SilentlyContinue
  if (-not $task) {
    # v0.1.0 images used a Run-key entry instead of a logon task; migrate in place.
    # Use -ErrorAction Stop so a failed registration never deletes the legacy Run key (remote ErrorActionPreference is Continue).
    try {
      $a  = New-ScheduledTaskAction -Execute $helperExe -Argument $helperArgs -ErrorAction Stop
      $t  = New-ScheduledTaskTrigger -AtLogOn -User vmlab -ErrorAction Stop
      $pr = New-ScheduledTaskPrincipal -UserId vmlab -LogonType Interactive -RunLevel Limited -ErrorAction Stop
      $st = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Priority 4 -ErrorAction Stop
      $task = Register-ScheduledTask -TaskName 'vmlab-guest' -Action $a -Trigger $t -Principal $pr -Settings $st -Force -ErrorAction Stop
      if ($task) {
        Remove-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'vmlab-guest' -ErrorAction SilentlyContinue
        return @{ state = "$($task.State)"; changed = $true }
      }
    } catch {
      return @{ state = 'Missing'; changed = $false }
    }
    return @{ state = 'Missing'; changed = $false }
  }
  $acts = @($task.Actions)
  $changed = $false
  if ($acts.Count -ne 1 -or $acts[0].Execute -ne $helperExe -or $acts[0].Arguments -ne $helperArgs) {
    try {
      $a = New-ScheduledTaskAction -Execute $helperExe -Argument $helperArgs -ErrorAction Stop
      Set-ScheduledTask -TaskName 'vmlab-guest' -Action $a -ErrorAction Stop | Out-Null
      $changed = $true
    } catch { }
  }
  @{ state = "$($task.State)"; changed = $changed }
}
function Test-SavedHelperDead([string]$pidFile = 'C:\vmlab\admin\helper.pid') {
  if (-not (Test-Path -LiteralPath $pidFile)) { return $false }
  $raw = Get-Content -LiteralPath $pidFile -Raw -ErrorAction SilentlyContinue
  if (-not $raw) { return $false }
  $parts = $raw.Trim().Split(';')
  $savedPid = 0; $savedTicks = 0L
  if ($parts[0] -match '^\d+$') { $savedPid = [int]$parts[0] }
  if ($parts.Length -ge 2 -and $parts[1] -match '^\d+$') { $savedTicks = [long]$parts[1] }
  if ($savedPid -le 0) { return $false }
  $dp = try { [System.Diagnostics.Process]::GetProcessById($savedPid) } catch { $null }
  if (-not $dp) { return $true }
  try {
    if ($dp.HasExited) { return $true }
    if ($savedTicks -gt 0L -and $dp.StartTime.ToUniversalTime().Ticks -ne $savedTicks) { return $true }
    return $false
  } catch { return $true }
  finally { $dp.Dispose() }
}
function Invoke-VerifiedPipe([string]$payloadJson, [int]$connectMs = 5000, [int]$readTimeoutMs = 600000, [string]$pipeName = 'vmlab-desktop') {
  $p = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipeName, [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous, [System.Security.Principal.TokenImpersonationLevel]::Identification)
  $sent = $false
  try {
    try {
      if ($connectMs -gt 250) {
        try { $p.Connect(250) } catch {
          if (Test-SavedHelperDead) { return @{ connectFailed = $true; dead = $true; err = 'desktop helper process exited' } }
          $p.Connect($connectMs - 250)
        }
      } else {
        $p.Connect($connectMs)
      }
    } catch { return @{ connectFailed = $true; dead = $true; err = $_.Exception.Message } }
    [uint32]$spid = 0
    if (-not [VmlabAdminNet]::GetNamedPipeServerProcessId($p.SafePipeHandle, [ref]$spid) -or -not (Verify-HelperPid $spid)) {
      if ($spid -gt 0) { try { Stop-Process -Id $spid -Force -ErrorAction SilentlyContinue } catch { } }
      return @{ connectFailed = $true; dead = $true; squatted = $true; err = "untrusted process $spid on guest pipe" }
    }
    # Mark uncertain delivery BEFORE initiating the pipe write so a partial write never triggers an automatic replay.
    $sent = $true
    [VmlabAdminNet]::WriteLineBounded($p, $payloadJson, 15000)
    $line = [VmlabAdminNet]::ReadLineBounded($p, 8388608, $readTimeoutMs)
    if (-not $line) { return @{ connectFailed = $false; dead = $true; err = 'empty response' } }
    $d = $script:vmlabJs.DeserializeObject($line)
    return @{ ok = $true; data = $d }
  } catch {
    return @{ connectFailed = (-not $sent); dead = $true; err = $_.Exception.Message }
  } finally {
    $p.Dispose()
  }
}
'@

# Ensures the hardened Named Pipe guest helper (\\.\pipe\vmlab-desktop) and job-worker.ps1 are running under
# 'conhost.exe --headless' inside the VM. Auto-upgrades already-built base images, migrates the vmlab-guest logon task,
# enforces read-only helper ACLs, and recovers a dead helper via schtasks (failing fast if unrecoverable).
function Ensure-FastHelper([int]$WaitSec = 30) {
  if (-not $script:helperBytes -or -not $script:workerBytes) { return $false }
  if ($helperReady[$Name] -eq $script:helperHash) { return $true }
  $ok = Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit, $script:helperBytes, $script:workerBytes, $script:helperHash, $script:helperFileHash, $script:workerHash, $script:helperExe, $script:helperArgs, $WaitSec) -ScriptBlock {
    param([string]$init, [byte[]]$hBytes, [byte[]]$wBytes, [string]$expectedHash, [string]$expectedHelperFileHash, [string]$expectedWorkerHash, [string]$helperExe, [string]$helperArgs, [int]$waitSec)
    . ([scriptblock]::Create($init))
    Protect-VmlabTree
    # Clean up old desktop cancel flags (> 30 s) inside read-only-for-Users C:\vmlab\cancel.
    $cutoff = (Get-Date).AddSeconds(-30)
    Get-ChildItem -LiteralPath 'C:\vmlab\cancel' -Filter 'cancel-*.flag' -ErrorAction SilentlyContinue |
      Where-Object { $_.LastWriteTime -lt $cutoff } |
      Remove-Item -Force -ErrorAction SilentlyContinue
    # Always verify job-worker.ps1 hash and read-only ACL (guards against zero-filled files and fresh images).
    $workerPath = 'C:\vmlab\job-worker.ps1'
    $curWorkerHash = if (Test-Path -LiteralPath $workerPath) { try { (Get-FileHash -LiteralPath $workerPath -Algorithm SHA256).Hash.Substring(0, 16) } catch { '' } } else { '' }
    if ($curWorkerHash -ne $expectedWorkerHash) {
      Write-FileFlushed $workerPath $wBytes
      Protect-HelperFile $workerPath
      try { Write-VolumeCache -DriveLetter C -ErrorAction SilentlyContinue } catch { }
    } elseif (Test-Path -LiteralPath $workerPath) {
      Protect-HelperFile $workerPath
    }
    $taskInfo = Sync-GuestHelperTask $helperExe $helperArgs
    $ping = Invoke-VerifiedPipe '{"op":"ping"}' 250 2000
    if ($ping.ok -and $ping.data['ok'] -and $ping.data['ver'] -eq $expectedHash) {
      if (Test-Path -LiteralPath 'C:\vmlab\guest-helper.ps1') { Protect-HelperFile 'C:\vmlab\guest-helper.ps1' }
      if (Test-HelperHeadlessHost ([int]$ping.data['pid'])) { return $true }
      # If the logon task is disabled or missing, don't tear down an already-working helper.
      if ($taskInfo.state -in 'Disabled', 'Missing') { return $true }
    }
    # Dead, older (v1/v2), or non-headless helper: fail fast if the logon task cannot start it.
    if ($taskInfo.state -in 'Disabled', 'Missing') { return $false }
    $helperPath = 'C:\vmlab\guest-helper.ps1'
    $curHelperHash = if (Test-Path -LiteralPath $helperPath) { try { (Get-FileHash -LiteralPath $helperPath -Algorithm SHA256).Hash.Substring(0, 16) } catch { '' } } else { '' }
    if ($curHelperHash -ne $expectedHelperFileHash) {
      Write-FileFlushed $helperPath $hBytes
      Protect-HelperFile $helperPath
      try { Write-VolumeCache -DriveLetter C -ErrorAction SilentlyContinue } catch { }
    } elseif (Test-Path -LiteralPath $helperPath) {
      Protect-HelperFile $helperPath
    }
    Remove-Item -LiteralPath 'C:\vmlab\admin\helper.pid' -Force -ErrorAction SilentlyContinue

    # Stop any old/non-headless helper process (anchored to -File C:\vmlab\guest-helper.ps1) and restart via logon task.
    $helperRx = '(?i)(?:^|\s)-File\s+"?C:\\vmlab\\guest-helper\.ps1"?(?:\s|$)'
    & schtasks.exe /end /tn vmlab-guest 2>$null | Out-Null
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
      Where-Object { $_.CommandLine -match $helperRx } |
      ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    $stopSw = [Diagnostics.Stopwatch]::StartNew()
    while ($stopSw.ElapsedMilliseconds -lt 2000) {
      $stNow = (Get-ScheduledTask -TaskName 'vmlab-guest' -ErrorAction SilentlyContinue).State
      $upNow = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -match $helperRx }).Count
      if ($stNow -ne 'Running' -and $upNow -eq 0) { break }
      Start-Sleep -Milliseconds 50
    }
    & schtasks.exe /run /tn vmlab-guest 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { return $false }
    $t0 = [Diagnostics.Stopwatch]::StartNew()
    $retriedRun = $false
    while ($t0.Elapsed.TotalSeconds -lt $waitSec) {
      Start-Sleep -Milliseconds 200
      $p3 = Invoke-VerifiedPipe '{"op":"ping"}' 250 2000
      if ($p3.ok -and $p3.data['ok'] -and $p3.data['ver'] -eq $expectedHash) { return $true }
      if (-not $retriedRun -and $waitSec -ge 20 -and $t0.Elapsed.TotalSeconds -ge 15) {
        $retriedRun = $true
        $aliveCount = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -match $helperRx }).Count
        if ($aliveCount -eq 0) { & schtasks.exe /run /tn vmlab-guest 2>$null | Out-Null }
      }
    }
    $false
  }
  if ($ok) { $helperReady[$Name] = $script:helperHash }
  [bool]$ok
}

# Language-independent Heartbeat check: matches Hyper-V's Heartbeat component GUID or name and checks the
# non-localized PrimaryOperationalStatus enum (falling back to 'OK' description).
function Test-VmHeartbeatOk([string]$vmName) {
  $hb = Get-VMIntegrationService -VMName $vmName -ErrorAction SilentlyContinue |
    Where-Object { $_.Id -like '*84E2B2A2-4929-4248-A510-B1A808F04F11*' -or $_.Name -eq 'Heartbeat' } |
    Select-Object -First 1
  if (-not $hb) { return $false }
  $ops = @($hb.PrimaryOperationalStatus)
  return ($ops -contains 'Ok') -or ($hb.PrimaryStatusDescription -eq 'OK')
}

# Waits until the VM's desktop is signed in and its guest helper is running. Uses Heartbeat as a fast-path signal
# (up to 25 s grace so disabled/localized Heartbeat falls through to PowerShell Direct), caches the opened PSSession
# in $sessions[$Name], disables WinRE Automatic Repair on existing images, and kick-starts the guest helper if needed.
function Wait-Desktop([switch]$AllowRetryStart, [int]$HeartbeatGraceSec = 25, [switch]$Resuming, [Nullable[guid]]$VmId = $null) {
  $getTargetVm = {
    if ($null -ne $VmId) {
      $vTarget = Get-VM -Id $VmId -ErrorAction SilentlyContinue
      if (-not $vTarget) { throw "VM '$Name' ($VmId) no longer exists" }
      return $vTarget
    }
    Get-VM -Name $Name
  }
  Progress $(if ($Resuming) { 'Waking Windows' } else { 'Starting Windows' })
  $hbOk = $false; $waitedForBoot = $false; $retriedStart = $false
  $hbSw = [Diagnostics.Stopwatch]::StartNew()
  while (-not $hbOk -and $sw.Elapsed.TotalSeconds -lt 300 -and $hbSw.Elapsed.TotalSeconds -lt $HeartbeatGraceSec) {
    $st = (& $getTargetVm).State.ToString()
    if ($st -in 'Off', 'Saved') {
      if ($AllowRetryStart -and -not $retriedStart) {
        $retriedStart = $true
        Ensure-VmRunning $Name
        $waitedForBoot = $true
        $hbSw.Restart()
        Start-Sleep -Milliseconds 300
        continue
      }
      throw "VM '$Name' stopped (state: $st) while waiting for its desktop"
    }
    if (Test-VmHeartbeatOk $Name) { $hbOk = $true; break }
    $waitedForBoot = $true
    Start-Sleep -Milliseconds 300
  }
  Progress $(if ($Resuming) { 'Connecting to desktop' } else { 'Signing in' })
  if ($waitedForBoot -and $hbOk) { Start-Sleep -Milliseconds 1500 }
  $ready = $false; $s = $null; $cred = Cred $Name; $psConnectedAt = $null; $lastKickAt = $null
  while (-not $ready -and $sw.Elapsed.TotalSeconds -lt 300) {
    $st = (& $getTargetVm).State.ToString()
    if ($st -in 'Off', 'Saved') {
      if ($s) { Remove-PSSession $s -ErrorAction SilentlyContinue; $s = $null }
      if ($AllowRetryStart -and -not $retriedStart) {
        $retriedStart = $true
        Ensure-VmRunning $Name
        Start-Sleep -Milliseconds 300
        $hbSw2 = [Diagnostics.Stopwatch]::StartNew()
        while ($sw.Elapsed.TotalSeconds -lt 300 -and $hbSw2.Elapsed.TotalSeconds -lt $HeartbeatGraceSec) {
          $st2 = (& $getTargetVm).State.ToString()
          if ($st2 -in 'Off', 'Saved') { throw "VM '$Name' stopped (state: $st2) while waiting for its desktop" }
          if (Test-VmHeartbeatOk $Name) { Start-Sleep -Milliseconds 1500; break }
          Start-Sleep -Milliseconds 300
        }
        continue
      }
      throw "VM '$Name' stopped (state: $st) while waiting for its desktop"
    }
    try {
      if (-not $s -or $s.State -ne 'Opened') {
        if ($s) { Remove-PSSession $s -ErrorAction SilentlyContinue }
        $s = if ($null -ne $VmId) { New-PSSession -VMId $VmId -Credential $cred -ErrorAction Stop }
             else { New-PSSession -VMName $Name -Credential $cred -ErrorAction Stop }
        if ($null -eq $psConnectedAt) { $psConnectedAt = $sw.Elapsed.TotalSeconds }
      }
      $hostUtc = [DateTime]::UtcNow.ToFileTimeUtc()
      $tryKick = ($null -ne $psConnectedAt) -and (($sw.Elapsed.TotalSeconds - $psConnectedAt) -ge 10) -and ($null -eq $lastKickAt -or ($sw.Elapsed.TotalSeconds - $lastKickAt) -ge 15)
      $probe = Invoke-Command -Session $s -ArgumentList $script:GuestClientInit, $hostUtc, $tryKick -ErrorAction Stop -ScriptBlock {
        param([string]$init, [long]$utcFt, [bool]$kickTask)
        . ([scriptblock]::Create($init))
        $hostNow = [DateTime]::FromFileTimeUtc($utcFt).ToLocalTime()
        if ([Math]::Abs(((Get-Date) - $hostNow).TotalSeconds) -gt 5) {
          try { Set-Date -Date $hostNow | Out-Null } catch { }
        }
        $ping = Invoke-VerifiedPipe '{"op":"ping"}' 150 2000
        if ($ping.ok -and $ping.data['ok']) { return @{ ready = $true; kicked = $false } }
        $bootUtc = try { (Get-CimInstance Win32_OperatingSystem -ErrorAction Stop).LastBootUpTime.ToUniversalTime() } catch { [datetime]::MinValue }
        if (Test-AliveFileFresh 'C:\vmlab\outbox\alive.txt' ([DateTime]::UtcNow) $bootUtc 10) { return @{ ready = $true; kicked = $false } }
        $kicked = $false
        if ($kickTask -and @(Get-Process -Name explorer -ErrorAction SilentlyContinue).Count -gt 0) {
          & schtasks.exe /run /tn vmlab-guest 2>$null | Out-Null
          $kicked = $true
        }
        @{ ready = $false; kicked = $kicked }
      }
      if ($probe.kicked) { $lastKickAt = $sw.Elapsed.TotalSeconds }
      $ready = [bool]$probe.ready
      if (-not $ready) { Start-Sleep -Milliseconds 250 }
    } catch {
      if ($s) { Remove-PSSession $s -ErrorAction SilentlyContinue; $s = $null }
      Start-Sleep -Milliseconds 500
    }
  }
  if (-not $ready) {
    if ($s) { Remove-PSSession $s -ErrorAction SilentlyContinue }
    throw "VM '$Name' did not reach its desktop within 5 minutes"
  }
  if ($sessions[$Name] -and $sessions[$Name] -ne $s) { Remove-PSSession $sessions[$Name] -ErrorAction SilentlyContinue }
  $sessions[$Name] = $s
  $vNow = & $getTargetVm
  $vmSessionMeta[$Name] = @{ Id = $vNow.Id; Boot = (Get-Date) - $vNow.Uptime; LastUsed = [DateTime]::UtcNow }
  Ensure-NoWinRE
  if ($script:helperBytes -and -not (Ensure-FastHelper)) {
    throw "VM '$Name' reached its desktop, but its guest helper did not start"
  }
}
# Lines starting with '@progress ' are passed on to the caller while the request runs.
function Progress($m) { Write-Output "@progress $m" }

# Stages and runs a host-validated .ps1 or WinGet Configuration file elevated as vmlab-admin inside $Name.
# Uses Invoke-Vm without -AllowRetry so non-idempotent provisioning scripts are never replayed on disconnect.
function Invoke-VmProvision($ProvisionInfo, [string]$DisplayName = '', [Nullable[guid]]$VmId = $null) {
  $label = if ($DisplayName) { $DisplayName } else { Split-Path $ProvisionInfo.Path -Leaf }
  $guestProvision = "C:\vmlab\admin\provision$($ProvisionInfo.Extension)"
  $bytes = [IO.File]::ReadAllBytes($ProvisionInfo.Path)
  Progress "Provisioning $Name with $label"
  $res = Invoke-Vm -VmId $VmId -ArgumentList @($script:GuestClientInit, [string]${function:Resolve-WingetExe}, [string]${function:Invoke-GuestProvision}, $guestProvision, $ProvisionInfo.Kind, $bytes, [string]${function:Ensure-WingetSource}) -ScriptBlock {
    param([string]$init, [string]$resolveWgBody, [string]$provisionBody, [string]$file, [string]$kind, [byte[]]$content, [string]$ensureWgSrcBody)
    $ErrorActionPreference = 'Stop'
    . ([scriptblock]::Create($init))
    . ([scriptblock]::Create("function Resolve-WingetExe { $resolveWgBody }"))
    . ([scriptblock]::Create("function Ensure-WingetSource { $ensureWgSrcBody }"))
    . ([scriptblock]::Create("function Invoke-GuestProvision { $provisionBody }"))
    Protect-VmlabTree
    try {
      Write-FileFlushed $file $content
      Protect-AdminFile $file
      Invoke-GuestProvision -Path $file -Kind $kind -ReturnResult
    } finally {
      if (Test-Path -LiteralPath $file) {
        $null = [VmlabAdminNet]::DeleteFileNoReparse($file)
        if (Test-Path -LiteralPath $file) {
          Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
        }
      }
    }
  }
  if ($null -ne $res -and -not $res.ok) {
    $script:lastProvisionOutput = if ($res.output) { "$($res.output)" } else { '' }
    throw $(if ($res.error) { "$($res.error)" } else { 'Provisioning failed.' })
  }
}

# A VM's Notes say 'vmlab;<SID of the user who created it>'. Only that user can use it, or with -AllowAdmin also an
# elevated administrator. VMs made by vmlab 0.2 and earlier say just 'vmlab' and are shared by all vmlab users.
# Internal standby VMs ('vmlab-standby...') never match Test-Owner and never appear in listings.
# Reapplies the pre-reset network connection state after a snapshot restore or disk swap, preserving 'net off'
# and ensuring 'net on' always has intact internet-only ACLs without ever mutating ACLs on a connected port.
function Sync-VmNetworkState([string]$vmName, [bool]$hadNic, [bool]$wasConnected) {
  if (-not $hadNic) { return }
  $postNics = @(Get-VMNetworkAdapter -VMName $vmName -ErrorAction Stop | Where-Object { $_ })
  if ($postNics.Count -eq 0) { return }
  if (-not $wasConnected) {
    foreach ($n in $postNics) {
      if ($n.SwitchName) {
        Disconnect-VMNetworkAdapter -VMNetworkAdapter $n -ErrorAction Stop
      }
    }
    return
  }
  $primary = $postNics | Select-Object -First 1
  if ($postNics.Count -eq 1 -and $primary.SwitchName -eq 'Default Switch' -and (Test-InternetOnly $vmName $primary)) {
    return
  }
  try {
    foreach ($n in $postNics) {
      if ($n.SwitchName) {
        Disconnect-VMNetworkAdapter -VMNetworkAdapter $n -ErrorAction Stop
      }
    }
    Set-InternetOnly $vmName
    Connect-VMNetworkAdapter -VMNetworkAdapter $primary -SwitchName 'Default Switch' -ErrorAction Stop
  } catch {
    foreach ($n in $postNics) {
      try { Disconnect-VMNetworkAdapter -VMNetworkAdapter $n -ErrorAction SilentlyContinue } catch { }
    }
    throw
  }
}

function Test-Owner([string]$notes, [string]$owner, [string]$admin, [switch]$AllowAdmin, [string]$Prefix = 'vmlab') {
  if ($Prefix -eq 'vmlab' -and $notes -eq 'vmlab') { return $true }
  ($owner -and $notes -eq "$Prefix;$owner") -or ($AllowAdmin -and $admin -eq 'true' -and $notes -like "$Prefix;*")
}

# Atomically claims a Saved-State standby VM under a machine-wide named mutex and re-verifies ownership by VM Id.
function Try-ClaimStandby([string]$targetName, [string]$expectedNote, [string]$owner, [switch]$AlreadyLocked, [string]$VmNameFile = '', [string]$TargetNotes = '') {
  $desiredNotes = if ($TargetNotes) { $TargetNotes } else { "vmlab;$owner" }
  $body = {
    if (Get-Command Remove-AbandonedCreatingVms -ErrorAction SilentlyContinue) {
      Remove-AbandonedCreatingVms -NameFilter $targetName -AlreadyLocked
    }
    if (Get-VM -Name $targetName -ErrorAction SilentlyContinue) { throw "a VM named '$targetName' already exists" }
    $allVms = @(Get-VM)
    if (Get-Command Remove-StrandedStandbyClaims -ErrorAction SilentlyContinue) {
      Remove-StrandedStandbyClaims $allVms
    }
    $sb = $allVms | Where-Object { $_.Notes -eq $expectedNote -and $_.Name -like 'vmlab-standby-*' -and $_.State -eq 'Saved' } | Select-Object -First 1
    if (-not $sb) { return $false }
    $sbId = $sb.Id
    if ($VmNameFile -and $null -ne $sbId) {
      [IO.File]::WriteAllText($VmNameFile, "$targetName;$(([guid]$sbId).ToString('D'))")
    }
    try {
      Set-VM -VM $sb -Notes $desiredNotes -ErrorAction Stop
      try {
        Rename-VM -VM $sb -NewName $targetName -ErrorAction Stop
      } catch {
        try { Set-VM -VM $sb -Notes $expectedNote -ErrorAction SilentlyContinue } catch { }
        if ($VmNameFile) { try { Remove-Item -LiteralPath $VmNameFile -Force -ErrorAction SilentlyContinue } catch { } }
        return $false
      }
      $verify = Get-VM -Id $sbId -ErrorAction Stop
      if ($verify.Name -ne $targetName -or $verify.Notes -ne $desiredNotes) {
        if ($verify.Name -like 'vmlab-standby-*') {
          try { Set-VM -VM $verify -Notes $expectedNote -ErrorAction SilentlyContinue } catch { }
        }
        if ($VmNameFile) { try { Remove-Item -LiteralPath $VmNameFile -Force -ErrorAction SilentlyContinue } catch { } }
        return $false
      }
      return $true
    } catch {
      if ($VmNameFile) { try { Remove-Item -LiteralPath $VmNameFile -Force -ErrorAction SilentlyContinue } catch { } }
      return $false
    }
  }
  if ($AlreadyLocked) { & $body } else { Invoke-WithStandbyLock $body }
}

# Generates a friendly lowercase '<adjective>-<noun>' name for unnamed 'vmlab new', retrying on Hyper-V VM name
# collisions and falling back to '<adjective>-<noun>-<4hex>' so unnamed creation never fails on collision.
function New-RandomVmName([int]$MaxAttempts = 20) {
  $adjectives = @(
    'amber', 'bold', 'brisk', 'bright', 'calm', 'clever', 'cozy', 'crisp',
    'eager', 'fair', 'fresh', 'gentle', 'glad', 'golden', 'happy', 'jolly',
    'keen', 'kind', 'lively', 'lucky', 'merry', 'neat', 'nimble', 'noble',
    'peppy', 'quiet', 'rapid', 'smart', 'sunny', 'swift', 'vivid', 'warm'
  )
  $nouns = @(
    'badger', 'beaver', 'bison', 'bobcat', 'condor', 'crane', 'dolphin', 'eagle',
    'falcon', 'ferret', 'finch', 'fox', 'gecko', 'heron', 'husky', 'iguana',
    'jaguar', 'koala', 'lemur', 'lynx', 'marmot', 'newt', 'osprey', 'otter',
    'owl', 'panda', 'puffin', 'quail', 'robin', 'seal', 'toucan', 'wren'
  )
  $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
  try {
    $buf = New-Object byte[] 8
    $lastBase = $null
    for ($i = 0; $i -lt $MaxAttempts; $i++) {
      $rng.GetBytes($buf)
      $adj = $adjectives[[int]([BitConverter]::ToUInt32($buf, 0) % [uint32]$adjectives.Count)]
      $noun = $nouns[[int]([BitConverter]::ToUInt32($buf, 4) % [uint32]$nouns.Count)]
      $candidate = "$adj-$noun"
      $lastBase = $candidate
      if (-not (Get-VM -Name $candidate -ErrorAction SilentlyContinue)) {
        return $candidate
      }
    }
    if (-not $lastBase) {
      $rng.GetBytes($buf)
      $adj = $adjectives[[int]([BitConverter]::ToUInt32($buf, 0) % [uint32]$adjectives.Count)]
      $noun = $nouns[[int]([BitConverter]::ToUInt32($buf, 4) % [uint32]$nouns.Count)]
      $lastBase = "$adj-$noun"
    }
    for ($j = 0; $j -lt 10; $j++) {
      $fallback = "$lastBase-$([guid]::NewGuid().ToString('N').Substring(0, 4))"
      if (-not (Get-VM -Name $fallback -ErrorAction SilentlyContinue)) { return $fallback }
    }
    return "$lastBase-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
  } finally {
    $rng.Dispose()
  }
}

function New-VmlabSessionPassword {
  # 16 unambiguous characters in 4 groups of 4 (92 bits entropy) with guaranteed upper, lower, digit, and '-' symbol.
  $upper = 'ABCDEFGHJKLMNPQRSTUVWXYZ'
  $lower = 'abcdefghjkmnpqrstuvwxyz'
  $digit = '23456789'
  $all   = $upper + $lower + $digit
  $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
  try {
    $pick = {
      param([string]$alphabet)
      $b = New-Object byte[] 4
      $limit = [uint32]([Math]::Floor([uint32]::MaxValue / $alphabet.Length) * $alphabet.Length)
      do {
        $rng.GetBytes($b)
        $v = [BitConverter]::ToUInt32($b, 0)
      } while ($v -ge $limit)
      return $alphabet[[int]($v % [uint32]$alphabet.Length)]
    }
    $chars = New-Object char[] 16
    $chars[0] = & $pick $upper
    $chars[1] = & $pick $lower
    $chars[2] = & $pick $digit
    for ($i = 3; $i -lt 16; $i++) { $chars[$i] = & $pick $all }
    # Fisher-Yates shuffle
    for ($i = 15; $i -gt 0; $i--) {
      $b = New-Object byte[] 4
      $span = [uint32]($i + 1)
      $limit = [uint32]([Math]::Floor([uint32]::MaxValue / $span) * $span)
      do {
        $rng.GetBytes($b)
        $v = [BitConverter]::ToUInt32($b, 0)
      } while ($v -ge $limit)
      $j = [int]($v % $span)
      $tmp = $chars[$i]; $chars[$i] = $chars[$j]; $chars[$j] = $tmp
    }
    $s = -join $chars
    return "$($s.Substring(0,4))-$($s.Substring(4,4))-$($s.Substring(8,4))-$($s.Substring(12,4))"
  } finally {
    $rng.Dispose()
  }
}

function Invoke-Request([string]$Verb, [string]$Name, [string]$Script, [string]$Src, [string]$Dst,
                        [int]$Timeout = 600, [int]$Cpu = 4, [int]$MemGB = 4, [string]$Offline, [string]$StaticMemory, [string]$NoSecureBoot, [string]$Owner, [string]$Admin, [string]$UiArgs,
                        [int]$Fps = 15, [int]$MaxEdge, [string]$Cursor, [int]$Duration, [string]$Image, [string]$NewImage,
                        [string]$JobId, [string]$JobKind = '', [string]$RecordingId = '', [int]$VmGen = 0, [string]$AllowStandby = 'true', [string]$BuildingOnly = 'false', [string]$ExpectMissing = 'false', [string]$NetState = '', [string]$Enhanced = 'false', [string]$Provision = '', [string]$ProvisionName = '', [string]$VmNameFile = '', [string]$VmId = '', [string]$Result) {
$sw = [Diagnostics.Stopwatch]::StartNew()
$script:lastProvisionOutput = ''
try {
  Read-Images
  if ($Verb -ne 'image-rm' -and (Get-Command Repair-InterruptedReset -ErrorAction SilentlyContinue)) {
    $repairWait = if ($Verb -in 'list', 'images') { 5000 } else { 0 }
    try { Repair-InterruptedReset $repairWait } catch { }
  }
  if ($Name -and $VmGen -gt 0 -and $vmGens[$Name] -ne $VmGen) {
    Clear-VmCache $Name
    $vmGens[$Name] = $VmGen
  }
  # Strict GUID-targeted rm (used by provisioned 'new' cleanup): look up ONLY by Hyper-V GUID, verify name and owner,
  # and treat an already-missing GUID as clean so replacement VMs sharing the same name are never touched.
  $rmByGuid = ($Verb -eq 'rm' -and -not [string]::IsNullOrEmpty($VmId))
  $targetVmGuid = $null
  if ($rmByGuid) {
    $parsedGuid = [guid]::Empty
    if (-not [guid]::TryParse($VmId, [ref]$parsedGuid) -or $parsedGuid -eq [guid]::Empty) {
      throw "invalid VmId '$VmId'"
    }
    $targetVmGuid = $parsedGuid
    $vm = Get-VM -Id $targetVmGuid -ErrorAction SilentlyContinue
    if (-not $vm) {
      Done @{ alreadyRemoved = $true }
      return
    }
    if ($vm.Name -ine $Name) {
      throw "VM '$Name' ($VmId) no longer matches expected name '$($vm.Name)'"
    }
    $isUserVm = if (Get-Command Test-UserVmlabVm -ErrorAction SilentlyContinue) { Test-UserVmlabVm $vm } else { $vm.Name -notlike 'vmlab-standby-*' }
    $isCreatorCreating = (Get-Command Test-CreatingVm -ErrorAction SilentlyContinue) -and (Test-CreatingVm $vm) -and (($Admin -eq 'true') -or ($Owner -and $vm.Notes -eq "vmlab-creating;$Owner"))
    $isCreatorProvisioning = (Get-Command Test-ProvisioningVm -ErrorAction SilentlyContinue) -and (Test-ProvisioningVm $vm) -and (Test-Owner $vm.Notes $Owner $Admin -AllowAdmin -Prefix 'vmlab-provisioning')
    if (-not $isCreatorCreating -and -not $isCreatorProvisioning -and (-not $isUserVm -or -not (Test-Owner $vm.Notes $Owner $Admin -AllowAdmin))) {
      throw "VM '$Name' ($VmId) is not owned by caller"
    }
  }
  # Only the caller's own vmlab VMs can be touched; other VMs (and internal standby VMs) are off limits.
  if (-not $rmByGuid -and $Verb -notin 'new', 'list', 'images', 'image-rm', 'standby-prepare', 'standby-prune') {
    $vm = Get-VM -Name $Name -ErrorAction SilentlyContinue
    if ($vm -and $vm.Name -notlike 'vmlab-standby-*' -and $vm.Notes -like 'vmlab-standby*' -and $data -and (Get-Command Repair-InterruptedReset -ErrorAction SilentlyContinue)) {
      if (Test-Path -LiteralPath (Join-Path $data "reset-$($vm.Id.ToString('D')).notes")) {
        try { Repair-InterruptedReset 30000 } catch { }
        $vm = Get-VM -Name $Name -ErrorAction SilentlyContinue
      }
    }
    $isUserVm = if ($vm) { if (Get-Command Test-UserVmlabVm -ErrorAction SilentlyContinue) { Test-UserVmlabVm $vm } else { $vm.Name -notlike 'vmlab-standby-*' } } else { $false }
    $canRemoveAbandonedCreating = $false
    $canRemoveProvisioning = ($Verb -eq 'rm') -and $vm -and (Get-Command Test-ProvisioningVm -ErrorAction SilentlyContinue) -and (Test-ProvisioningVm $vm) -and (Test-Owner $vm.Notes $Owner $Admin -AllowAdmin -Prefix 'vmlab-provisioning')
    if ($Verb -eq 'rm' -and $vm -and (Get-Command Test-CreatingVm -ErrorAction SilentlyContinue) -and (Test-CreatingVm $vm)) {
      $isCreatorOrAdmin = ($Admin -eq 'true') -or ($Owner -and $vm.Notes -eq "vmlab-creating;$Owner")
      if ($isCreatorOrAdmin) {
        $probed = try { [bool](Invoke-WithStandbyLock -TimeoutMs 0 { $true }) } catch { $false }
        if (-not $probed) { throw "VM '$Name' is still being created; try again in a moment" }
        $vm = if ($vm.PSObject.Properties['Id'] -and $vm.Id) { Get-VM -Id $vm.Id -ErrorAction SilentlyContinue } else { Get-VM -Name $Name -ErrorAction SilentlyContinue }
        if ($vm -and (Test-CreatingVm $vm)) { $canRemoveAbandonedCreating = $true }
      }
    }
    if (-not $vm -or (-not $canRemoveAbandonedCreating -and -not $canRemoveProvisioning -and (-not $isUserVm -or -not (Test-Owner $vm.Notes $Owner $Admin -AllowAdmin)))) {
      $mine = @(Get-VM | Where-Object {
        $u = if (Get-Command Test-UserVmlabVm -ErrorAction SilentlyContinue) { Test-UserVmlabVm $_ } else { $_.Name -notlike 'vmlab-standby-*' }
        $u -and (Test-Owner $_.Notes $Owner $Admin)
      } | ForEach-Object Name)
      $createTarget = if ($Name -like 'vmlab-standby*') { '<vm>' } else { $Name }
      throw $(if ($mine) { "no VM named '$Name'. Your VMs: $($mine -join ', '). Run 'vmlab list' to see your VMs, or 'vmlab new $createTarget' to create one." } else { "no VM named '$Name'. You have no VMs yet. Run 'vmlab list' to see your VMs, or 'vmlab new $createTarget' to create one." })
    }
    # If this VM was restarted or replaced externally outside vmlab, drop stale cached session/handles before invoking.
    if ($sessions[$Name] -and $vmSessionMeta[$Name]) {
      $meta = $vmSessionMeta[$Name]
      $bootNow = (Get-Date) - $vm.Uptime
      if ($vm.State -ne 'Running' -or $vm.Id -ne $meta.Id -or [Math]::Abs(($bootNow - $meta.Boot).TotalSeconds) -gt 15) {
        Clear-VmCache $Name
      }
    }
  }
  switch ($Verb) {
    'new' {
      if (-not $Owner) { throw 'missing owner' }
      $provInfo = if ($Provision) { Resolve-ProvisionFile $Provision } else { $null }
      $provLabel = if ($provInfo) { if ($ProvisionName) { $ProvisionName } else { Split-Path $provInfo.Path -Leaf } } else { '' }
      $autoNamed = [string]::IsNullOrEmpty($Name)
      if (-not $autoNamed) {
        if ($Name -like 'vmlab-standby*') { throw "VM names starting with 'vmlab-standby' are reserved for internal standby VMs" }
        foreach ($existing in @(Get-VM -Name $Name -ErrorAction SilentlyContinue | Where-Object { $_ })) {
          if (-not ((Get-Command Test-CreatingVm -ErrorAction SilentlyContinue) -and (Test-CreatingVm $existing))) {
            throw "a VM named '$Name' already exists"
          }
        }
      }
      $memCfg = Get-VmMemoryConfig $MemGB ($StaticMemory -eq 'true')
      # Keep room for this PC: static VMs lock MemGB up front; dynamic VMs start at StartupBytes (up to 2 GB) and grow on demand.
      $freeGB = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
      $needGB = [int]($memCfg.StartupBytes / 1GB) + 2
      if ($freeGB -lt $needGB) { throw ('not enough free memory for a {0} GB VM ({1:N1} GB free, {2} GB needed). Delete VMs you no longer need: vmlab list' -f $MemGB, $freeGB, $needGB) }
      if (-not $Image) { $Image = $defaultImage }
      if ($imageInfo.Count -eq 0) { throw (Format-NoImagesError) }
      if (-not $imageInfo[$Image]) { throw (Format-UnknownImageError $Image) }
      $base = Join-Path $images $imageInfo[$Image].file
      if (-not (Test-Path -LiteralPath $base)) { throw (Format-MissingImageError $Image $base) }
      New-Item -ItemType Directory -Force $clones | Out-Null
      $diskGB = Get-FreeDiskGB $clones

      # Fast path: atomically claim a Saved-State standby VM when requesting default config for the default image.
      # Claiming an already-allocated standby consumes no extra upfront disk (~5.4 GB is already on disk), so allow
      # >= 14 GB free for standby claim while keeping the full 20 GB floor for cold creation.
      $claimedStandby = $false
      $claimedVmId = $null
      if ($diskGB -ge 14 -and $AllowStandby -ne 'false' -and (Test-StandbyEnabled) -and $Offline -ne 'true' -and $StaticMemory -ne 'true' -and $NoSecureBoot -ne 'true' -and $Cpu -eq 4 -and $MemGB -eq 4 -and $Image -eq $defaultImage) {
        $gw = Get-DefaultSwitchGateway
        $expectedNote = Get-ExpectedStandbyNote $Image $gw
        if ($expectedNote) {
          $claimRes = Invoke-WithStandbyLock {
            $cand = if ($autoNamed) { New-RandomVmName } else { $Name }
            $claimNotes = if ($provInfo) { "vmlab-provisioning;$Owner" } else { '' }
            if (Try-ClaimStandby $cand $expectedNote $Owner -AlreadyLocked -VmNameFile $VmNameFile -TargetNotes $claimNotes) {
              $claimed = @(Get-VM -Name $cand -ErrorAction SilentlyContinue) | Select-Object -First 1
              $cid = if ($claimed -and $claimed.PSObject.Properties['Id'] -and $claimed.Id) { [guid]$claimed.Id } else { $null }
              if ($VmNameFile -and $null -ne $cid -and -not (Test-Path -LiteralPath $VmNameFile)) {
                [IO.File]::WriteAllText($VmNameFile, "$cand;$($cid.ToString('D'))")
              }
              @{ ok = $true; name = $cand; id = $cid }
            } else {
              @{ ok = $false }
            }
          }
          if ($claimRes.ok) {
            $Name = $claimRes.name
            $claimedVmId = $claimRes.id
            if ($autoNamed) { Clear-VmCache $Name }
            $claimedStandby = $true
            try {
              Progress "Starting $Name from image '$Image' (standby)"
              Start-VM -Name $Name
              Wait-Desktop -Resuming -VmId $claimedVmId
              if ($provInfo) {
                Invoke-VmProvision $provInfo $provLabel -VmId $claimedVmId
                $provVm = if ($null -ne $claimedVmId) { Get-VM -Id $claimedVmId -ErrorAction SilentlyContinue } else { Get-VM -Name $Name -ErrorAction SilentlyContinue }
                $isProv = $provVm -and (((Get-Command Test-ProvisioningVm -ErrorAction SilentlyContinue) -and (Test-ProvisioningVm $provVm)) -or ($provVm.Notes -match '^vmlab-provisioning(;|$)'))
                if (-not $provVm -or -not $isProv) {
                  throw "VM '$Name' ($claimedVmId) was replaced or removed during provisioning"
                }
                Set-VM -VM $provVm -Notes "vmlab;$Owner"
              }
            } catch {
              if ($null -ne $claimedVmId) {
                try { Remove-VmAndDisks $Name -VmId $claimedVmId -IgnoreMissing } catch { }
              }
              throw
            }
          }
        }
      }

      if (-not $claimedStandby) {
        if ($diskGB -lt 20) { throw ('not enough free disk space for a VM ({0:N1} GB free, 20 GB needed). Delete VMs (vmlab rm) or disable standby (vmlab standby off) to free space.' -f $diskGB) }
        $reg = @{ name = $Name; vhd = ''; createdVhd = $false; vm = $null; vmId = $null }
        try {
          # Serialize name selection + off-VM setup (including network isolation) under Invoke-WithStandbyLock.
          # Non-owned sentinel Notes ('vmlab-creating;<Owner>') protect against early disconnect; any matching VM
          # observed while holding the lock is proven abandoned and can be swept cleanly.
          Invoke-WithStandbyLock {
            if ($autoNamed) { $reg.name = New-RandomVmName }
            if (Get-Command Remove-AbandonedCreatingVms -ErrorAction SilentlyContinue) {
              Remove-AbandonedCreatingVms -NameFilter $reg.name -AlreadyLocked
            }
            if (Get-VM -Name $reg.name -ErrorAction SilentlyContinue) {
              throw "a VM named '$($reg.name)' already exists"
            }
            $n = $reg.name
            $vPath = Join-Path $clones "$n.vhdx"
            if (Test-Path -LiteralPath $vPath) {
              $vPath = Join-Path $clones "$n-$([guid]::NewGuid().ToString('N').Substring(0, 6)).vhdx"
            }
            $reg.vhd = $vPath
            New-VHD -Path $vPath -ParentPath $base -Differencing | Out-Null
            $reg.createdVhd = $true
            $vmObj = New-VM -Name $n -Generation 2 -MemoryStartupBytes $memCfg.StartupBytes -VHDPath $vPath -SwitchName 'Default Switch'
            $reg.vm = $vmObj
            if ($vmObj -and $vmObj.PSObject.Properties['Id'] -and $vmObj.Id) {
              $reg.vmId = [guid]$vmObj.Id
            }
            # Throwaway: turned off (not saved) when the PC shuts down, and not started again afterwards.
            $vmCfg = @{
              ProcessorCount              = $Cpu
              CheckpointType              = 'Standard'
              AutomaticCheckpointsEnabled = $false
              AutomaticStopAction         = 'TurnOff'
              AutomaticStartAction        = 'Nothing'
              Notes                       = "vmlab-creating;$Owner"
            }
            if ($vmObj) { Set-VM -VM $vmObj @vmCfg } else { Set-VM -Name $n @vmCfg }
            Set-VmMemoryMode $n $memCfg
            try { Set-VMKeyProtector -VMName $n -NewLocalKeyProtector; Enable-VMTPM -VMName $n } catch { }
            try { Set-VMVideo -VMName $n -HorizontalResolution 1920 -VerticalResolution 1080 -ResolutionType Single } catch { }
            if ($Offline -eq 'true') { Remove-VMNetworkAdapter -VMName $n } else { Set-InternetOnly $n }
            Enable-VMIntegrationService -VMName $n -Name 'Guest Service Interface'
            if ($NoSecureBoot -eq 'true') { Set-VMFirmware -VMName $n -EnableSecureBoot Off }
            if ($VmNameFile -and $null -ne $reg.vmId) { [IO.File]::WriteAllText($VmNameFile, "$n;$($reg.vmId.ToString('D'))") }
            $readyNotes = if ($provInfo) { "vmlab-provisioning;$Owner" } else { "vmlab;$Owner" }
            if ($vmObj) { Set-VM -VM $vmObj -Notes $readyNotes } else { Set-VM -Name $n -Notes $readyNotes }
          }
          $Name = $reg.name
          if ($autoNamed) { Clear-VmCache $Name }
          Progress "Creating $Name from image '$Image' ($Cpu $(if ($Cpu -eq 1) { 'core' } else { 'cores' }), $MemGB GB$(if (-not $memCfg.Dynamic) { ' static' })$(if ($NoSecureBoot -eq 'true') { ', no secure boot' }))"
          Start-VM -Name $Name
          Wait-Desktop -VmId $reg.vmId
          if ($provInfo) {
            Invoke-VmProvision $provInfo $provLabel -VmId $reg.vmId
            $provVm = if ($null -ne $reg.vmId) { Get-VM -Id $reg.vmId -ErrorAction SilentlyContinue } else { Get-VM -Name $Name -ErrorAction SilentlyContinue }
            $isProv = $provVm -and (((Get-Command Test-ProvisioningVm -ErrorAction SilentlyContinue) -and (Test-ProvisioningVm $provVm)) -or ($provVm.Notes -match '^vmlab-provisioning(;|$)'))
            if (-not $provVm -or -not $isProv) {
              throw "VM '$Name' ($($reg.vmId)) was replaced or removed during provisioning"
            }
            Set-VM -VM $provVm -Notes "vmlab;$Owner"
          }
        } catch {
          if ($null -ne $reg.vmId) {
            try { Remove-VmAndDisks $reg.name -VmId $reg.vmId -FallbackVhd $(if ($reg.createdVhd) { $reg.vhd } else { '' }) -IgnoreMissing } catch { }
          } elseif ($reg.createdVhd -and $reg.vhd) {
            try { Remove-VmAndDisks '' -FallbackVhd $reg.vhd -IgnoreMissing } catch { }
          }
          throw
        }
      }
      # Record generation for auto-named VMs too so the first 'exec' keeps the warm PSSession opened in Wait-Desktop.
      $vmGens[$Name] = if ($VmGen -gt 0) { $VmGen } else { 1 }
      $os = $imageInfo[$Image].windows
      if (-not $os) {
        $os = Invoke-Vm -AllowRetry -ScriptBlock {
          $v = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
          "$((Get-CimInstance Win32_OperatingSystem).Caption -replace '^Microsoft ', ''), $($v.CurrentBuild).$($v.UBR)"
        }
      }
      $createdVmId = if ($claimedStandby) { $claimedVmId } else { $reg.vmId }
      $doneObj = @{ name = $Name; image = $Image; cpu = $Cpu; memGB = $MemGB; dynamicMemory = [bool]$memCfg.Dynamic; secureBoot = ($NoSecureBoot -ne 'true'); windows = "$os"; standby = $claimedStandby }
      if ($null -ne $createdVmId) { $doneObj.vmId = ([guid]$createdVmId).ToString('D') }
      if ($provLabel) { $doneObj.provision = $provLabel }
      Done $doneObj
    }
    'standby-prepare' {
      # Internal service-only verb: keeps at most 1 Saved-State standby VM (0 GB idle RAM) for the default image.
      if (-not (Test-StandbyEnabled)) {
        Remove-StandbyVms
        Done @{ ready = $false; skipped = 'disabled' }; return
      }
      $targetImage = $defaultImage
      if (-not $imageInfo[$targetImage]) { Done @{ ready = $false; skipped = 'no-image' }; return }
      $base = Join-Path $images $imageInfo[$targetImage].file
      if (-not (Test-Path -LiteralPath $base)) { Done @{ ready = $false; skipped = 'no-image' }; return }
      $gw = Get-DefaultSwitchGateway
      $expectedNote = Get-ExpectedStandbyNote $targetImage $gw
      if (-not $expectedNote) { Done @{ ready = $false; skipped = 'no-gateway' }; return }
      $existingStandby = Invoke-WithStandbyLock {
        $valid = @()
        foreach ($cand in @(Get-VM | Where-Object { Test-StandbyVm $_ })) {
          if ($cand.Notes -eq $expectedNote -and $cand.State -eq 'Saved' -and $valid.Count -eq 0) {
            $valid += $cand
          } else {
            try { Remove-StandbyVmById $cand.Id } catch { }
          }
        }
        if ($valid.Count -gt 0) { $valid[0].Name } else { $null }
      }
      if ($existingStandby) { Done @{ ready = $true; created = $false; name = $existingStandby }; return }
      $osMem = Get-CimInstance Win32_OperatingSystem
      $totalRamGB = Get-HostTotalMemoryGB $osMem
      if (Test-StandbyBlockedByLowRam $totalRamGB) {
        Done @{ ready = $false; skipped = 'low-ram-vm-running' }; return
      }
      $memCfg = Get-VmMemoryConfig 4 $false
      $freeGB = $osMem.FreePhysicalMemory / 1MB
      New-Item -ItemType Directory -Force $clones | Out-Null
      $diskGB = Get-FreeDiskGB $clones
      # Building a standby allocates ~5.4 GB (VHDX/AVHDX + saved state); require >= 28 GB so C: stays well above new's 20 GB floor.
      if ($freeGB -lt ([int]($memCfg.StartupBytes / 1GB) + 2) -or $diskGB -lt 28) { Done @{ ready = $false; skipped = 'low-resources' }; return }
      $Name = 'vmlab-standby-' + [guid]::NewGuid().ToString('N').Substring(0, 6)
      $vhd = Join-Path $clones "$Name.vhdx"
      if (Test-Path -LiteralPath $vhd) {
        $vhd = Join-Path $clones "$Name-$([guid]::NewGuid().ToString('N').Substring(0, 6)).vhdx"
      }
      $createdVhd = $false
      $published = $false
      try {
        New-VHD -Path $vhd -ParentPath $base -Differencing | Out-Null
        $createdVhd = $true
        New-VM -Name $Name -Generation 2 -MemoryStartupBytes $memCfg.StartupBytes -VHDPath $vhd -SwitchName 'Default Switch' | Out-Null
        Set-VM -Name $Name -ProcessorCount 4 -CheckpointType Standard -AutomaticCheckpointsEnabled $false -AutomaticStopAction TurnOff -AutomaticStartAction Nothing -Notes "vmlab-standby-building;$targetImage"
        Set-VmMemoryMode $Name $memCfg
        try { Set-VMKeyProtector -VMName $Name -NewLocalKeyProtector; Enable-VMTPM -VMName $Name } catch { }
        try { Set-VMVideo -VMName $Name -HorizontalResolution 1920 -VerticalResolution 1080 -ResolutionType Single } catch { }
        Set-InternetOnly $Name
        Enable-VMIntegrationService -VMName $Name -Name 'Guest Service Interface'
        Start-VM -Name $Name
        Wait-Desktop
        if ($PSScriptRoot -and (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'vmlab-ui.exe'))) { try { $null = Ui-Exe } catch { } }
        try { Invoke-Vm -AllowRetry -ScriptBlock { Write-VolumeCache -DriveLetter C -ErrorAction SilentlyContinue } } catch { }
        Checkpoint-VM -Name $Name -SnapshotName $script:cleanCheckpoint
        Clear-VmCache $Name
        Save-VM -Name $Name
        # Re-check standby config & default image under the standby lock before publishing so concurrent --standby off
        # or 'image default' never leaves a disabled/stale standby published.
        $published = Invoke-WithStandbyLock {
          Read-Images
          $stillValid = (Test-StandbyEnabled) -and ($defaultImage -eq $targetImage) -and ((Get-ExpectedStandbyNote $targetImage $gw) -eq $expectedNote)
          $sbNow = Get-VM -Name $Name -ErrorAction SilentlyContinue
          if (-not $stillValid -or -not $sbNow) {
            if ($sbNow) { try { Remove-StandbyVmById $sbNow.Id } catch { } }
            return $false
          }
          Set-VM -VM $sbNow -Notes $expectedNote
          return $true
        }
      } catch {
        try { Remove-VmAndDisks $Name -FallbackVhd $(if ($createdVhd) { $vhd } else { '' }) -IgnoreMissing } catch { }
        throw
      }
      if (-not $published) { Done @{ ready = $false; skipped = 'config-changed' }; return }
      Done @{ ready = $true; created = $true; name = $Name }
    }
    'standby-prune' {
      Remove-StandbyVms $Image -BuildingOnly:($BuildingOnly -eq 'true')
      if (Get-Command Remove-AbandonedCreatingVms -ErrorAction SilentlyContinue) {
        Remove-AbandonedCreatingVms -ImageFilter $Image
      }
      Done @{}
    }
    'reset' {
      $preNics = @(Get-VMNetworkAdapter -VMName $Name -ErrorAction Stop | Where-Object { $_ })
      $hadNic = $preNics.Count -gt 0
      $wasConnected = @($preNics | Where-Object { $_.SwitchName }).Count -gt 0
      $snap = Get-VMSnapshot -VMName $Name -Name $script:cleanCheckpoint -ErrorAction SilentlyContinue
      Clear-VmCache $Name
      if ($snap) {
        $resetVmId = $vm.Id
        $savedNotes = $vm.Notes
        $journal = if ($data -and (Test-Path -LiteralPath $data)) { Join-Path $data "reset-$($resetVmId.ToString('D')).notes" } else { $null }
        Progress "Resetting $Name"
        Invoke-WithStandbyLock {
          if ($journal -and $savedNotes -match '^vmlab(;|$)') {
            $fs = New-Object System.IO.FileStream($journal, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
            try {
              $bytes = [Text.Encoding]::UTF8.GetBytes($savedNotes)
              $fs.Write($bytes, 0, $bytes.Length)
              $fs.Flush($true)
            } finally { $fs.Dispose() }
          }
          try {
            Restore-VMSnapshot -VMSnapshot $snap -Confirm:$false
          } finally {
            if ($savedNotes) {
              $vAfter = Get-VM -Id $resetVmId -ErrorAction SilentlyContinue
              if ($vAfter) {
                Set-VM -VM $vAfter -Notes $savedNotes
                $vCheck = Get-VM -Id $resetVmId -ErrorAction SilentlyContinue
                if ($journal -and $vCheck -and $vCheck.Notes -eq $savedNotes) {
                  Remove-Item -LiteralPath $journal -Force -ErrorAction SilentlyContinue
                }
              }
            }
          }
        }
        $restoredState = (Get-VM -Name $Name).State.ToString()
        if ($restoredState -eq 'Off') {
          if ($hadNic) { Sync-VmNetworkState $Name $hadNic $wasConnected }
          Ensure-VmRunning $Name
        } else {
          Ensure-VmRunning $Name
          if ($hadNic) { Sync-VmNetworkState $Name $hadNic $wasConnected }
        }
        Wait-Desktop -AllowRetryStart
      } else {
        # Cold-created (or older) VM with no clean checkpoint yet: recreate its differencing disk from the same base
        # image at a fresh path, swap in place preserving Gen 2 UEFI boot order, boot, and lazily take vmlab-clean.
        $otherSnaps = @(Get-VMSnapshot -VMName $Name -ErrorAction SilentlyContinue | Where-Object { $_ })
        if ($otherSnaps.Count -gt 0) {
          throw "VM '$Name' has $($otherSnaps.Count) unexpected checkpoint(s); remove them before resetting or delete and recreate the VM"
        }
        $drives = @(Get-VMHardDiskDrive -VMName $Name)
        if ($drives.Count -gt 1) {
          throw "VM '$Name' has $($drives.Count) virtual hard drives; vmlab reset only supports single-disk VMs"
        }
        $img = Image-Of $Name
        if (-not $img -or -not $imageInfo[$img]) { throw "can't tell which image $Name was made from, so vmlab can't reset it" }
        $base = Join-Path $images $imageInfo[$img].file
        if (-not (Test-Path -LiteralPath $base)) { throw (Format-MissingImageError $img $base) }
        Progress "Resetting $Name (fresh disk from image '$img')"
        $drive = $drives[0]
        $oldFiles = @(Get-VmCloneFiles $vm)
        if ((Get-VM -Name $Name).State -ne 'Off') { Stop-VM -Name $Name -TurnOff -Force }
        $tOff = [Diagnostics.Stopwatch]::StartNew()
        while ((Get-VM -Name $Name).State -ne 'Off' -and $tOff.Elapsed.TotalSeconds -lt 30) { Start-Sleep -Milliseconds 200 }
        if ((Get-VM -Name $Name).State -ne 'Off') { throw "VM '$Name' did not turn off within 30 s" }
        $newVhd = Join-Path $clones "$Name-$([guid]::NewGuid().ToString('N').Substring(0, 6)).vhdx"
        New-VHD -Path $newVhd -ParentPath $base -Differencing | Out-Null
        try {
          if ($drive) { Set-VMHardDiskDrive -VMHardDiskDrive $drive -Path $newVhd }
          else { Add-VMHardDiskDrive -VMName $Name -Path $newVhd | Out-Null }
          $bootDrive = @(Get-VMHardDiskDrive -VMName $Name)[0]
          if ($bootDrive) { try { Set-VMFirmware -VMName $Name -FirstBootDevice $bootDrive } catch { } }
        } catch {
          Remove-Item -LiteralPath $newVhd -Force -ErrorAction SilentlyContinue
          throw
        }
        $stillUsed = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        $null = $stillUsed.Add(([IO.Path]::GetFullPath($newVhd)))
        foreach ($u in (Get-VmCloneFiles (Get-VM -Name $Name))) {
          $uf = try { [IO.Path]::GetFullPath($u) } catch { $u }
          $null = $stillUsed.Add($uf)
        }
        foreach ($f in ($oldFiles | Select-Object -Unique)) {
          if (-not $stillUsed.Contains($f)) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue }
        }
        Set-VM -Name $Name -CheckpointType Standard
        if ($hadNic) { Sync-VmNetworkState $Name $hadNic $wasConnected }
        Start-VM -Name $Name
        Wait-Desktop -AllowRetryStart
        Progress 'Snapshotting clean state'
        try { Invoke-Vm -AllowRetry -ScriptBlock { Write-VolumeCache -DriveLetter C -ErrorAction SilentlyContinue } } catch { }
        Checkpoint-VM -Name $Name -SnapshotName $script:cleanCheckpoint
      }
      Done @{}
    }
    'images' {
      $hasProvFn = [bool](Get-Command Test-ProvisioningVm -ErrorAction SilentlyContinue)
      $use = @{}; foreach ($v in Get-VM | Where-Object { (Test-UserVmlabVm $_) -or ($hasProvFn -and (Test-ProvisioningVm $_)) }) { $i = Image-Of $v.Name; if ($i) { $use[$i]++ } }
      Done @{ images = @($imageInfo.Keys | Sort-Object | ForEach-Object {
        $p = Join-Path $images $imageInfo[$_].file
        @{ name = $_; sizeGB = [math]::Round($(if (Test-Path -LiteralPath $p) { (Get-Item -LiteralPath $p).Length } else { 0 }) / 1GB, 1); vms = [int]$use[$_]; exists = (Test-Path -LiteralPath $p) }
      }) }
    }
    'image-rm' {
      # Any user's VM made from it keeps it, since the VM's disk only holds changes on top of the image.
      # Hold the standby lock across reset-journal recovery, dependency scan, standby removal, and VHDX deletion
      # so a concurrent reset or unresolved journal can never hide a user VM under standby Notes.
      if (-not $imageInfo[$Image]) { throw (Format-UnknownImageError $Image) }
      Invoke-WithStandbyLock {
        if (Get-Command Repair-InterruptedReset -ErrorAction SilentlyContinue) {
          Repair-InterruptedReset -AlreadyLocked
          if ($data -and (Test-Path -LiteralPath $data) -and @([IO.Directory]::GetFiles($data, 'reset-*.notes')).Count -gt 0) {
            throw "cannot delete image '$Image' while an interrupted VM reset is still pending recovery; try again in a moment"
          }
        }
        if (Get-Command Remove-AbandonedCreatingVms -ErrorAction SilentlyContinue) {
          Remove-AbandonedCreatingVms -ImageFilter $Image -AlreadyLocked -ThrowOnError
        }
        $usingMine = @(); $usingOthers = 0; $unknownMine = @(); $unknownOthers = 0
        $hasCreatingFn = [bool](Get-Command Test-CreatingVm -ErrorAction SilentlyContinue)
        $hasProvFn = [bool](Get-Command Test-ProvisioningVm -ErrorAction SilentlyContinue)
        foreach ($v in @(Get-VM | Where-Object { (Test-UserVmlabVm $_) -or ($hasCreatingFn -and (Test-CreatingVm $_)) -or ($hasProvFn -and (Test-ProvisioningVm $_)) })) {
          $imgOf = Image-Of $v.Name
          $canSee = (Test-Owner $v.Notes $Owner $Admin -AllowAdmin) -or ($hasProvFn -and (Test-ProvisioningVm $v) -and (Test-Owner $v.Notes $Owner $Admin -AllowAdmin -Prefix 'vmlab-provisioning'))
          if ($imgOf -eq $Image) {
            if ($canSee) { $usingMine += $v.Name } else { $usingOthers++ }
          } elseif (-not $imgOf) {
            if ($canSee) { $unknownMine += $v.Name } else { $unknownOthers++ }
          }
        }
        if ($usingMine.Count -gt 0 -and $usingOthers -gt 0) {
          throw "image '$Image' is used by $($usingMine.Count) of your VM(s) ($($usingMine -join ', ')) and $usingOthers VM(s) belonging to another user. Delete your VM(s) first:`n  vmlab rm $($usingMine -join ' ')`nAsk the other user to delete theirs (or run as an elevated administrator)."
        }
        if ($usingOthers -gt 0) {
          throw "image '$Image' is used by $usingOthers VM(s) belonging to another user. Ask them to delete their VM(s) first (or run as an elevated administrator)."
        }
        if ($usingMine.Count -gt 0) {
          throw "image '$Image' is used by $($usingMine.Count) VM(s) ($($usingMine -join ', ')). Delete them first:`n  vmlab rm $($usingMine -join ' ')"
        }
        if ($unknownMine.Count -gt 0 -or $unknownOthers -gt 0) {
          $totalUnknown = $unknownMine.Count + $unknownOthers
          $detail = if ($unknownMine.Count -gt 0) { " ($($unknownMine -join ', '))" } else { '' }
          throw "can't tell which image $totalUnknown VM(s) use$detail; refusing to delete '$Image'"
        }
        $p = Join-Path $images $imageInfo[$Image].file
        if ($ExpectMissing -eq 'true' -and (Test-Path -LiteralPath $p)) {
          throw "base image '$Image' disk file was restored on disk ($p); refusing to delete the default image"
        }
        Remove-StandbyVms $Image -ThrowOnError
        if (Test-Path -LiteralPath $p) {
          Set-ItemProperty -LiteralPath $p IsReadOnly $false
          try { Remove-Item -LiteralPath $p -Force }
          catch {
            if (Test-Path -LiteralPath $p) { try { Set-ItemProperty -LiteralPath $p IsReadOnly $true -ErrorAction SilentlyContinue } catch { } }
            throw
          }
        }
      }
      Done @{}
    }
    'image-save' {
      # A VM's disk, merged with its image, becomes a new image. The VM must have been shut down cleanly ('vmlab stop',
      # not turned off), so Windows has written everything to disk. Its guest accounts and password stay as they are.
      if (-not $NewImage) { throw 'missing image name' }
      if ($imageInfo[$NewImage]) { throw "an image named '$NewImage' already exists" }
      $src = Image-Of $Name
      if (-not $src) { throw "can't tell which image $Name was made from" }
      $dst = Join-Path $images "$NewImage.vhdx"
      $claimedByOther = @($imageInfo.Values | Where-Object { $_.file -ieq "$NewImage.vhdx" }).Count -gt 0
      if (-not $claimedByOther -and (Test-Path -LiteralPath $dst)) { throw "$dst already exists" }
      Clear-VmCache $Name
      $saveSt = (Get-VM -Name $Name).State.ToString()
      if ($saveSt -eq 'Saved') { throw "VM '$Name' is sleeping (saved state). Wake and shut it down cleanly first so Windows writes everything to disk: run 'vmlab start $Name', then 'vmlab stop $Name'" }
      if ($saveSt -ne 'Off') { throw "$Name is running. Shut it down cleanly first, so Windows has written everything to its disk: vmlab stop $Name" }
      Progress "Saving $Name as image '$NewImage' (a few minutes)"
      # Write to a unique hidden-prefix temp VHDX; the service atomically publishes it and updates config.json.
      $tmpName = ".$NewImage.$([guid]::NewGuid().ToString('N')).tmp.vhdx"
      $tmpDst = Join-Path $images $tmpName
      try {
        Convert-VHD -Path (@(Get-VMHardDiskDrive -VMName $Name)[0].Path) -DestinationPath $tmpDst -VHDType Dynamic
      } catch {
        if (Test-Path -LiteralPath $tmpDst) {
          try { Set-ItemProperty -LiteralPath $tmpDst IsReadOnly $false -ErrorAction SilentlyContinue } catch { }
          Remove-Item -LiteralPath $tmpDst -Force -ErrorAction SilentlyContinue
        }
        throw
      }
      Done @{ source = $src; stagedFile = $tmpName; sizeGB = [math]::Round((Get-Item -LiteralPath $tmpDst).Length / 1GB, 1) }
    }
    { $_ -in 'exec', 'ui', 'record-start' } {
      if (-not $JobId) { $JobId = 'job-' + [guid]::NewGuid().ToString('N').Substring(0, 8) }
      if ($Verb -eq 'record-start') {
        $recState = Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit) -ScriptBlock {
          param([string]$init)
          . ([scriptblock]::Create($init))
          Protect-VmlabTree
          if (Test-Path -LiteralPath 'C:\vmlab\cancel\record.stop') {
            Assert-NoReparsePoint 'C:\vmlab\cancel\record.stop'
            Remove-Item -LiteralPath 'C:\vmlab\cancel\record.stop' -Force -ErrorAction SilentlyContinue
          }
          if (@(Get-CimInstance Win32_Process -Filter "Name='vmlab-ui.exe'" | Where-Object CommandLine -match '__record').Count) { 'running' }
          elseif (Test-Path -LiteralPath 'C:\vmlab\rec\result.json') { 'done' }
        }
        if ($recState -eq 'running') { throw "$Name is already being recorded. Stop it first: vmlab record $Name --stop <file.mp4>" }
        if ($recState -eq 'done') { throw "a finished recording of $Name hasn't been saved yet: vmlab record $Name --stop <file.mp4>" }
      }
      Ensure-NoWinRE
      if (-not (Ensure-FastHelper -WaitSec 15)) {
        throw "$Name's desktop helper isn't running. Restart the VM (vmlab stop $Name && vmlab start $Name) or reset it (vmlab reset $Name)"
      }
      $reqPayload = switch ($Verb) {
        'ui'           { @{ op = 'ui'; jobId = $JobId; exe = [string](Ui-Exe); uiArgs = [string]$UiArgs; timeout = [int]$Timeout } }
        'record-start' { @{ op = 'record-start'; exe = [string](Ui-Exe); fps = [int]$Fps; maxEdge = [int]$MaxEdge; cursor = $(if ($Cursor -eq 'true') { 1 } else { 0 }); duration = [int]$Duration } }
        default        { @{ op = 'exec'; jobId = $JobId; code = [IO.File]::ReadAllText($Script); timeout = [int]$Timeout } }
      }
      $reqJson = $reqPayload | ConvertTo-Json -Compress
      $pipeReadMs = if ($Verb -eq 'record-start') { 30000 } else { ([int]$Timeout + 30) * 1000 }
      $r = $null
      for ($pipeAttempt = 0; $pipeAttempt -lt 2; $pipeAttempt++) {
        $r = Invoke-Vm -ArgumentList @($script:GuestClientInit, $reqJson, $pipeReadMs) -ScriptBlock {
          param([string]$init, [string]$payloadJson, [int]$readMs)
          . ([scriptblock]::Create($init))
          $resp = Invoke-VerifiedPipe $payloadJson 5000 $readMs
          if ($resp.ok) {
            $d = $resp.data
            return @{ exit = "$($d['exit'])"; stdout = "$($d['stdout'])"; stderr = "$($d['stderr'])" }
          }
          return @{ dead = $true; connectFailed = [bool]$resp.connectFailed; err = "$($resp.err)" }
        }
        # Only recover and retry if we failed BEFORE sending the payload (e.g. helper died between commands); never replay!
        if ($r.dead -and $r.connectFailed -and $pipeAttempt -eq 0) {
          $helperReady.Remove($Name)
          if (Ensure-FastHelper -WaitSec 15) { continue }
        }
        break
      }
      if ($r.dead) {
        $helperReady.Remove($Name)
        throw "$Name's desktop helper isn't running ($($r.err)). Restart the VM (vmlab stop $Name && vmlab start $Name) or reset it (vmlab reset $Name)"
      }
      $hostExit = if ("$($r.exit)" -ceq '') { 'no result (VM busy?)' } else { Normalize-GuestExit $r.exit }
      if ($Verb -eq 'record-start') {
        if ($hostExit -cne '0') { throw $(if ("$($r.stderr)".Trim()) { "$($r.stderr)".Trim() } else { "the recording didn't start ($hostExit)" }) }
        Done @{}
      } else {
        Done @{ exit = $hostExit; stdout = "$($r.stdout)"; stderr = "$($r.stderr)" }
      }
    }
    'record-stop' {
      $res = Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit) -ScriptBlock {
        param([string]$init)
        . ([scriptblock]::Create($init))
        Protect-VmlabTree
        $d = 'C:\vmlab\rec'
        $stopFile = 'C:\vmlab\cancel\record.stop'
        $resultFile = "$d\result.json"
        $running = @(Get-CimInstance Win32_Process -Filter "Name='vmlab-ui.exe'" | Where-Object CommandLine -match '__record').Count
        if (-not $running -and -not (Test-Path -LiteralPath $resultFile)) { return @{ status = 'none' } }
        if ($running) {
          Assert-NoReparsePoint $stopFile
          Set-Content -LiteralPath $stopFile -Value '1' -Encoding ASCII
        }
        $t0 = Get-Date
        while (-not (Test-Path -LiteralPath $resultFile) -and ((Get-Date) - $t0).TotalSeconds -lt 120) { Start-Sleep -Milliseconds 200 }
        if (Test-Path -LiteralPath $resultFile) {
          $raw = [VmlabAdminNet]::ReadTextBoundedNoReparse($resultFile, 65536)
          @{ status = 'ok'; raw = $raw; recordingId = (Get-RecordingToken $raw) }
        } else { @{ status = 'timeout' } }
      }
      if ($res.status -eq 'none') { throw "$Name isn't being recorded. Start a recording first: vmlab record $Name --start" }
      if ($res.status -eq 'timeout') { throw "the recorder in $Name didn't finish within 2 minutes" }
      $recordingId = "$($res.recordingId)"
      $rec = $res.raw | ConvertFrom-Json
      if (-not $rec.ok) {
        try {
          Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit, $recordingId) -ScriptBlock {
            param([string]$init, [string]$expectedId)
            . ([scriptblock]::Create($init))
            Protect-VmlabTree
            $null = Clear-RecordingIfMatch $expectedId 'C:\vmlab\rec' 'C:\vmlab\cancel\record.stop'
          }
        } catch { }
        throw "the recording failed: $($rec.error)"
      }
      try {
        Pull-File 'C:\vmlab\rec\recording.mp4' $Dst -NoReparsePoint
      } catch {
        Remove-Item -LiteralPath $Dst -Force -ErrorAction SilentlyContinue
        $msg = "$($_.Exception.Message)".Trim().TrimEnd('.')
        if (-not $msg) { $msg = 'Failed to pull recording from VM' }
        $permanent = ($msg -like '*refusing to trust reparse point*') -or ($msg -like '*refusing to trust non-disk file*')
        if (-not $permanent) {
          try {
            $permanent = Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit) -ScriptBlock {
              param([string]$init)
              . ([scriptblock]::Create($init))
              -not (Test-Path -LiteralPath 'C:\vmlab\rec\recording.mp4' -PathType Leaf)
            }
          } catch { }
        }
        if ($permanent) {
          try {
            Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit, $recordingId) -ScriptBlock {
              param([string]$init, [string]$expectedId)
              . ([scriptblock]::Create($init))
              Protect-VmlabTree
              $null = Clear-RecordingIfMatch $expectedId 'C:\vmlab\rec' 'C:\vmlab\cancel\record.stop'
            }
          } catch { }
          throw $msg
        }
        throw "$msg. Recording kept in VM. Retry 'vmlab record $Name --stop <other-path>'."
      }
      $safeLong = {
        param($v)
        $n = 0L
        if ($null -ne $v -and [long]::TryParse("$v", [Globalization.NumberStyles]::Integer, [Globalization.CultureInfo]::InvariantCulture, [ref]$n) -and $n -ge 0) { $n } else { 0L }
      }
      $safeDouble = {
        param($v)
        $d = 0.0
        if ($null -ne $v -and [double]::TryParse("$v", [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$d) -and -not [double]::IsNaN($d) -and -not [double]::IsInfinity($d) -and $d -ge 0) { $d } else { 0.0 }
      }
      Done @{
        recordingId = $recordingId
        frames      = (& $safeLong $rec.frames)
        fps         = (& $safeDouble $rec.fps)
        width       = (& $safeLong $rec.width)
        height      = (& $safeLong $rec.height)
        seconds     = (& $safeDouble $rec.seconds)
        bytes       = (& $safeLong $rec.bytes)
        stopReason  = $(if ($null -ne $rec.stopReason) { "$($rec.stopReason)" } else { $null })
      }
    }
    'record-ack' {
      if (-not $RecordingId) { throw 'missing RecordingId' }
      $cleared = Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit, $RecordingId) -ScriptBlock {
        param([string]$init, [string]$expectedId)
        . ([scriptblock]::Create($init))
        Protect-VmlabTree
        Clear-RecordingIfMatch $expectedId 'C:\vmlab\rec' 'C:\vmlab\cancel\record.stop'
      }
      Done @{ cleared = [bool]$cleared }
    }
    'exec-admin' {
      # Run elevated inside an on-demand isolated powershell.exe child (full OS-process isolation: Add-Type,
      # [Console]::WriteLine, [Environment]::Exit(N), CWD C:\Windows\System32; never kills wsmprovhost or replays;
      # keeps 0 idle admin spares to avoid ~125 MB of unused elevated PowerShell processes per VM).
      if (-not $JobId) { $JobId = 'job-' + [guid]::NewGuid().ToString('N').Substring(0, 8) }
      Ensure-NoWinRE
      $r = Invoke-Vm -ArgumentList @($script:GuestClientInit, $JobId, [IO.File]::ReadAllText($Script), $Timeout, $script:workerBytes, $script:workerHash) -ScriptBlock {
        param([string]$init, [string]$id, [string]$code, [int]$timeout, [byte[]]$wBytes, [string]$wHash)
        . ([scriptblock]::Create($init))
        Protect-VmlabTree
        $worker = 'C:\vmlab\admin\job-worker.ps1'
        $curW = if (Test-Path -LiteralPath $worker) { try { (Get-FileHash -LiteralPath $worker -Algorithm SHA256).Hash.Substring(0, 16) } catch { '' } } else { '' }
        if ($wBytes -and ($script:adminWorkerVer -ne $wHash -or $curW -ne $wHash)) {
          Write-FileFlushed $worker $wBytes
          Protect-AdminFile $worker
          $script:adminWorkerVer = $wHash
        } elseif (Test-Path -LiteralPath $worker) {
          Protect-AdminFile $worker
        }
        $dir = 'C:\vmlab\admin'
        $jobScript = "$dir\$id.script.ps1"
        $pidFile = "$dir\pid-$id.txt"
        $cancelFlag = "$dir\cancel-$id.flag"
        $p = $null; $outCap = $null; $errCap = $null
        try {
          if ([IO.File]::Exists($cancelFlag)) {
            try { [IO.File]::Delete($cancelFlag) } catch { }
            return @{ exit = 'cancelled'; stdout = ''; stderr = '' }
          }
          Set-Content -LiteralPath $jobScript -Value $code -Encoding UTF8
          $psi = New-Object System.Diagnostics.ProcessStartInfo 'powershell.exe'
          $psi.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $worker + '"'
          $psi.WorkingDirectory = 'C:\Windows\System32'
          $psi.UseShellExecute = $false
          $psi.CreateNoWindow = $true
          $psi.RedirectStandardInput = $true
          $psi.RedirectStandardOutput = $true
          $psi.RedirectStandardError = $true
          $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
          $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
          $p = [System.Diagnostics.Process]::Start($psi)
          Set-Content -LiteralPath $pidFile -Value "$($p.Id)" -Encoding ASCII
          $readyTask = $p.StandardOutput.ReadLineAsync()
          if (-not $readyTask.Wait(15000) -or $readyTask.Result -ne '@ready') {
            try { & taskkill /PID $p.Id /T /F 2>$null | Out-Null } catch { }
            try { $p.Kill() } catch { }
            if ([IO.File]::Exists($cancelFlag)) {
              try { [IO.File]::Delete($cancelFlag) } catch { }
              return @{ exit = 'cancelled'; stdout = ''; stderr = '' }
            }
            throw 'admin PowerShell worker did not become ready'
          }
          if ([IO.File]::Exists($cancelFlag)) {
            try { [IO.File]::Delete($cancelFlag) } catch { }
            try { & taskkill /PID $p.Id /T /F 2>$null | Out-Null } catch { }
            try { $p.Kill() } catch { }
            return @{ exit = 'cancelled'; stdout = ''; stderr = '' }
          }
          $outCap = New-Object VmlabAdminNet+TailCapture ($p.StandardOutput, 262144)
          $errCap = New-Object VmlabAdminNet+TailCapture ($p.StandardError, 262144)
          $p.StandardInput.WriteLine($jobScript)
          $p.StandardInput.Close()
          $sw = [Diagnostics.Stopwatch]::StartNew()
          $timedOut = $false; $cancelled = $false
          while (-not $p.WaitForExit(50)) {
            if ($sw.Elapsed.TotalSeconds -ge $timeout) { $timedOut = $true; break }
            if ([IO.File]::Exists($cancelFlag)) {
              try { [IO.File]::Delete($cancelFlag) } catch { }
              $cancelled = $true; break
            }
          }
          if ($timedOut -or $cancelled) {
            try { & taskkill /PID $p.Id /T /F 2>$null | Out-Null } catch { }
            try { $p.Kill() } catch { }
          } else {
            $p.WaitForExit()
          }
          $stdout = $outCap.Finish(1500)
          $stderr = $errCap.Finish(1500)
          $exit = if ($timedOut) { 'timeout' } elseif ($cancelled) { 'cancelled' } else { "$($p.ExitCode)" }
          @{ exit = $exit; stdout = $stdout; stderr = $stderr }
        } finally {
          if ($outCap) { $outCap.Dispose() }
          if ($errCap) { $errCap.Dispose() }
          if ($p) { try { $p.Dispose() } catch { } }
          Remove-Item -LiteralPath $jobScript, $pidFile, $cancelFlag -Force -ErrorAction SilentlyContinue
        }
      }
      Done @{ exit = (Normalize-GuestExit $r.exit); stdout = "$($r.stdout)"; stderr = "$($r.stderr)" }
    }
    'sleep' {
      Clear-VmCache $Name
      $st = Wait-VmSettled $Name 30
      if ($st -in 'Stopping', 'Saving', 'Pausing', 'Reset', 'Starting', 'Resuming', 'FastSaving', 'ForceShutdown', 'ForceReboot') {
        throw "VM '$Name' is still in state '$st' after 30 s; try again shortly"
      }
      if ($st -eq 'Saved') { Done @{ alreadySaved = $true }; return }
      if ($st -eq 'Off') { throw "VM '$Name' is off (already uses 0 MB RAM). Start it with: vmlab start $Name" }
      if ($st -notin 'Running', 'Paused') { throw "can't sleep VM '$Name' while it is in state '$st'" }
      # Save-VM writes up to the VM's assigned/configured RAM to the saved-state volume; keep the 5 GB host disk reserve.
      $vNow = Get-VM -Name $Name
      if ((Get-Command Test-VmBusy -ErrorAction SilentlyContinue) -and (Test-VmBusy $vNow)) {
        throw "VM '$Name' is still busy with a Hyper-V operation after 30 s; try again shortly"
      }
      $saveDir = if ($vNow.PSObject.Properties['Path'] -and $vNow.Path -and [IO.Path]::IsPathRooted($vNow.Path)) { $vNow.Path } else { $clones }
      $memBytes = Get-VmSaveMemoryBytes $vNow
      $needGB = [int][math]::Ceiling($memBytes / 1GB) + 5
      $freeDiskGB = Get-FreeDiskGB $saveDir
      if ($freeDiskGB -lt $needGB) {
        throw ('not enough free disk space to sleep {0} ({1:N1} GB free, {2} GB needed to save memory while keeping 5 GB free). Shut it down instead (vmlab stop {0}) or delete VMs (vmlab rm).' -f $Name, $freeDiskGB, $needGB)
      }
      Progress "Saving $Name to disk"
      Save-VM -Name $Name -ErrorAction Stop
      Done @{ alreadySaved = $false }
    }
    'stop' {
      Clear-VmCache $Name
      $st = Wait-VmSettled $Name 30
      if ($st -eq 'Saved') { throw "VM '$Name' is sleeping (saved state). Wake it first to shut down cleanly: run 'vmlab start $Name', then 'vmlab stop $Name'" }
      if ($st -ne 'Off') { Progress "Shutting down $Name"; Stop-VM -Name $Name -Force }
      Done @{}
    }
    'console' {
      $st = (Get-VM -Name $Name).State.ToString()
      if ($st -in 'Starting', 'Resuming') { Wait-Desktop }
      elseif ($st -eq 'Stopping') {
        $t = [Diagnostics.Stopwatch]::StartNew()
        while ($t.Elapsed.TotalSeconds -lt 15 -and (Get-VM -Name $Name).State.ToString() -eq 'Stopping') { Start-Sleep -Milliseconds 200 }
      }
      $null = Assert-VmRunning $Name
      $liveVm = Get-VM -Name $Name
      if ($Enhanced -eq 'true') {
        $vmHost = Get-VMHost -ErrorAction Stop
        if (-not $vmHost.EnableEnhancedSessionMode) {
          throw "Hyper-V Enhanced Session Mode is disabled on this PC. Enable it from an Administrator PowerShell terminal and try again:`n  Set-VMHost -EnableEnhancedSessionMode `$true"
        }
        $img = Image-Of $Name
        if (-not $img -or -not $imageInfo.ContainsKey($img)) {
          throw "can't tell which image $Name was made from"
        }
        $adminUser = Admin-User $imageInfo[$img]
        $isLegacy = ($adminUser -ieq 'vmlab')
        $sessionPassword = if (-not $isLegacy) { New-VmlabSessionPassword } else { $null }
        Invoke-Vm -AllowRetry -ArgumentList @($sessionPassword, $isLegacy, $Name) -ScriptBlock {
          param([string]$pw, [bool]$legacy, [string]$vmName = '<vm>')
          $ErrorActionPreference = 'Stop'

          # 1. Verify TermService is installed before mutating guest registry/groups/credentials.
          $ts = Get-Service -Name 'TermService' -ErrorAction SilentlyContinue
          if (-not $ts) { throw 'Remote Desktop Services (TermService) is not installed in this VM; Enhanced Session Mode is unavailable.' }

          # 2. Enforce fDenyTSConnections = 1 and enable audio playback (fDisableCam = 0) and microphone capture
          #    (fDisableAudioCapture = 0) BEFORE starting TermService so TCP 3389 stays closed even on custom images.
          $tsKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
          if (Test-Path -LiteralPath $tsKey) {
            Set-ItemProperty -LiteralPath $tsKey -Name 'fDenyTSConnections' -Type DWord -Value 1
          }
          $rdpTcp = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp'
          if (Test-Path -LiteralPath $rdpTcp) {
            Set-ItemProperty -LiteralPath $rdpTcp -Name 'fDisableCam' -Type DWord -Value 0
            Set-ItemProperty -LiteralPath $rdpTcp -Name 'fDisableAudioCapture' -Type DWord -Value 0
          }
          $tsPolicy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
          if (Test-Path -LiteralPath $tsPolicy) {
            $pol = Get-ItemProperty -LiteralPath $tsPolicy -ErrorAction SilentlyContinue
            foreach ($prop in 'fDisableCam', 'fDisableAudioCapture') {
              if ($pol -and $pol.PSObject.Properties[$prop] -and $pol.$prop -ne 0) {
                Set-ItemProperty -LiteralPath $tsPolicy -Name $prop -Type DWord -Value 0
              }
            }
          }

          # 3. Ensure TermService, vmicrdv (when present), and Windows audio services are enabled and running.
          if ($ts.StartType -eq 'Disabled') { Set-Service -Name 'TermService' -StartupType Manual -ErrorAction Stop }
          if ($ts.Status -ne 'Running') { Start-Service -Name 'TermService' -ErrorAction Stop }

          $rdv = Get-Service -Name 'vmicrdv' -ErrorAction SilentlyContinue
          if ($rdv) {
            if ($rdv.StartType -eq 'Disabled') { Set-Service -Name 'vmicrdv' -StartupType Manual -ErrorAction Stop }
            if ($rdv.Status -ne 'Running') { Start-Service -Name 'vmicrdv' -ErrorAction Stop }
          }

          foreach ($audioSvc in 'AudioEndpointBuilder', 'Audiosrv') {
            $as = Get-Service -Name $audioSvc -ErrorAction SilentlyContinue
            if ($as) {
              if ($as.StartType -eq 'Disabled') { Set-Service -Name $audioSvc -StartupType Automatic -ErrorAction SilentlyContinue }
              if ($as.Status -ne 'Running') { Start-Service -Name $audioSvc -ErrorAction SilentlyContinue }
            }
          }

          # 4. Grant the Standard User 'vmlab' Remote Desktop access by SID (S-1-5-32-555, locale-independent).
          #    Add directly and treat MemberExists as success to avoid PS 5.1 Get-LocalGroupMember failures on unresolved SIDs.
          $rduSid = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-555'
          $vmlabSid = (Get-LocalUser -Name 'vmlab' -ErrorAction Stop).SID
          try {
            Add-LocalGroupMember -SID $rduSid -Member $vmlabSid.Value -ErrorAction Stop
          } catch {
            if ($_.FullyQualifiedErrorId -notlike 'MemberExists*' -and $_.Exception.GetType().Name -ne 'MemberExistsException') { throw }
          }

          # 5. On modern two-account images, compile VmlabLsa BEFORE rotating 'vmlab' password and syncing LSA DefaultPassword.
          if (-not $legacy -and $pw) {
            if (-not ('VmlabLsa' -as [type])) {
              Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class VmlabLsa {
    [StructLayout(LayoutKind.Sequential)]
    struct LSA_UNICODE_STRING {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct LSA_OBJECT_ATTRIBUTES {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern uint LsaOpenPolicy(IntPtr SystemName, ref LSA_OBJECT_ATTRIBUTES ObjectAttributes, uint DesiredAccess, out IntPtr PolicyHandle);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern uint LsaStorePrivateData(IntPtr PolicyHandle, ref LSA_UNICODE_STRING KeyName, ref LSA_UNICODE_STRING PrivateData);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern uint LsaClose(IntPtr ObjectHandle);
    [DllImport("advapi32.dll")]
    static extern uint LsaNtStatusToWinError(uint status);

    static LSA_UNICODE_STRING MakeString(string s) {
        var u = new LSA_UNICODE_STRING();
        u.Buffer = Marshal.StringToHGlobalUni(s);
        u.Length = (ushort)(s.Length * 2);
        u.MaximumLength = (ushort)((s.Length + 1) * 2);
        return u;
    }

    static void ZeroAndFree(LSA_UNICODE_STRING u) {
        if (u.Buffer == IntPtr.Zero) return;
        for (int i = 0; i < u.MaximumLength; i++) Marshal.WriteByte(u.Buffer, i, 0);
        Marshal.FreeHGlobal(u.Buffer);
    }

    public static void SetDefaultPassword(string password) {
        var oa = new LSA_OBJECT_ATTRIBUTES { Length = Marshal.SizeOf(typeof(LSA_OBJECT_ATTRIBUTES)) };
        IntPtr hPolicy;
        uint st = LsaOpenPolicy(IntPtr.Zero, ref oa, 0x00000020u, out hPolicy);
        if (st != 0) throw new System.ComponentModel.Win32Exception((int)LsaNtStatusToWinError(st), "LsaOpenPolicy failed");
        var key = MakeString("DefaultPassword");
        var val = MakeString(password);
        try {
            st = LsaStorePrivateData(hPolicy, ref key, ref val);
            if (st != 0) throw new System.ComponentModel.Win32Exception((int)LsaNtStatusToWinError(st), "LsaStorePrivateData failed");
        } finally {
            ZeroAndFree(val);
            Marshal.FreeHGlobal(key.Buffer);
            LsaClose(hPolicy);
        }
    }
}
"@
            }
            Set-LocalUser -Name 'vmlab' -Password (ConvertTo-SecureString $pw -AsPlainText -Force) -ErrorAction Stop
            try {
              [VmlabLsa]::SetDefaultPassword($pw)
            } catch {
              throw "Updated the 'vmlab' password, but failed to sync AutoAdminLogon (LSA DefaultPassword): $($_.Exception.Message). Re-run 'vmlab open $vmName --enhanced' or reset the VM with 'vmlab reset $vmName'."
            }
            Remove-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name 'DefaultPassword' -ErrorAction SilentlyContinue
          }
        }
        $out = @{ enhanced = $true; user = 'vmlab'; vmId = "$($liveVm.Id.ToString('D'))" }
        if ($sessionPassword) { $out.password = $sessionPassword }
        if ($isLegacy) { $out.legacyImage = $true }
        Done $out
      } else {
        Invoke-Vm -AllowRetry -ArgumentList @($Name) -ScriptBlock {
          param([string]$vmName = '<vm>')
          $ErrorActionPreference = 'Stop'
          # Skip WTS Add-Type and tscon recovery when both TermService and vmicrdv are already disabled and stopped.
          $ts = Get-Service -Name 'TermService' -ErrorAction SilentlyContinue
          $rdv = Get-Service -Name 'vmicrdv' -ErrorAction SilentlyContinue
          $needsConsoleCheck = ($ts -and ($ts.StartType -ne 'Disabled' -or ($ts.Status -and $ts.Status -ne 'Stopped'))) -or ($rdv -and ($rdv.StartType -ne 'Disabled' -or ($rdv.Status -and $rdv.Status -ne 'Stopped')))
          if ($needsConsoleCheck) {
            if (-not ('VmlabWts' -as [type])) {
              Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class VmlabWts {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WTS_SESSION_INFOW {
        public uint SessionId;
        public IntPtr pWinStationName;
        public int State;
    }
    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSEnumerateSessionsW(IntPtr hServer, uint Reserved, uint Version, out IntPtr ppSessionInfo, out uint pCount);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQuerySessionInformationW(IntPtr hServer, uint SessionId, int WTSInfoClass, out IntPtr ppBuffer, out uint pBytesReturned);
    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(IntPtr pMemory);
    [DllImport("kernel32.dll")]
    public static extern uint WTSGetActiveConsoleSessionId();

    public static int FindUserSession(string targetUser) {
        IntPtr pInfo;
        uint count;
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out pInfo, out count)) return -1;
        try {
            int sz = Marshal.SizeOf(typeof(WTS_SESSION_INFOW));
            for (uint i = 0; i < count; i++) {
                var si = (WTS_SESSION_INFOW)Marshal.PtrToStructure(IntPtr.Add(pInfo, (int)(i * sz)), typeof(WTS_SESSION_INFOW));
                if (si.SessionId == 0 || si.SessionId >= 65536) continue;
                IntPtr pUser; uint bytes;
                if (WTSQuerySessionInformationW(IntPtr.Zero, si.SessionId, 5, out pUser, out bytes) && pUser != IntPtr.Zero) {
                    try {
                        string user = Marshal.PtrToStringUni(pUser) ?? "";
                        if (string.Equals(user, targetUser, StringComparison.OrdinalIgnoreCase))
                            return (int)si.SessionId;
                    } finally { WTSFreeMemory(pUser); }
                }
            }
        } finally { WTSFreeMemory(pInfo); }
        return -1;
    }
}
"@
            }
            $vmlabSid = [VmlabWts]::FindUserSession('vmlab')
            $consoleSid = [VmlabWts]::WTSGetActiveConsoleSessionId()
            if ($vmlabSid -gt 0 -and $vmlabSid -ne $consoleSid) {
              $tsKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
              if (Test-Path -LiteralPath $tsKey) {
                Set-ItemProperty -LiteralPath $tsKey -Name 'fDenyTSConnections' -Type DWord -Value 1
              }
              if ($ts -and $ts.Status -ne 'Running') {
                if ($ts.StartType -eq 'Disabled') { Set-Service -Name 'TermService' -StartupType Manual -ErrorAction Stop }
                Start-Service -Name 'TermService' -ErrorAction Stop
              }
              $taskName = 'vmlab-tscon-recover'
              $act = New-ScheduledTaskAction -Execute 'C:\Windows\System32\tscon.exe' -Argument "$vmlabSid /dest:console"
              $pri = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
              Register-ScheduledTask -TaskName $taskName -Action $act -Principal $pri -Force | Out-Null
              try {
                Start-ScheduledTask -TaskName $taskName
                $sw = [Diagnostics.Stopwatch]::StartNew()
                while ($sw.Elapsed.TotalSeconds -lt 10) {
                  if ([VmlabWts]::WTSGetActiveConsoleSessionId() -eq $vmlabSid) { break }
                  Start-Sleep -Milliseconds 150
                }
              } finally {
                Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
              }
              if ([VmlabWts]::WTSGetActiveConsoleSessionId() -ne $vmlabSid) {
                throw "Failed to reconnect the 'vmlab' desktop session ($vmlabSid) to the local console. Retry 'vmlab open $vmName' or reset the VM with 'vmlab reset $vmName'."
              }
            }
          }

          # Remove 'vmlab' from Remote Desktop Users (S-1-5-32-555) so Basic Session and image-save stay clean.
          $vmlabLocalUser = Get-LocalUser -Name 'vmlab' -ErrorAction SilentlyContinue
          if ($vmlabLocalUser -and $vmlabLocalUser.SID) {
            $rduSid = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-555'
            try {
              Remove-LocalGroupMember -SID $rduSid -Member $vmlabLocalUser.SID.Value -ErrorAction Stop
            } catch {
              if ($_.FullyQualifiedErrorId -notlike 'MemberNotFound*' -and $_.Exception.GetType().Name -ne 'MemberNotFoundException') { throw }
            }
          }

          foreach ($svc in 'TermService', 'vmicrdv') {
            $s = Get-Service -Name $svc -ErrorAction SilentlyContinue
            if ($s -and $s.StartType -ne 'Disabled') {
              Set-Service -Name $svc -StartupType Disabled -ErrorAction SilentlyContinue
              Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
            }
          }
        }
        Done @{}
      }
    }
    'start' {
      Clear-VmCache $Name
      $wasSaved = $vm.State.ToString() -in 'Saved', 'Saving'
      Ensure-VmRunning $Name
      Wait-Desktop -AllowRetryStart -Resuming:$wasSaved
      Done @{ resumed = $wasSaved }
    }
    'net' {
      if ($NetState -and $NetState -notin 'on', 'off') {
        throw "invalid network state '$NetState' (expected 'on' or 'off')"
      }
      $nics = @(Get-VMNetworkAdapter -VMName $Name -ErrorAction Stop | Where-Object { $_ })
      $nic = $nics | Select-Object -First 1
      if (-not $NetState) {
        $connected = @($nics | Where-Object { $_.SwitchName }).Count -gt 0
        Done @{ name = $Name; state = $(if ($connected) { 'on' } else { 'off' }) }
        return
      }
      if ($NetState -eq 'off') {
        $connectedNics = @($nics | Where-Object { $_.SwitchName })
        if ($connectedNics.Count -eq 0) {
          Done @{ name = $Name; state = 'off' }
          return
        }
      }
      if ($NetState -eq 'on' -and -not $nic) {
        throw "$Name was created with --offline and has no network adapter. Create a standard VM with 'vmlab new' and use 'vmlab net <vm> off' if you want to toggle networking."
      }
      $st = if (Get-Command Wait-VmSettled -ErrorAction SilentlyContinue) { Wait-VmSettled $Name 30 } else { $vm.State.ToString() }
      if ($st -eq 'Saved') {
        throw "can't change network while VM '$Name' is sleeping (saved state). Wake it first with 'vmlab start $Name'."
      }
      if ($st -notin 'Running', 'Off', 'Paused') {
        throw "can't change network while VM '$Name' is in state '$st'"
      }
      if ($NetState -eq 'off') {
        foreach ($n in $connectedNics) {
          Disconnect-VMNetworkAdapter -VMNetworkAdapter $n -ErrorAction Stop
        }
        Done @{ name = $Name; state = 'off' }
        return
      }
      # If the single primary adapter is already on Default Switch with intact internet-only ACLs,
      # return idempotently without stripping live ACLs.
      if ($nics.Count -eq 1 -and $nic.SwitchName -eq 'Default Switch' -and (Test-InternetOnly $Name $nic)) {
        Done @{ name = $Name; state = 'on' }
        return
      }
      try {
        # Never mutate ACLs on a connected port: disconnect every adapter first, apply ACLs offline, then connect.
        foreach ($n in $nics) {
          if ($n.SwitchName) {
            Disconnect-VMNetworkAdapter -VMNetworkAdapter $n -ErrorAction Stop
          }
        }
        Set-InternetOnly $Name
        Connect-VMNetworkAdapter -VMNetworkAdapter $nic -SwitchName 'Default Switch' -ErrorAction Stop
      } catch {
        foreach ($n in $nics) {
          try { Disconnect-VMNetworkAdapter -VMNetworkAdapter $n -ErrorAction SilentlyContinue } catch { }
        }
        throw
      }
      Done @{ name = $Name; state = 'on' }
    }
    'cancel' {
      # The caller went away (Ctrl+C): cancel ONLY this specific job's process tree, never touching recordings or other jobs.
      # Desktop jobs are terminated as non-elevated 'vmlab' by guest-helper.ps1 via read-only C:\vmlab\cancel\cancel-$jid.flag
      # (never trusting a desktop-writable PID file); elevated --admin job PIDs live only in admin-only C:\vmlab\admin\.
      Invoke-Command -VMName $Name -Credential (Cred $Name) -ArgumentList @($script:GuestClientInit, $JobId, $JobKind) -ScriptBlock {
        param([string]$init, [string]$jid, [string]$kind)
        . ([scriptblock]::Create($init))
        Protect-VmlabTree
        $cutoff = (Get-Date).AddSeconds(-30)
        Get-ChildItem -LiteralPath 'C:\vmlab\cancel' -Filter 'cancel-*.flag' -ErrorAction SilentlyContinue |
          Where-Object { $_.LastWriteTime -lt $cutoff } |
          Remove-Item -Force -ErrorAction SilentlyContinue
        if ($jid) {
          if ($kind -ne 'admin') {
            $deskFlag = "C:\vmlab\cancel\cancel-$jid.flag"
            Assert-NoReparsePoint $deskFlag
            Set-Content -LiteralPath $deskFlag -Value '1' -Encoding ASCII
          }
          if ($kind -ne 'desktop') {
            $adminFlag = "C:\vmlab\admin\cancel-$jid.flag"
            Assert-NoReparsePoint $adminFlag
            Set-Content -LiteralPath $adminFlag -Value '1' -Encoding ASCII
            $adminPidFile = "C:\vmlab\admin\pid-$jid.txt"
            if (Test-Path -LiteralPath $adminPidFile) {
              $pidText = (Get-Content -LiteralPath $adminPidFile -Raw -ErrorAction SilentlyContinue)
              if ($pidText -and $pidText.Trim() -match '^\d+$') {
                try { & taskkill /PID ([int]$pidText.Trim()) /T /F 2>$null | Out-Null } catch { }
              }
              Remove-Item -LiteralPath $adminPidFile, $adminFlag, "C:\vmlab\admin\$jid.script.ps1" -Force -ErrorAction SilentlyContinue
            }
          }
        }
      }
      Done @{}
    }
    'cp-in' {
      $null = Assert-VmRunning $Name $vm
      Enable-Gsi
      Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit) -ScriptBlock {
        param([string]$init)
        . ([scriptblock]::Create($init))
        Protect-VmlabTree
        New-Item -ItemType Directory -Force 'C:\vmlab\admin\in' | Out-Null
      }
      if (Test-Path -LiteralPath $Src -PathType Container) {
        $zip = "$Src.zip"; $vmZip = "C:\vmlab\admin\in\$([guid]::NewGuid().ToString('N')).zip"
        [IO.Compression.ZipFile]::CreateFromDirectory($Src, $zip, [IO.Compression.CompressionLevel]::NoCompression, $false)
        Copy-VMFile -Name $Name -SourcePath $zip -DestinationPath $vmZip -FileSource Host -CreateFullPath -Force
        Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit, $vmZip, $Dst) -ScriptBlock {
          param([string]$init, $z, $d)
          . ([scriptblock]::Create($init))
          Protect-VmlabTree
          Add-Type -AssemblyName System.IO.Compression.FileSystem
          $a = $null
          try {
            Ensure-GuestDir $d
            $a = [IO.Compression.ZipFile]::OpenRead($z)
            foreach ($e in $a.Entries) {
              $t = Join-Path $d $e.FullName
              Assert-NoReparsePointInPath $t
              if (-not $e.Name) { Ensure-GuestDir $t; continue }
              Ensure-GuestDir ([IO.Path]::GetDirectoryName($t))
              $es = $e.Open()
              try {
                $fs = [VmlabAdminNet]::OpenFileNoReparse($t, $true)
                try { $es.CopyTo($fs) } finally { $fs.Dispose() }
              } finally { $es.Dispose() }
            }
          } finally {
            if ($a) { $a.Dispose() }
            Remove-Item -LiteralPath $z -Force -ErrorAction SilentlyContinue
          }
        }
      } else {
        # Stage single files into admin-only C:\vmlab\admin\in\ so SYSTEM (Copy-VMFile) never writes into user-writable paths.
        $vmTmp = "C:\vmlab\admin\in\$([guid]::NewGuid().ToString('N')).bin"
        Copy-VMFile -Name $Name -SourcePath $Src -DestinationPath $vmTmp -FileSource Host -CreateFullPath -Force
        Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit, $vmTmp, $Dst, (Split-Path $Src -Leaf)) -ScriptBlock {
          param([string]$init, $srcTmp, $d, $leaf)
          . ([scriptblock]::Create($init))
          Protect-VmlabTree
          try {
            Assert-NoReparsePointInPath $d
            $t = if (Test-Path -LiteralPath $d -PathType Container) { Join-Path $d $leaf } else { $d }
            Assert-NoReparsePointInPath $t
            Ensure-GuestDir ([IO.Path]::GetDirectoryName($t))
            $inFs = [IO.File]::OpenRead($srcTmp)
            try {
              $outFs = [VmlabAdminNet]::OpenFileNoReparse($t, $true)
              try { $inFs.CopyTo($outFs) } finally { $outFs.Dispose() }
            } finally { $inFs.Dispose() }
          } finally {
            Remove-Item -LiteralPath $srcTmp -Force -ErrorAction SilentlyContinue
          }
        }
      }
      Done @{}
    }
    'cp-out' {
      $item = Invoke-Vm -AllowRetry -ArgumentList @($script:GuestClientInit, $Src) -ScriptBlock {
        param([string]$init, $p)
        $i = Get-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
        if (-not $i) { throw "not found in the VM: $p" }
        if (-not $i.PSIsContainer) { return @{ path = $i.FullName; dir = $false } }
        if (-not $i.Parent) { throw "can't copy a whole drive out of the VM; copy a folder" }
        . ([scriptblock]::Create($init))
        Protect-VmlabTree
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $z = "C:\vmlab\admin\out-$([guid]::NewGuid().ToString('N')).zip"
        [IO.Compression.ZipFile]::CreateFromDirectory($i.FullName, $z, [IO.Compression.CompressionLevel]::Fastest, $false)
        @{ path = $z; dir = $true }
      }
      try { Pull-File $item.path $Dst -TryCompress:(-not $item.dir) }
      finally {
        if ($item.dir) { try { Invoke-Vm -AllowRetry -ArgumentList @($item.path) -ScriptBlock { param($z) Remove-Item -LiteralPath $z -Force -ErrorAction SilentlyContinue } } catch { } }
      }
      Done @{ dir = [bool]$item.dir }
    }
    'screenshot' {
      $null = Assert-VmRunning $Name $vm
      $authId = $vm.Id
      $vmGuid = $authId.ToString('D')
      Add-Type -AssemblyName System.Drawing
      $W = 1920; $H = 1080
      $bytes = $null
      for ($try = 0; $try -lt 2; $try++) {
        try {
          if (-not $script:cimSvc) {
            $script:cimSvc = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_VirtualSystemManagementService -ErrorAction Stop
          }
          if (-not $script:cimSvc) { throw "Hyper-V management service is unavailable" }
          $cached = $vssds[$Name]
          $vssd = if ($cached -is [hashtable] -and $cached.Id -eq $authId) { $cached.Vssd } else { $null }
          if (-not $vssd) {
            $sys = @(Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_ComputerSystem -Filter "Name='$vmGuid'" -ErrorAction Stop) | Select-Object -First 1
            if (-not $sys -or $sys.Name -ne $vmGuid) { throw "no VM named '$Name'" }
            $vssd = @(Get-CimAssociatedInstance -InputObject $sys -ResultClassName Msvm_VirtualSystemSettingData -ErrorAction Stop | Where-Object VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized') | Select-Object -First 1
            if (-not $vssd) { throw "could not read display settings for VM '$Name'" }
            $vssds[$Name] = @{ Id = $authId; Vssd = $vssd }
          }
          $thumb = Invoke-CimMethod -InputObject $script:cimSvc -MethodName GetVirtualSystemThumbnailImage -Arguments @{ TargetSystem = $vssd; WidthPixels = [uint16]$W; HeightPixels = [uint16]$H } -ErrorAction Stop
          $retVal = if ($null -ne $thumb -and $thumb.PSObject.Properties['ReturnValue'] -and $null -ne $thumb.ReturnValue) { [uint32]$thumb.ReturnValue } else { [uint32]0 }
          if ($retVal -ne 0) { throw "Hyper-V screenshot failed for VM '$Name' (code $retVal)" }
          if ($null -eq $thumb -or $null -eq $thumb.ImageData) { throw "VM '$Name' returned an empty screen (is it still booting?)" }
          $bytes = [byte[]]$thumb.ImageData
          if ($bytes.Length -eq 0) { throw "VM '$Name' returned an empty screen (is it still booting?)" }
          break
        } catch {
          $vssds.Remove($Name); $script:cimSvc = $null
          $liveVm = Get-VM -Id $authId -ErrorAction SilentlyContinue
          $isUserVm = if ($liveVm) { if (Get-Command Test-UserVmlabVm -ErrorAction SilentlyContinue) { Test-UserVmlabVm $liveVm } else { $liveVm.Name -notlike 'vmlab-standby-*' } } else { $false }
          if (-not $liveVm -or -not $isUserVm -or -not (Test-Owner $liveVm.Notes $Owner $Admin -AllowAdmin)) { throw "no VM named '$Name'" }
          $null = Assert-VmRunning $Name $liveVm
          $vm = $liveVm
          if ($try -eq 1) { throw }
        }
      }
      $bmp = New-Object System.Drawing.Bitmap $W, $H, ([System.Drawing.Imaging.PixelFormat]::Format16bppRgb565)
      try {
        $d = $bmp.LockBits((New-Object System.Drawing.Rectangle 0, 0, $W, $H), 'WriteOnly', $bmp.PixelFormat)
        try {
          [System.Runtime.InteropServices.Marshal]::Copy($bytes, 0, $d.Scan0, [Math]::Min($bytes.Length, $d.Stride * $H))
        } finally {
          $bmp.UnlockBits($d)
        }
        New-Item -ItemType Directory -Force (Split-Path $Dst) | Out-Null
        $bmp.Save($Dst)
      } finally {
        $bmp.Dispose()
      }
      Done @{}
    }
    'rm' {
      if ($rmByGuid) { Remove-VmAndDisks $Name -VmId $targetVmGuid -IgnoreMissing }
      elseif ($vm -and $vm.PSObject.Properties['Id'] -and $vm.Id) { Remove-VmAndDisks $Name -VmId $vm.Id }
      else { Remove-VmAndDisks $Name }
      Done @{}
    }
    'list' {
      $all = @(Get-VM)
      $hasStranded = (Get-Command Remove-StrandedStandbyClaims -ErrorAction SilentlyContinue) -and @($all | Where-Object { Test-StrandedStandbyClaim $_ }).Count -gt 0
      $hasCreating = (Get-Command Test-CreatingVm -ErrorAction SilentlyContinue) -and (Get-Command Remove-AbandonedCreatingVms -ErrorAction SilentlyContinue) -and @($all | Where-Object { Test-CreatingVm $_ }).Count -gt 0
      if ($hasStranded -or $hasCreating) {
        try {
          Invoke-WithStandbyLock -TimeoutMs 0 {
            if ($hasStranded) { Remove-StrandedStandbyClaims }
            if ($hasCreating) { Remove-AbandonedCreatingVms -AlreadyLocked }
          }
          $all = @(Get-VM)
        } catch { }
      }
      $standbyEnabled = Test-StandbyEnabled
      $standbyState = 'off'
      if ($standbyEnabled) {
        $gw = try { Get-DefaultSwitchGateway } catch { $null }
        $expectedSb = if ($gw) { Get-ExpectedStandbyNote $defaultImage $gw } else { $null }
        if ($expectedSb -and @($all | Where-Object { $_.Notes -eq $expectedSb -and $_.Name -like 'vmlab-standby-*' -and $_.State -eq 'Saved' }).Count -gt 0) {
          $standbyState = 'ready'
        } elseif (@($all | Where-Object { $_.Notes -like 'vmlab-standby-building*' -and $_.Name -like 'vmlab-standby-*' }).Count -gt 0) {
          $standbyState = 'preparing'
        } elseif (Test-StandbyBlockedByLowRam (Get-HostTotalMemoryGB) $all) {
          $standbyState = 'paused-low-ram'
        } else {
          $standbyState = 'idle'
        }
      }
      $hasProvFn = [bool](Get-Command Test-ProvisioningVm -ErrorAction SilentlyContinue)
      Done @{
        vms = @($all | Where-Object {
          $u = if (Get-Command Test-UserVmlabVm -ErrorAction SilentlyContinue) { Test-UserVmlabVm $_ } else { $_.Name -notlike 'vmlab-standby-*' }
          $isProv = $hasProvFn -and (Test-ProvisioningVm $_) -and (Test-Owner $_.Notes $Owner $Admin -Prefix 'vmlab-provisioning')
          ($u -and (Test-Owner $_.Notes $Owner $Admin)) -or $isProv
        } | ForEach-Object {
          $m = Get-VmMemoryInfo $_
          $st = if ($hasProvFn -and (Test-ProvisioningVm $_)) { 'Provisioning' } else { "$($_.State)" }
          @{ name = $_.Name; state = $st; uptime = [int]$_.Uptime.TotalMinutes; cpu = $_.ProcessorCount; memGB = $m.memGB; memAssignedMB = $m.memAssignedMB; dynamicMemory = $m.dynamicMemory; image = "$(Image-Of $_.Name)" }
        })
        standby = $standbyState
      }
    }
    default { throw "unknown verb $Verb" }
  }
} catch {
  $errObj = @{ ok = $false; error = $_.Exception.Message }
  if ($script:lastProvisionOutput) { $errObj.provisionOutput = $script:lastProvisionOutput }
  $errObj | ConvertTo-Json | Set-Content $Result -Encoding UTF8
}
}

# Load the Hyper-V module, System.Drawing and zip support now, so the first request is fast too.
$null = Get-VM -Name 'vmlab-warmup' -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.Drawing, System.IO.Compression.FileSystem
try { Repair-InterruptedReset 0 } catch { }
[Console]::Out.WriteLine('@ready')
while ($null -ne ($line = [Console]::In.ReadLine())) {
  $r = $line | ConvertFrom-Json
  $p = @{}; foreach ($k in $r.PSObject.Properties) { $p[$k.Name] = $k.Value }
  Invoke-Request @p
  [Console]::Out.WriteLine('@done')
}
