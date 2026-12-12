# Builds a vmlab base image from a Windows VHDX, ISO, or install.wim/esd. Run by the vmlab service (vmlab image add).
#   1. Get a disk: copy the VHDX, or apply an install.wim/esd (direct or from a mounted ISO) to a new VHDX.
#   2. Check the Windows architecture matches this PC (an x64 image can't boot on an Arm64 PC, and vice versa).
#   3. Add the answer file (Standard User 'vmlab' auto sign-in, admin 'vmlab-admin', never locks, the image's language,
#      this PC's time zone), the guest helper, Developer Mode, shell policy keys, and Default-profile cleanup.
#   4. Boot once (internet only) until the desktop is ready, switch the guest helper to a logon task, lock down C:\vmlab
#      ACLs, remove the answer file, disable noisy background services, add helper Defender exclusions, optionally run a
#      --provision script/WinGet config elevated, shut down, and mark the disk read-only.
# The vmlab-admin password comes in a file only administrators can read (not on the command line); it is deleted once read.
param(
  [Parameter(Mandatory)][string]$Image,
  [Parameter(Mandatory)][string]$Out,
  [Parameter(Mandatory)][string]$PasswordFile,
  [string]$Provision = '',
  [string]$ProvisionName = '',
  [string]$BuildVmName = '',
  [string]$HiveSuffix = '',
  [switch]$AllowImageBcdboot,
  [switch]$DeleteExtractedSource
)
$ErrorActionPreference = 'Stop'
$Password = (Get-Content -LiteralPath $PasswordFile -Raw).Trim(); Remove-Item -LiteralPath $PasswordFile -Force
$here = $PSScriptRoot
$hostArch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'amd64' }
function Say($m) { Write-Output ("{0:HH:mm:ss} {1}" -f (Get-Date), $m) }
function Get-WinPartition($disk) {
  $p = Get-Partition -DiskNumber $disk.Number | Where-Object Type -eq 'Basic' | Sort-Object Size -Descending | Select-Object -First 1
  if (-not $p.DriveLetter) { $p | Add-PartitionAccessPath -AssignDriveLetter; $p = Get-Partition -DiskNumber $disk.Number -PartitionNumber $p.PartitionNumber }
  $p
}
function Get-PeArch($file) {
  $b = [IO.File]::ReadAllBytes($file); $pe = [BitConverter]::ToInt32($b, 0x3C)
  switch ([BitConverter]::ToUInt16($b, $pe + 4)) { 0xAA64 { 'arm64' } 0x8664 { 'amd64' } default { 'other' } }
}
function Invoke-RegUnload([string]$Key, [int]$Attempts = 10, [switch]$ThrowOnFailure, [string]$RegExe = (Join-Path $env:SystemRoot 'System32\reg.exe')) {
  $prev = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try {
    $out = $null
    for ($i = 0; $i -lt $Attempts; $i++) {
      if ($i -gt 0) { [gc]::Collect(); [gc]::WaitForPendingFinalizers(); Start-Sleep 1 }
      $out = & $RegExe unload $Key 2>&1
      if ($LASTEXITCODE -eq 0) { return $true }
    }
    if ($ThrowOnFailure) { throw "reg unload $Key failed after $Attempts attempts ($LASTEXITCODE): $out" }
    return $false
  } finally { $ErrorActionPreference = $prev }
}
function Set-OfflineGuestPolicies([string]$SoftwareKey = 'HKLM\VMLAB_IMG', [string]$RegExe = (Join-Path $env:SystemRoot 'System32\reg.exe')) {
  $policies = @(
    @{ SubKey = 'Policies\Microsoft\Dsh'; Name = 'AllowNewsAndInterests'; Value = 0 }
    @{ SubKey = 'Policies\Microsoft\Windows\GameDVR'; Name = 'AllowGameDVR'; Value = 0 }
    @{ SubKey = 'Policies\Microsoft\Windows\Windows Search'; Name = 'DisableWebSearch'; Value = 1 }
    @{ SubKey = 'Policies\Microsoft\Windows\Windows Search'; Name = 'ConnectedSearchUseWeb'; Value = 0 }
  )
  foreach ($p in $policies) {
    try { & $RegExe add "$SoftwareKey\$($p.SubKey)" /v $p.Name /t REG_DWORD /d $p.Value /f 2>$null | Out-Null } catch { }
  }
}
function Remove-OfflineDefaultOneDrive([string]$WinRoot, [string]$LoadedKey = '', [string]$RegExe = (Join-Path $env:SystemRoot 'System32\reg.exe')) {
  if ($LoadedKey) {
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
      foreach ($val in 'OneDriveSetup', 'OneDrive') {
        try { & $RegExe delete "$LoadedKey\Software\Microsoft\Windows\CurrentVersion\Run" /v $val /f 2>$null | Out-Null } catch { }
      }
    } finally { $ErrorActionPreference = $prev }
    return
  }
  $defaultHive = [IO.Path]::Combine($WinRoot, 'Users\Default\NTUSER.DAT')
  try {
    if (Test-Path -LiteralPath $defaultHive) {
      $loaded = $false
      try {
        & $RegExe load HKU\VMLAB_DEF $defaultHive 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) {
          $loaded = $true
          foreach ($val in 'OneDriveSetup', 'OneDrive') {
            try { & $RegExe delete 'HKU\VMLAB_DEF\Software\Microsoft\Windows\CurrentVersion\Run' /v $val /f 2>$null | Out-Null } catch { }
          }
        }
      } catch { } finally {
        if ($loaded) { $null = Invoke-RegUnload 'HKU\VMLAB_DEF' -RegExe $RegExe }
      }
    }
  } catch { }
}
function New-RandomPassword {
  $b = New-Object byte[] 12
  $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
  try { $rng.GetBytes($b) } finally { $rng.Dispose() }
  'Vm!' + [BitConverter]::ToString($b).Replace('-', '')
}
function New-Unattend([string]$Template, [string]$AdminPassword, [string]$UserPassword, [string]$Arch, [string]$TimeZone, [string]$Lang) {
  $x = { param($s) [Security.SecurityElement]::Escape($s) }
  $Template.Replace('__ADMIN_PASSWORD__', (& $x $AdminPassword)).Replace('__USER_PASSWORD__', (& $x $UserPassword)).Replace('__ARCH__', $Arch).Replace('__TIMEZONE__', (& $x $TimeZone)).Replace('__LANG__', (& $x $Lang))
}
function Invoke-NativeChecked([string]$Exe, [string[]]$ArgList) {
  $prev = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try { $out = & $Exe @ArgList 2>&1; $code = $LASTEXITCODE } finally { $ErrorActionPreference = $prev }
  if ($code -ne 0) { throw "$Exe $($ArgList -join ' ') failed ($code): $out" }
}
function Remove-UnattendFiles([string[]]$Paths = @(
  'C:\Windows\Panther\unattend.xml',
  'C:\Windows\Panther\Unattend\unattend.xml',
  'C:\Windows\System32\Sysprep\unattend.xml',
  'C:\Windows\System32\Sysprep\Panther\unattend.xml'
)) {
  foreach ($up in $Paths) {
    if (-not (Test-Path -LiteralPath $up)) { continue }
    $removed = $false
    for ($try = 0; $try -lt 5 -and -not $removed; $try++) {
      try {
        Remove-Item -LiteralPath $up -Force -ErrorAction Stop
        $removed = -not (Test-Path -LiteralPath $up)
      } catch {
        if ($try -eq 4) { throw "Failed to remove answer file ${up}: $($_.Exception.Message)" }
        Start-Sleep -Milliseconds 500
      }
    }
    if (Test-Path -LiteralPath $up) { throw "Answer file still present after deletion: $up" }
  }
}
function Resolve-ProvisionFile([string]$Path) {
  if ([string]::IsNullOrWhiteSpace($Path)) { throw 'Provision path cannot be empty.' }
  if ($Path.StartsWith('\\') -or $Path.StartsWith('//')) {
    throw "Provision path must be a local file path (UNC and device paths are not supported): $Path"
  }
  $trimmed = $Path.TrimEnd('\', '/')
  if ($trimmed.Length -gt 2 -and $trimmed.IndexOf(':', 2) -ge 0) {
    throw "Invalid provision file name: $Path"
  }
  $leaf = [IO.Path]::GetFileName($trimmed)
  if (-not $leaf -or $leaf.Contains(':')) { throw "Invalid provision file name: $Path" }
  $ext = $null
  foreach ($candidate in '.dsc.yaml', '.ps1', '.winget', '.yaml') {
    if ($leaf.Length -gt $candidate.Length -and $leaf.EndsWith($candidate, [StringComparison]::OrdinalIgnoreCase)) {
      $ext = $candidate
      break
    }
  }
  if (-not $ext) {
    throw "Unsupported provision file type '$leaf': use .ps1, .dsc.yaml, .winget, or .yaml."
  }
  $full = [IO.Path]::GetFullPath($Path)
  if ($full -notmatch '^[A-Za-z]:\\') {
    throw "Provision path must be a local file path: $Path"
  }
  if ($full.TrimEnd('\', '/').Length -ne $full.Length) {
    throw "Provision path must be a file, not a directory: $Path"
  }
  $attr = $null
  try { $attr = [IO.File]::GetAttributes($full) }
  catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
    throw "Provision file not found: $Path"
  }
  if (($attr -band [IO.FileAttributes]::Directory) -ne 0) {
    throw "Provision path must be a file, not a directory: $Path"
  }
  [pscustomobject]@{
    Path      = $full
    Extension = $ext
    Kind      = if ($ext -eq '.ps1') { 'ps1' } else { 'winget' }
  }
}
function Resolve-WingetExe {
  $cmd = Get-Command winget.exe -ErrorAction SilentlyContinue
  if ($cmd) { return $(if ($cmd.Source) { $cmd.Source } else { $cmd.Name }) }
  $alias = if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\winget.exe' } else { $null }
  if ($alias -and (Test-Path -LiteralPath $alias -PathType Leaf)) { return $alias }
  # vmlab-admin connects over PowerShell Direct without an interactive logon, so App Installer may be present
  # machine-wide without yet being registered for vmlab-admin's profile.
  $pkg = $null
  try {
    $pkg = Get-AppxPackage -AllUsers -Name 'Microsoft.DesktopAppInstaller' -ErrorAction SilentlyContinue |
      Sort-Object { try { [version]$_.Version } catch { [version]'0.0.0.0' } } -Descending |
      Select-Object -First 1
  } catch { }
  if ($pkg) {
    try {
      if ($pkg.PackageFamilyName) {
        Add-AppxPackage -RegisterByFamilyName -MainPackage $pkg.PackageFamilyName -ErrorAction SilentlyContinue
      } elseif ($pkg.InstallLocation) {
        $manifest = Join-Path $pkg.InstallLocation 'AppxManifest.xml'
        if (Test-Path -LiteralPath $manifest -PathType Leaf) {
          Add-AppxPackage -Register $manifest -DisableDevelopmentMode -ErrorAction SilentlyContinue
        }
      }
    } catch { }
    $cmd = Get-Command winget.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $(if ($cmd.Source) { $cmd.Source } else { $cmd.Name }) }
    if ($alias -and (Test-Path -LiteralPath $alias -PathType Leaf)) { return $alias }
    if ($pkg.InstallLocation) {
      $direct = Join-Path $pkg.InstallLocation 'winget.exe'
      if (Test-Path -LiteralPath $direct -PathType Leaf) { return $direct }
    }
  }
  return $null
}
function Invoke-GuestProvision {
  param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory)][ValidateSet('ps1', 'winget')][string]$Kind
  )
  $ErrorActionPreference = 'Stop'
  try {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
      throw "Staged provision file not found in VM: $Path"
    }
    if ($Kind -eq 'ps1') {
      $prevEap = $ErrorActionPreference
      $ErrorActionPreference = 'Continue'
      try {
        $global:LASTEXITCODE = 0
        & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $Path 2>&1 | ForEach-Object { "$_" }
        $code = $global:LASTEXITCODE
      } finally { $ErrorActionPreference = $prevEap }
      if ($code -ne 0) {
        throw "Provisioning script failed with exit code $code."
      }
    } else {
      $wingetExe = Resolve-WingetExe
      if (-not $wingetExe) {
        throw 'winget.exe is not installed or not available on this Windows image (for example, Windows LTSC or an offline image without App Installer). Use a .ps1 provisioning script or an image with winget installed.'
      }
      $prevEap = $ErrorActionPreference
      $ErrorActionPreference = 'Continue'
      try {
        $global:LASTEXITCODE = 0
        & $wingetExe configure -f $Path --accept-configuration-agreements --disable-interactivity 2>&1 | ForEach-Object { "$_" }
        $code = $global:LASTEXITCODE
      } finally { $ErrorActionPreference = $prevEap }
      if ($code -ne 0) {
        throw "winget configure failed with exit code $code."
      }
    }
  } finally {
    if (Test-Path -LiteralPath $Path) {
      Remove-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    }
  }
  if (Test-Path -LiteralPath $Path) {
    throw "Failed to remove staged provision file: $Path"
  }
}
function Invoke-BuildVmProvision([string]$VmName, [pscredential]$Credential, $ProvisionInfo, [string]$DisplayName = '', [string]$GuestAdminDir = 'C:\vmlab\admin') {
  $label = if ($DisplayName) { $DisplayName } else { Split-Path $ProvisionInfo.Path -Leaf }
  $guestProvision = Join-Path $GuestAdminDir "provision$($ProvisionInfo.Extension)"
  $bytes = [IO.File]::ReadAllBytes($ProvisionInfo.Path)
  Say "Provisioning image with $label"
  Invoke-Command -VMName $VmName -Credential $Credential -ErrorAction Stop -ArgumentList @([string]${function:Resolve-WingetExe}, [string]${function:Invoke-GuestProvision}, $guestProvision, $ProvisionInfo.Kind, $bytes) -ScriptBlock {
    param([string]$resolveWgBody, [string]$provisionBody, [string]$file, [string]$kind, [byte[]]$content)
    $ErrorActionPreference = 'Stop'
    . ([scriptblock]::Create("function Resolve-WingetExe { $resolveWgBody }"))
    . ([scriptblock]::Create("function Invoke-GuestProvision { $provisionBody }"))
    try {
      [IO.File]::WriteAllBytes($file, $content)
      Invoke-GuestProvision -Path $file -Kind $kind
    } finally {
      if (Test-Path -LiteralPath $file) {
        Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
      }
    }
  }
}
function Mount-IsoImage {
  param(
    [Parameter(Mandatory)][string]$ImagePath,
    [int]$MaxAttempts = 3,
    [int]$RetryDelaySeconds = 3,
    [int]$VolumeWaitSeconds = 15
  )
  $waitForDriveLetter = {
    param($diskImg, [int]$seconds)
    $maxPolls = [Math]::Max(0, $seconds * 2)
    for ($poll = 0; $poll -le $maxPolls; $poll++) {
      $vol = $null
      try { $vol = $diskImg | Get-Volume -ErrorAction SilentlyContinue } catch { }
      $letter = $vol | Where-Object { $_ -and $_.DriveLetter } | Select-Object -First 1 -ExpandProperty DriveLetter
      if ($letter) { return [string]$letter }
      if ($poll -lt $maxPolls) { Start-Sleep -Milliseconds 500 }
    }
    return $null
  }

  $preExisting = $null
  try { $preExisting = Get-DiskImage -ImagePath $ImagePath -ErrorAction SilentlyContinue } catch { }
  if ($preExisting -and $preExisting.Attached) {
    $dl = & $waitForDriveLetter $preExisting 0
    if ($dl) {
      Say "ISO is already mounted at ${dl}:; reusing existing mount" | Out-Host
      return [pscustomobject]@{ DriveLetter = $dl; ShouldDismount = $false }
    }
    throw "The ISO '$ImagePath' is already mounted without a drive letter. Dismount it first, then run the command again."
  }

  for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
    $iso = $null; $retryLog = $null; $finalError = $null
    try {
      $iso = Mount-DiskImage -ImagePath $ImagePath -StorageType ISO -Access ReadOnly -PassThru -ErrorAction Stop
    } catch {
      $err = $_
      $ex = $err.Exception
      $inner = if ($ex) { $ex.InnerException } else { $null }
      $hr = if ($ex) { '0x{0:X8}' -f $ex.HResult } else { '' }
      $innerHr = if ($inner) { '0x{0:X8}' -f $inner.HResult } else { '' }
      $msg = if ($ex) { $ex.Message } else { "$err" }
      $innerMsg = if ($inner) { $inner.Message } else { '' }
      $diag = "$($err.FullyQualifiedErrorId) $hr $innerHr $msg $innerMsg"
      $isTimeout = $diag -match '0x80070079|semaphore timeout'
      $isTransient = $isTimeout -or ($diag -match '0x80070020|0x80070015|sharing violation|being used by another process|device is not ready')
      if (-not $isTransient) { throw }

      $existing = $null
      try { $existing = Get-DiskImage -ImagePath $ImagePath -ErrorAction SilentlyContinue } catch { }
      if ($existing -and $existing.Attached) {
        $recovered = & $waitForDriveLetter $existing ([Math]::Min($VolumeWaitSeconds, 5))
        if ($recovered) {
          Say "ISO attached at ${recovered}: after transient mount error; continuing" | Out-Host
          return [pscustomobject]@{ DriveLetter = $recovered; ShouldDismount = $true }
        }
      }

      $retryLog = "Mount-DiskImage failed (attempt $attempt of $MaxAttempts): $msg"
      $finalError = if ($isTimeout) {
        "Windows timed out mounting the ISO after $MaxAttempts attempts (0x80070079). Antivirus software scanning a large ISO or a busy Virtual Disk Service often causes this. Wait a minute and run the command again."
      } else {
        "Failed to mount the ISO after $MaxAttempts attempts: $msg. Wait a minute and run the command again."
      }
    }

    if (-not $finalError) {
      $dl = & $waitForDriveLetter $iso $VolumeWaitSeconds
      if ($dl) { return [pscustomobject]@{ DriveLetter = $dl; ShouldDismount = $true } }
      $retryLog = "Mounted ISO did not receive a drive letter (attempt $attempt of $MaxAttempts)"
      $finalError = "Mounted the ISO, but Windows did not assign a drive letter within $VolumeWaitSeconds seconds. Run the command again."
    }

    try { Dismount-DiskImage -ImagePath $ImagePath -ErrorAction SilentlyContinue | Out-Null } catch { }
    if ($attempt -lt $MaxAttempts) {
      $delay = $RetryDelaySeconds * $attempt
      Say "$retryLog. Retrying in ${delay}s..." | Out-Host
      Start-Sleep -Seconds $delay
      continue
    }
    throw $finalError
  }
}
function Assert-NoReparseUnderRoot([string]$Root, [string[]]$RelPaths) {
  $base = $Root.TrimEnd('\', '/')
  foreach ($rel in $RelPaths) {
    $cur = $base
    foreach ($seg in ($rel.Trim('\', '/') -split '[\\/]+')) {
      if (-not $seg) { continue }
      $cur = "$cur\$seg"
      if (-not (Test-Path -LiteralPath $cur)) { break }
      $attr = [IO.File]::GetAttributes($cur)
      if (($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        if (($attr -band [IO.FileAttributes]::Directory) -ne 0) {
          throw "Refusing to trust reparse point inside mounted image: $cur"
        }
        # Lazily compile only when a regular file actually carries ReparsePoint; allow only CompactOS WOF (IO_REPARSE_TAG_WOF).
        if (-not ('VmlabReparseProbe' -as [type])) {
          Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class VmlabReparseProbe {
    const uint IO_REPARSE_TAG_WOF = 0x80000017u;
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    public struct WIN32_FIND_DATAW {
        public uint dwFileAttributes;
        public long ftCreationTime, ftLastAccessTime, ftLastWriteTime;
        public uint nFileSizeHigh, nFileSizeLow, dwReserved0, dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]  public string cAlternateFileName;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATAW lpFindFileData);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool FindClose(IntPtr hFindFile);
    public static bool IsCompactOsWofFile(string path) {
        WIN32_FIND_DATAW d;
        IntPtr h = FindFirstFileW(path, out d);
        if (h == new IntPtr(-1)) return false;
        try { return (d.dwFileAttributes & 0x410u) == 0x400u && d.dwReserved0 == IO_REPARSE_TAG_WOF; }
        finally { FindClose(h); }
    }
}
"@
        }
        if (-not [VmlabReparseProbe]::IsCompactOsWofFile($cur)) {
          throw "Refusing to trust reparse point inside mounted image: $cur"
        }
      }
    }
  }
}
function Invoke-ImageBcdboot {
  param(
    [Parameter(Mandatory)][string]$WinDrive,
    [Parameter(Mandatory)][string]$EfiDrive,
    [switch]$AllowImageFallback,
    [string]$HostBcd = (Join-Path $env:SystemRoot 'System32\bcdboot.exe'),
    [string]$ImageBcd = ''
  )
  $bcdArgs = @("${WinDrive}:\Windows", '/s', "${EfiDrive}:", '/f', 'UEFI')
  $prev = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  $hostCode = -1; $hostOut = $null
  try {
    $global:LASTEXITCODE = 0
    $hostOut = & $HostBcd @bcdArgs 2>&1
    $hostCode = $global:LASTEXITCODE
  } catch {
    $hostOut = $_.Exception.Message
    $hostCode = -1
  } finally { $ErrorActionPreference = $prev }
  if ($hostCode -eq 0) { return }
  $hostErr = "host bcdboot failed ($hostCode): $hostOut"
  $imgBcd = if ($ImageBcd) { $ImageBcd } else { "${WinDrive}:\Windows\System32\bcdboot.exe" }
  if ($AllowImageFallback -and (Test-Path -LiteralPath $imgBcd)) {
    if (-not $ImageBcd) { Assert-NoReparseUnderRoot "${WinDrive}:" @('Windows\System32\bcdboot.exe') }
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $imgCode = -1; $imgOut = $null
    try {
      $global:LASTEXITCODE = 0
      $imgOut = & $imgBcd @bcdArgs 2>&1
      $imgCode = $global:LASTEXITCODE
    } catch {
      $imgOut = $_.Exception.Message
      $imgCode = -1
    } finally { $ErrorActionPreference = $prev }
    if ($imgCode -eq 0) { return }
    throw "image bcdboot failed ($imgCode): $imgOut (after $hostErr)"
  }
  throw $hostErr
}
function Remove-BuildVmAndDisk([guid]$VmId, [string]$DiskPath, [bool]$DeleteDisk) {
  Get-VM -Id $VmId -ErrorAction SilentlyContinue | Where-Object { $_ } | ForEach-Object {
    if ($_.State -ne 'Off') { Stop-VM -VM $_ -TurnOff -Force -ErrorAction SilentlyContinue }
    Remove-VM -VM $_ -Force
  }
  if ($DeleteDisk -and $DiskPath -and (Test-Path -LiteralPath $DiskPath)) {
    try { Set-ItemProperty -LiteralPath $DiskPath -Name IsReadOnly -Value $false -ErrorAction SilentlyContinue } catch { }
    Remove-Item -LiteralPath $DiskPath -Force -ErrorAction SilentlyContinue
  }
}

function Invoke-WithWindowsImage {
  param(
    [Parameter(Mandatory)][string]$ImagePath,
    [Parameter(Mandatory)][scriptblock]$Action,
    [switch]$DeleteExtractedSource
  )
  if ($ImagePath -notmatch '\.(iso|wim|esd)$') {
    throw "Use a .vhdx, .iso, .wim, or .esd file."
  }
  $mount = $null
  try {
    if ($ImagePath -match '\.iso$') {
      $mount = Mount-IsoImage -ImagePath $ImagePath
      $dl = $mount.DriveLetter
      $wim = "${dl}:\sources\install.wim"
      if (-not (Test-Path -LiteralPath $wim)) { $wim = "${dl}:\sources\install.esd" }
    } else {
      $wim = $ImagePath
    }
    $deleteAfterExpand = $DeleteExtractedSource.IsPresent -and ($ImagePath -match '\.(wim|esd)$')
    & $Action $wim $deleteAfterExpand
  } finally {
    if ($mount -and $mount.ShouldDismount) { Dismount-DiskImage -ImagePath $ImagePath -ErrorAction SilentlyContinue | Out-Null }
  }
}

$provisionInfo = if ($Provision) { Resolve-ProvisionFile $Provision } else { $null }
$Image = (Resolve-Path -LiteralPath $Image).Path
$sameInOut = [StringComparer]::OrdinalIgnoreCase.Equals([IO.Path]::GetFullPath($Image), [IO.Path]::GetFullPath($Out))
if ($sameInOut -and $Image -notmatch '\.vhdx$') { throw 'Output path cannot match input image path.' }
if (Test-Path -LiteralPath $Out) {
  Set-ItemProperty -LiteralPath $Out -Name IsReadOnly -Value $false
  if (-not $sameInOut) { Remove-Item -LiteralPath $Out -Force }
}
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null

if ($Image -match '\.(iso|wim|esd)$') {
  Say "Reading $Image"
  Invoke-WithWindowsImage -ImagePath $Image -DeleteExtractedSource:$DeleteExtractedSource -Action {
    param([string]$wim, [bool]$deleteAfterExpand)
    $all = Get-WindowsImage -ImagePath $wim
    $pick = ($all | Where-Object ImageName -match 'Enterprise(?! N)' | Select-Object -First 1), ($all | Where-Object ImageName -match 'Pro(?! N)' | Select-Object -First 1), $all[0] | Where-Object { $_ } | Select-Object -First 1
    $info = Get-WindowsImage -ImagePath $wim -Index $pick.ImageIndex
    $arch = switch ($info.Architecture) { 12 { 'arm64' } 9 { 'amd64' } default { "type $($info.Architecture)" } }
    if ($arch -ne $hostArch) { throw "This image is $arch Windows, but this PC is $hostArch. Use a Windows image made for $hostArch." }
    Say "Applying '$($pick.ImageName)' to a new disk (a few minutes)"
    New-VHD -Path $Out -SizeBytes 80GB -Dynamic | Out-Null
    $disk = Mount-VHD -Path $Out -Passthru | Get-Disk
    try {
    Initialize-Disk -Number $disk.Number -PartitionStyle GPT
    $efi = New-Partition -DiskNumber $disk.Number -Size 260MB -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
    Format-Volume -Partition $efi -FileSystem FAT32 -NewFileSystemLabel System -Force | Out-Null
    $efi | Add-PartitionAccessPath -AssignDriveLetter
    New-Partition -DiskNumber $disk.Number -Size 16MB -GptType '{e3c9e316-0b5c-4db8-817d-f92df00215ae}' | Out-Null
    $winP = New-Partition -DiskNumber $disk.Number -UseMaximumSize -AssignDriveLetter
    Format-Volume -Partition $winP -FileSystem NTFS -NewFileSystemLabel Windows -Force | Out-Null
    $s = (Get-Partition -DiskNumber $disk.Number -PartitionNumber $efi.PartitionNumber).DriveLetter
    $w = (Get-Partition -DiskNumber $disk.Number -PartitionNumber $winP.PartitionNumber).DriveLetter
    Expand-WindowsImage -ImagePath $wim -Index $pick.ImageIndex -ApplyPath "${w}:\" | Out-Null
    if ($deleteAfterExpand) { Remove-Item -LiteralPath $wim -Force -ErrorAction SilentlyContinue }
    # Try host System32\bcdboot.exe first (always host-only for --eval, Win 11 ISOs, and WDAC hosts).
    # For admin-gated --source ISOs (-AllowImageBcdboot), fall back to reparse-checked image bcdboot on failure (Win 10 ISOs on 26xxx hosts).
    Invoke-ImageBcdboot -WinDrive $w -EfiDrive $s -AllowImageFallback:$AllowImageBcdboot
    } finally { Dismount-VHD -Path $Out }
  }
} elseif ($Image -match '\.vhdx$') {
  if (-not $sameInOut) {
    Say "Copying $Image"
    Copy-Item -LiteralPath $Image -Destination $Out
  }
} else { throw "Use a .vhdx, .iso, .wim, or .esd file." }

Say 'Preparing the image'
$disk = Mount-VHD -Path $Out -Passthru | Get-Disk
try {
  $w = (Get-WinPartition $disk).DriveLetter
  Assert-NoReparseUnderRoot "${w}:" @(
    'Windows\System32\ntoskrnl.exe',
    'Windows\Setup\State\State.ini',
    'Windows\Panther\unattend.xml',
    'Windows\System32\config\SOFTWARE',
    'Users\Default\NTUSER.DAT',
    'vmlab\outbox',
    'vmlab\guest-helper.ps1',
    'vmlab\job-worker.ps1'
  )
  if (-not (Test-Path -LiteralPath "${w}:\Windows\System32\ntoskrnl.exe")) { throw 'No Windows installation found on this disk.' }
  $arch = Get-PeArch "${w}:\Windows\System32\ntoskrnl.exe"
  if ($arch -ne $hostArch) { throw "This image is $arch Windows, but this PC is $hostArch. Use an image made for $hostArch." }
  $state = "$(Get-Content -LiteralPath "${w}:\Windows\Setup\State\State.ini" -ErrorAction SilentlyContinue)"
  if ($state -notmatch 'IMAGE_STATE_GENERALIZE_RESEAL_TO_OOBE|IMAGE_STATE_UNDEPLOYABLE' -and $state) { throw "This VHDX is an already set-up Windows (not generalized). Use a sysprepped VHDX or an ISO." }
  New-Item -ItemType Directory -Force "${w}:\Windows\Panther", "${w}:\vmlab\outbox" | Out-Null
  # Hyper-V gives VMs a clock in this PC's *system* time zone (on Cloud PCs often UTC, even when the user's session
  # shows local time), so the guest must use the same zone or its clock is off by hours.
  $tz = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\TimeZoneInformation').TimeZoneKeyName
  # Windows setup stops and waits for someone to pick a language if the answer file names one the image doesn't have.
  $dismExe = Join-Path $env:SystemRoot 'System32\dism.exe'
  $regExe  = Join-Path $env:SystemRoot 'System32\reg.exe'
  $lang = if ("$(& $dismExe /English "/Image:${w}:\" /Get-Intl)" -match 'Default system UI language : ([A-Za-z]{2,3}-[A-Za-z0-9-]+)') { $Matches[1] } else { 'en-US' }
  Say "Windows language: $lang"
  # Give the Standard User 'vmlab' its own random password so it never shares credentials with 'vmlab-admin'.
  $userPassword = New-RandomPassword
  New-Unattend (Get-Content (Join-Path $here 'unattend.xml') -Raw) $Password $userPassword $hostArch $tz $lang |
    Set-Content -LiteralPath "${w}:\Windows\Panther\unattend.xml" -Encoding UTF8
  Copy-Item -LiteralPath (Join-Path $here 'guest-helper.ps1') -Destination "${w}:\vmlab\guest-helper.ps1" -Force
  Copy-Item -LiteralPath (Join-Path $here 'job-worker.ps1') -Destination "${w}:\vmlab\job-worker.ps1" -Force
  $hiveSuffix = if ($HiveSuffix) { $HiveSuffix } else { [guid]::NewGuid().ToString('N').Substring(0, 8) }
  $imgHive = "HKLM\VMLAB_IMG_$hiveSuffix"
  Invoke-NativeChecked $regExe @('load', $imgHive, "${w}:\Windows\System32\config\SOFTWARE")
  try {
    Invoke-NativeChecked $regExe @('add', "$imgHive\Microsoft\Windows\CurrentVersion\Run", '/v', 'vmlab-guest', '/t', 'REG_SZ', '/d', 'C:\Windows\System32\conhost.exe --headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\vmlab\guest-helper.ps1', '/f')
    Invoke-NativeChecked $regExe @('add', "$imgHive\Microsoft\Windows\CurrentVersion\AppModelUnlock", '/v', 'AllowDevelopmentWithoutDevLicense', '/t', 'REG_DWORD', '/d', '1', '/f')
    Invoke-NativeChecked $regExe @('add', "$imgHive\Policies\Microsoft\Windows\Personalization", '/v', 'NoLockScreen', '/t', 'REG_DWORD', '/d', '1', '/f')
    Set-OfflineGuestPolicies $imgHive
  } finally { $null = Invoke-RegUnload $imgHive -ThrowOnFailure }
  # Load the default user hive once to disable screensaver (avoids FirstLogonCommands) and remove OneDrive Run entries.
  $defHive = "${w}:\Users\Default\NTUSER.DAT"
  if (Test-Path -LiteralPath $defHive) {
    $defKey = "HKU\VMLAB_DEF_$hiveSuffix"
    Invoke-NativeChecked $regExe @('load', $defKey, $defHive)
    try {
      Invoke-NativeChecked $regExe @('add', "$defKey\Control Panel\Desktop", '/v', 'ScreenSaveActive', '/t', 'REG_SZ', '/d', '0', '/f')
      Remove-OfflineDefaultOneDrive "${w}:\" $defKey
    } finally { $null = Invoke-RegUnload $defKey -ThrowOnFailure }
  }
} finally { Dismount-VHD -Path $Out }

Say 'First boot: Windows setup and first sign-in (about 5-10 minutes)'
# A name of its own, and only this VM (by its ID) is removed again, so no one else's VM is touched.
$vm = if ($BuildVmName) { $BuildVmName } else { 'vmlab-image-build-' + [guid]::NewGuid().ToString('N').Substring(0, 6) }
$vmId = (New-VM -Name $vm -Generation 2 -MemoryStartupBytes 4GB -VHDPath $Out -SwitchName 'Default Switch').Id
$buildSucceeded = $false
try {
Set-VM -Name $vm -ProcessorCount 4 -StaticMemory -AutomaticCheckpointsEnabled $false
. (Join-Path $here 'network.ps1'); Set-InternetOnly $vm
try { Set-VMKeyProtector -VMName $vm -NewLocalKeyProtector; Enable-VMTPM -VMName $vm } catch { }
Start-VM $vm
$cred = New-Object PSCredential('vmlab-admin', (ConvertTo-SecureString $Password -AsPlainText -Force))
$sw = [Diagnostics.Stopwatch]::StartNew(); $ok = $false; $next = 60; $probeEvery = 0
while (-not $ok -and $sw.Elapsed.TotalMinutes -lt 40) {
  Start-Sleep 5
  if ($sw.Elapsed.TotalSeconds -ge $next) { Say ("Still setting up Windows ({0:N0} min)" -f $sw.Elapsed.TotalMinutes); $next += 60 }
  $hb = Get-VMIntegrationService -VMName $vm -ErrorAction SilentlyContinue | Where-Object { $_.Id -like '*84E2B2A2-4929-4248-A510-B1A808F04F11*' -or $_.Name -eq 'Heartbeat' } | Select-Object -First 1
  $hbOk = $hb -and ($hb.PrimaryOperationalStatus -eq 'Ok' -or $hb.PrimaryStatusDescription -eq 'OK')
  if (-not $hbOk) {
    $probeEvery++
    if ($sw.Elapsed.TotalSeconds -lt 30 -or ($probeEvery % 3) -ne 0) { continue }
  }
  try { $ok = Invoke-Command -VMName $vm -Credential $cred -ErrorAction Stop -ScriptBlock { (Test-Path C:\vmlab\outbox\alive.txt) -and (((Get-Date) - (Get-Item C:\vmlab\outbox\alive.txt).LastWriteTime).TotalSeconds -lt 10) } } catch { }
}
if (-not $ok) { throw 'The image did not reach a signed-in desktop within 40 minutes.' }
Say ("Desktop ready after {0:N0} s; letting first sign-in finish" -f $sw.Elapsed.TotalSeconds)
Start-Sleep 60
# From now on start the guest helper with a logon task: Windows holds back Run-key programs for about a minute on a
# new VM's first sign-in, and 'vmlab new' waits for the helper. Run it via 'conhost.exe --headless' so Windows 11
# doesn't attach its console to Windows Terminal (otherwise killing WindowsTerminal kills the helper too).
Invoke-Command -VMName $vm -Credential $cred -ArgumentList ([string]${function:Remove-UnattendFiles}) -ScriptBlock {
  param([string]$removeUnattendBody)
  $ErrorActionPreference = 'Stop'
  # HKLM and power settings require admin (FirstLogonCommands is not used because AutoLogon signs in Standard User 'vmlab').
  foreach ($cmd in @(
    @('reg.exe',      'add', 'HKLM\SOFTWARE\Policies\Microsoft\Windows\Personalization', '/v', 'NoLockScreen', '/t', 'REG_DWORD', '/d', '1', '/f'),
    @('reg.exe',      'add', 'HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock', '/v', 'AllowDevelopmentWithoutDevLicense', '/t', 'REG_DWORD', '/d', '1', '/f'),
    @('powercfg.exe', '/change', 'monitor-timeout-ac', '0'),
    @('powercfg.exe', '/change', 'standby-timeout-ac', '0'),
    @('powercfg.exe', '/SETACVALUEINDEX', 'SCHEME_CURRENT', 'SUB_NONE', 'CONSOLELOCK', '0'),
    @('powercfg.exe', '/SETACTIVE', 'SCHEME_CURRENT')
  )) {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $out = & $cmd[0] $cmd[1..($cmd.Length - 1)] 2>&1; $code = $LASTEXITCODE } finally { $ErrorActionPreference = $prevEap }
    if ($code -ne 0) { throw "$($cmd -join ' ') failed ($code): $out" }
  }
  $a = New-ScheduledTaskAction -Execute 'C:\Windows\System32\conhost.exe' -Argument '--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\vmlab\guest-helper.ps1'
  $t = New-ScheduledTaskTrigger -AtLogOn -User vmlab
  $p = New-ScheduledTaskPrincipal -UserId vmlab -LogonType Interactive -RunLevel Limited
  $s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Priority 4
  Register-ScheduledTask vmlab-guest -Action $a -Trigger $t -Principal $p -Settings $s -Force | Out-Null
  Remove-ItemProperty HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run -Name vmlab-guest
  Remove-Item C:\vmlab\outbox\* -Force -ErrorAction SilentlyContinue
  # The answer file holds the VM passwords in plain text; remove all known locations and fail if any remain.
  & ([scriptblock]::Create($removeUnattendBody))
  # Harden C:\vmlab root (strip inherited Authenticated Users:Modify from C:\), keep admin/cancel protected,
  # and allow Users write access only to leaf folders (outbox, rec).
  $adminSid = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'
  $sysSid   = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'
  $usrSid   = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-545'
  $inherit  = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
  $noProp   = [System.Security.AccessControl.PropagationFlags]::None
  $allow    = [System.Security.AccessControl.AccessControlType]::Allow
  New-Item -ItemType Directory -Force 'C:\vmlab', 'C:\vmlab\admin', 'C:\vmlab\cancel', 'C:\vmlab\outbox', 'C:\vmlab\rec' | Out-Null
  foreach ($roDir in 'C:\vmlab', 'C:\vmlab\cancel') {
    $dAcl = New-Object System.Security.AccessControl.DirectorySecurity
    $dAcl.SetOwner($adminSid)
    $dAcl.SetAccessRuleProtection($true, $false)
    $dAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sysSid,   [System.Security.AccessControl.FileSystemRights]::FullControl,    $inherit, $noProp, $allow)))
    $dAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid, [System.Security.AccessControl.FileSystemRights]::FullControl,    $inherit, $noProp, $allow)))
    $dAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usrSid,   [System.Security.AccessControl.FileSystemRights]::ReadAndExecute, $inherit, $noProp, $allow)))
    Set-Acl -LiteralPath $roDir -AclObject $dAcl
  }
  $aAcl = New-Object System.Security.AccessControl.DirectorySecurity
  $aAcl.SetOwner($adminSid)
  $aAcl.SetAccessRuleProtection($true, $false)
  $aAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sysSid,   [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, $noProp, $allow)))
  $aAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid, [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, $noProp, $allow)))
  Set-Acl -LiteralPath 'C:\vmlab\admin' -AclObject $aAcl
  $rwDirRights = [System.Security.AccessControl.FileSystemRights]::ReadAndExecute -bor [System.Security.AccessControl.FileSystemRights]::WriteData -bor [System.Security.AccessControl.FileSystemRights]::AppendData
  foreach ($rwDir in 'C:\vmlab\outbox', 'C:\vmlab\rec') {
    $wAcl = New-Object System.Security.AccessControl.DirectorySecurity
    $wAcl.SetOwner($adminSid)
    $wAcl.SetAccessRuleProtection($true, $false)
    $wAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sysSid,   [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, $noProp, $allow)))
    $wAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid, [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, $noProp, $allow)))
    $wAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usrSid,   $rwDirRights, [System.Security.AccessControl.InheritanceFlags]::None, $noProp, $allow)))
    $wAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usrSid,   [System.Security.AccessControl.FileSystemRights]::Modify, $inherit, [System.Security.AccessControl.PropagationFlags]::InheritOnly, $allow)))
    Set-Acl -LiteralPath $rwDir -AclObject $wAcl
  }
  Copy-Item -LiteralPath 'C:\vmlab\job-worker.ps1' -Destination 'C:\vmlab\admin\job-worker.ps1' -Force -ErrorAction SilentlyContinue
  if (Test-Path -LiteralPath 'C:\vmlab\admin\job-worker.ps1') {
    $afAcl = New-Object System.Security.AccessControl.FileSecurity
    $afAcl.SetOwner($adminSid)
    $afAcl.SetAccessRuleProtection($true, $false)
    $afAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sysSid,   [System.Security.AccessControl.FileSystemRights]::FullControl, $allow)))
    $afAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid, [System.Security.AccessControl.FileSystemRights]::FullControl, $allow)))
    Set-Acl -LiteralPath 'C:\vmlab\admin\job-worker.ps1' -AclObject $afAcl
  }
  foreach ($hf in 'C:\vmlab\guest-helper.ps1', 'C:\vmlab\job-worker.ps1') {
    if (Test-Path -LiteralPath $hf) {
      $fAcl = New-Object System.Security.AccessControl.FileSecurity
      $fAcl.SetOwner($adminSid)
      $fAcl.SetAccessRuleProtection($true, $false)
      $fAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sysSid,   [System.Security.AccessControl.FileSystemRights]::FullControl,    $allow)))
      $fAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid, [System.Security.AccessControl.FileSystemRights]::FullControl,    $allow)))
      $fAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usrSid,   [System.Security.AccessControl.FileSystemRights]::ReadAndExecute, $allow)))
      Set-Acl -LiteralPath $hf -AclObject $fAcl
    }
  }
  # Prevent Windows Automatic Repair (WinRE) from trapping throwaway VMs after hard TurnOff shutdowns (best-effort).
  $prevEap = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try {
    & bcdedit.exe /set '{default}' recoveryenabled No 2>$null | Out-Null
    & bcdedit.exe /set '{default}' bootstatuspolicy ignoreallfailures 2>$null | Out-Null
  } finally { $ErrorActionPreference = $prevEap }
  # Trim noisy background services and remaining shell clutter in the base image (best-effort across Win10 LTSC / Win11 x64 & Arm64).
  # Keeps AppXSvc, ClipSVC, Developer Mode, Explorer, and UI Automation intact; does not disable Defender real-time protection.
  function Optimize-VmlabGuest {
    # Disable StartupType only; Stop-VM shuts down the build VM right after, avoiding an unbounded Stop-Service wait.
    foreach ($svc in 'WSearch', 'SysMain', 'DiagTrack', 'UsoSvc') {
      try {
        if (Get-Service -Name $svc -ErrorAction SilentlyContinue) {
          Set-Service -Name $svc -StartupType Disabled -ErrorAction SilentlyContinue
        }
      } catch { }
    }
    $runKeys = @('HKCU:\Software\Microsoft\Windows\CurrentVersion\Run')
    try {
      $vmlabSid = (New-Object System.Security.Principal.NTAccount($env:COMPUTERNAME, 'vmlab')).Translate([System.Security.Principal.SecurityIdentifier]).Value
      $vmlabRun = "Registry::HKEY_USERS\$vmlabSid\Software\Microsoft\Windows\CurrentVersion\Run"
      if (Test-Path -LiteralPath $vmlabRun) { $runKeys += $vmlabRun }
    } catch { }
    foreach ($rk in $runKeys) {
      foreach ($val in 'OneDriveSetup', 'OneDrive') {
        try { Remove-ItemProperty -Path $rk -Name $val -Force -ErrorAction SilentlyContinue } catch { }
      }
    }
    # Exclude only admin-owned, non-user-writable helper paths (leaving guest-writable outbox/rec covered by Defender).
    try {
      Add-MpPreference -ExclusionPath @('C:\vmlab\guest-helper.ps1', 'C:\vmlab\job-worker.ps1', 'C:\vmlab\admin', 'C:\vmlab\ui') -ErrorAction SilentlyContinue
    } catch { }
  }
  Optimize-VmlabGuest
}
if ($provisionInfo) {
  Invoke-BuildVmProvision $vm $cred $provisionInfo $ProvisionName
}
Stop-VM $vm -Force
$buildSucceeded = $true
} finally {
  Remove-BuildVmAndDisk $vmId $Out (-not $buildSucceeded)
}
Set-ItemProperty $Out IsReadOnly $true
Say "Image ready: $Out"
