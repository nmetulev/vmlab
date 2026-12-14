# Single-use PowerShell worker child process (pre-spawned warm spare in guest-helper.ps1 for desktop exec;
# launched on demand by vmlab-core.ps1 for exec --admin). Keeps PowerShell startup (~600-960 ms) off the desktop
# hot path while giving every job full OS-process isolation: Add-Type never leaks, [Console]::WriteLine is captured,
# [Environment]::Exit(N) exits only this child process, and default CWD is C:\Windows\System32.
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
# Default PowerShell 5.1 redirection (> / >> / Out-File) to UTF-8 instead of UTF-16LE.
$PSDefaultParameterValues['Out-File:Encoding'] = 'utf8'
# Snapshot persistent Machine/User env keys before @ready so deletions while the spare waits are reflected too.
$__vmlabInitEnv = & {
  $skip = @('Path', 'USERNAME', 'PSModulePath')
  $set = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  foreach ($s in 'Machine', 'User') {
    foreach ($k in [Environment]::GetEnvironmentVariables($s).Keys) {
      if ($k -notin $skip) { $null = $set.Add([string]$k) }
    }
  }
  ,$set
}
[Console]::Out.WriteLine('@ready')
[Console]::Out.Flush()
$scriptPath = [Console]::In.ReadLine()
if (-not $scriptPath) { exit 0 }
# Refresh Machine + User env vars (and merged Path) from the registry so warm spares see persistent changes from prior jobs.
& {
  $skip = @('Path', 'USERNAME', 'PSModulePath')
  $cur = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  foreach ($s in 'Machine', 'User') {
    foreach ($e in [Environment]::GetEnvironmentVariables($s).GetEnumerator()) {
      $k = [string]$e.Key
      if ($k -in $skip) { continue }
      if ($s -eq 'Machine' -and $k -in @('TEMP', 'TMP') -and [Environment]::GetEnvironmentVariable($k, 'User')) { continue }
      $null = $cur.Add($k)
      [Environment]::SetEnvironmentVariable($k, [string]$e.Value, 'Process')
    }
  }
  foreach ($k in $__vmlabInitEnv) {
    if (-not $cur.Contains($k)) { [Environment]::SetEnvironmentVariable($k, $null, 'Process') }
  }
  $mPath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
  $uPath = [Environment]::GetEnvironmentVariable('Path', 'User')
  if ($mPath -or $uPath) { $env:Path = (@($mPath, $uPath) | Where-Object { $_ }) -join ';' }
}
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
