# vmlab guest helper (v3). Baked into new images and auto-upgraded on already-built images; starts at sign-in
# (logon task 'vmlab-guest') inside the signed-in interactive desktop session so commands, UI automation, and screen
# recording run on the real desktop.
# Listens on a single hardened local named pipe \\.\pipe\vmlab-desktop (FILE_FLAG_FIRST_PIPE_INSTANCE, max 1 instance,
# user ACL ReadWrite only without CreateNewInstance, reused via Disconnect() so no squatter can claim the name):
#   - op='exec':         runs PowerShell scripts in a pre-spawned warm spare powershell.exe child (C:\vmlab\job-worker.ps1)
#                        giving full OS-process isolation (Add-Type, [Console]::WriteLine, [Environment]::Exit, CWD)
#   - op='ui':           launches vmlab-ui.exe directly via Process.Start (no child powershell.exe spawn)
#   - op='record-start': launches vmlab-ui.exe __record detached from job cancellation and waits for the first frame
#   - op='ping':         health/version/PID check
# Updates C:\vmlab\outbox\alive.txt for liveness detection (does not poll legacy C:\vmlab\inbox jobs).
$ErrorActionPreference = 'Stop'
$out = 'C:\vmlab\outbox'
New-Item -ItemType Directory -Force $out -ErrorAction SilentlyContinue | Out-Null

Add-Type -AssemblyName System.Web.Extensions
Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

public static class VmlabGuestNet {
    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafePipeHandle CreateNamedPipeW(
        string lpName, uint dwOpenMode, uint dwPipeMode, uint nMaxInstances,
        uint nOutBufferSize, uint nInBufferSize, uint nDefaultTimeOut, ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CancelIoEx(SafeHandle hFile, IntPtr lpOverlapped);

    public static NamedPipeServerStream CreateHardenedServer(string pipeName, PipeSecurity security) {
        byte[] sd = security.GetSecurityDescriptorBinaryForm();
        GCHandle pin = GCHandle.Alloc(sd, GCHandleType.Pinned);
        try {
            var sa = new SECURITY_ATTRIBUTES {
                nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)),
                lpSecurityDescriptor = pin.AddrOfPinnedObject(),
                bInheritHandle = 0
            };
            // PIPE_ACCESS_DUPLEX (0x3) | FILE_FLAG_OVERLAPPED (0x40000000) | FILE_FLAG_FIRST_PIPE_INSTANCE (0x00080000)
            SafePipeHandle h = CreateNamedPipeW(@"\\.\pipe\" + pipeName, 0x40080003u, 0u, 1u, 65536u, 65536u, 0u, ref sa);
            if (h.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return new NamedPipeServerStream(PipeDirection.InOut, true, false, h);
        } finally {
            pin.Free();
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

    public static void WriteLineBounded(PipeStream pipe, string line, int timeoutMs, bool waitForClose) {
        var data = Encoding.UTF8.GetBytes(line + "\n");
        var t = pipe.WriteAsync(data, 0, data.Length);
        if (!t.Wait(timeoutMs)) {
            try { CancelIoEx(pipe.SafePipeHandle, IntPtr.Zero); } catch { }
            try { t.Wait(200); } catch { }
            throw new TimeoutException("pipe write timed out");
        }
        t.GetAwaiter().GetResult();
        if (waitForClose) {
            // Wait briefly for client to finish reading and close its end (EOF) so Disconnect() does not discard buffered bytes.
            var eofBuf = new byte[1];
            try {
                var rt = pipe.ReadAsync(eofBuf, 0, 1);
                if (!rt.Wait(Math.Min(timeoutMs, 5000))) {
                    try { CancelIoEx(pipe.SafePipeHandle, IntPtr.Zero); } catch { }
                    try { rt.Wait(200); } catch { }
                }
            } catch { }
        }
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

$script:js = New-Object System.Web.Script.Serialization.JavaScriptSerializer
$script:js.MaxJsonLength = 16777216
function To-Json($obj) { $script:js.Serialize($obj) }
function From-Json([string]$s) { $script:js.DeserializeObject($s) }

function Get-ShortSha256([string]$Path) {
  if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return '' }
  try { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.Substring(0, 16) } catch { '' }
}

function Get-HelperVersionHash([string]$HelperPath, [string]$WorkerPath) {
  $hHash = Get-ShortSha256 $HelperPath
  if (-not $hHash) { $hHash = 'v3' }
  $wHash = Get-ShortSha256 $WorkerPath
  if ($wHash) { "$hHash-$wHash" } else { $hHash }
}

$script:workerPath = 'C:\vmlab\job-worker.ps1'
$script:loadedHelperHash = Get-ShortSha256 $PSCommandPath
if (-not $script:loadedHelperHash) { $script:loadedHelperHash = 'v3' }
$script:myHash = Get-HelperVersionHash $PSCommandPath $script:workerPath
Set-Content -LiteralPath "$out\helper.ver" -Value $script:myHash -Encoding ASCII
Set-Content -LiteralPath "$out\alive.txt" -Value (Get-Date -Format o) -Encoding ASCII
Remove-Item "$out\upgrade-helper.*" -Force -ErrorAction SilentlyContinue

[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
$script:wsh = try { New-Object -ComObject WScript.Shell } catch { $null }
function Unlock-DesktopFocus {
  if ($script:wsh) { try { $null = $script:wsh.SendKeys('%{F15}') } catch { } }
}

# Pool of pre-spawned warm spare powershell.exe child processes so desktop exec avoids PowerShell startup latency
# while keeping full v0.4.0 OS-process isolation per job.
$script:spares = New-Object System.Collections.Generic.Queue[hashtable]
function Start-SpareWorker([string]$WorkerHash = '') {
  $wHash = if ($WorkerHash) { $WorkerHash } else { Get-ShortSha256 $script:workerPath }
  $psi = New-Object System.Diagnostics.ProcessStartInfo 'powershell.exe'
  $psi.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $script:workerPath + '"'
  $psi.WorkingDirectory = 'C:\Windows\System32'
  $psi.UseShellExecute = $false
  $psi.CreateNoWindow = $true
  $psi.RedirectStandardInput = $true
  $psi.RedirectStandardOutput = $true
  $psi.RedirectStandardError = $true
  $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
  $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
  $p = [System.Diagnostics.Process]::Start($psi)
  @{ P = $p; ReadyTask = $p.StandardOutput.ReadLineAsync(); WorkerHash = $wHash }
}
function Ensure-Spares([int]$count = 1, [string]$CurrentHash = '') {
  if (-not (Test-Path -LiteralPath $script:workerPath)) { return }
  $curHash = if ($CurrentHash) { $CurrentHash } else { Get-ShortSha256 $script:workerPath }
  # Drop any dead or stale (worker script updated or unreadable hash) spares before topping up.
  $alive = New-Object System.Collections.Generic.Queue[hashtable]
  while ($script:spares.Count -gt 0) {
    $sp = $script:spares.Dequeue()
    if (-not $sp.P.HasExited -and $curHash -and $sp.WorkerHash -eq $curHash) {
      $alive.Enqueue($sp)
    } else {
      try { if (-not $sp.P.HasExited) { $sp.P.Kill() } } catch { }
      try { $sp.P.Dispose() } catch { }
    }
  }
  $script:spares = $alive
  while ($script:spares.Count -lt $count) {
    try { $script:spares.Enqueue((Start-SpareWorker $curHash)) } catch { break }
  }
}
function Take-SpareWorker {
  $curHash = Get-ShortSha256 $script:workerPath
  $picked = $null
  while ($script:spares.Count -gt 0) {
    $sp = $script:spares.Dequeue()
    if (-not $sp.P.HasExited -and $curHash -and $sp.WorkerHash -eq $curHash) { $picked = $sp; break }
    try { if (-not $sp.P.HasExited) { $sp.P.Kill() } } catch { }
    try { $sp.P.Dispose() } catch { }
  }
  if ($null -eq $picked) { $picked = Start-SpareWorker $curHash }
  # Top up 1 spare immediately in parallel while this job executes so back-to-back calls hit a warm spare.
  Ensure-Spares 1 $curHash
  $picked
}
function Invoke-HelperPing {
  $curW = Get-ShortSha256 $script:workerPath
  Ensure-Spares 1 $curW
  $script:myHash = if ($curW) { "$($script:loadedHelperHash)-$curW" } else { $script:loadedHelperHash }
  try { Set-Content -LiteralPath "$out\helper.ver" -Value $script:myHash -Encoding ASCII } catch { }
  @{ ok = $true; ver = $script:myHash; pid = $PID }
}
function Stop-AllSpares {
  while ($script:spares.Count -gt 0) {
    $sp = $script:spares.Dequeue()
    try { if (-not $sp.P.HasExited) { $sp.P.Kill() } } catch { }
    try { $sp.P.Dispose() } catch { }
  }
}

function Invoke-FastExec([string]$JobId, [string]$Code, [int]$TimeoutSec) {
  if (-not $JobId) { $JobId = 'job-' + [guid]::NewGuid().ToString('N').Substring(0, 8) }
  $cancelFlag = "C:\vmlab\cancel\cancel-$JobId.flag"
  Unlock-DesktopFocus
  $jobScript = "$out\$JobId.script.ps1"
  Set-Content -LiteralPath $jobScript -Value $Code -Encoding UTF8
  $sp = Take-SpareWorker
  $p = $sp.P
  $outCap = $null; $errCap = $null
  try {
    if (-not $sp.ReadyTask.Wait(15000) -or $sp.ReadyTask.Result -ne '@ready') {
      try { & taskkill /PID $p.Id /T /F 2>$null | Out-Null } catch { }
      throw 'warm PowerShell worker did not become ready'
    }
    $outCap = New-Object VmlabGuestNet+TailCapture ($p.StandardOutput, 262144)
    $errCap = New-Object VmlabGuestNet+TailCapture ($p.StandardError, 262144)
    $p.StandardInput.WriteLine($jobScript)
    $p.StandardInput.Close()
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $timedOut = $false; $cancelled = $false
    while (-not $p.WaitForExit(50)) {
      if ($sw.Elapsed.TotalSeconds -ge $TimeoutSec) { $timedOut = $true; break }
      if ([IO.File]::Exists($cancelFlag)) { $cancelled = $true; break }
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
    try { $p.Dispose() } catch { }
    Remove-Item -LiteralPath $jobScript -Force -ErrorAction SilentlyContinue
  }
}

function Invoke-FastUi([string]$JobId, [string]$Exe, [string]$UiArgs, [int]$TimeoutSec) {
  if (-not $JobId) { $JobId = 'job-' + [guid]::NewGuid().ToString('N').Substring(0, 8) }
  $cancelFlag = "C:\vmlab\cancel\cancel-$JobId.flag"
  Unlock-DesktopFocus
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = $Exe
  $psi.UseShellExecute = $false
  $psi.CreateNoWindow = $true
  $psi.RedirectStandardOutput = $true
  $psi.RedirectStandardError = $true
  $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
  $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
  $psi.EnvironmentVariables['VMLAB_UI_ARGS'] = $UiArgs
  $p = [System.Diagnostics.Process]::Start($psi)
  $outCap = $null; $errCap = $null
  try {
    $outCap = New-Object VmlabGuestNet+TailCapture ($p.StandardOutput, 262144)
    $errCap = New-Object VmlabGuestNet+TailCapture ($p.StandardError, 262144)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $timedOut = $false; $cancelled = $false
    while (-not $p.WaitForExit(50)) {
      if ($sw.Elapsed.TotalSeconds -ge $TimeoutSec) { $timedOut = $true; break }
      if ([IO.File]::Exists($cancelFlag)) { $cancelled = $true; break }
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
    try { $p.Dispose() } catch { }
  }
}

function Invoke-RecordStart([string]$Exe, [int]$Fps, [int]$MaxEdge, [int]$Cursor, [int]$Duration) {
  $d = 'C:\vmlab\rec'
  if (Test-Path -LiteralPath $d) {
    Get-ChildItem -LiteralPath $d -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
  } else {
    New-Item -ItemType Directory -Force $d | Out-Null
  }
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = $Exe
  $psi.Arguments = "__record $Fps $MaxEdge $Cursor $Duration"
  $psi.UseShellExecute = $false
  $psi.CreateNoWindow = $true
  $p = [System.Diagnostics.Process]::Start($psi)
  try {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath "$d\started") -and -not $p.HasExited -and $sw.Elapsed.TotalSeconds -lt 20) {
      Start-Sleep -Milliseconds 100
    }
    if (Test-Path -LiteralPath "$d\started") {
      return @{ exit = '0'; stdout = ''; stderr = '' }
    }
    $err = if (Test-Path -LiteralPath "$d\result.json") {
      try { (Get-Content -LiteralPath "$d\result.json" -Raw | ConvertFrom-Json).error } catch { 'the recorder failed to start' }
    } else { 'the recorder did not start within 20 s' }
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    Get-ChildItem -LiteralPath $d -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    return @{ exit = '1'; stdout = ''; stderr = "$err" }
  } finally {
    $p.Dispose()
  }
}

# Restrict pipe access strictly: SYSTEM & Administrators FullControl; signed-in user ReadWrite ONLY (no CreateNewInstance).
function New-GuestPipeSecurity {
  $sec = New-Object System.IO.Pipes.PipeSecurity
  $sec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'), [System.IO.Pipes.PipeAccessRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow)))
  $sec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule((New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'), [System.IO.Pipes.PipeAccessRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow)))
  $sec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule(([Security.Principal.WindowsIdentity]::GetCurrent().User), [System.IO.Pipes.PipeAccessRights]::ReadWrite, [System.Security.AccessControl.AccessControlType]::Allow)))
  $sec
}
$pipeSec = New-GuestPipeSecurity

# Serialize startup with a per-session named mutex so simultaneous Run-key / logon-task launches never mutually kill.
$startMtx = New-Object System.Threading.Mutex($false, 'Local\vmlab-guest-helper-startup')
$gotStartMtx = $false
$pipe = $null
try {
  try { $gotStartMtx = $startMtx.WaitOne(15000) } catch [System.Threading.AbandonedMutexException] { $gotStartMtx = $true }
  if (-not $gotStartMtx) { exit 0 }

  # If a healthy instance at this exact hash is already serving the pipe, keep it and exit cleanly.
  try {
    $probe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'vmlab-desktop', [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous, [System.Security.Principal.TokenImpersonationLevel]::Identification)
    try {
      $probe.Connect(200)
      [VmlabGuestNet]::WriteLineBounded($probe, '{"op":"ping"}', 1000, $false)
      $pLine = [VmlabGuestNet]::ReadLineBounded($probe, 65536, 1000)
      if ($pLine) {
        $pObj = From-Json $pLine
        if ($pObj['ok'] -and $pObj['ver'] -eq $script:myHash) { exit 0 }
      }
    } finally { $probe.Dispose() }
  } catch { }

  # Replace any older or wedged guest-helper instance before creating the single hardened pipe server.
  try {
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
      Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -match '(?i)(?:^|\s)-File\s+"?C:\\vmlab\\guest-helper\.ps1"?(?:\s|$)' } |
      ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  } catch { }

  for ($attempt = 0; $attempt -lt 25 -and $null -eq $pipe; $attempt++) {
    try {
      $pipe = [VmlabGuestNet]::CreateHardenedServer('vmlab-desktop', $pipeSec)
    } catch {
      Start-Sleep -Milliseconds 200
    }
  }
} finally {
  if ($gotStartMtx) { try { $startMtx.ReleaseMutex() } catch { } }
  $startMtx.Dispose()
}
if ($null -eq $pipe) { exit 1 }

Ensure-Spares 1
try {
  while ($true) {
    $connected = $false
    try {
      $ar = $pipe.BeginWaitForConnection($null, $null)
      while (-not $ar.IsCompleted) {
        if ($ar.AsyncWaitHandle.WaitOne(3000)) { break }
        Set-Content -LiteralPath "$out\alive.txt" -Value (Get-Date -Format o) -Encoding ASCII
      }
      $pipe.EndWaitForConnection($ar)
      $connected = $true
      $line = [VmlabGuestNet]::ReadLineBounded($pipe, 8388608, 10000)
      if ($line) {
        $req = From-Json $line
        $op = $req['op']
        $resp = switch ($op) {
          'ping'         { Invoke-HelperPing }
          'ui'           { Invoke-FastUi $req['jobId'] $req['exe'] $req['uiArgs'] ([int]$req['timeout']) }
          'exec'         { Invoke-FastExec $req['jobId'] $req['code'] ([int]$req['timeout']) }
          'record-start' { Invoke-RecordStart $req['exe'] ([int]$req['fps']) ([int]$req['maxEdge']) ([int]$req['cursor']) ([int]$req['duration']) }
          default        { @{ exit = '1'; stdout = ''; stderr = "unknown op: $op" } }
        }
        [VmlabGuestNet]::WriteLineBounded($pipe, (To-Json $resp), 15000, $true)
        Set-Content -LiteralPath "$out\alive.txt" -Value (Get-Date -Format o) -Encoding ASCII
      }
    } catch {
      # Ignore broken/stalled client pipes (e.g. cancelled caller) and keep the hardened server handle alive.
      if (-not $connected) { Start-Sleep -Milliseconds 100 }
    } finally {
      try { $pipe.Disconnect() } catch { }
    }
    Ensure-Spares 1
  }
} finally {
  Stop-AllSpares
  if ($pipe) { $pipe.Dispose() }
}
