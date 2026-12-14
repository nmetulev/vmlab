# Single-use PowerShell worker child process (pre-spawned warm spare in guest-helper.ps1 for desktop exec;
# launched on demand by vmlab-core.ps1 for exec --admin). Keeps PowerShell startup (~600-960 ms) off the desktop
# hot path while giving every job full OS-process isolation: Add-Type never leaks, [Console]::WriteLine is captured,
# [Environment]::Exit(N) exits only this child process, and default CWD is C:\Windows\System32.
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
# Default PowerShell 5.1 redirection (> / >> / Out-File) to UTF-8 instead of UTF-16LE.
$PSDefaultParameterValues['Out-File:Encoding'] = 'utf8'

# Refresh Machine + User env vars (and merged Path) from the registry before running a job:
# - Prunes stale inherited persistent vars that were deleted after guest-helper or the admin session started.
# - Preserves OS-synthesized and volatile session vars (USERNAME, PSModulePath, HKCU\Volatile Environment, etc.).
# - Expands REG_EXPAND_SZ after writing non-expandable values so same-scope references resolve cleanly.
function Sync-WorkerEnvironment {
  param(
    [hashtable]$Machine = $null,
    [hashtable]$User = $null,
    [string[]]$VolatileKeys = $null
  )
  $readKey = {
    param([Microsoft.Win32.RegistryKey]$Root, [string]$SubKey)
    $map = @{}
    $rk = $Root.OpenSubKey($SubKey)
    if ($rk) {
      try {
        foreach ($n in $rk.GetValueNames()) {
          if (-not $n) { continue }
          $val = $rk.GetValue($n, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
          $exp = $rk.GetValueKind($n) -eq [Microsoft.Win32.RegistryValueKind]::ExpandString
          $map[$n] = @{ Value = [string]$val; Expand = $exp }
        }
      } finally { $rk.Close() }
    }
    $map
  }
  if ($null -eq $Machine) { $Machine = & $readKey ([Microsoft.Win32.Registry]::LocalMachine) 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment' }
  if ($null -eq $User) { $User = & $readKey ([Microsoft.Win32.Registry]::CurrentUser) 'Environment' }
  $keep = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  foreach ($k in @(
    'ALLUSERSPROFILE', 'APPDATA', 'CLIENTNAME', 'CommonProgramFiles', 'CommonProgramFiles(x86)',
    'CommonProgramW6432', 'COMPUTERNAME', 'HOMEDRIVE', 'HOMEPATH', 'LOCALAPPDATA', 'LOGONSERVER',
    'Path', 'ProgramData', 'ProgramFiles', 'ProgramFiles(x86)', 'ProgramW6432', 'PSModulePath',
    'PUBLIC', 'SESSIONNAME', 'SystemDrive', 'SystemRoot', 'USERDNSDOMAIN', 'USERDOMAIN',
    'USERDOMAIN_ROAMINGPROFILE', 'USERNAME', 'USERPROFILE'
  )) { $null = $keep.Add($k) }
  if ($null -eq $VolatileKeys) {
    $vk = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Volatile Environment')
    if ($vk) {
      try {
        foreach ($n in $vk.GetValueNames()) { if ($n) { $null = $keep.Add($n) } }
        foreach ($sub in $vk.GetSubKeyNames()) {
          $sk = $vk.OpenSubKey($sub)
          if ($sk) { try { foreach ($n in $sk.GetValueNames()) { if ($n) { $null = $keep.Add($n) } } } finally { $sk.Close() } }
        }
      } finally { $vk.Close() }
    }
  } else {
    foreach ($n in $VolatileKeys) { if ($n) { $null = $keep.Add($n) } }
  }
  $skip = @('Path', 'USERNAME', 'PSModulePath')
  $effective = @{}
  foreach ($s in @(@{ Scope = 'Machine'; Map = $Machine }, @{ Scope = 'User'; Map = $User })) {
    foreach ($e in $s.Map.GetEnumerator()) {
      $k = [string]$e.Key
      if ($k -in $skip) { continue }
      $entry = if ($e.Value -is [hashtable]) { $e.Value } else { @{ Value = [string]$e.Value; Expand = $false } }
      $effective[$k] = @{ Value = [string]$entry.Value; Expand = [bool]$entry.Expand; Scope = $s.Scope }
    }
  }
  foreach ($k in @([Environment]::GetEnvironmentVariables('Process').Keys)) {
    $name = [string]$k
    if (-not $keep.Contains($name) -and -not $effective.ContainsKey($name)) {
      [Environment]::SetEnvironmentVariable($name, $null, 'Process')
    }
  }
  foreach ($e in $effective.GetEnumerator()) {
    if (-not $e.Value.Expand) { [Environment]::SetEnvironmentVariable([string]$e.Key, $e.Value.Value, 'Process') }
  }
  foreach ($scope in 'Machine', 'User') {
    $expandable = @($effective.GetEnumerator() | Where-Object { $_.Value.Expand -and $_.Value.Scope -eq $scope })
    foreach ($e in $expandable) {
      [Environment]::SetEnvironmentVariable([string]$e.Key, [Environment]::ExpandEnvironmentVariables($e.Value.Value), 'Process')
    }
    foreach ($e in $expandable) {
      $k = [string]$e.Key
      if ($e.Value.Value -notmatch "(?i)%$([regex]::Escape($k))%") {
        [Environment]::SetEnvironmentVariable($k, [Environment]::ExpandEnvironmentVariables($e.Value.Value), 'Process')
      }
    }
  }
  $expandPath = {
    param([hashtable]$Map)
    foreach ($e in $Map.GetEnumerator()) {
      if ([string]$e.Key -ieq 'Path') {
        $raw = if ($e.Value -is [hashtable]) { [string]$e.Value.Value } else { [string]$e.Value }
        if ($raw) { return [Environment]::ExpandEnvironmentVariables($raw) }
      }
    }
    $null
  }
  $mPath = & $expandPath $Machine
  $uPath = & $expandPath $User
  if ($mPath -or $uPath) { $env:Path = (@($mPath, $uPath) | Where-Object { $_ }) -join ';' }
}

[Console]::Out.WriteLine('@ready')
[Console]::Out.Flush()
$scriptPath = [Console]::In.ReadLine()
if (-not $scriptPath) { exit 0 }
Sync-WorkerEnvironment
Remove-Item Function:\Sync-WorkerEnvironment -ErrorAction SilentlyContinue
$global:LASTEXITCODE = 0
try {
  & $scriptPath | Out-Default
} catch {
  [Console]::Error.Write(($_ | Out-String -Width 4096))
  exit 1
} finally {
  [Console]::Out.Flush()
  [Console]::Error.Flush()
}
exit $LASTEXITCODE
