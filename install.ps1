<#
.SYNOPSIS
Installs or upgrades vmlab from GitHub Releases.

.DESCRIPTION
Detects the true 64-bit Windows OS CPU architecture (x64 or arm64), downloads
the matching vmlab release binary and SHA256SUMS.txt into a fresh staging
folder, holds an exclusive read lock while verifying the SHA-256 checksum and
Authenticode publisher signature (including timestamp), runs 'vmlab setup',
cleans up the staging folder, and refreshes PATH in the current PowerShell
session when installation completes.

.PARAMETER Version
Optional GitHub release tag to install (for example, v0.5.0). Defaults to the
latest GitHub Release.

.PARAMETER Eval
Forwards --eval to 'vmlab setup' to download and build Microsoft's 90-day
Windows 11 Enterprise evaluation base image (x64 only).

.PARAMETER Image
Path to a local Windows ISO or VHDX file, forwarded as --image to
'vmlab setup'. Supports ~ and relative paths.

.PARAMETER Name
Optional base image name forwarded as --name to 'vmlab setup' (requires -Eval
or -Image).

.PARAMETER Standby
Optional standby pool mode ('on' or 'off', also accepts 'true'/'false'),
forwarded as --standby to 'vmlab setup'.

.PARAMETER Force
Forwards --force to 'vmlab setup' when replacing an existing base image that
has VMs.

.PARAMETER AllowUnsigned
Allows installing an older unsigned release (Authenticode status NotSigned).
Tampered, untrusted, or third-party signed binaries are still rejected.

.EXAMPLE
# First-time install on x64 using Microsoft's 90-day evaluation image:
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Eval

.EXAMPLE
# First-time install on x64 or Arm64 using a local Windows ISO or VHDX:
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Image ~\Downloads\windows.iso

.EXAMPLE
# Install a specific release tag:
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Version v0.5.0 -Eval

.EXAMPLE
# Upgrade an existing vmlab installation:
irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex

.NOTES
Piping to Invoke-Expression (irm ... | iex) executes the top-level param block
in the caller's scope, which sets variables named Version, Eval, Image, Name,
Standby, Force, and AllowUnsigned in that shell. Use & ([scriptblock]::Create((irm ...)))
to avoid modifying caller variables.
#>
[CmdletBinding()]
param(
    [string]$Version = '',
    [switch]$Eval,
    [string]$Image = '',
    [string]$Name = '',
    [string]$Standby = '',
    [switch]$Force,
    [switch]$AllowUnsigned
)

& {
    Set-StrictMode -Version Latest
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'

    $repo = 'nmetulev/vmlab'
    $scriptUrl = "https://raw.githubusercontent.com/$repo/main/install.ps1"

    function Test-VmlabNeedsTls12 {
        param(
            [string]$Edition = '',
            [int]$CurrentProtocol = 0
        )

        # Only adjust ServicePointManager on Windows PowerShell 5.1 (Desktop) when
        # SecurityProtocol is neither SystemDefault (0) nor already including Tls12 (3072).
        if ($Edition -ne 'Desktop') { return $false }
        if ($CurrentProtocol -eq 0) { return $false }
        return (($CurrentProtocol -band [int][Net.SecurityProtocolType]::Tls12) -eq 0)
    }

    function Get-VmlabArch {
        [CmdletBinding()]
        param(
            [AllowEmptyString()]
            [string]$OsArchitecture,
            [AllowEmptyString()]
            [string]$ProcessorArchitew6432,
            [AllowEmptyString()]
            [string]$ProcessorArchitecture
        )

        # Check PROCESSOR_ARCHITEW6432 first: Windows only sets it in emulated
        # processes (WOW64 x86 or x64 emulation on Arm64) to the real host CPU.
        $raw = if ($PSBoundParameters.ContainsKey('ProcessorArchitew6432')) {
            $ProcessorArchitew6432
        } else {
            [Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITEW6432')
        }

        if ([string]::IsNullOrWhiteSpace($raw)) {
            $raw = if ($PSBoundParameters.ContainsKey('OsArchitecture')) {
                $OsArchitecture
            } else {
                try {
                    [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
                } catch {
                    ''
                }
            }
        }

        if ([string]::IsNullOrWhiteSpace($raw)) {
            $raw = if ($PSBoundParameters.ContainsKey('ProcessorArchitecture')) {
                $ProcessorArchitecture
            } else {
                [Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITECTURE')
            }
        }

        $normalized = if ($null -ne $raw) { $raw.Trim().ToUpperInvariant() } else { '' }
        switch ($normalized) {
            'X64'   { return 'x64' }
            'AMD64' { return 'x64' }
            'ARM64' { return 'arm64' }
            default {
                throw "Unsupported Windows CPU architecture '$raw'. vmlab requires 64-bit Windows (x64 or arm64)."
            }
        }
    }

    function Get-VmlabReleaseApiUrl {
        param(
            [AllowEmptyString()]
            [string]$Version = '',
            [string]$Repo = 'nmetulev/vmlab'
        )

        if ([string]::IsNullOrWhiteSpace($Version)) {
            return "https://api.github.com/repos/$Repo/releases/latest"
        }

        $tag = $Version.Trim()
        if ($tag -notmatch '^[vV]?[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$') {
            throw "Invalid version '$Version'. Expected a release tag such as v0.5.0."
        }
        $tag = 'v' + $tag.TrimStart('v', 'V')
        return "https://api.github.com/repos/$Repo/releases/tags/$tag"
    }

    function Assert-VmlabReleaseUrl {
        param(
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$Url,
            [string]$Repo = 'nmetulev/vmlab',
            [AllowEmptyString()]
            [string]$Tag = ''
        )

        [Uri]$uri = $null
        if ([string]::IsNullOrWhiteSpace($Url) -or -not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$uri)) {
            throw "Invalid download URL '$Url'."
        }
        if (-not $uri.Scheme.Equals('https', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing non-HTTPS download URL '$Url'."
        }
        if (-not [string]::IsNullOrEmpty($uri.UserInfo)) {
            throw "Refusing download URL with embedded credentials '$Url'."
        }
        if (-not $uri.IsDefaultPort) {
            throw "Refusing download URL with non-default port '$Url'."
        }

        $allowedHosts = @(
            'github.com',
            'objects.githubusercontent.com',
            'release-assets.githubusercontent.com'
        )
        $hostName = $uri.IdnHost.ToLowerInvariant()
        if ($allowedHosts -notcontains $hostName) {
            throw "Refusing download URL from untrusted host '$hostName'."
        }
        if ($hostName -eq 'github.com') {
            $expectedPrefix = if (-not [string]::IsNullOrWhiteSpace($Tag)) {
                $cleanTag = $Tag.Trim()
                if ($cleanTag -notmatch '^[0-9A-Za-z._-]+$' -or $cleanTag -eq '.' -or $cleanTag -eq '..') {
                    throw "Invalid release tag '$Tag'."
                }
                "/$Repo/releases/download/$cleanTag/"
            } else {
                "/$Repo/releases/download/"
            }
            if (-not $uri.AbsolutePath.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Refusing GitHub URL outside '$expectedPrefix': '$Url'."
            }
        }
    }

    function Resolve-VmlabRedirectUrl {
        param(
            [Parameter(Mandatory)]
            [string]$CurrentUrl,
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$Location,
            [string]$Repo = 'nmetulev/vmlab',
            [AllowEmptyString()]
            [string]$Tag = ''
        )

        if ([string]::IsNullOrWhiteSpace($Location)) {
            throw "Redirect response from '$CurrentUrl' did not include a Location header."
        }
        [Uri]$baseUri = $null
        [Uri]$nextUri = $null
        if (-not [Uri]::TryCreate($CurrentUrl, [UriKind]::Absolute, [ref]$baseUri) -or
            -not [Uri]::TryCreate($baseUri, $Location.Trim(), [ref]$nextUri)) {
            throw "Invalid redirect target '$Location' from '$CurrentUrl'."
        }
        Assert-VmlabReleaseUrl -Url $nextUri.AbsoluteUri -Repo $Repo -Tag $Tag
        return $nextUri.AbsoluteUri
    }

    function Get-VmlabReleaseMetadata {
        param(
            [Parameter(Mandatory)]
            [string]$ApiUrl,
            [Parameter(Mandatory)]
            [hashtable]$Headers,
            [AllowEmptyString()]
            [string]$RequestedVersion = '',
            [string]$Repo = 'nmetulev/vmlab'
        )

        try {
            $release = Invoke-RestMethod -Uri $ApiUrl -Headers $Headers
        } catch {
            $statusCode = $null
            $ex = $_.Exception
            if ($null -ne $ex -and $ex.PSObject.Properties['Response'] -and $null -ne $ex.Response) {
                $resp = $ex.Response
                if ($resp.PSObject.Properties['StatusCode'] -and $null -ne $resp.StatusCode) {
                    $statusCode = [int]$resp.StatusCode
                }
            }
            if ($statusCode -eq 404) {
                if (-not [string]::IsNullOrWhiteSpace($RequestedVersion)) {
                    throw "Release '$RequestedVersion' was not found in $Repo. Check available releases at https://github.com/$Repo/releases."
                }
                throw "No published release was found in $Repo (https://github.com/$Repo/releases)."
            }
            if ($statusCode -in 403, 429) {
                throw "GitHub API rate limit exceeded while checking releases for $Repo (HTTP $statusCode). Wait a few minutes and try again."
            }
            throw "Failed to fetch release metadata from '$ApiUrl': $($ex.Message)"
        }

        if ($null -eq $release) {
            throw "GitHub Releases API returned an empty response for '$ApiUrl'."
        }
        return $release
    }

    function Get-VmlabReleaseAssetUrl {
        param(
            [Parameter(Mandatory)]
            $Release,
            [Parameter(Mandatory)]
            [string]$AssetName,
            [string]$Repo = 'nmetulev/vmlab',
            [AllowEmptyString()]
            [string]$Tag = ''
        )

        $assetsProp = $Release.PSObject.Properties['assets']
        $assets = if ($null -ne $assetsProp -and $null -ne $assetsProp.Value) { @($assetsProp.Value) } else { @() }
        foreach ($asset in $assets) {
            if ($null -eq $asset) { continue }
            $nameProp = $asset.PSObject.Properties['name']
            if ($null -eq $nameProp -or $null -eq $nameProp.Value) { continue }
            if ([string]$nameProp.Value -ieq $AssetName) {
                $urlProp = $asset.PSObject.Properties['browser_download_url']
                $url = if ($null -ne $urlProp -and $null -ne $urlProp.Value) { [string]$urlProp.Value } else { '' }
                Assert-VmlabReleaseUrl -Url $url -Repo $Repo -Tag $Tag
                return $url
            }
        }

        throw "Release metadata does not contain asset '$AssetName'."
    }

    function Invoke-VmlabDownload {
        param(
            [Parameter(Mandatory)]
            [string]$Url,
            [Parameter(Mandatory)]
            [string]$OutFile,
            [string]$Repo = 'nmetulev/vmlab',
            [AllowEmptyString()]
            [string]$Tag = ''
        )

        $currentUrl = $Url
        $maxRedirects = 5
        for ($hop = 0; $hop -le $maxRedirects; $hop++) {
            Assert-VmlabReleaseUrl -Url $currentUrl -Repo $Repo -Tag $Tag
            $request = [Net.HttpWebRequest][Net.WebRequest]::CreateHttp($currentUrl)
            $request.Method = 'GET'
            $request.AllowAutoRedirect = $false
            $request.UserAgent = 'vmlab-installer'

            $response = $null
            try {
                try {
                    $response = [Net.HttpWebResponse]$request.GetResponse()
                } catch [Net.WebException] {
                    $webResp = $_.Exception.Response
                    if ($null -ne $webResp -and $webResp -is [Net.HttpWebResponse]) {
                        $response = [Net.HttpWebResponse]$webResp
                    } else {
                        throw
                    }
                }

                $code = [int]$response.StatusCode
                if ($code -in 301, 302, 303, 307, 308) {
                    if ($hop -eq $maxRedirects) {
                        throw "Too many redirects while downloading '$Url'."
                    }
                    $location = $response.Headers['Location']
                    $currentUrl = Resolve-VmlabRedirectUrl -CurrentUrl $currentUrl -Location $location -Repo $Repo -Tag $Tag
                    continue
                }

                if ($code -ne 200) {
                    throw "Download failed with HTTP $code for '$currentUrl'."
                }

                $srcStream = $response.GetResponseStream()
                $dstStream = [IO.File]::Open($OutFile, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                try {
                    $srcStream.CopyTo($dstStream)
                } finally {
                    $dstStream.Dispose()
                    if ($null -ne $srcStream) { $srcStream.Dispose() }
                }
                return
            } finally {
                if ($null -ne $response) { $response.Dispose() }
            }
        }
    }

    function Get-VmlabExpectedHash {
        param(
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$SumsContent,
            [Parameter(Mandatory)]
            [string]$AssetName
        )

        $matched = $null
        foreach ($line in ($SumsContent -split "`r?`n")) {
            $trimmed = $line.Trim()
            if (-not $trimmed) { continue }
            if ($trimmed -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
                $hash = $Matches[1].ToLowerInvariant()
                $name = $Matches[2].Trim()
                if ($name.Equals($AssetName, [StringComparison]::OrdinalIgnoreCase)) {
                    if ($null -ne $matched -and $matched -ne $hash) {
                        throw "SHA256SUMS.txt contains conflicting hashes for '$AssetName'."
                    }
                    $matched = $hash
                }
            }
        }

        if (-not $matched) {
            throw "SHA256SUMS.txt does not contain a valid SHA-256 entry for '$AssetName'."
        }
        return $matched
    }

    function Assert-VmlabFileHash {
        param(
            [Parameter(Mandatory)]
            [string]$FilePath,
            [Parameter(Mandatory)]
            [string]$ExpectedHash
        )

        $expected = $ExpectedHash.Trim().ToLowerInvariant()
        if ($expected -notmatch '^[0-9a-f]{64}$') {
            throw "Invalid expected SHA-256 hash '$ExpectedHash'."
        }
        $actual = (Get-FileHash -LiteralPath $FilePath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) {
            $leaf = [IO.Path]::GetFileName($FilePath)
            throw "SHA-256 mismatch for '$leaf'. Expected $expected, got $actual."
        }
    }

    function Assert-VmlabSignature {
        param(
            [Parameter(Mandatory)]
            [string]$FilePath,
            [switch]$AllowUnsigned,
            [string]$ExpectedSubjectCn = 'CN=Nikola Metulev',
            [string]$ExpectedSubjectO = 'O=Nikola Metulev'
        )

        $sig = Get-AuthenticodeSignature -LiteralPath $FilePath
        $leaf = [IO.Path]::GetFileName($FilePath)

        if ($sig.Status -eq 'NotSigned') {
            if ($AllowUnsigned) {
                Write-Warning "Skipping Authenticode verification for unsigned binary '$leaf' (-AllowUnsigned)."
                return
            }
            throw "Authenticode signature check failed for '$leaf' (Status: NotSigned). Pass -AllowUnsigned only when installing an older unsigned release."
        }

        if ($sig.Status -ne 'Valid') {
            throw "Authenticode signature check failed for '$leaf' (Status: $($sig.Status): $($sig.StatusMessage))."
        }

        $isOsProp = $sig.PSObject.Properties['IsOSBinary']
        if ($null -ne $isOsProp -and [bool]$isOsProp.Value) {
            throw "Authenticode signature check failed for '$leaf': refusing OS catalog binary."
        }

        $signerProp = $sig.PSObject.Properties['SignerCertificate']
        $signer = if ($null -ne $signerProp) { $signerProp.Value } else { $null }
        if ($null -eq $signer -or [string]::IsNullOrWhiteSpace([string]$signer.Subject)) {
            throw "Authenticode signature check failed for '$leaf': missing signer certificate."
        }

        $tsProp = $sig.PSObject.Properties['TimeStamperCertificate']
        $timestamper = if ($null -ne $tsProp) { $tsProp.Value } else { $null }
        if ($null -eq $timestamper) {
            throw "Authenticode signature check failed for '$leaf': signature is missing a trusted timestamp."
        }

        # Match exact RDN fields so Azure Artifact Signing leaf cert rotation continues to work
        # while unrelated third-party certificates are rejected.
        $rdns = @([string]$signer.Subject -split ',\s*' | ForEach-Object { $_.Trim() })
        if (($rdns -notcontains $ExpectedSubjectCn) -or ($rdns -notcontains $ExpectedSubjectO)) {
            throw "Authenticode signature check failed for '$leaf': unexpected signer '$($signer.Subject)'."
        }
    }

    function Resolve-VmlabImagePath {
        param(
            [AllowEmptyString()]
            [string]$Image = ''
        )

        if ([string]::IsNullOrWhiteSpace($Image)) {
            return ''
        }
        $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Image)
        if (-not (Test-Path -LiteralPath $resolved -PathType Leaf)) {
            throw "Image file not found: '$resolved'."
        }
        return $resolved
    }

    function Assert-VmlabInstallPreconditions {
        param(
            [Parameter(Mandatory)]
            [string]$Arch,
            [switch]$Eval,
            [AllowEmptyString()]
            [string]$Image = '',
            [bool]$InstalledExeExists = $false,
            [string]$ScriptUrl = 'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1'
        )

        if ($Eval -and $Arch -ne 'x64') {
            throw "Microsoft's Windows 11 Enterprise evaluation is only available for x64 PCs. On Arm64, pass a Windows Arm64 ISO or VHDX with -Image <path>."
        }
        if (-not $Eval -and [string]::IsNullOrWhiteSpace($Image) -and -not $InstalledExeExists) {
            if ($Arch -eq 'x64') {
                throw "First-time install needs a Windows image. Run one of:`n  & ([scriptblock]::Create((irm $ScriptUrl))) -Eval`n  & ([scriptblock]::Create((irm $ScriptUrl))) -Image <path-to-windows.iso>`n(For upgrades on a PC that already has vmlab, bare 'irm $ScriptUrl | iex' works without flags.)"
            }
            throw "First-time install on Arm64 needs a Windows Arm64 ISO or VHDX. Run:`n  & ([scriptblock]::Create((irm $ScriptUrl))) -Image <path-to-windows-arm64.iso>`n(For upgrades on a PC that already has vmlab, bare 'irm $ScriptUrl | iex' works without flags.)"
        }
    }

    function Get-VmlabSetupArguments {
        param(
            [switch]$Eval,
            [AllowEmptyString()]
            [string]$Image = '',
            [AllowEmptyString()]
            [string]$Name = '',
            [AllowEmptyString()]
            [string]$Standby = '',
            [switch]$Force
        )

        if ($Eval -and -not [string]::IsNullOrWhiteSpace($Image)) {
            throw 'Use either -Eval or -Image, not both.'
        }
        if (-not [string]::IsNullOrWhiteSpace($Name) -and -not $Eval -and [string]::IsNullOrWhiteSpace($Image)) {
            throw '-Name requires -Eval or -Image.'
        }

        $standbyValue = switch ($Standby.Trim().ToLowerInvariant()) {
            ''      { '' }
            'on'    { 'on' }
            'true'  { 'on' }
            'off'   { 'off' }
            'false' { 'off' }
            default { throw "-Standby must be 'on' or 'off'." }
        }

        $list = [System.Collections.Generic.List[string]]::new()
        $list.Add('setup')
        if ($Eval) {
            $list.Add('--eval')
        }
        if (-not [string]::IsNullOrWhiteSpace($Image)) {
            $list.Add('--image')
            $list.Add($Image)
        }
        if (-not [string]::IsNullOrWhiteSpace($Name)) {
            $list.Add('--name')
            $list.Add($Name)
        }
        if ($standbyValue) {
            $list.Add('--standby')
            $list.Add($standbyValue)
        }
        if ($Force) {
            $list.Add('--force')
        }
        return $list.ToArray()
    }

    function Get-VmlabInstallDir {
        param(
            [AllowEmptyString()]
            [string]$ProgramW6432,
            [AllowEmptyString()]
            [string]$ProgramFiles
        )

        $w64 = if ($PSBoundParameters.ContainsKey('ProgramW6432')) {
            $ProgramW6432
        } else {
            [Environment]::GetEnvironmentVariable('ProgramW6432')
        }
        $root = if (-not [string]::IsNullOrWhiteSpace($w64)) {
            $w64
        } elseif ($PSBoundParameters.ContainsKey('ProgramFiles')) {
            $ProgramFiles
        } else {
            [Environment]::GetFolderPath('ProgramFiles')
        }
        return [IO.Path]::Combine($root, 'vmlab')
    }

    function Add-VmlabPathEntry {
        param(
            [AllowEmptyString()]
            [string]$CurrentPath = '',
            [Parameter(Mandatory)]
            [string]$Directory
        )

        $target = $Directory.Trim().Trim('"').TrimEnd('\')
        $hasEntries = $false
        foreach ($entry in ($CurrentPath -split ';')) {
            if ([string]::IsNullOrWhiteSpace($entry)) { continue }
            $hasEntries = $true
            if ($entry.Trim().Trim('"').TrimEnd('\').Equals($target, [StringComparison]::OrdinalIgnoreCase)) {
                return $CurrentPath
            }
        }
        if (-not $hasEntries) {
            return $target
        }
        return ($CurrentPath.TrimEnd(';') + ';' + $target)
    }

    function Get-VmlabRerunCommand {
        param(
            [AllowEmptyString()]
            [string]$Version = '',
            [switch]$Eval,
            [AllowEmptyString()]
            [string]$Image = '',
            [AllowEmptyString()]
            [string]$Name = '',
            [AllowEmptyString()]
            [string]$Standby = '',
            [switch]$Force,
            [switch]$AllowUnsigned,
            [string]$Url = 'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1'
        )

        $parts = [System.Collections.Generic.List[string]]::new()
        if (-not [string]::IsNullOrWhiteSpace($Version)) { $parts.Add("-Version '$($Version.Trim().Replace("'", "''"))'") }
        if ($Eval) { $parts.Add('-Eval') }
        if (-not [string]::IsNullOrWhiteSpace($Image)) { $parts.Add("-Image '$($Image.Replace("'", "''"))'") }
        if (-not [string]::IsNullOrWhiteSpace($Name)) { $parts.Add("-Name '$($Name.Replace("'", "''"))'") }
        if (-not [string]::IsNullOrWhiteSpace($Standby)) { $parts.Add("-Standby $($Standby.Trim().ToLowerInvariant())") }
        if ($Force) { $parts.Add('-Force') }
        if ($AllowUnsigned) { $parts.Add('-AllowUnsigned') }

        if ($parts.Count -eq 0) {
            return "irm $Url | iex"
        }
        return "& ([scriptblock]::Create((irm $Url))) $($parts -join ' ')"
    }

    function Get-VmlabNextStepMessage {
        param(
            [bool]$Installed = $true,
            [AllowEmptyString()]
            [string]$RerunCommand = ''
        )

        if (-not $Installed) {
            return "vmlab setup has not finished installing yet (for example, a restart is needed after enabling Hyper-V). After restarting, run:`n  $RerunCommand"
        }
        return 'vmlab is ready in this terminal. Next: vmlab new'
    }

    function Test-VmlabIsAdmin {
        $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }

    function New-VmlabStagingDir {
        param(
            [bool]$IsAdmin = $false,
            [AllowEmptyString()]
            [string]$BaseDir = ''
        )

        $root = if (-not [string]::IsNullOrWhiteSpace($BaseDir)) {
            $BaseDir
        } elseif ($IsAdmin) {
            [IO.Path]::Combine([Environment]::GetFolderPath('Windows'), 'Temp')
        } else {
            [IO.Path]::GetTempPath()
        }

        if ((Test-Path -LiteralPath $root) -and (([IO.File]::GetAttributes($root) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
            throw "Refusing to stage installer files in reparse point '$root'."
        }

        $dir = [IO.Path]::Combine($root, 'vmlab-install-' + [guid]::NewGuid().ToString('N'))
        $null = [IO.Directory]::CreateDirectory($dir)
        if (([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to use reparse point staging directory '$dir'."
        }

        if ($IsAdmin) {
            $acl = New-Object System.Security.AccessControl.DirectorySecurity
            $adminSid = New-Object System.Security.Principal.SecurityIdentifier ([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
            $sysSid = New-Object System.Security.Principal.SecurityIdentifier ([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
            $acl.SetOwner($adminSid)
            $acl.SetAccessRuleProtection($true, $false)
            foreach ($sid in @($sysSid, $adminSid)) {
                $rule = New-Object System.Security.AccessControl.FileSystemAccessRule (
                    $sid,
                    [System.Security.AccessControl.FileSystemRights]::FullControl,
                    ([System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit),
                    [System.Security.AccessControl.PropagationFlags]::None,
                    [System.Security.AccessControl.AccessControlType]::Allow
                )
                $acl.AddAccessRule($rule)
            }
            Set-Acl -LiteralPath $dir -AclObject $acl
        }

        return $dir
    }

    function Remove-VmlabStagingDir {
        param(
            [AllowEmptyString()]
            [string]$Path = ''
        )

        if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path)) {
            return
        }
        try {
            if (([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                return
            }
            [IO.Directory]::Delete($Path, $true)
        } catch {
            # Best-effort cleanup.
        }
    }

    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        throw 'vmlab requires 64-bit Windows (Hyper-V).'
    }

    $arch = Get-VmlabArch
    $installDir = Get-VmlabInstallDir
    $installedExePath = [IO.Path]::Combine($installDir, 'vmlab.exe')
    $resolvedImage = Resolve-VmlabImagePath -Image $Image
    $setupArgs = @(Get-VmlabSetupArguments -Eval:$Eval -Image $resolvedImage -Name $Name -Standby $Standby -Force:$Force)
    Assert-VmlabInstallPreconditions -Arch $arch -Eval:$Eval -Image $resolvedImage -InstalledExeExists (Test-Path -LiteralPath $installedExePath -PathType Leaf)
    $apiUrl = Get-VmlabReleaseApiUrl -Version $Version -Repo $repo

    $edition = if ($PSVersionTable.PSObject.Properties['PSEdition']) { [string]$PSVersionTable.PSEdition } else { '' }
    $originalSecurityProtocol = [Net.ServicePointManager]::SecurityProtocol
    $restoreSecurityProtocol = $false
    if (Test-VmlabNeedsTls12 -Edition $edition -CurrentProtocol ([int]$originalSecurityProtocol)) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $restoreSecurityProtocol = $true
    }

    $tempDir = ''
    $exeLock = $null
    try {
        $apiHeaders = @{
            'User-Agent' = 'vmlab-installer'
            'Accept'     = 'application/vnd.github+json'
        }

        Write-Host "Fetching release metadata from $repo..."
        $release = Get-VmlabReleaseMetadata -ApiUrl $apiUrl -Headers $apiHeaders -RequestedVersion $Version -Repo $repo
        $tagProp = $release.PSObject.Properties['tag_name']
        $tag = if ($null -ne $tagProp -and $null -ne $tagProp.Value) { [string]$tagProp.Value } else { '' }

        $assetName = "vmlab-$arch.exe"
        $exeUrl = Get-VmlabReleaseAssetUrl -Release $release -AssetName $assetName -Repo $repo -Tag $tag
        $sumsUrl = Get-VmlabReleaseAssetUrl -Release $release -AssetName 'SHA256SUMS.txt' -Repo $repo -Tag $tag

        $tempDir = New-VmlabStagingDir -IsAdmin (Test-VmlabIsAdmin)
        $exePath = [IO.Path]::Combine($tempDir, $assetName)
        $sumsPath = [IO.Path]::Combine($tempDir, 'SHA256SUMS.txt')

        $displayTag = if ($tag) { $tag } else { 'latest' }
        Write-Host "Downloading $assetName ($displayTag)..."
        Invoke-VmlabDownload -Url $sumsUrl -OutFile $sumsPath -Repo $repo -Tag $tag
        Invoke-VmlabDownload -Url $exeUrl -OutFile $exePath -Repo $repo -Tag $tag

        # Hold a read-only handle (blocking write/delete/rename) across hash, signature, and launch.
        $exeLock = [IO.File]::Open($exePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)

        Write-Host 'Verifying SHA-256 checksum...'
        $sumsContent = [IO.File]::ReadAllText($sumsPath)
        $expectedHash = Get-VmlabExpectedHash -SumsContent $sumsContent -AssetName $assetName
        Assert-VmlabFileHash -FilePath $exePath -ExpectedHash $expectedHash

        Write-Host 'Verifying Authenticode signature...'
        Assert-VmlabSignature -FilePath $exePath -AllowUnsigned:$AllowUnsigned

        Write-Host "Running $assetName $($setupArgs -join ' ')..."
        $global:LASTEXITCODE = 0
        & $exePath @setupArgs
        $exitCode = $global:LASTEXITCODE
        if ($exitCode -ne 0) {
            throw "vmlab setup failed (exit code $exitCode)."
        }
    } finally {
        if ($null -ne $exeLock) {
            $exeLock.Dispose()
            $exeLock = $null
        }
        Remove-VmlabStagingDir -Path $tempDir
        if ($restoreSecurityProtocol) {
            [Net.ServicePointManager]::SecurityProtocol = $originalSecurityProtocol
        }
    }

    if (-not (Test-Path -LiteralPath $installedExePath -PathType Leaf)) {
        $rerun = Get-VmlabRerunCommand -Version $Version -Eval:$Eval -Image $resolvedImage -Name $Name -Standby $Standby -Force:$Force -AllowUnsigned:$AllowUnsigned -Url $scriptUrl
        Write-Host (Get-VmlabNextStepMessage -Installed $false -RerunCommand $rerun)
        return
    }

    $currentPath = [Environment]::GetEnvironmentVariable('PATH', 'Process')
    if ($null -eq $currentPath) { $currentPath = '' }
    $env:PATH = Add-VmlabPathEntry -CurrentPath $currentPath -Directory $installDir

    Write-Host (Get-VmlabNextStepMessage -Installed $true)
}
