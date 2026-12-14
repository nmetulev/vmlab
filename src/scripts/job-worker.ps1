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
# - Preserves OS-synthesized, PowerShell process, and volatile session vars (PSExecutionPolicyPreference, USERNAME,
#   PSModulePath, HKCU\Volatile Environment, x64/Arm64 ProgramFiles, etc.).
# - Processes Machine (including Machine Path) before User so User overrides never leak into Machine expansion and
#   User REG_EXPAND_SZ vars extending Machine vars (e.g. %PATHEXT%;.PY) expand cleanly once.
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
    'ALLUSERSPROFILE', 'APPDATA', 'CLIENTNAME', 'CommonProgramFiles', 'CommonProgramFiles(Arm)',
    'CommonProgramFiles(x86)', 'CommonProgramW6432', 'COMPUTERNAME', 'HOMEDRIVE', 'HOMEPATH',
    'LOCALAPPDATA', 'LOGONSERVER', 'Path', 'PROCESSOR_ARCHITEW6432', 'ProgramData', 'ProgramFiles',
    'ProgramFiles(Arm)', 'ProgramFiles(x86)', 'ProgramW6432', 'PSExecutionPolicyPreference',
    'PSModulePath', 'PUBLIC', 'SESSIONNAME', 'SystemDrive', 'SystemRoot', 'USERDNSDOMAIN',
    'USERDOMAIN', 'USERDOMAIN_ROAMINGPROFILE', 'USERNAME', 'USERPROFILE'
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
  $skip = @('Path', 'USERNAME', 'PSModulePath', 'PSExecutionPolicyPreference')
  $present = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  foreach ($map in $Machine, $User) {
    foreach ($k in $map.Keys) {
      $name = [string]$k
      if ($name -notin $skip) { $null = $present.Add($name) }
    }
  }
  foreach ($k in @([Environment]::GetEnvironmentVariables('Process').Keys)) {
    $name = [string]$k
    if (-not $keep.Contains($name) -and -not $present.Contains($name)) {
      [Environment]::SetEnvironmentVariable($name, $null, 'Process')
    }
  }
  $applyScope = {
    param([hashtable]$Map)
    $expandable = @()
    $rawPath = $null
    foreach ($e in $Map.GetEnumerator()) {
      $k = [string]$e.Key
      $entry = if ($e.Value -is [hashtable]) { $e.Value } else { @{ Value = [string]$e.Value; Expand = $false } }
      if ($k -ieq 'Path') { $rawPath = [string]$entry.Value; continue }
      if ($k -in $skip) { continue }
      if ([bool]$entry.Expand) {
        $expandable += @{ Key = $k; Value = [string]$entry.Value }
      } else {
        [Environment]::SetEnvironmentVariable($k, [string]$entry.Value, 'Process')
      }
    }
    foreach ($item in $expandable) {
      [Environment]::SetEnvironmentVariable($item.Key, [Environment]::ExpandEnvironmentVariables($item.Value), 'Process')
    }
    foreach ($item in $expandable) {
      if ($item.Value -notmatch "(?i)%$([regex]::Escape($item.Key))%") {
        [Environment]::SetEnvironmentVariable($item.Key, [Environment]::ExpandEnvironmentVariables($item.Value), 'Process')
      }
    }
    if ($rawPath) { [Environment]::ExpandEnvironmentVariables($rawPath) } else { $null }
  }
  $mPath = & $applyScope $Machine
  $uPath = & $applyScope $User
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
