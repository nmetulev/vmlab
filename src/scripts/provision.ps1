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
    [string]$SourceUrl = 'https://cdn.winget.microsoft.com/cache/source.msix',
    [scriptblock]$DownloadFile = $null,
    [string]$PolicyPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppInstaller',
    [int]$MaxAgeDays = 7,
    [int]$MaxBytes = 67108864,
    [int]$TimeoutMs = 15000,
    [int]$DeadlineSec = 30,
    [scriptblock]$HasNetwork = $null,
    [Nullable[datetime]]$UtcNow = $null,
    [hashtable]$Diagnostics = $null
  )
  # Older App Installer releases (such as WinGet 1.6 on Windows 11 Eval) deploy the default winget index
  # as the Microsoft.Winget.Source AppX package. Non-interactive PowerShell Direct sessions (vmlab-admin)
  # fail user-scoped AddPackage with 0x80073D19 / 0x8A15000F; staging machine-wide first works cleanly.
  $family = 'Microsoft.Winget.Source_8wekyb3d8bbwe'
  $expectedPublisher = 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US'
  $nowUtc = if ($null -ne $UtcNow) { [DateTime]$UtcNow } else { [DateTime]::UtcNow }

  # Skip when App Installer policy disables the default public WinGet source.
  try {
    if ($PolicyPath -and (Test-Path -LiteralPath $PolicyPath)) {
      $pol = Get-ItemProperty -LiteralPath $PolicyPath -ErrorAction SilentlyContinue
      if ($pol -and $pol.PSObject.Properties['EnableDefaultSource'] -and $pol.EnableDefaultSource -eq 0) {
        return
      }
    }
  } catch { }

  $isFreshSource = {
    param($pkg)
    if (-not $pkg) { return $false }
    if ($pkg.PackageFamilyName -cne $family) { return $false }
    if ($MaxAgeDays -le 0) { return $true }
    $verStr = "$($pkg.Version)"
    if ($verStr -match '^(\d{4})\.(\d{2})(\d{2})\.') {
      try {
        $pkgDate = [DateTime]::new([int]$Matches[1], [int]$Matches[2], [int]$Matches[3], 0, 0, 0, [DateTimeKind]::Utc)
        return (($nowUtc - $pkgDate).TotalDays -le $MaxAgeDays)
      } catch {
        return $false
      }
    }
    return $false
  }

  $installed = $null
  try {
    $installed = Get-AppxPackage -Name 'Microsoft.Winget.Source' -ErrorAction SilentlyContinue |
      Where-Object { $_.PackageFamilyName -ceq $family } |
      Select-Object -First 1
  } catch { }
  if (& $isFreshSource $installed) { return }

  if (-not $installed) {
    try {
      Add-AppxPackage -RegisterByFamilyName -MainPackage $family -ErrorAction SilentlyContinue
      $installed = Get-AppxPackage -Name 'Microsoft.Winget.Source' -ErrorAction SilentlyContinue |
        Where-Object { $_.PackageFamilyName -ceq $family } |
        Select-Object -First 1
    } catch { }
    if (& $isFreshSource $installed) { return }
  }

  # Skip network download on offline VMs with no active non-loopback network interface.
  $netOnline = $true
  try {
    if ($null -ne $HasNetwork) {
      $netOnline = [bool](& $HasNetwork)
    } else {
      $netOnline = [bool]([Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() | Where-Object {
        $_.OperationalStatus -eq [Net.NetworkInformation.OperationalStatus]::Up -and
        $_.NetworkInterfaceType -ne [Net.NetworkInformation.NetworkInterfaceType]::Loopback -and
        $_.NetworkInterfaceType -ne [Net.NetworkInformation.NetworkInterfaceType]::Tunnel
      } | Select-Object -First 1)
    }
  } catch {
    $netOnline = $true
  }
  if (-not $netOnline) {
    if ($Diagnostics) { $Diagnostics['error'] = 'Skipped WinGet source download because no active network interface is available.' }
    return
  }

  $assertMsHttpsUrl = {
    param([uri]$u)
    if ($null -eq $u -or -not $u.IsAbsoluteUri -or $u.Scheme -ine 'https') {
      throw "Refusing non-HTTPS WinGet source URL: $u"
    }
    $h = $u.Host
    if ($h -ine 'microsoft.com' -and -not $h.EndsWith('.microsoft.com', [StringComparison]::OrdinalIgnoreCase)) {
      throw "Refusing non-Microsoft WinGet source host '$h'."
    }
  }

  $tmp = Join-Path ([IO.Path]::GetTempPath()) ("vmlab-winget-source-" + [guid]::NewGuid().ToString('N') + '.msix')
  $origProto = [Net.ServicePointManager]::SecurityProtocol
  $restoreProto = $false
  try {
    $curUri = $null
    if (-not [Uri]::TryCreate($SourceUrl, [UriKind]::Absolute, [ref]$curUri)) {
      throw "Invalid WinGet source URL: $SourceUrl"
    }
    & $assertMsHttpsUrl $curUri

    if ($null -ne $DownloadFile) {
      & $DownloadFile $curUri.AbsoluteUri $tmp
      if (-not (Test-Path -LiteralPath $tmp -PathType Leaf)) {
        throw 'WinGet source download did not produce a package file.'
      }
      $len = (Get-Item -LiteralPath $tmp).Length
      if ($len -gt $MaxBytes) {
        throw "WinGet source package exceeds maximum size ($len > $MaxBytes bytes)."
      }
    } else {
      $protoInt = [int]$origProto
      if ($protoInt -ne 0 -and ($protoInt -band [int][Net.SecurityProtocolType]::Tls12) -eq 0) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $restoreProto = $true
      }
      $sw = [Diagnostics.Stopwatch]::StartNew()
      $resp = $null
      for ($hop = 0; $hop -le 5; $hop++) {
        & $assertMsHttpsUrl $curUri
        $remMs = [int](($DeadlineSec * 1000) - $sw.ElapsedMilliseconds)
        if ($remMs -le 0) { throw "WinGet source download exceeded ${DeadlineSec}s deadline." }
        $hopTimeout = [Math]::Min($TimeoutMs, $remMs)
        $req = [Net.HttpWebRequest][Net.WebRequest]::Create($curUri)
        $req.Method = 'GET'
        $req.AllowAutoRedirect = $false
        $req.Timeout = $hopTimeout
        $req.ReadWriteTimeout = $hopTimeout
        $req.UserAgent = 'vmlab'
        $r = $null
        try {
          $r = [Net.HttpWebResponse]$req.GetResponse()
        } catch [Net.WebException] {
          $wr = $_.Exception.Response
          if ($null -ne $wr -and $wr -is [Net.HttpWebResponse]) {
            $r = [Net.HttpWebResponse]$wr
          } else {
            throw
          }
        }
        $sc = [int]$r.StatusCode
        if ($sc -in 301, 302, 303, 307, 308) {
          $loc = $r.Headers['Location']
          $r.Close()
          if ([string]::IsNullOrWhiteSpace($loc)) { throw "WinGet source redirect ($sc) missing Location header." }
          if ($hop -ge 5) { throw 'WinGet source download exceeded maximum redirect hops (5).' }
          $curUri = [uri]::new($curUri, $loc)
          continue
        }
        if ($sc -lt 200 -or $sc -ge 300) {
          $r.Close()
          throw "WinGet source download returned HTTP $sc."
        }
        $resp = $r
        break
      }
      if ($null -eq $resp) { throw 'WinGet source download failed to obtain a response.' }
      try {
        if ($resp.ContentLength -gt $MaxBytes) {
          throw "WinGet source package exceeds maximum size ($($resp.ContentLength) > $MaxBytes bytes)."
        }
        $inStream = $resp.GetResponseStream()
        $outStream = [IO.File]::Open($tmp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try {
          $buf = New-Object byte[] 65536
          [long]$total = 0
          while (($read = $inStream.Read($buf, 0, $buf.Length)) -gt 0) {
            $total += $read
            if ($total -gt $MaxBytes) {
              throw "WinGet source package exceeded maximum size ($MaxBytes bytes)."
            }
            if ($sw.Elapsed.TotalSeconds -gt $DeadlineSec) {
              throw "WinGet source download exceeded ${DeadlineSec}s deadline."
            }
            $outStream.Write($buf, 0, $read)
          }
        } finally {
          $outStream.Dispose()
          $inStream.Dispose()
        }
      } finally {
        $resp.Close()
      }
    }

    # Verify Microsoft Authenticode signature before staging machine-wide.
    $sig = Get-AuthenticodeSignature -LiteralPath $tmp
    if (-not $sig -or $sig.Status -ne 'Valid' -or -not $sig.SignerCertificate -or $sig.SignerCertificate.Subject -cne $expectedPublisher) {
      $st = if ($sig) { "$($sig.Status)" } else { 'Missing' }
      $subj = if ($sig -and $sig.SignerCertificate) { $sig.SignerCertificate.Subject } else { '' }
      throw "WinGet source Authenticode check failed (Status=$st, Subject='$subj')."
    }

    # Verify AppxManifest.xml Identity inside the MSIX archive (bounded read, DTD prohibited).
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($tmp)
    try {
      $entry = $zip.GetEntry('AppxManifest.xml')
      if (-not $entry) { throw 'WinGet source package is missing AppxManifest.xml.' }
      $maxManifestBytes = 262144
      if ($entry.Length -le 0 -or $entry.Length -gt $maxManifestBytes) {
        throw "WinGet source AppxManifest.xml has invalid size ($($entry.Length) bytes)."
      }
      $ms = New-Object IO.MemoryStream
      $es = $entry.Open()
      try {
        $mbuf = New-Object byte[] 8192
        [long]$mread = 0
        while (($n = $es.Read($mbuf, 0, $mbuf.Length)) -gt 0) {
          $mread += $n
          if ($mread -gt $maxManifestBytes) { throw 'WinGet source AppxManifest.xml exceeded 256 KB limit.' }
          $ms.Write($mbuf, 0, $n)
        }
      } finally {
        $es.Dispose()
      }
      $ms.Position = 0
      $xs = New-Object Xml.XmlReaderSettings
      $xs.DtdProcessing = [Xml.DtdProcessing]::Prohibit
      $xs.XmlResolver = $null
      $xs.MaxCharactersInDocument = $maxManifestBytes
      $idName = $null
      $idPub = $null
      $xr = [Xml.XmlReader]::Create($ms, $xs)
      try {
        while ($xr.Read()) {
          if ($xr.NodeType -eq [Xml.XmlNodeType]::Element -and $xr.Depth -eq 1 -and $xr.LocalName -ceq 'Identity') {
            $idName = $xr.GetAttribute('Name')
            $idPub = $xr.GetAttribute('Publisher')
            break
          }
        }
      } finally {
        $xr.Dispose()
        $ms.Dispose()
      }
      if ($idName -cne 'Microsoft.Winget.Source' -or $idPub -cne $expectedPublisher) {
        throw "WinGet source manifest identity mismatch (Name='$idName', Publisher='$idPub')."
      }
    } finally {
      $zip.Dispose()
    }

    Add-AppxPackage -Path $tmp -Stage -ErrorAction Stop
    Add-AppxPackage -RegisterByFamilyName -MainPackage $family -ErrorAction Stop
  } catch {
    # Best-effort: preserve any existing source and capture diagnostics only if subsequent winget fails.
    if ($Diagnostics) { $Diagnostics['error'] = $_.Exception.Message }
  } finally {
    if ($restoreProto) {
      [Net.ServicePointManager]::SecurityProtocol = $origProto
    }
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
        $wgSrcDiag = @{}
        Ensure-WingetSource -Diagnostics $wgSrcDiag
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
          if ($wgSrcDiag.error) {
            $diagLine = "WinGet source bootstrap warning: $($wgSrcDiag.error)"
            & $recordLine $diagLine
            if (-not $ReturnResult) { [Console]::Error.WriteLine($diagLine) }
          }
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
