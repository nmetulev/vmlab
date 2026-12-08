# Pre-spawned single-use PowerShell worker child process (used by guest-helper.ps1 for desktop exec and by
# vmlab-core.ps1 for exec --admin). Starts idle in the background so PowerShell startup (~600-960 ms) is paid
# off the critical path, while giving every job full OS-process isolation: Add-Type never leaks, [Console]::WriteLine
# is captured, [Environment]::Exit(N) exits only this child process, and default CWD is C:\Windows\System32.
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
[Console]::Out.WriteLine('@ready')
[Console]::Out.Flush()
$scriptPath = [Console]::In.ReadLine()
if (-not $scriptPath) { exit 0 }
# Refresh Machine + User PATH from the registry so pre-spawned warm spares see tools installed by prior jobs.
$mPath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
$uPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if ($mPath -or $uPath) { $env:Path = (@($mPath, $uPath) | Where-Object { $_ }) -join ';' }
$global:LASTEXITCODE = 0
try {
  & $scriptPath | Out-Default
} catch {
  [Console]::Error.Write(($_ | Out-String -Width 4096))
  exit 1
}
exit $LASTEXITCODE
