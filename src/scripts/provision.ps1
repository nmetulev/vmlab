# Shared guest provisioning helpers used by build-image.ps1 (vmlab image add --provision)
# and vmlab-core.ps1 (vmlab new --provision).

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

# region guest-winget-helpers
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

function Ensure-WingetSource {
  param(
    [string]$SourceUrl = 'https://cdn.winget.microsoft.com/cache/source.msix'
  )
  # Older App Installer releases (such as WinGet 1.6 on Windows 11 Eval) deploy the default winget index
  # as the Microsoft.Winget.Source AppX package. Non-interactive PowerShell Direct sessions (vmlab-admin)
  # fail user-scoped AddPackage with 0x80073D19 / 0x8A15000F; staging machine-wide first works cleanly.
  $family = 'Microsoft.Winget.Source_8wekyb3d8bbwe'
  try {
    if (Get-AppxPackage -Name 'Microsoft.Winget.Source' -ErrorAction SilentlyContinue) { return }
  } catch { }
  try {
    Add-AppxPackage -RegisterByFamilyName -MainPackage $family -ErrorAction SilentlyContinue
    if (Get-AppxPackage -Name 'Microsoft.Winget.Source' -ErrorAction SilentlyContinue) { return }
  } catch { }
  $tmp = Join-Path ([IO.Path]::GetTempPath()) ("vmlab-winget-source-" + [guid]::NewGuid().ToString('N') + '.msix')
  try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $wc = New-Object System.Net.WebClient
    try {
      $wc.DownloadFile($SourceUrl, $tmp)
    } finally {
      $wc.Dispose()
    }
    Add-AppxPackage -Path $tmp -Stage -ErrorAction Stop
    Add-AppxPackage -RegisterByFamilyName -MainPackage $family -ErrorAction Stop
  } catch {
    # Best-effort: offline images, custom sources, or newer WinGet builds that do not use source.msix still proceed.
  } finally {
    if (Test-Path -LiteralPath $tmp) {
      Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    }
  }
}
# endregion guest-winget-helpers

function Invoke-GuestProvision {
  param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory)][ValidateSet('ps1', 'winget')][string]$Kind,
    [switch]$ReturnResult
  )
  $ErrorActionPreference = 'Stop'
  $tail = New-Object 'System.Collections.Generic.Queue[string]'
  $recordLine = {
    param([string]$line)
    $clean = ($line -replace '\x1B\[[0-9;?]*[ -/]*[@-~]', '').Trim()
    if (-not $clean) { return }
    if ($clean.Length -gt 240) { $clean = $clean.Substring(0, 240) + '...' }
    $tail.Enqueue($clean)
    while ($tail.Count -gt 15) { $null = $tail.Dequeue() }
  }
  $failMsg = $null
  try {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
      $failMsg = "Staged provision file not found in VM: $Path"
      if (-not $ReturnResult) { throw $failMsg }
    } elseif ($Kind -eq 'ps1') {
      $prevEap = $ErrorActionPreference
      $ErrorActionPreference = 'Continue'
      try {
        $global:LASTEXITCODE = 0
        & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $Path 2>&1 | ForEach-Object {
          $s = "$_"
          & $recordLine $s
          if (-not $ReturnResult) { $s }
        }
        $code = $global:LASTEXITCODE
      } finally { $ErrorActionPreference = $prevEap }
      if ($code -ne 0) {
        $failMsg = "Provisioning script failed with exit code $code."
        if (-not $ReturnResult) { throw $failMsg }
      }
    } else {
      $wingetExe = Resolve-WingetExe
      if (-not $wingetExe) {
        $failMsg = 'winget.exe is not installed or not available on this Windows image (for example, Windows LTSC or an offline image without App Installer). Use a .ps1 provisioning script or an image with winget installed.'
        if (-not $ReturnResult) { throw $failMsg }
      } else {
        Ensure-WingetSource
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
          $global:LASTEXITCODE = 0
          & $wingetExe configure -f $Path --accept-configuration-agreements --disable-interactivity 2>&1 | ForEach-Object {
            $s = "$_"
            & $recordLine $s
            if (-not $ReturnResult) { $s }
          }
          $code = $global:LASTEXITCODE
        } finally { $ErrorActionPreference = $prevEap }
        if ($code -ne 0) {
          $failMsg = "winget configure failed with exit code $code."
          if (-not $ReturnResult) { throw $failMsg }
        }
      }
    }
  } finally {
    if (Test-Path -LiteralPath $Path) {
      Remove-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    }
  }
  if (Test-Path -LiteralPath $Path) {
    $rmErr = "Failed to remove staged provision file: $Path"
    if ($ReturnResult) {
      return @{ ok = $false; error = $(if ($failMsg) { $failMsg } else { $rmErr }); output = ($tail.ToArray() -join "`n") }
    }
    throw $rmErr
  }
  if ($ReturnResult) {
    if ($failMsg) {
      return @{ ok = $false; error = $failMsg; output = ($tail.ToArray() -join "`n") }
    }
    return @{ ok = $true; error = ''; output = '' }
  }
}
