# vmlab VM operations, run by the vmlab service (as SYSTEM). It stays running as a worker: each line on stdin is one
# request (JSON); the result goes to the request's JSON result file, then '@done' on stdout. Staying warm saves loading
# PowerShell and the Hyper-V module (~1.2 s) and opening a PowerShell Direct session (~0.3 s) on every command.
# Host files are never touched here except vmlab's own folder: the service stages copies under C:\ProgramData\vmlab\tmp.
$ErrorActionPreference = 'Stop'
$data   = Join-Path $env:ProgramData 'vmlab'
$images = Join-Path $data 'images'
$clones = Join-Path $data 'clones'
$sessions = @{}
# The base images (config.json, read again for each request since images can be added): name -> file, password, ...
function Read-Images {
  $c = Get-Content (Join-Path $data 'config.json') -Raw | ConvertFrom-Json
  $script:defaultImage = if ($c.defaultImage) { $c.defaultImage } else { 'default' }
  $script:imageInfo = @{}
  if ($c.images) { foreach ($p in $c.images.PSObject.Properties) { $script:imageInfo[$p.Name] = $p.Value } }
  elseif ($c.password) { $script:imageInfo['default'] = [pscustomobject]@{ file = 'master.vhdx'; password = $c.password } }  # from vmlab 0.4
}
# The image a VM was made from: its disk is a copy-on-write child of that image's file.
function Image-Of($vmName) {
  $d = @(Get-VMHardDiskDrive -VMName $vmName)[0]
  $parent = if ($d) { (Get-VHD -Path $d.Path -ErrorAction SilentlyContinue).ParentPath }
  foreach ($k in $imageInfo.Keys) { if ($parent -and [IO.Path]::GetFileName($parent) -eq $imageInfo[$k].file) { return $k } }
}
# The 'vmlab' account's credentials in a VM (each image has its own password).
function Cred($vmName) {
  $i = Image-Of $vmName
  if (-not $i) { throw "can't tell which image $vmName was made from, so vmlab can't sign in to it" }
  New-Object PSCredential('vmlab', (ConvertTo-SecureString $imageInfo[$i].password -AsPlainText -Force))
}
function Done($obj) { $obj.ok = $true; $obj.sec = [math]::Round($sw.Elapsed.TotalSeconds, 1); $obj | ConvertTo-Json -Depth 4 | Set-Content $Result -Encoding UTF8 }
# One PowerShell Direct session per VM, reused while it still answers (a restarted or recreated VM gets a new one).
function Session {
  $s = $sessions[$Name]
  if ($s -and $s.State -eq 'Opened') { try { Invoke-Command -Session $s { } -ErrorAction Stop; return $s } catch { } }
  if ($s) { Remove-PSSession $s -ErrorAction SilentlyContinue }
  if ((Get-VM -Name $Name).State -ne 'Running') { throw "$Name is off (VMs don't start again after this PC restarts). Start it: vmlab start $Name" }
  $s = New-PSSession -VMName $Name -Credential (Cred $Name); $sessions[$Name] = $s; $s
}
# Copy-VMFile needs the VM's Guest Service Interface (on for VMs from vmlab 0.3 and later; older ones get it now).
function Enable-Gsi {
  $gsi = Get-VMIntegrationService -VMName $Name -Name 'Guest Service Interface'
  if (-not $gsi.Enabled) { Enable-VMIntegrationService -VMName $Name -Name 'Guest Service Interface' }
  for ($i = 0; $i -lt 20 -and (Get-VMIntegrationService -VMName $Name -Name 'Guest Service Interface').PrimaryStatusDescription -ne 'OK'; $i++) { Start-Sleep -Milliseconds 500 }
}
# 'vmlab ui': the job that runs vmlab-ui.exe in the VM with the caller's arguments. vmlab-ui is copied in the first
# time; its folder is named after its content, so a newer vmlab brings its own copy. The arguments travel as JSON in
# an environment variable, because PowerShell 5.1 drops double quotes from arguments it passes to a program.
function UiJob($s) {
  "`$env:VMLAB_UI_ARGS = '$($UiArgs -replace "'", "''")'`r`n& '$(Ui-Exe $s)'"
}
# vmlab-ui.exe in the VM (it also records the screen), copied in on first use.
function Ui-Exe($s) {
  $exe = Join-Path $PSScriptRoot 'vmlab-ui.exe'
  if (-not (Test-Path -LiteralPath $exe)) { throw 'this vmlab build has no UI tools (vmlab-ui.exe is missing). Release builds include them; see build.ps1.' }
  if (-not $script:uiHash) { $script:uiHash = (Get-FileHash -LiteralPath $exe).Hash.Substring(0, 16) }
  $vmExe = "C:\vmlab\ui\$($script:uiHash)\vmlab-ui.exe"
  if (-not (Invoke-Command -Session $s -ArgumentList $vmExe -ScriptBlock { param($p) Test-Path -LiteralPath $p })) {
    Enable-Gsi
    Copy-VMFile -Name $Name -SourcePath $exe -DestinationPath $vmExe -FileSource Host -CreateFullPath -Force
  }
  $vmExe
}
# 'vmlab record --start': a desktop job that starts the recorder in the background and returns once it has its first
# frame, so commands keep running while it records. Only one recording per VM at a time.
function RecordJob($s) {
  $exe = Ui-Exe $s
  $state = Invoke-Command -Session $s -ScriptBlock {
    if (@(Get-CimInstance Win32_Process -Filter "Name='vmlab-ui.exe'" | Where-Object CommandLine -match '__record').Count) { 'running' }
    elseif (Test-Path C:\vmlab\rec\result.json) { 'done' }
  }
  if ($state -eq 'running') { throw "$Name is already being recorded. Stop it first: vmlab record $Name --stop <file.mp4>" }
  if ($state -eq 'done') { throw "a finished recording of $Name hasn't been saved yet: vmlab record $Name --stop <file.mp4>" }
  $a = "'__record', '$Fps', '$MaxEdge', '$(if ($Cursor -eq 'true') { 1 } else { 0 })', '$Duration'"
  @"
`$d = 'C:\vmlab\rec'; Remove-Item `$d -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory `$d | Out-Null
`$p = Start-Process '$exe' -ArgumentList $a -WindowStyle Hidden -PassThru
`$t0 = Get-Date
while (-not (Test-Path "`$d\started") -and -not `$p.HasExited -and ((Get-Date) - `$t0).TotalSeconds -lt 20) { Start-Sleep -Milliseconds 100 }
if (Test-Path "`$d\started") { exit 0 }
`$e = if (Test-Path "`$d\result.json") { (Get-Content "`$d\result.json" -Raw | ConvertFrom-Json).error } else { 'the recorder did not start within 20 s' }
Stop-Process -Id `$p.Id -Force -ErrorAction SilentlyContinue; Remove-Item `$d -Recurse -Force -ErrorAction SilentlyContinue
[Console]::Error.WriteLine(`$e); exit 1
"@
}
# Copies a file out of the VM as plain bytes into $hostFile (a staging file the service named), keeping 5 GB free.
function Pull-File($s, $vmPath, $hostFile) {
  $budget = (New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($hostFile))).AvailableFreeSpace - 5GB
  $f = [IO.File]::Create($hostFile)
  try {
    $pos = 0L
    while ($true) {
      $chunk = Invoke-Command -Session $s -ArgumentList $vmPath, $pos -ScriptBlock {
        param($p, $o) $f = [IO.File]::OpenRead($p)
        try { $b = New-Object byte[] 16MB; $f.Position = $o; $n = $f.Read($b, 0, $b.Length); if ($n -lt $b.Length) { [Array]::Resize([ref]$b, $n) }; ,$b }
        finally { $f.Dispose() }
      }
      if ($chunk -isnot [byte[]] -or $chunk.Length -gt 16MB) { throw 'the VM sent something other than file data' }
      if ($chunk.Length -eq 0) { break }
      $pos += $chunk.Length
      if ($pos -gt $budget) { throw "not enough free disk space on this PC to copy $vmPath" }
      $f.Write($chunk, 0, $chunk.Length)
    }
  } finally { $f.Dispose() }
}
# Waits until the VM's desktop is signed in and its guest helper is running.
function Wait-Desktop {
  Progress 'Starting Windows'
  $ready = $false; $up = $false; $cred = Cred $Name
  while (-not $ready -and $sw.Elapsed.TotalSeconds -lt 300) {
    Start-Sleep 1
    try {
      $ready = Invoke-Command -VMName $Name -Credential $cred -ErrorAction Stop -ScriptBlock { (Test-Path C:\vmlab\outbox\alive.txt) -and (((Get-Date) - (Get-Item C:\vmlab\outbox\alive.txt).LastWriteTime).TotalSeconds -lt 10) }
      if (-not $up) { $up = $true; Progress 'Signing in' }
    } catch { }
  }
  if (-not $ready) { throw "VM '$Name' did not reach its desktop within 5 minutes" }
}
# Lines starting with '@progress ' are passed on to the caller while the request runs.
function Progress($m) { Write-Output "@progress $m" }

# Reads a job's output file in the VM, at most its last 256 KB, so a job that prints gigabytes can't flood this PC.
$Tail = @'
param($f)
if (-not (Test-Path -LiteralPath $f)) { return '' }
$s = [IO.File]::Open($f, 'Open', 'Read', 'ReadWrite')
try {
  $n = [int][Math]::Min($s.Length, 256KB); $s.Position = $s.Length - $n
  $b = New-Object byte[] $n; $null = $s.Read($b, 0, $n)
  $t = [Text.Encoding]::UTF8.GetString($b).TrimStart([char]0xFEFF)
  if ($s.Length -gt $n) { "...(only the last 256 KB of output is shown)...`n" + $t } else { $t }
} finally { $s.Dispose() }
'@

# Every job runs through this wrapper so output is UTF-8 and the exit code is the script's own 'exit N' or, failing
# that, the exit code of the last program it ran (like cmd and bash). A script that throws exits with 1.
# '| Out-Default' flushes formatted output (tables) before 'exit'; without it PowerShell 5.1 drops that output.
# -Desktop: jobs run from a hidden background process, so once any window has been in front, Windows keeps the windows
# a job opens behind it, and UI automation refuses to act on them. An Alt key press lifts that lock; Alt+F15 does it
# without opening menus or showing focus rectangles in the app that has focus.
function Wrapper($scriptPath, [switch]$Desktop) {
  $unlock = if ($Desktop) { "try { (New-Object -ComObject WScript.Shell).SendKeys('%{F15}') } catch { }`r`n" } else { '' }
  "[Console]::OutputEncoding = New-Object Text.UTF8Encoding `$false`r`n$unlock& '$scriptPath' | Out-Default`r`nexit `$LASTEXITCODE"
}

. (Join-Path $PSScriptRoot 'network.ps1')

# A VM's Notes say 'vmlab;<SID of the user who created it>'. Only that user can use it, or with -AllowAdmin also an
# elevated administrator. VMs made by vmlab 0.2 and earlier say just 'vmlab' and are shared by all vmlab users.
function Test-Owner([string]$notes, [string]$owner, [string]$admin, [switch]$AllowAdmin) {
  $notes -eq 'vmlab' -or ($owner -and $notes -eq "vmlab;$owner") -or ($AllowAdmin -and $admin -eq 'true' -and $notes -like 'vmlab;*')
}

function Invoke-Request([string]$Verb, [string]$Name, [string]$Script, [string]$Src, [string]$Dst,
                        [int]$Timeout = 600, [int]$Cpu = 4, [int]$MemGB = 4, [string]$Offline, [string]$Owner, [string]$Admin, [string]$UiArgs, [int]$Fps = 15, [int]$MaxEdge, [string]$Cursor, [int]$Duration, [string]$Image, [string]$NewImage, [string]$Result) {
$sw = [Diagnostics.Stopwatch]::StartNew()
try {
  Read-Images
  # Only the caller's own vmlab VMs can be touched; other VMs on this PC are off limits.
  if ($Verb -notin 'new', 'list', 'images', 'image-rm') {
    $vm = Get-VM -Name $Name -ErrorAction SilentlyContinue
    if (-not $vm -or -not (Test-Owner $vm.Notes $Owner $Admin -AllowAdmin)) {
      $mine = @(Get-VM | Where-Object { Test-Owner $_.Notes $Owner $Admin } | ForEach-Object Name)
      throw $(if ($mine) { "no VM named '$Name'. Your VMs: $($mine -join ', ')" } else { "no VM named '$Name'. You have no VMs yet." })
    }
  }
  switch ($Verb) {
    'new' {
      if (-not $Owner) { throw 'missing owner' }
      if (-not $Name) { $Name = 'vm-' + [guid]::NewGuid().ToString('N').Substring(0, 6) }
      if (Get-VM -Name $Name -ErrorAction SilentlyContinue) { throw "a VM named '$Name' already exists" }
      # VM memory is reserved up front, and its disk grows as Windows runs: keep room for this PC.
      $freeGB = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
      if ($freeGB -lt $MemGB + 2) { throw ('not enough free memory for a {0} GB VM ({1:N1} GB free). Delete VMs you no longer need: vmlab list' -f $MemGB, $freeGB) }
      New-Item -ItemType Directory -Force $clones | Out-Null
      $diskGB = (New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($clones))).AvailableFreeSpace / 1GB
      if ($diskGB -lt 20) { throw ('not enough free disk space for a VM ({0:N0} GB free, 20 GB needed)' -f $diskGB) }
      if (-not $Image) { $Image = $defaultImage }
      if (-not $imageInfo[$Image]) { throw "no image named '$Image'. Images: $($imageInfo.Keys -join ', ') (see: vmlab images)" }
      $base = Join-Path $images $imageInfo[$Image].file
      if (-not (Test-Path -LiteralPath $base)) { throw "the file of image '$Image' is missing: $base" }
      Progress "Creating $Name from image '$Image' ($Cpu $(if ($Cpu -eq 1) { 'core' } else { 'cores' }), $MemGB GB)"
      $vhd = Join-Path $clones "$Name.vhdx"
      try {
      New-VHD -Path $vhd -ParentPath $base -Differencing | Out-Null
      New-VM -Name $Name -Generation 2 -MemoryStartupBytes ([int64]$MemGB * 1GB) -VHDPath $vhd -SwitchName 'Default Switch' | Out-Null
      # Throwaway: turned off (not saved) when the PC shuts down, and not started again afterwards.
      Set-VM -Name $Name -ProcessorCount $Cpu -StaticMemory -AutomaticCheckpointsEnabled $false -AutomaticStopAction TurnOff -AutomaticStartAction Nothing -Notes "vmlab;$Owner"
      try { Set-VMKeyProtector -VMName $Name -NewLocalKeyProtector; Enable-VMTPM -VMName $Name } catch { }
      try { Set-VMVideo -VMName $Name -HorizontalResolution 1920 -VerticalResolution 1080 -ResolutionType Single } catch { }
      # Offline: no network adapter at all. Otherwise internet only.
      if ($Offline -eq 'true') { Remove-VMNetworkAdapter -VMName $Name } else { Set-InternetOnly $Name }
      # Lets the host copy files into the VM with Copy-VMFile (host to guest only; the VM can't use it to reach the host).
      Enable-VMIntegrationService -VMName $Name -Name 'Guest Service Interface'
      Start-VM -Name $Name
      Wait-Desktop
      } catch {
        # Leave nothing behind: this VM and disk were made by this request (the name was free).
        Get-VM -Name $Name -ErrorAction SilentlyContinue | ForEach-Object { Stop-VM -VM $_ -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VM -VM $_ -Force }
        Remove-Item -LiteralPath $vhd -Force -ErrorAction SilentlyContinue
        throw
      }
      # Which Windows the image is, for 'vmlab images' (the service saves it the first time).
      $os = Invoke-Command -Session (Session) -ScriptBlock {
        $v = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
        "$((Get-CimInstance Win32_OperatingSystem).Caption -replace '^Microsoft ', ''), $($v.CurrentBuild).$($v.UBR)"
      }
      Done @{ name = $Name; image = $Image; cpu = $Cpu; memGB = $MemGB; windows = "$os" }
    }
    'images' {
      $use = @{}; foreach ($v in Get-VM | Where-Object Notes -match '^vmlab(;|$)') { $i = Image-Of $v.Name; if ($i) { $use[$i]++ } }
      Done @{ images = @($imageInfo.Keys | Sort-Object | ForEach-Object {
        $p = Join-Path $images $imageInfo[$_].file
        @{ name = $_; sizeGB = [math]::Round($(if (Test-Path -LiteralPath $p) { (Get-Item -LiteralPath $p).Length } else { 0 }) / 1GB, 1); vms = [int]$use[$_]; exists = (Test-Path -LiteralPath $p) }
      }) }
    }
    'image-rm' {
      # Any user's VM made from it keeps it, since the VM's disk only holds changes on top of the image.
      if (-not $imageInfo[$Image]) { throw "no image named '$Image'" }
      $using = @(Get-VM | Where-Object Notes -match '^vmlab(;|$)' | Where-Object { (Image-Of $_.Name) -eq $Image } | ForEach-Object Name)
      if ($using) { throw "image '$Image' is used by $($using.Count) VM(s) ($($using -join ', ')). Delete them first: vmlab rm <vm>" }
      $p = Join-Path $images $imageInfo[$Image].file
      if (Test-Path -LiteralPath $p) { Set-ItemProperty -LiteralPath $p IsReadOnly $false; Remove-Item -LiteralPath $p -Force }
      Done @{}
    }
    'image-save' {
      # A VM's disk, merged with its image, becomes a new image. The VM must have been shut down cleanly ('vmlab stop',
      # not turned off), so Windows has written everything to disk. Its 'vmlab' account and password stay as they are.
      if (-not $NewImage) { throw 'missing image name' }
      if ($imageInfo[$NewImage]) { throw "an image named '$NewImage' already exists" }
      $src = Image-Of $Name
      if (-not $src) { throw "can't tell which image $Name was made from" }
      $dst = Join-Path $images "$NewImage.vhdx"
      if (Test-Path -LiteralPath $dst) { throw "$dst already exists" }
      if ($sessions[$Name]) { Remove-PSSession $sessions[$Name] -ErrorAction SilentlyContinue; $sessions.Remove($Name) }
      if ((Get-VM -Name $Name).State -ne 'Off') { throw "$Name is running. Shut it down cleanly first, so Windows has written everything to its disk: vmlab stop $Name" }
      Progress "Saving $Name as image '$NewImage' (a few minutes)"
      try { Convert-VHD -Path (@(Get-VMHardDiskDrive -VMName $Name)[0].Path) -DestinationPath $dst -VHDType Dynamic }
      catch { Remove-Item -LiteralPath $dst -Force -ErrorAction SilentlyContinue; throw }
      Set-ItemProperty -LiteralPath $dst IsReadOnly $true
      Done @{ source = $src; file = "$NewImage.vhdx"; sizeGB = [math]::Round((Get-Item -LiteralPath $dst).Length / 1GB, 1) }
    }
    { $_ -in 'exec', 'ui', 'record-start' } {
      $id = 'job-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
      $s = Session
      if (-not (Invoke-Command -Session $s -ScriptBlock { @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object CommandLine -match 'guest-helper').Count })) {
        throw "$Name's desktop helper isn't running, so nothing can run on its desktop. Recreate the VM: vmlab rm $Name; vmlab new $Name"
      }
      $code = switch ($Verb) { 'ui' { UiJob $s } 'record-start' { RecordJob $s } default { Get-Content $Script -Raw } }
      $wrap = "# timeout=$Timeout`r`n" + (Wrapper "C:\vmlab\outbox\$id.script.ps1" -Desktop)
      Invoke-Command -Session $s -ArgumentList $id, $code, $wrap -ScriptBlock {
        param($id, $b, $w)
        Set-Content "C:\vmlab\outbox\$id.script.ps1" $b -Encoding UTF8
        Set-Content "C:\vmlab\inbox\$id.tmp" $w -Encoding UTF8; Move-Item "C:\vmlab\inbox\$id.tmp" "C:\vmlab\inbox\$id.ps1"
      }
      $r = Invoke-Command -Session $s -ArgumentList $id, ($Timeout + 30), $Tail -ScriptBlock {
        param($id, $limit, $tail) $t0 = Get-Date
        while (-not (Test-Path "C:\vmlab\outbox\$id.exit") -and ((Get-Date) - $t0).TotalSeconds -lt $limit) { Start-Sleep -Milliseconds 50 }
        $read = [scriptblock]::Create($tail)
        $r = @{ stdout = & $read "C:\vmlab\outbox\$id.out"; stderr = & $read "C:\vmlab\outbox\$id.err"; exit = (& $read "C:\vmlab\outbox\$id.exit").Trim() }
        if ($r.exit) { Remove-Item "C:\vmlab\outbox\$id.*" -Force -ErrorAction SilentlyContinue }
        $r
      }
      if ($Verb -eq 'record-start') {
        if ($r.exit -ne '0') { throw $(if ("$($r.stderr)".Trim()) { "$($r.stderr)".Trim() } else { "the recording didn't start ($($r.exit))" }) }
        Done @{}
      }
      Done @{ exit = $(if ($r.exit) { $r.exit } else { 'no result (VM busy?)' }); stdout = "$($r.stdout)"; stderr = "$($r.stderr)" }
    }
    'record-stop' {
      # Asks the recorder to stop (it finishes the MP4 first), then copies the MP4 out like 'cp' does.
      $s = Session
      $res = Invoke-Command -Session $s -ScriptBlock {
        $d = 'C:\vmlab\rec'
        $running = @(Get-CimInstance Win32_Process -Filter "Name='vmlab-ui.exe'" | Where-Object CommandLine -match '__record').Count
        if (-not $running -and -not (Test-Path "$d\result.json")) { return 'none' }
        if ($running) { New-Item -ItemType File "$d\stop" -Force | Out-Null }
        $t0 = Get-Date
        while (-not (Test-Path "$d\result.json") -and ((Get-Date) - $t0).TotalSeconds -lt 120) { Start-Sleep -Milliseconds 200 }
        if (Test-Path "$d\result.json") { Get-Content "$d\result.json" -Raw } else { 'timeout' }
      }
      if ($res -eq 'none') { throw "$Name isn't being recorded. Start a recording first: vmlab record $Name --start" }
      if ($res -eq 'timeout') { throw "the recorder in $Name didn't finish within 2 minutes" }
      $rec = $res | ConvertFrom-Json
      try {
        if (-not $rec.ok) { throw "the recording failed: $($rec.error)" }
        Pull-File $s 'C:\vmlab\rec\recording.mp4' $Dst
      } finally { Invoke-Command -Session $s -ScriptBlock { Remove-Item C:\vmlab\rec -Recurse -Force -ErrorAction SilentlyContinue } }
      Done @{ frames = $rec.frames; fps = $rec.fps; width = $rec.width; height = $rec.height; seconds = $rec.seconds; bytes = $rec.bytes; stopReason = $rec.stopReason }
    }
    'exec-admin' {
      # Same wrapper as 'exec', run elevated in a PowerShell Direct session (no desktop), with the same time limit.
      $id = 'job-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
      $r = Invoke-Command -Session (Session) -ArgumentList $id, (Get-Content $Script -Raw), (Wrapper "C:\vmlab\admin\$id.script.ps1"), $Timeout, $Tail -ScriptBlock {
        param($id, $b, $w, $timeout, $tail)
        $dir = 'C:\vmlab\admin'; New-Item -ItemType Directory -Force $dir | Out-Null
        Set-Content "$dir\$id.script.ps1" $b -Encoding UTF8; Set-Content "$dir\$id.ps1" $w -Encoding UTF8
        $p = Start-Process powershell.exe -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "$dir\$id.ps1") -WindowStyle Hidden -PassThru `
          -RedirectStandardOutput "$dir\$id.out" -RedirectStandardError "$dir\$id.err"
        $null = $p.Handle
        if (-not $p.WaitForExit($timeout * 1000)) { & taskkill /PID $p.Id /T /F | Out-Null; $exit = 'timeout' } else { $p.WaitForExit(); $exit = "$($p.ExitCode)" }
        $read = [scriptblock]::Create($tail)
        $r = @{ stdout = & $read "$dir\$id.out"; stderr = & $read "$dir\$id.err"; exit = $exit }
        Remove-Item "$dir\$id.*" -Force -ErrorAction SilentlyContinue
        $r
      }
      Done @{ exit = $r.exit; stdout = "$($r.stdout)"; stderr = "$($r.stderr)" }
    }
    'stop' {
      # A clean Windows shutdown. The VM and its disk stay, so 'vmlab start' brings back everything copied into it.
      if ($sessions[$Name]) { Remove-PSSession $sessions[$Name] -ErrorAction SilentlyContinue; $sessions.Remove($Name) }
      if ($vm.State -ne 'Off') { Progress "Shutting down $Name"; Stop-VM -Name $Name -Force }
      Done @{}
    }
    'console' {
      # For 'vmlab open': vmconnect would start an enhanced session (Remote Desktop), which asks for the password and
      # signs in a second time. With Remote Desktop off in the VM, it shows the signed-in desktop (a basic session).
      # vmlab itself never uses Remote Desktop (it uses PowerShell Direct).
      Invoke-Command -Session (Session) -ScriptBlock {
        foreach ($svc in 'TermService', 'vmicrdv') {
          if ((Get-Service $svc -ErrorAction SilentlyContinue).StartType -ne 'Disabled') { Set-Service $svc -StartupType Disabled; Stop-Service $svc -Force -ErrorAction SilentlyContinue }
        }
      }
      Done @{}
    }
    'start' {
      # VMs are turned off when this PC shuts down; this brings one back to its signed-in desktop.
      if ($vm.State -ne 'Running') { Start-VM -Name $Name }
      Wait-Desktop
      Done @{}
    }
    'cancel' {
      # The caller went away (Ctrl+C): stop its job in the VM so the next command doesn't wait for it.
      Invoke-Command -VMName $Name -Credential (Cred $Name) -ScriptBlock {
        Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object CommandLine -match 'C:\\vmlab\\(outbox|admin)\\job-' |
          ForEach-Object { & taskkill /PID $_.ProcessId /T /F | Out-Null }
      }
      Done @{}
    }
    'cp-in' {
      # Copy-VMFile is ~4x faster than copying over PowerShell Direct. A folder travels as one zip (many small files
      # are slow to send one by one), and its contents go into $Dst, so copying it again updates it instead of nesting.
      Enable-Gsi
      $s = Session
      if (Test-Path -LiteralPath $Src -PathType Container) {
        $zip = "$Src.zip"; $vmZip = "C:\vmlab\in\$([guid]::NewGuid().ToString('N')).zip"
        [IO.Compression.ZipFile]::CreateFromDirectory($Src, $zip, [IO.Compression.CompressionLevel]::NoCompression, $false)
        Copy-VMFile -Name $Name -SourcePath $zip -DestinationPath $vmZip -FileSource Host -CreateFullPath -Force
        Invoke-Command -Session $s -ArgumentList $vmZip, $Dst -ScriptBlock {
          param($z, $d)
          Add-Type -AssemblyName System.IO.Compression.FileSystem
          New-Item -ItemType Directory -Force $d | Out-Null
          $a = [IO.Compression.ZipFile]::OpenRead($z)
          try {
            foreach ($e in $a.Entries) {
              $t = Join-Path $d $e.FullName
              if (-not $e.Name) { New-Item -ItemType Directory -Force $t | Out-Null; continue }  # folder entry
              New-Item -ItemType Directory -Force (Split-Path $t) | Out-Null
              [IO.Compression.ZipFileExtensions]::ExtractToFile($e, $t, $true)
            }
          } finally { $a.Dispose(); Remove-Item $z -Force }
        }
      } else {
        # Copying a file onto an existing folder puts it inside that folder.
        $target = Invoke-Command -Session $s -ArgumentList $Dst, (Split-Path $Src -Leaf) -ScriptBlock { param($d, $leaf) if (Test-Path -LiteralPath $d -PathType Container) { Join-Path $d $leaf } else { $d } }
        Copy-VMFile -Name $Name -SourcePath $Src -DestinationPath $target -FileSource Host -CreateFullPath -Force
      }
      Done @{}
    }
    'cp-out' {
      # The VM only sends bytes; it never names a file on this PC. A folder comes as one zip (also faster than many
      # small files), which the service unpacks as the caller after checking every name in it. $Dst is a staging file
      # the service named.
      $s = Session
      $item = Invoke-Command -Session $s -ArgumentList $Src -ScriptBlock {
        param($p)
        $i = Get-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
        if (-not $i) { throw "not found in the VM: $p" }
        if (-not $i.PSIsContainer) { return @{ path = $i.FullName; dir = $false } }
        if (-not $i.Parent) { throw "can't copy a whole drive out of the VM; copy a folder" }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $z = "C:\vmlab\out-$([guid]::NewGuid().ToString('N')).zip"
        [IO.Compression.ZipFile]::CreateFromDirectory($i.FullName, $z, [IO.Compression.CompressionLevel]::NoCompression, $false)
        @{ path = $z; dir = $true }
      }
      try { Pull-File $s $item.path $Dst }
      finally {
        if ($item.dir) { Invoke-Command -Session $s -ArgumentList $item.path -ScriptBlock { param($z) Remove-Item -LiteralPath $z -Force -ErrorAction SilentlyContinue } }
      }
      Done @{ dir = [bool]$item.dir }
    }
    'screenshot' {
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
      if ($sessions[$Name]) { Remove-PSSession $sessions[$Name] -ErrorAction SilentlyContinue; $sessions.Remove($Name) }
      Stop-VM -Name $Name -TurnOff -Force -ErrorAction SilentlyContinue
      Remove-VM -Name $Name -Force
      Remove-Item (Join-Path $clones "$Name.vhdx") -Force -ErrorAction SilentlyContinue
      Done @{}
    }
    'list' { Done @{ vms = @(Get-VM | Where-Object { Test-Owner $_.Notes $Owner $Admin } | ForEach-Object { @{ name = $_.Name; state = "$($_.State)"; uptime = [int]$_.Uptime.TotalMinutes; cpu = $_.ProcessorCount; memGB = [int]($_.MemoryStartup / 1GB); image = "$(Image-Of $_.Name)" } }) } }
    default { throw "unknown verb $Verb" }
  }
} catch {
  @{ ok = $false; error = $_.Exception.Message } | ConvertTo-Json | Set-Content $Result -Encoding UTF8
}
}

# Load the Hyper-V module, System.Drawing and zip support now, so the first request is fast too.
$null = Get-VM -Name 'vmlab-warmup' -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.Drawing, System.IO.Compression.FileSystem
while ($null -ne ($line = [Console]::In.ReadLine())) {
  $r = $line | ConvertFrom-Json
  $p = @{}; foreach ($k in $r.PSObject.Properties) { $p[$k.Name] = $k.Value }
  Invoke-Request @p
  [Console]::Out.WriteLine('@done')
}
