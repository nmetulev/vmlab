# vmlab guest helper. Baked into the image; starts at sign-in (logon task) inside the signed-in desktop session, so
# commands it runs can use the UI (automation, screen recording). Runs each C:\vmlab\inbox\<id>.ps1 one at a time and
# writes <id>.out, <id>.err and <id>.exit to C:\vmlab\outbox. A first line "# timeout=<sec>" sets the time limit.
$in = 'C:\vmlab\inbox'; $out = 'C:\vmlab\outbox'
New-Item -ItemType Directory -Force $in, $out | Out-Null
while ($true) {
  Set-Content "$out\alive.txt" (Get-Date -Format o)
  foreach ($f in Get-ChildItem $in -Filter *.ps1 | Sort-Object LastWriteTime) {
    $id = $f.BaseName; $run = "$out\$id.ps1"
    Move-Item $f.FullName $run -Force
    $timeout = 600
    if ((Get-Content $run -TotalCount 1) -match '^#\s*timeout=(\d+)') { $timeout = [int]$Matches[1] }
    $p = Start-Process powershell.exe -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $run) -WindowStyle Hidden -PassThru `
      -RedirectStandardOutput "$out\$id.out" -RedirectStandardError "$out\$id.err"
    $null = $p.Handle
    if (-not $p.WaitForExit($timeout * 1000)) { & taskkill /PID $p.Id /T /F | Out-Null; Set-Content "$out\$id.exit" 'timeout' }
    else { $p.WaitForExit(); Set-Content "$out\$id.exit" "$($p.ExitCode)" }
  }
  Start-Sleep -Milliseconds 300
}
