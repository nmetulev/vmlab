<#
.SYNOPSIS
Installs or upgrades vmlab from GitHub Releases.

.DESCRIPTION
Detects the true 64-bit Windows OS CPU architecture (x64 or arm64). When run
from a standard (non-Administrator) PowerShell terminal, validates parameters
and prerequisites first, prompts once via UAC to run elevated (never staging
files in user-writable TEMP), and refreshes PATH in the calling terminal when
installation finishes. Inside the elevated process, resolves the latest or
requested GitHub Release tag, downloads SHA256SUMS.txt into memory and
vmlab-<arch>.msi (falling back to vmlab-<arch>.exe on older releases) into an
administrator-only staging folder under %SystemRoot%\Temp, holds a
FileShare.Read lock across SHA-256 verification, Authenticode
publisher/timestamp verification, and installer execution (msiexec.exe /i /qn
for MSI releases or 'vmlab setup' for legacy .exe releases), cleans up the
staging folder, and refreshes PATH in the current PowerShell session when
installation completes.

.PARAMETER Version
Optional GitHub release tag to install (for example, v0.5.0). Defaults to the
latest GitHub Release.

.PARAMETER Eval
Forwards --eval to 'vmlab setup' on v0.6.0 and earlier releases (x64 only).
On v0.7.0+, install vmlab first and run 'vmlab image add --eval'.

.PARAMETER Image
Path to a local Windows ISO or VHDX file (no network drives or symlink/junction
segments), forwarded as --image to 'vmlab setup' on v0.6.0 and earlier releases.
On v0.7.0+, install vmlab first and run 'vmlab image add --source <path>'.

.PARAMETER Name
Optional base image name forwarded as --name to 'vmlab setup' on v0.5.0-v0.6.0
(requires -Eval or -Image; starts with a letter or digit, 2-40 letters, digits,
'.', '_', or '-'). On v0.7.0+, pass --name to 'vmlab image add'.

.PARAMETER User
Optional Windows account (DOMAIN\name) forwarded as --user to 'vmlab setup'
when an administrator installs vmlab for another user.

.PARAMETER Standby
Optional standby pool mode ('on' or 'off', also accepts 'true'/'false'),
forwarded as --standby to 'vmlab setup'.

.PARAMETER Force
Forwards --force to 'vmlab setup' on v0.6.0 and earlier releases when replacing
an existing base image that has VMs. On v0.7.0+, pass --force to 'vmlab image add'.

.PARAMETER AllowUnsigned
Allows installing an older unsigned release (Authenticode status NotSigned).
Tampered, untrusted, catalog-signed, or third-party signed binaries are still
rejected.

.EXAMPLE
# Install or upgrade vmlab (prompts once for UAC if not elevated):
irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex

.EXAMPLE
# Install or upgrade vmlab with standby disabled:
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Standby off

.EXAMPLE
# Install v0.6.0 on x64 using Microsoft's 90-day evaluation image:
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Version v0.6.0 -Eval

.EXAMPLE
# Install v0.6.0 on x64 or Arm64 using a local Windows ISO or VHDX:
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Version v0.6.0 -Image ~\Downloads\windows.iso

.NOTES
Piping to Invoke-Expression (irm ... | iex) executes the top-level param block
in the caller's scope, which sets variables named Version, Eval, Image, Name,
User, Standby, Force, and AllowUnsigned in that shell. Use
& ([scriptblock]::Create((irm ...))) to avoid modifying caller variables.

Auto-elevation re-fetches main/install.ps1 over HTTPS inside the elevated
process and verifies that its SHA-256 matches the running script. To run a
pinned release tag, commit, or locally saved copy of install.ps1, open an
Administrator PowerShell terminal and run it directly.
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [string]$Version = '',
    [switch]$Eval,
    [string]$Image = '',
    [string]$Name = '',
    [string]$User = '',
    [string]$Standby = '',
    [switch]$Force,
    [switch]$AllowUnsigned
)

& {
    param([bool]$DirectFileInvocation)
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
            [string]$RegistryArchitecture,
            [AllowEmptyString()]
            [string]$OsArchitecture,
            [AllowEmptyString()]
            [string]$ProcessorArchitew6432,
            [AllowEmptyString()]
            [string]$ProcessorArchitecture
        )

        # Check the machine's native Session Manager registry value first so WOW64 and
        # x64-emulated processes on Windows Arm64 still detect the true host CPU.
        $raw = if ($PSBoundParameters.ContainsKey('RegistryArchitecture')) {
            $RegistryArchitecture
        } else {
            try {
                [string][Microsoft.Win32.Registry]::GetValue(
                    'HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Environment',
                    'PROCESSOR_ARCHITECTURE',
                    ''
                )
            } catch {
                ''
            }
        }

        if ([string]::IsNullOrWhiteSpace($raw)) {
            $raw = if ($PSBoundParameters.ContainsKey('ProcessorArchitew6432')) {
                $ProcessorArchitew6432
            } else {
                [Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITEW6432')
            }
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

    function Get-VmlabNormalizedTag {
        param(
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$Version
        )

        $tag = $Version.Trim()
        if ($tag -notmatch '^[vV]?[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$') {
            throw "Invalid version '$Version'. Expected a release tag such as v0.5.0."
        }
        return 'v' + $tag.TrimStart('v', 'V')
    }

    function Assert-VmlabReleaseUrl {
        param(
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$Url,
            [string]$Repo = 'nmetulev/vmlab',
            [Parameter(Mandatory)]
            [string]$Tag,
            [AllowEmptyString()]
            [string]$AssetName = '',
            [switch]$AllowCdn
        )

        $cleanTag = Get-VmlabNormalizedTag -Version $Tag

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

        $allowedHosts = if ($AllowCdn) {
            @('github.com', 'objects.githubusercontent.com', 'release-assets.githubusercontent.com')
        } else {
            @('github.com')
        }
        $hostName = $uri.IdnHost.ToLowerInvariant()
        if ($allowedHosts -notcontains $hostName) {
            throw "Refusing download URL from untrusted host '$hostName'."
        }

        if ($hostName -eq 'github.com') {
            $rawPath = ($uri.OriginalString -split '[?#]', 2)[0]
            if ($rawPath -match '%2[efEF]|%5[cC]') {
                throw "Refusing GitHub URL with encoded path characters: '$Url'."
            }
            if (-not [string]::IsNullOrWhiteSpace($AssetName)) {
                $expectedPath = "/$Repo/releases/download/$cleanTag/$AssetName"
                if (-not $uri.AbsolutePath.Equals($expectedPath, [StringComparison]::OrdinalIgnoreCase)) {
                    throw "Refusing GitHub URL outside '$expectedPath': '$Url'."
                }
            } else {
                $expectedPrefix = "/$Repo/releases/download/$cleanTag/"
                if (-not $uri.AbsolutePath.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
                    throw "Refusing GitHub URL outside '$expectedPrefix': '$Url'."
                }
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
            [Parameter(Mandatory)]
            [string]$Tag,
            [AllowEmptyString()]
            [string]$AssetName = ''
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
        Assert-VmlabReleaseUrl -Url $nextUri.AbsoluteUri -Repo $Repo -Tag $Tag -AssetName $AssetName -AllowCdn
        return $nextUri.AbsoluteUri
    }

    function Get-VmlabTagFromLatestLocation {
        param(
            [Parameter(Mandatory)]
            [string]$LatestUrl,
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$Location,
            [string]$Repo = 'nmetulev/vmlab'
        )

        if ([string]::IsNullOrWhiteSpace($Location)) {
            throw "Release lookup at '$LatestUrl' did not include a Location header."
        }
        [Uri]$baseUri = $null
        [Uri]$nextUri = $null
        if (-not [Uri]::TryCreate($LatestUrl, [UriKind]::Absolute, [ref]$baseUri) -or
            -not [Uri]::TryCreate($baseUri, $Location.Trim(), [ref]$nextUri)) {
            throw "Invalid release redirect target '$Location'."
        }
        if (-not $nextUri.Scheme.Equals('https', [StringComparison]::OrdinalIgnoreCase) -or
            -not [string]::IsNullOrEmpty($nextUri.UserInfo) -or
            -not $nextUri.IsDefaultPort -or
            $nextUri.IdnHost.ToLowerInvariant() -ne 'github.com') {
            throw "Refusing untrusted release redirect '$($nextUri.AbsoluteUri)'."
        }
        $prefix = "/$Repo/releases/tag/"
        if (-not $nextUri.AbsolutePath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Unexpected release redirect path '$($nextUri.AbsolutePath)'."
        }
        $rawTag = $nextUri.AbsolutePath.Substring($prefix.Length).Trim('/')
        return Get-VmlabNormalizedTag -Version $rawTag
    }

    function Resolve-VmlabLatestTag {
        param(
            [string]$Repo = 'nmetulev/vmlab',
            [string]$LatestUrl = ''
        )

        $url = if ($LatestUrl) { $LatestUrl } else { "https://github.com/$Repo/releases/latest" }
        $request = [Net.HttpWebRequest][Net.WebRequest]::CreateHttp($url)
        $request.Method = 'HEAD'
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
                    throw "Failed to resolve latest release from '$url': $($_.Exception.Message)"
                }
            }

            $code = [int]$response.StatusCode
            if ($code -in 301, 302, 303, 307, 308) {
                $location = [string]$response.Headers['Location']
                return Get-VmlabTagFromLatestLocation -LatestUrl $url -Location $location -Repo $Repo
            }
            if ($code -eq 404) {
                throw "No published release was found in $Repo (https://github.com/$Repo/releases)."
            }
            throw "Failed to resolve latest release from '$url' (HTTP $code)."
        } finally {
            if ($null -ne $response) { $response.Dispose() }
        }
    }

    function Invoke-VmlabDownload {
        param(
            [Parameter(Mandatory)]
            [string]$Url,
            [AllowEmptyString()]
            [string]$OutFile = '',
            [switch]$AsString,
            [int]$MaxStringBytes = 65536,
            [string]$Repo = 'nmetulev/vmlab',
            [Parameter(Mandatory)]
            [string]$Tag,
            [AllowEmptyString()]
            [string]$AssetName = ''
        )

        if (-not $AsString -and [string]::IsNullOrWhiteSpace($OutFile)) {
            throw 'Invoke-VmlabDownload requires -OutFile or -AsString.'
        }

        $currentUrl = $Url
        $maxRedirects = 5
        for ($hop = 0; $hop -le $maxRedirects; $hop++) {
            Assert-VmlabReleaseUrl -Url $currentUrl -Repo $Repo -Tag $Tag -AssetName $AssetName -AllowCdn:($hop -gt 0)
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
                        throw "Failed to download '$currentUrl': $($_.Exception.Message)"
                    }
                }

                $code = [int]$response.StatusCode
                if ($code -in 301, 302, 303, 307, 308) {
                    if ($hop -eq $maxRedirects) {
                        throw "Too many redirects while downloading '$Url'."
                    }
                    $location = [string]$response.Headers['Location']
                    $currentUrl = Resolve-VmlabRedirectUrl -CurrentUrl $currentUrl -Location $location -Repo $Repo -Tag $Tag -AssetName $AssetName
                    continue
                }

                if ($code -eq 404) {
                    throw "Release asset was not found at '$currentUrl' (HTTP 404). Check available releases at https://github.com/$Repo/releases."
                }
                if ($code -ne 200) {
                    throw "Download failed with HTTP $code for '$currentUrl'."
                }

                $srcStream = $response.GetResponseStream()
                try {
                    if ($AsString) {
                        $ms = New-Object IO.MemoryStream
                        try {
                            $buf = New-Object byte[] 4096
                            $total = 0
                            while (($n = $srcStream.Read($buf, 0, $buf.Length)) -gt 0) {
                                $total += $n
                                if ($total -gt $MaxStringBytes) {
                                    throw "Downloaded text from '$currentUrl' exceeded $MaxStringBytes bytes."
                                }
                                $ms.Write($buf, 0, $n)
                            }
                            $text = [Text.Encoding]::UTF8.GetString($ms.ToArray())
                            if ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) {
                                $text = $text.Substring(1)
                            }
                            return $text
                        } finally {
                            $ms.Dispose()
                        }
                    }

                    $dstStream = [IO.File]::Open($OutFile, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                    try {
                        $srcStream.CopyTo($dstStream)
                    } finally {
                        $dstStream.Dispose()
                    }
                    return
                } finally {
                    if ($null -ne $srcStream) { $srcStream.Dispose() }
                }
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
            [string]$AssetName,
            [switch]$Optional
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
            if ($Optional) { return $null }
            throw "SHA256SUMS.txt does not contain a valid SHA-256 entry for '$AssetName'."
        }
        return $matched
    }

    function Resolve-VmlabInstallerAsset {
        param(
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$SumsContent,
            [Parameter(Mandatory)]
            [string]$Arch
        )

        $msiName = "vmlab-$Arch.msi"
        $msiHash = Get-VmlabExpectedHash -SumsContent $SumsContent -AssetName $msiName -Optional
        if ($msiHash) {
            return @{ AssetName = $msiName; Kind = 'msi'; ExpectedHash = $msiHash }
        }
        $exeName = "vmlab-$Arch.exe"
        $exeHash = Get-VmlabExpectedHash -SumsContent $SumsContent -AssetName $exeName -Optional
        if ($exeHash) {
            return @{ AssetName = $exeName; Kind = 'exe'; ExpectedHash = $exeHash }
        }
        throw "SHA256SUMS.txt does not contain a valid SHA-256 entry for '$msiName' or '$exeName'."
    }

    function Get-VmlabValidatedSetupOptions {
        param(
            [AllowEmptyString()]
            [string]$User = '',
            [AllowEmptyString()]
            [string]$UserSid = '',
            [AllowEmptyString()]
            [string]$Standby = ''
        )

        $cleanUser = $User.Trim()
        if ($cleanUser) {
            if ($cleanUser.StartsWith('-') -or $cleanUser.EndsWith('\') -or $cleanUser -match '[\r\n\t"\x00]') {
                throw "Invalid user name '$User'."
            }
        }

        $cleanUserSid = $UserSid.Trim()
        if (-not $cleanUser -and $cleanUserSid) {
            if (-not (Test-VmlabUserSid -Sid $cleanUserSid)) {
                throw "Invalid user SID '$UserSid'."
            }
        }

        $standbyValue = switch ($Standby.Trim().ToLowerInvariant()) {
            ''      { '' }
            'on'    { 'on' }
            'true'  { 'on' }
            'off'   { 'off' }
            'false' { 'off' }
            default { throw "-Standby must be 'on' or 'off'." }
        }

        return @{
            User = $cleanUser
            UserSid = if ($cleanUser) { '' } else { $cleanUserSid }
            Standby = $standbyValue
        }
    }

    function Get-VmlabMsiArguments {
        param(
            [Parameter(Mandatory)]
            [string]$MsiPath,
            [AllowEmptyString()]
            [string]$User = '',
            [AllowEmptyString()]
            [string]$UserSid = '',
            [AllowEmptyString()]
            [string]$Standby = '',
            [AllowEmptyString()]
            [string]$LogPath = ''
        )

        $validated = Get-VmlabValidatedSetupOptions -User $User -UserSid $UserSid -Standby $Standby
        $list = [System.Collections.Generic.List[string]]::new()
        $list.Add('/i')
        $list.Add($MsiPath)
        $list.Add('/qn')
        $list.Add('/norestart')
        if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
            $list.Add('/l*v')
            $list.Add($LogPath)
        }
        if ($validated['User']) {
            $list.Add("VMLAB_USER=$($validated['User'])")
        } elseif ($validated['UserSid']) {
            $list.Add("VMLAB_USER_SID=$($validated['UserSid'])")
        }
        if ($validated['Standby']) {
            $list.Add("VMLAB_STANDBY=$($validated['Standby'])")
        }
        return $list.ToArray()
    }

    function Format-VmlabMsiArguments {
        param(
            [Parameter(Mandatory)]
            [string[]]$Arguments
        )

        return @($Arguments | ForEach-Object {
            if ($_ -match '^([A-Z0-9_]+)=(.*\s.*)$') {
                "$($Matches[1])=`"$($Matches[2])`""
            } elseif ($_ -match '\s') {
                '"' + $_.Replace('"', '\"') + '"'
            } else {
                $_
            }
        })
    }

    function Get-VmlabMsiFailureSummary {
        param(
            [AllowEmptyString()]
            [string]$LogPath = ''
        )

        if ([string]::IsNullOrWhiteSpace($LogPath) -or -not (Test-Path -LiteralPath $LogPath -PathType Leaf)) {
            return ''
        }
        try {
            $lines = @(Get-Content -LiteralPath $LogPath -ErrorAction SilentlyContinue)
            $specific = $lines | Where-Object {
                $_ -match 'Error 1721|Error 1722|Error 1920|Windows Home does not include Hyper-V|A newer version of vmlab is already installed|LaunchConditions'
            } | Select-Object -First 1
            $summary = if ($null -ne $specific) {
                ([string]$specific).Trim()
            } else {
                $rv3 = $lines | Where-Object { $_ -match 'Return value 3' } | Select-Object -First 1
                if ($null -ne $rv3) { ([string]$rv3).Trim() } else { '' }
            }
            if ($summary) {
                $isPostInstall = ($summary -match 'MsiPostInstall') -or [bool]($lines | Where-Object { $_ -match 'Action ended .*MsiPostInstall.*Return value 3' } | Select-Object -First 1)
                if ($isPostInstall) {
                    return "$summary (see C:\ProgramData\vmlab\logs\msi-setup.log)"
                }
                return $summary
            }
        } catch {
            # Best-effort log extraction.
        }
        return ''
    }

    function Assert-VmlabSupportedWindowsEdition {
        param(
            [AllowEmptyString()]
            [string]$EditionId
        )

        $ed = if ($PSBoundParameters.ContainsKey('EditionId')) {
            $EditionId
        } else {
            try {
                [string][Microsoft.Win32.Registry]::GetValue(
                    'HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion',
                    'EditionID',
                    ''
                )
            } catch {
                ''
            }
        }
        if ($ed -and $ed.Trim().StartsWith('Core', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Windows Home does not include Hyper-V. vmlab requires Windows 10 or 11 Pro, Enterprise, or Education.'
        }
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

        $sigTypeProp = $sig.PSObject.Properties['SignatureType']
        $sigType = if ($null -ne $sigTypeProp -and $null -ne $sigTypeProp.Value) { [string]$sigTypeProp.Value } else { '' }
        if ($sigType -ne 'Authenticode') {
            throw "Authenticode signature check failed for '$leaf': expected SignatureType 'Authenticode', got '$sigType'."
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

        # Parse the X.500 Subject with .NET's ASN.1/RFC 4514 parser and reject embedded CR/LF so
        # quoted commas, duplicate RDNs, and crafted multiline ASN.1 values cannot bypass pinning.
        $subjectNameProp = $signer.PSObject.Properties['SubjectName']
        $dn = if ($null -ne $subjectNameProp -and $subjectNameProp.Value -is [Security.Cryptography.X509Certificates.X500DistinguishedName]) {
            $subjectNameProp.Value
        } else {
            New-Object Security.Cryptography.X509Certificates.X500DistinguishedName ([string]$signer.Subject)
        }
        if ($dn.Decode([Security.Cryptography.X509Certificates.X500DistinguishedNameFlags]::None) -match '[\r\n]') {
            throw "Authenticode signature check failed for '$leaf': invalid newline in signer subject."
        }
        $rdns = @($dn.Format($true) -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        $cnValues = @($rdns | Where-Object { $_.StartsWith('CN=', [StringComparison]::OrdinalIgnoreCase) })
        $oValues = @($rdns | Where-Object { $_.StartsWith('O=', [StringComparison]::OrdinalIgnoreCase) })
        if ($cnValues.Count -ne 1 -or $oValues.Count -ne 1 -or
            -not $cnValues[0].Equals($ExpectedSubjectCn, [StringComparison]::Ordinal) -or
            -not $oValues[0].Equals($ExpectedSubjectO, [StringComparison]::Ordinal)) {
            throw "Authenticode signature check failed for '$leaf': unexpected signer '$($signer.Subject)'."
        }
    }

    function Test-VmlabReparsePointIsLink {
        [CmdletBinding()]
        param(
            [Parameter(Mandatory)]
            [string]$Path,
            [Parameter(Mandatory)]
            [IO.FileAttributes]$Attributes,
            [AllowEmptyString()]
            [string]$ReparseQueryOutput
        )

        if (($Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
            return $false
        }
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
        if ($null -eq $item) {
            # Fail closed when a reparse point cannot be inspected.
            return $true
        }
        # PowerShell 7+ (.NET 8+) exposes LinkTarget; only short-circuit when non-null because
        # .NET returns $null both for non-link reparse points AND when opening a Deny R link fails.
        if (-not $PSBoundParameters.ContainsKey('ReparseQueryOutput')) {
            $linkTargetProp = $item.PSObject.Properties['LinkTarget']
            if ($null -ne $linkTargetProp -and $null -ne $linkTargetProp.Value) {
                return $true
            }
            $linkTypeProp = $item.PSObject.Properties['LinkType']
            if ($null -ne $linkTypeProp -and $linkTypeProp.Value -in 'SymbolicLink', 'Junction') {
                return $true
            }
        }
        # Windows PowerShell 5.1: query the NTFS reparse tag via inbox fsutil.exe without following
        # the link (works even on Deny RD/REA links and preserves hydrated OneDrive 0x9000*01A and
        # CompactOS/WOF 0x80000017 files).
        $text = ''
        if ($PSBoundParameters.ContainsKey('ReparseQueryOutput')) {
            $text = $ReparseQueryOutput
        } else {
            $fsutil = [IO.Path]::Combine([Environment]::GetFolderPath('System'), 'fsutil.exe')
            $prevEa = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $global:LASTEXITCODE = 0
                $out = @(& $fsutil reparsepoint query $Path 2>&1)
                $code = $global:LASTEXITCODE
            } catch {
                return $true
            } finally {
                $ErrorActionPreference = $prevEa
            }
            if ($code -ne 0) {
                return $true
            }
            $text = ($out | ForEach-Object { $_.ToString() }) -join "`n"
        }
        $m = [regex]::Match($text, '0x([0-9a-fA-F]{8})')
        if (-not $m.Success) {
            return $true
        }
        $tag = [Convert]::ToUInt32($m.Groups[1].Value, 16)
        # IsReparseTagNameSurrogate (bit 29 = 0x20000000): true for symlinks (0xA000000C) and
        # junctions/mount points (0xA0000003); false for OneDrive (0x9000*01A) and CompactOS (0x80000017).
        return (($tag -band [uint32]0x20000000) -ne 0)
    }

    function Resolve-VmlabImagePath {
        [CmdletBinding()]
        param(
            [AllowEmptyString()]
            [string]$Image = '',
            [IO.DriveType]$DriveType
        )

        if ([string]::IsNullOrWhiteSpace($Image)) {
            return ''
        }
        $trimmed = $Image.Trim()
        if ($trimmed -match '^~($|[\\/])') {
            $homeDir = [Environment]::GetFolderPath('UserProfile')
            $trimmed = $homeDir + $trimmed.Substring(1)
        }
        $provider = $null
        $drive = $null
        $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($trimmed, [ref]$provider, [ref]$drive)
        if ($null -eq $provider -or $provider.Name -ne 'FileSystem' -or $resolved -notmatch '^[A-Za-z]:[\\/]') {
            throw "Image path must be a local filesystem path: '$Image'."
        }
        if ($trimmed.EndsWith('\') -or $trimmed.EndsWith('/')) {
            throw "Image file not found: '$resolved'."
        }

        $driveLetter = $resolved.Substring(0, 1)
        $actualDriveType = if ($PSBoundParameters.ContainsKey('DriveType')) {
            $DriveType
        } else {
            try { (New-Object IO.DriveInfo ($driveLetter)).DriveType } catch { [IO.DriveType]::Unknown }
        }
        if ($actualDriveType -eq [IO.DriveType]::Network) {
            throw "Image path cannot be on a network drive: '$Image'. Copy the image to a local drive first."
        }

        # Walk top-down from the drive root one segment at a time so parent symlinks/junctions are
        # inspected and rejected BEFORE touching any child path beneath them (preventing SMB auth
        # through a UNC link) while still allowing OneDrive Files On-Demand and CompactOS files.
        $root = [IO.Path]::GetPathRoot($resolved)
        $rel = $resolved.Substring($root.Length)
        $segments = @($rel -split '[\\/]' | Where-Object { $_ })
        if ($segments.Count -eq 0) {
            throw "Image file not found: '$resolved'."
        }
        $cur = $root.TrimEnd('\', '/')
        for ($i = 0; $i -lt $segments.Count; $i++) {
            $cur = $cur + '\' + $segments[$i]
            $isLeaf = ($i -eq ($segments.Count - 1))
            $attrs = [IO.FileAttributes]0
            try {
                $attrs = [IO.File]::GetAttributes($cur)
            } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
                throw "Image file not found: '$resolved'."
            }
            if (Test-VmlabReparsePointIsLink -Path $cur -Attributes $attrs) {
                if ($isLeaf) {
                    throw "Image path cannot use a link: '$Image'."
                }
                throw "Image path cannot go through a link ($cur): '$Image'."
            }
            if ($isLeaf -and (($attrs -band [IO.FileAttributes]::Directory) -ne 0 -or -not [IO.File]::Exists($cur))) {
                throw "Image file not found: '$resolved'."
            }
        }
        return $cur
    }

    function Test-VmlabIsImageLessRelease {
        param(
            [AllowEmptyString()]
            [string]$Tag = ''
        )

        if ([string]::IsNullOrWhiteSpace($Tag)) { return $false }
        $m = [regex]::Match($Tag.Trim(), '^v([0-9]+)\.([0-9]+)\.([0-9]+)(-[0-9A-Za-z.-]+)?$')
        if (-not $m.Success) { return $false }
        $ver = New-Object Version ([int]$m.Groups[1].Value, [int]$m.Groups[2].Value, [int]$m.Groups[3].Value)
        return ($ver -ge [Version]'0.7.0')
    }

    function Assert-VmlabInstallPreconditions {
        param(
            [Parameter(Mandatory)]
            [string]$Arch,
            [switch]$Eval,
            [AllowEmptyString()]
            [string]$Image = '',
            [bool]$HasExistingInstall = $false,
            [bool]$RequiresImage = $true,
            [AllowEmptyString()]
            [string]$RequestedVersion = '',
            [AllowEmptyString()]
            [string]$User = '',
            [AllowEmptyString()]
            [string]$Standby = '',
            [switch]$AllowUnsigned,
            [string]$ScriptUrl = 'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1'
        )

        if ($Eval -and $Arch -ne 'x64') {
            if ($RequiresImage) {
                throw "Microsoft's Windows 11 Enterprise evaluation is only available for x64 PCs. On Arm64, pass a Windows Arm64 ISO or VHDX with -Image <path>."
            }
            throw "Microsoft's Windows 11 Enterprise evaluation is only available for x64 PCs. On Arm64, install vmlab first and then run: vmlab image add --source <windows-arm64.iso> (in an Administrator terminal)."
        }
        if ($RequiresImage -and -not $Eval -and [string]::IsNullOrWhiteSpace($Image) -and -not $HasExistingInstall) {
            $hasExtra = (-not [string]::IsNullOrWhiteSpace($RequestedVersion)) -or (-not [string]::IsNullOrWhiteSpace($User)) -or (-not [string]::IsNullOrWhiteSpace($Standby)) -or $AllowUnsigned
            if ($hasExtra -and (Get-Command Get-VmlabRerunCommand -ErrorAction SilentlyContinue)) {
                $evalCmd = Get-VmlabRerunCommand -Version $RequestedVersion -Eval -User $User -Standby $Standby -AllowUnsigned:$AllowUnsigned -Url $ScriptUrl
                $imgBase = Get-VmlabRerunCommand -Version $RequestedVersion -Image '__VMLAB_IMG_PLACEHOLDER__' -User $User -Standby $Standby -AllowUnsigned:$AllowUnsigned -Url $ScriptUrl
                $imgCmdX64 = $imgBase.Replace("'__VMLAB_IMG_PLACEHOLDER__'", '<path-to-windows.iso>')
                $imgCmdArm = $imgBase.Replace("'__VMLAB_IMG_PLACEHOLDER__'", '<path-to-windows-arm64.iso>')
            } else {
                $evalCmd = "& ([scriptblock]::Create((irm $ScriptUrl))) -Eval"
                $imgCmdX64 = "& ([scriptblock]::Create((irm $ScriptUrl))) -Image <path-to-windows.iso>"
                $imgCmdArm = "& ([scriptblock]::Create((irm $ScriptUrl))) -Image <path-to-windows-arm64.iso>"
            }
            if ($Arch -eq 'x64') {
                throw "First-time install needs a Windows image. Run one of:`n  $evalCmd`n  $imgCmdX64`n(For upgrades on a PC that already has vmlab, bare 'irm $ScriptUrl | iex' works without flags.)"
            }
            throw "First-time install on Arm64 needs a Windows Arm64 ISO or VHDX. Run:`n  $imgCmdArm`n(For upgrades on a PC that already has vmlab, bare 'irm $ScriptUrl | iex' works without flags.)"
        }
    }

    function Test-VmlabUserSid {
        param(
            [AllowEmptyString()]
            [string]$Sid = ''
        )

        $trimmed = $Sid.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed)) { return $false }
        # Validate 32-bit subauthorities via .NET SecurityIdentifier, then restrict to individual
        # local/AD user SIDs (RID 500 or >= 1000, excluding domain group RIDs 512-999) and
        # 4-subauthority Entra ID user SIDs (S-1-12-1-a-b-c-d).
        try {
            $parsed = New-Object System.Security.Principal.SecurityIdentifier ($trimmed)
            if (-not $parsed.Value.Equals($trimmed, [StringComparison]::OrdinalIgnoreCase)) { return $false }
        } catch {
            return $false
        }
        if ($trimmed -match '^S-1-5-21-[0-9]+-[0-9]+-[0-9]+-([0-9]+)$') {
            $rid = [uint32]$Matches[1]
            return ($rid -eq 500 -or $rid -ge 1000)
        }
        return ($trimmed -match '^S-1-12-1-[0-9]+-[0-9]+-[0-9]+-[0-9]+$')
    }

    function Get-VmlabSetupArguments {
        param(
            [switch]$Eval,
            [AllowEmptyString()]
            [string]$Image = '',
            [AllowEmptyString()]
            [string]$Name = '',
            [AllowEmptyString()]
            [string]$User = '',
            [AllowEmptyString()]
            [string]$UserSid = '',
            [AllowEmptyString()]
            [string]$Standby = '',
            [switch]$Force
        )

        if ($Eval -and -not [string]::IsNullOrWhiteSpace($Image)) {
            throw 'Use either -Eval or -Image, not both.'
        }
        $cleanName = $Name.Trim()
        if ($cleanName -and -not $Eval -and [string]::IsNullOrWhiteSpace($Image)) {
            throw '-Name requires -Eval or -Image.'
        }
        if ($cleanName -and $cleanName -cnotmatch '^[A-Za-z0-9][A-Za-z0-9_.-]{1,39}$') {
            throw "Invalid image name '$Name'. Image names are 2-40 letters, digits, '.', '_' or '-'."
        }

        $validated = Get-VmlabValidatedSetupOptions -User $User -UserSid $UserSid -Standby $Standby

        $list = [System.Collections.Generic.List[string]]::new()
        $list.Add('setup')
        if ($Eval) {
            $list.Add('--eval')
        }
        if (-not [string]::IsNullOrWhiteSpace($Image)) {
            $list.Add('--image')
            $list.Add($Image)
        }
        if ($cleanName) {
            $list.Add('--name')
            $list.Add($cleanName)
        }
        if ($validated['User']) {
            $list.Add('--user')
            $list.Add($validated['User'])
        } elseif ($validated['UserSid']) {
            $list.Add('--user-sid')
            $list.Add($validated['UserSid'])
        }
        if ($validated['Standby']) {
            $list.Add('--standby')
            $list.Add($validated['Standby'])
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

    function Get-VmlabDataDir {
        return [IO.Path]::Combine([Environment]::GetFolderPath('CommonApplicationData'), 'vmlab')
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

    function Format-VmlabPowerShellString {
        param(
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$Value
        )

        if ($Value -match '[\r\n\x00]') {
            throw 'Argument values cannot contain line breaks or NUL characters.'
        }
        # PowerShell collapses doubled Unicode smart quotes (U+2018..U+201B) inside '...'
        # into ASCII "'", which would corrupt paths containing those characters.
        if ($Value -match '[\u2018-\u201B]') {
            $parts = [System.Collections.Generic.List[string]]::new()
            $sb = New-Object System.Text.StringBuilder
            foreach ($ch in $Value.ToCharArray()) {
                $code = [int]$ch
                if ($code -ge 0x2018 -and $code -le 0x201B) {
                    if ($sb.Length -gt 0) {
                        $parts.Add("'" + [Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($sb.ToString()) + "'")
                        $null = $sb.Clear()
                    }
                    $parts.Add("[char]$code")
                } else {
                    $null = $sb.Append($ch)
                }
            }
            if ($sb.Length -gt 0) {
                $parts.Add("'" + [Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($sb.ToString()) + "'")
            }
            return '(' + ($parts -join ' + ') + ')'
        }
        return "'" + [Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($Value) + "'"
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
            [string]$User = '',
            [AllowEmptyString()]
            [string]$Standby = '',
            [switch]$Force,
            [switch]$AllowUnsigned,
            [string]$Url = 'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1'
        )

        $parts = [System.Collections.Generic.List[string]]::new()
        if (-not [string]::IsNullOrWhiteSpace($Version)) { $parts.Add("-Version $(Format-VmlabPowerShellString -Value $Version.Trim())") }
        if ($Eval) { $parts.Add('-Eval') }
        if (-not [string]::IsNullOrWhiteSpace($Image)) { $parts.Add("-Image $(Format-VmlabPowerShellString -Value $Image)") }
        if (-not [string]::IsNullOrWhiteSpace($Name)) { $parts.Add("-Name $(Format-VmlabPowerShellString -Value $Name.Trim())") }
        if (-not [string]::IsNullOrWhiteSpace($User)) { $parts.Add("-User $(Format-VmlabPowerShellString -Value $User.Trim())") }
        if (-not [string]::IsNullOrWhiteSpace($Standby)) { $parts.Add("-Standby $($Standby.Trim().ToLowerInvariant())") }
        if ($Force) { $parts.Add('-Force') }
        if ($AllowUnsigned) { $parts.Add('-AllowUnsigned') }

        if ($parts.Count -eq 0) {
            return "irm $Url | iex"
        }
        return "& ([scriptblock]::Create((irm $Url))) $($parts -join ' ')"
    }

    function Test-VmlabSetupRebootRequired {
        param(
            [Parameter(Mandatory)]
            [int]$ExitCode,
            [bool]$HadVmmsBefore = $true,
            [bool]$SawLegacyDism3010 = $false,
            [AllowEmptyString()]
            [string]$Tag = ''
        )

        if ($ExitCode -eq 3010) {
            return $true
        }
        if ($ExitCode -ne 0) {
            # Legacy <= v0.6.0 fallback: v0.5.0 exited 1 when DISM returned 3010.
            if (-not $HadVmmsBefore -and $SawLegacyDism3010 -and -not (Test-VmlabIsImageLessRelease -Tag $Tag)) {
                return $true
            }
            throw "vmlab setup failed (exit code $ExitCode)."
        }
        if (-not $HadVmmsBefore) {
            return $true
        }
        return $false
    }

    function Get-VmlabNextStepMessage {
        param(
            [bool]$Installed = $true,
            [switch]$RebootRequired,
            [switch]$FileInUseReboot,
            [AllowEmptyString()]
            [string]$RerunCommand = '',
            [AllowEmptyString()]
            [string]$Name = '',
            [switch]$Eval,
            [bool]$NeedsImage = $false,
            [string]$Arch = 'x64',
            [bool]$SharedPc = $false
        )

        if (-not $Installed) {
            if ($FileInUseReboot) {
                return 'vmlab was installed, but Windows needs a restart to finish replacing an in-use file. Restart your PC.'
            }
            if ($RebootRequired) {
                return "Hyper-V enabled. Restart your PC. After restarting, run setup again:`n  $RerunCommand"
            }
            return "vmlab setup has not finished installing yet (for example, a restart is needed after enabling Hyper-V). After restarting, run:`n  $RerunCommand"
        }
        if ($NeedsImage) {
            if ($Arch -eq 'arm64') {
                return 'PATH refreshed - vmlab is installed. Next (in an Administrator terminal): vmlab image add --source <windows-arm64.iso>'
            }
            if ($SharedPc) {
                return 'PATH refreshed - vmlab is installed. Next (in an Administrator terminal): vmlab image add --eval (or: vmlab image add --source <windows.iso>)'
            }
            return 'PATH refreshed - vmlab is ready in this terminal (no need to open a new one). Next: vmlab image add --eval (or as admin: vmlab image add --source <windows.iso>)'
        }
        $cleanName = $Name.Trim()
        $nextCmd = if ($cleanName -and -not $cleanName.Equals('default', [StringComparison]::OrdinalIgnoreCase)) {
            "vmlab new --image $cleanName"
        } else {
            'vmlab new'
        }
        $statusNote = if ($Eval) { ' (run vmlab status to see evaluation expiry)' } else { '' }
        return "PATH refreshed - vmlab is ready in this terminal (no need to open a new one). Next: $nextCmd$statusNote"
    }

    function Test-VmlabIsAdmin {
        $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }

    function Test-VmlabIsInteractive {
        param(
            [bool]$UserInteractive = [Environment]::UserInteractive,
            [string[]]$CommandLineArgs = [Environment]::GetCommandLineArgs(),
            [string]$HostName = $(if ($null -ne $Host) { [string]$Host.Name } else { '' }),
            [bool]$IsInputRedirected = $(try { [Console]::IsInputRedirected } catch { $false })
        )

        if (-not $UserInteractive) { return $false }
        foreach ($arg in @($CommandLineArgs)) {
            if ($arg -match '^(?:--|[-/])noni(?:n(?:t(?:e(?:r(?:a(?:c(?:t(?:i(?:v(?:e)?)?)?)?)?)?)?)?)?)?$') {
                return $false
            }
        }
        if ($HostName -eq 'ConsoleHost' -and $IsInputRedirected) { return $false }
        return $true
    }

    function Get-VmlabCurrentUserSid {
        try {
            $id = [Security.Principal.WindowsIdentity]::GetCurrent()
            if ($null -ne $id -and $null -ne $id.User) {
                return [string]$id.User.Value
            }
            return ''
        } catch {
            return ''
        }
    }

    function Get-VmlabTextSha256 {
        param(
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$Text
        )

        $normalized = $Text
        if ($normalized.Length -gt 0 -and $normalized[0] -eq [char]0xFEFF) {
            $normalized = $normalized.Substring(1)
        }
        $normalized = $normalized.Replace("`r`n", "`n").Replace("`r", "`n")
        $bytes = [Text.Encoding]::UTF8.GetBytes($normalized)
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            return ([BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant())
        } finally {
            $sha.Dispose()
        }
    }

    function Get-VmlabCurrentScriptHash {
        $ast = $MyInvocation.MyCommand.ScriptBlock.Ast
        while ($null -ne $ast.Parent) {
            $ast = $ast.Parent
        }
        $fullText = $ast.Extent.StartScriptPosition.GetFullScript()
        if ([string]::IsNullOrWhiteSpace($fullText)) {
            $fullText = $ast.Extent.Text
        }
        return Get-VmlabTextSha256 -Text $fullText
    }

    function Get-VmlabPowerShellPath {
        param(
            [AllowEmptyString()]
            [string]$SystemDir = ''
        )

        # Always elevate inbox Windows PowerShell under System32 rather than an unverified
        # $PSHOME\pwsh.exe (portable/Scoop or MSIX WindowsApps) or 32-bit-only Sysnative
        # (which fails under ShellExecuteEx Verb=runas because AppInfo is 64-bit).
        $sysRoot = if (-not [string]::IsNullOrWhiteSpace($SystemDir)) { $SystemDir } else { [Environment]::GetFolderPath('System') }
        return [IO.Path]::Combine($sysRoot, 'WindowsPowerShell', 'v1.0', 'powershell.exe')
    }

    function New-VmlabElevatedScript {
        param(
            [AllowEmptyString()]
            [string]$Version = '',
            [switch]$Eval,
            [AllowEmptyString()]
            [string]$Image = '',
            [AllowEmptyString()]
            [string]$Name = '',
            [AllowEmptyString()]
            [string]$User = '',
            [AllowEmptyString()]
            [string]$UserSid = '',
            [AllowEmptyString()]
            [string]$Standby = '',
            [switch]$Force,
            [switch]$AllowUnsigned,
            [Parameter(Mandatory)]
            [string]$ExpectedScriptHash,
            [AllowEmptyString()]
            [string]$LogPipe = '',
            [AllowEmptyString()]
            [string]$PipeOwnerSid = '',
            [string]$ScriptUrl = 'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1'
        )

        if ([string]::IsNullOrWhiteSpace($ScriptUrl) -or
            -not $ScriptUrl.Equals('https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1', [StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing untrusted installer script URL '$ScriptUrl'."
        }

        $cleanHash = $ExpectedScriptHash.Trim().ToLowerInvariant()
        if ($cleanHash -notmatch '^[0-9a-f]{64}$') {
            throw "Invalid expected installer script SHA-256 hash '$ExpectedScriptHash'."
        }

        $cleanUserSid = $UserSid.Trim()
        if ($cleanUserSid -and -not (Test-VmlabUserSid -Sid $cleanUserSid)) {
            throw "Invalid user SID '$UserSid'."
        }

        $cleanLogPipe = $LogPipe.Trim()
        if ($cleanLogPipe -and $cleanLogPipe -notmatch '^vmlab-install-[0-9a-f]{32}$') {
            throw "Invalid log pipe name '$LogPipe'."
        }

        $cleanPipeOwnerSid = $PipeOwnerSid.Trim()
        if ($cleanPipeOwnerSid -and -not (Test-VmlabUserSid -Sid $cleanPipeOwnerSid)) {
            throw "Invalid pipe owner SID '$PipeOwnerSid'."
        }
        if ($cleanLogPipe -and -not $cleanPipeOwnerSid) {
            throw 'PipeOwnerSid is required when LogPipe is specified.'
        }

        $entries = [System.Collections.Generic.List[string]]::new()
        if (-not [string]::IsNullOrWhiteSpace($Version)) { $entries.Add("Version = $(Format-VmlabPowerShellString -Value $Version.Trim())") }
        if ($Eval) { $entries.Add('Eval = $true') }
        if (-not [string]::IsNullOrWhiteSpace($Image)) { $entries.Add("Image = $(Format-VmlabPowerShellString -Value $Image)") }
        if (-not [string]::IsNullOrWhiteSpace($Name)) { $entries.Add("Name = $(Format-VmlabPowerShellString -Value $Name.Trim())") }
        if (-not [string]::IsNullOrWhiteSpace($User)) { $entries.Add("User = $(Format-VmlabPowerShellString -Value $User.Trim())") }
        if (-not [string]::IsNullOrWhiteSpace($Standby)) { $entries.Add("Standby = $(Format-VmlabPowerShellString -Value $Standby.Trim().ToLowerInvariant())") }
        if ($Force) { $entries.Add('Force = $true') }
        if ($AllowUnsigned) { $entries.Add('AllowUnsigned = $true') }

        $splatBody = if ($entries.Count -gt 0) {
            '@{' + ($entries -join '; ') + '}'
        } else {
            '@{}'
        }
        $quotedUrl = Format-VmlabPowerShellString -Value 'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1'
        $bootstrapSid = if ([string]::IsNullOrWhiteSpace($User) -and $cleanUserSid) { $cleanUserSid } else { '' }

        return @"
try { if (`$null -ne `$Host -and `$null -ne `$Host.Runspace -and `$null -ne `$Host.Runspace.Debugger) { `$Host.Runspace.Debugger.SetDebugMode([Management.Automation.DebugModes]::None) }; `$Host.DebuggerEnabled = `$false } catch {}
Set-StrictMode -Version Latest
`$ErrorActionPreference = 'Stop'
`$ProgressPreference = 'SilentlyContinue'
`$__sysMods = [IO.Path]::Combine([Environment]::GetFolderPath('System'), 'WindowsPowerShell', 'v1.0', 'Modules')
`$__homeMods = [IO.Path]::Combine(`$PSHOME, 'Modules')
`$env:PSModulePath = if (`$__homeMods -ieq `$__sysMods) { `$__sysMods } else { "`$__homeMods;`$__sysMods" }
`$__pipeClient = `$null
`$__pipeWriter = `$null
`$script:__pipeBroken = `$false
if ('$cleanLogPipe') {
    try {
        `$__rights = [IO.Pipes.PipeAccessRights]::WriteData -bor [IO.Pipes.PipeAccessRights]::ReadPermissions
        `$__pipeClient = New-Object System.IO.Pipes.NamedPipeClientStream ('.', '$cleanLogPipe', `$__rights, [IO.Pipes.PipeOptions]::None, [Security.Principal.TokenImpersonationLevel]::Identification, [IO.HandleInheritability]::None)
        `$__pipeClient.Connect(5000)
        `$__aclExt = 'System.IO.Pipes.PipesAclExtensions' -as [type]
        `$__sec = if (`$null -ne `$__aclExt) { `$__aclExt::GetAccessControl(`$__pipeClient) } else { `$__pipeClient.GetAccessControl() }
        `$__owner = `$__sec.GetOwner([Security.Principal.SecurityIdentifier]).Value
        if (-not `$__owner.Equals('$cleanPipeOwnerSid', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Pipe owner mismatch.'
        }
        `$__pipeWriter = New-Object IO.StreamWriter (`$__pipeClient, (New-Object Text.UTF8Encoding `$false))
        `$__pipeWriter.AutoFlush = `$true
    } catch {
        if (`$null -ne `$__pipeWriter) { try { `$__pipeWriter.Dispose() } catch {} }
        if (`$null -ne `$__pipeClient) { try { `$__pipeClient.Dispose() } catch {} }
        exit 2
    }
}
function __WriteVmlabPipeLine {
    param([string]`$Line)
    if (`$script:__pipeBroken) { return }
    try {
        `$__pipeWriter.WriteLine(`$Line)
    } catch {
        `$script:__pipeBroken = `$true
        `$__bv = Get-Variable -Name '__vmlabBootstrap' -ErrorAction SilentlyContinue
        if (`$null -ne `$__bv -and `$__bv.Value -is [hashtable]) { `$__bv.Value['PipeBroken'] = `$true }
    }
}
function Write-Host {
    [CmdletBinding(PositionalBinding = `$false)]
    param([Parameter(Position = 0, ValueFromRemainingArguments = `$true)]`$Object, [ConsoleColor]`$ForegroundColor, [ConsoleColor]`$BackgroundColor, [switch]`$NoNewline)
    `$text = (@(`$Object) | ForEach-Object { if (`$null -ne `$_) { `$_.ToString() } }) -join ' '
    if (`$null -ne `$__pipeWriter) {
        __WriteVmlabPipeLine -Line `$text
    } else {
        Microsoft.PowerShell.Utility\Write-Host `$text
    }
}
function Write-Warning {
    param([Parameter(Position = 0)]`$Message)
    if (`$null -ne `$__pipeWriter) {
        __WriteVmlabPipeLine -Line ('WARNING: ' + [string]`$Message)
    } else {
        Microsoft.PowerShell.Utility\Write-Warning `$Message
    }
}
`$__exitCode = 1
try {
    if (`$PSVersionTable.PSVersion.Major -lt 6) {
        `$__proto = [int][Net.ServicePointManager]::SecurityProtocol
        if (`$__proto -ne 0 -and (`$__proto -band [int][Net.SecurityProtocolType]::Tls12) -eq 0) {
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        }
    }
    `$__req = [Net.HttpWebRequest][Net.WebRequest]::CreateHttp($quotedUrl)
    `$__req.Method = 'GET'
    `$__req.AllowAutoRedirect = `$false
    `$__req.UserAgent = 'vmlab-installer'
    `$__resp = `$null
    `$__code = ''
    try {
        try {
            `$__resp = [Net.HttpWebResponse]`$__req.GetResponse()
        } catch [Net.WebException] {
            `$__wr = `$_.Exception.Response
            if (`$null -ne `$__wr -and `$__wr -is [Net.HttpWebResponse]) {
                `$__resp = [Net.HttpWebResponse]`$__wr
            } else {
                throw ('Failed to download installer script: ' + `$_.Exception.Message)
            }
        }
        `$__sc = [int]`$__resp.StatusCode
        if (`$__sc -ne 200) {
            throw ('Installer script download returned unexpected HTTP ' + `$__sc + '.')
        }
        `$__st = `$__resp.GetResponseStream()
        `$__ms = New-Object IO.MemoryStream
        try {
            `$__buf = New-Object byte[] 4096
            `$__tot = 0
            while ((`$__n = `$__st.Read(`$__buf, 0, `$__buf.Length)) -gt 0) {
                `$__tot += `$__n
                if (`$__tot -gt 524288) {
                    throw 'Downloaded installer script exceeded 524288 bytes.'
                }
                `$__ms.Write(`$__buf, 0, `$__n)
            }
            `$__code = [Text.Encoding]::UTF8.GetString(`$__ms.ToArray())
        } finally {
            `$__ms.Dispose()
            if (`$null -ne `$__st) { `$__st.Dispose() }
        }
    } finally {
        if (`$null -ne `$__resp) { `$__resp.Dispose() }
    }
    if (`$__code.Length -gt 0 -and `$__code[0] -eq [char]0xFEFF) {
        `$__code = `$__code.Substring(1)
    }
    if ([string]::IsNullOrWhiteSpace(`$__code)) {
        throw 'Downloaded empty installer script.'
    }
    `$__norm = `$__code.Replace("``r``n", "``n").Replace("``r", "``n")
    `$__sha = [Security.Cryptography.SHA256]::Create()
    try {
        `$__actualHash = [BitConverter]::ToString(`$__sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(`$__norm))).Replace('-', '').ToLowerInvariant()
    } finally {
        `$__sha.Dispose()
    }
    if (`$__actualHash -ne '$cleanHash') {
        throw 'Downloaded main/install.ps1 does not match the script you started (for example, a pinned release tag or commit). To run a pinned or reviewed install.ps1, open an Administrator PowerShell terminal and run it directly.'
    }
    `$__params = $splatBody
    `$__vmlabBootstrap = @{ Elevated = `$true; UserSid = '$bootstrapSid'; Outcome = ''; PipeBroken = `$script:__pipeBroken }
    `$__outcome = ''
    try {
        & ([scriptblock]::Create(`$__code)) @__params
    } finally {
        `$__outcome = [string]`$__vmlabBootstrap['Outcome']
        `$__vmlabBootstrap = `$null
    }
    if (`$__outcome -eq 'installed') {
        `$__exitCode = 0
    } elseif (`$__outcome -eq 'reboot') {
        `$__exitCode = 3010
    } else {
        throw 'vmlab.exe was not installed or updated to the expected release.'
    }
} catch {
    foreach (`$__errLine in (([string]`$_.Exception.Message) -split "``r?``n")) {
        Write-Host ('ERROR: ' + `$__errLine)
    }
    `$__exitCode = 1
} finally {
    if (`$null -ne `$__pipeWriter) { try { `$__pipeWriter.Dispose() } catch {} }
    if (`$null -ne `$__pipeClient) { try { `$__pipeClient.Dispose() } catch {} }
}
exit `$__exitCode
"@
    }

    function Start-VmlabElevatedProcess {
        param(
            [Parameter(Mandatory)]
            [string]$FilePath,
            [Parameter(Mandatory)]
            [string[]]$ArgumentList,
            [AllowEmptyString()]
            [string]$WorkingDirectory = '',
            [AllowEmptyString()]
            [string]$LogPipe = '',
            [hashtable]$State = $null
        )

        # Use ProcessStartInfo directly so Win32Exception (NativeErrorCode 1223 on UAC cancel)
        # survives across all Windows locales without Start-Process stripping InnerException.
        # Run hidden and stream progress/errors back over a caller-owned one-way named pipe with
        # an explicit protected PipeSecurity DACL (no Everyone/ANONYMOUS LOGON access).
        $pipe = $null
        $connectTask = $null
        if (-not [string]::IsNullOrWhiteSpace($LogPipe)) {
            $meSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
            $sysSid = New-Object Security.Principal.SecurityIdentifier ([Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
            $admSid = New-Object Security.Principal.SecurityIdentifier ([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
            $pipeSec = New-Object System.IO.Pipes.PipeSecurity
            $pipeSec.SetOwner($meSid)
            $pipeSec.SetAccessRuleProtection($true, $false)
            $pipeSec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule ($meSid, [IO.Pipes.PipeAccessRights]::FullControl, [Security.AccessControl.AccessControlType]::Allow)))
            $pipeSec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule ($sysSid, [IO.Pipes.PipeAccessRights]::FullControl, [Security.AccessControl.AccessControlType]::Allow)))
            $admRights = [IO.Pipes.PipeAccessRights]::WriteData -bor [IO.Pipes.PipeAccessRights]::ReadPermissions -bor [IO.Pipes.PipeAccessRights]::ReadAttributes -bor [IO.Pipes.PipeAccessRights]::Synchronize
            $pipeSec.AddAccessRule((New-Object System.IO.Pipes.PipeAccessRule ($admSid, $admRights, [Security.AccessControl.AccessControlType]::Allow)))

            $pipeOpts = [IO.Pipes.PipeOptions]::Asynchronous
            if ([Enum]::IsDefined([IO.Pipes.PipeOptions], 'FirstPipeInstance')) {
                $pipeOpts = $pipeOpts -bor [IO.Pipes.PipeOptions]::FirstPipeInstance
            }
            $aclType = 'System.IO.Pipes.NamedPipeServerStreamAcl' -as [type]
            $pipe = if ($null -ne $aclType) {
                $aclType::Create($LogPipe, [IO.Pipes.PipeDirection]::In, 1, [IO.Pipes.PipeTransmissionMode]::Byte, $pipeOpts, 4096, 4096, $pipeSec)
            } else {
                New-Object System.IO.Pipes.NamedPipeServerStream ($LogPipe, [IO.Pipes.PipeDirection]::In, 1, [IO.Pipes.PipeTransmissionMode]::Byte, $pipeOpts, 4096, 4096, $pipeSec)
            }
            $connectTask = $pipe.WaitForConnectionAsync()
        }
        $proc = $null
        try {
            $psi = New-Object System.Diagnostics.ProcessStartInfo
            $psi.FileName = $FilePath
            $psi.Arguments = ($ArgumentList -join ' ')
            $psi.UseShellExecute = $true
            $psi.Verb = 'runas'
            $psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
            if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
                $psi.WorkingDirectory = $WorkingDirectory
            }
            $proc = [System.Diagnostics.Process]::Start($psi)
            if ($null -eq $proc) {
                throw 'Failed to start elevated PowerShell process.'
            }
            if ($null -ne $connectTask) {
                while (-not $connectTask.IsCompleted -and -not $proc.WaitForExit(100)) { }
                if (-not $connectTask.IsCompleted) {
                    try { $null = $connectTask.Wait(100) } catch {}
                }
                if ($connectTask.Status -eq [Threading.Tasks.TaskStatus]::RanToCompletion) {
                    $reader = New-Object IO.StreamReader ($pipe, [Text.Encoding]::UTF8)
                    try {
                        while ($true) {
                            $readTask = $reader.ReadLineAsync()
                            while (-not $readTask.Wait(200)) { }
                            $line = $readTask.Result
                            if ($null -eq $line) { break }
                            if ($line.StartsWith('WARNING: ', [StringComparison]::Ordinal)) {
                                Write-Warning $line.Substring(9)
                            } elseif ($line.StartsWith('ERROR: ', [StringComparison]::Ordinal)) {
                                if ($null -ne $State) {
                                    $errPart = $line.Substring(7)
                                    $prevErr = [string]$State['LastError']
                                    $State['LastError'] = if ([string]::IsNullOrEmpty($prevErr)) { $errPart } else { "$prevErr`n$errPart" }
                                }
                                Write-Host $line -ForegroundColor Red
                            } else {
                                Write-Host $line
                            }
                        }
                    } catch [IO.IOException], [AggregateException], [ObjectDisposedException] {
                        # Pipe read ended or broke; still wait for process exit code below.
                    } finally {
                        $reader.Dispose()
                    }
                }
            }
            while (-not $proc.WaitForExit(200)) { }
            return [int]$proc.ExitCode
        } finally {
            if ($null -ne $proc) {
                try {
                    if (-not $proc.HasExited) {
                        [Console]::Error.WriteLine('Interrupted. Elevated vmlab setup is still finishing in the background; wait for it to finish before running setup again.')
                    }
                } catch {}
                $proc.Dispose()
            }
            if ($null -ne $pipe) { $pipe.Dispose() }
        }
    }

    function Invoke-VmlabElevation {
        param(
            [AllowEmptyString()]
            [string]$Version = '',
            [switch]$Eval,
            [AllowEmptyString()]
            [string]$Image = '',
            [AllowEmptyString()]
            [string]$Name = '',
            [AllowEmptyString()]
            [string]$User = '',
            [AllowEmptyString()]
            [string]$UserSid = '',
            [AllowEmptyString()]
            [string]$PipeOwnerSid = '',
            [AllowEmptyString()]
            [string]$Standby = '',
            [switch]$Force,
            [switch]$AllowUnsigned,
            [Parameter(Mandatory)]
            [string]$ExpectedScriptHash,
            [AllowEmptyString()]
            [string]$RerunCommand = '',
            [string]$ScriptUrl = 'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1'
        )

        $logPipe = 'vmlab-install-' + [guid]::NewGuid().ToString('N')
        $elevatedScript = New-VmlabElevatedScript -Version $Version -Eval:$Eval -Image $Image -Name $Name -User $User -UserSid $UserSid -Standby $Standby -Force:$Force -AllowUnsigned:$AllowUnsigned -ExpectedScriptHash $ExpectedScriptHash -LogPipe $logPipe -PipeOwnerSid $PipeOwnerSid -ScriptUrl $ScriptUrl
        $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($elevatedScript))
        $psExe = Get-VmlabPowerShellPath
        $sysDir = [Environment]::GetFolderPath('System')
        $argList = @('-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded)

        Write-Host 'Asking for administrator permission...'
        $elevState = @{ LastError = '' }
        $exitCode = 0
        try {
            $exitCode = Start-VmlabElevatedProcess -FilePath $psExe -ArgumentList $argList -WorkingDirectory $sysDir -LogPipe $logPipe -State $elevState
        } catch {
            $isCanceled = $false
            for ($cur = $_.Exception; $null -ne $cur; $cur = $cur.InnerException) {
                if ($cur -is [System.OperationCanceledException]) {
                    $isCanceled = $true
                    break
                }
                if ($cur -is [System.ComponentModel.Win32Exception]) {
                    if ($cur.NativeErrorCode -eq 1223) {
                        $isCanceled = $true
                    }
                    break
                }
            }
            if ($isCanceled) {
                throw 'Administrator permission is required to install vmlab.'
            }
            throw
        }

        if ($exitCode -eq 0 -or $exitCode -eq 3010) {
            return $exitCode
        }
        if ($exitCode -eq 2) {
            $cmdHint = if (-not [string]::IsNullOrWhiteSpace($RerunCommand)) { $RerunCommand } else { "irm $ScriptUrl | iex" }
            $userHint = if (-not [string]::IsNullOrWhiteSpace($User)) {
                ''
            } elseif ($cmdHint -like '*| iex') {
                "`n(If elevating with a different administrator account, run: & ([scriptblock]::Create((irm $ScriptUrl))) -User <DOMAIN\name>)"
            } else {
                "`n(If elevating with a different administrator account, also pass -User <DOMAIN\name>.)"
            }
            throw "Could not connect to the elevated installer output stream. Open an Administrator PowerShell terminal and run:`n  $cmdHint$userHint"
        }
        if ($exitCode -eq -1073741510) {
            throw 'Elevated installer was interrupted before installation finished.'
        }
        $detail = [string]$elevState['LastError']
        if (-not [string]::IsNullOrWhiteSpace($detail)) {
            throw "Elevated installer failed (exit code $exitCode): $detail"
        }
        throw "Elevated installer failed (exit code $exitCode)."
    }

    function Test-VmlabHyperVServicePresent {
        return [bool](Get-Service -Name 'vmms' -ErrorAction SilentlyContinue)
    }

    function Assert-VmlabDataDirTrusted {
        param(
            [Parameter(Mandatory)]
            [string]$DataDir,
            [string[]]$TrustedOwnerSids = @(
                'S-1-5-18',                                                      # LocalSystem
                'S-1-5-32-544',                                                  # Builtin Administrators
                'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464' # TrustedInstaller
            )
        )

        $attrs = [IO.FileAttributes]0
        try {
            $attrs = [IO.File]::GetAttributes($DataDir)
        } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
            return $false
        }
        if (($attrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "$DataDir is a link (junction or symlink), which vmlab never makes. Delete it, then run install again."
        }
        if (($attrs -band [IO.FileAttributes]::Directory) -eq 0) {
            throw "$DataDir is not a directory. Delete it, then run install again."
        }
        $ownerSid = (Get-Acl -LiteralPath $DataDir).GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($TrustedOwnerSids -notcontains $ownerSid) {
            throw "$DataDir was not created by an administrator (owner: $ownerSid), so install.ps1 cannot trust it. Delete it, then run install again."
        }

        $configPath = [IO.Path]::Combine($DataDir, 'config.json')
        $cfgAttrs = [IO.FileAttributes]0
        try {
            $cfgAttrs = [IO.File]::GetAttributes($configPath)
        } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
            return $true
        }
        if (($cfgAttrs -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "$configPath is a link (junction or symlink), which vmlab never makes. Delete it, then run install again."
        }
        if (($cfgAttrs -band [IO.FileAttributes]::Directory) -ne 0) {
            throw "$configPath is not a file. Delete it, then run install again."
        }
        $cfgOwnerSid = (Get-Acl -LiteralPath $configPath).GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($TrustedOwnerSids -notcontains $cfgOwnerSid) {
            throw "$configPath was not created by an administrator (owner: $cfgOwnerSid), so install.ps1 cannot trust it. Delete it, then run install again."
        }
        return $true
    }

    function Assert-VmlabVersionCompatible {
        [CmdletBinding()]
        param(
            [Parameter(Mandatory)]
            [string]$Tag,
            [Parameter(Mandatory)]
            [string]$DataDir,
            [switch]$Eval,
            [AllowEmptyString()]
            [string]$Image = '',
            [AllowEmptyString()]
            [string]$Name = '',
            [AllowEmptyString()]
            [string]$Standby = '',
            [switch]$Force,
            [AllowEmptyString()]
            [string]$RequestedVersion = '',
            [AllowEmptyString()]
            [string]$User = '',
            [switch]$AllowUnsigned,
            [string]$Arch = 'x64',
            [string]$ScriptUrl = 'https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1',
            [string[]]$TrustedOwnerSids,
            [int]$MaxConfigBytes = 1048576,
            [bool]$SkipConfigCheck = $false
        )

        $m = [regex]::Match($Tag.Trim(), '^v([0-9]+)\.([0-9]+)\.([0-9]+)(-[0-9A-Za-z.-]+)?$')
        if (-not $m.Success) { return }
        $ver = New-Object Version ([int]$m.Groups[1].Value, [int]$m.Groups[2].Value, [int]$m.Groups[3].Value)
        $isPrerelease = $m.Groups[4].Success
        if ($ver -ge [Version]'0.7.0') {
            $removed = [System.Collections.Generic.List[string]]::new()
            if ($Eval) { $removed.Add('-Eval') }
            if (-not [string]::IsNullOrWhiteSpace($Image)) { $removed.Add('-Image') }
            if (-not [string]::IsNullOrWhiteSpace($Name)) { $removed.Add('-Name') }
            if ($Force) { $removed.Add('-Force') }
            if ($removed.Count -gt 0) {
                $flagList = $removed -join ', '
                $installCmd = if (Get-Command Get-VmlabRerunCommand -ErrorAction SilentlyContinue) {
                    Get-VmlabRerunCommand -Version $RequestedVersion -User $User -Standby $Standby -AllowUnsigned:$AllowUnsigned -Url $ScriptUrl
                } else {
                    "irm $ScriptUrl | iex"
                }
                $imgHint = if ($Arch -eq 'arm64') {
                    'vmlab image add --source <windows-arm64.iso>  (in an Administrator terminal)'
                } else {
                    'vmlab image add --eval   or   vmlab image add --source <windows.iso>'
                }
                throw "Release $Tag no longer creates base images during 'vmlab setup' ($flagList moved to 'vmlab image add'). First install with:`n  $installCmd`nThen create a base image with:`n  $imgHint"
            }
            return
        }
        if ($ver -lt [Version]'0.5.0' -and -not [string]::IsNullOrWhiteSpace($Name)) {
            throw "Release $Tag does not support -Name (added in v0.5.0). Install v0.5.0+ or omit -Name."
        }
        if (($ver -lt [Version]'0.5.0' -or ($ver -eq [Version]'0.5.0' -and $isPrerelease)) -and -not [string]::IsNullOrWhiteSpace($Standby)) {
            throw "Release $Tag does not support -Standby (added in v0.5.0). Install v0.5.0+ or omit -Standby."
        }
        if ($SkipConfigCheck -or $ver -gt [Version]'0.5.0') { return }

        $trustParams = @{ DataDir = $DataDir }
        if ($PSBoundParameters.ContainsKey('TrustedOwnerSids')) {
            $trustParams['TrustedOwnerSids'] = $TrustedOwnerSids
        }
        if (-not (Assert-VmlabDataDirTrusted @trustParams)) { return }

        $configPath = [IO.Path]::Combine($DataDir, 'config.json')
        if (-not [IO.File]::Exists($configPath)) { return }

        # Open config.json once and read at most MaxConfigBytes + 1 bytes from the locked stream.
        $rawJson = ''
        $prevTop = if ($global:Error.Count -gt 0) { $global:Error[0] } else { $null }
        $fs = $null
        try {
            $fs = [IO.File]::Open($configPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            $ms = New-Object IO.MemoryStream
            try {
                $buf = New-Object byte[] 4096
                $total = 0
                while (($n = $fs.Read($buf, 0, $buf.Length)) -gt 0) {
                    $total += $n
                    if ($total -gt $MaxConfigBytes) {
                        throw 'OVERSIZED_CONFIG'
                    }
                    $ms.Write($buf, 0, $n)
                }
                $rawJson = [Text.Encoding]::UTF8.GetString($ms.ToArray())
                if ($rawJson.Length -gt 0 -and $rawJson[0] -eq [char]0xFEFF) {
                    $rawJson = $rawJson.Substring(1)
                }
            } finally {
                $ms.Dispose()
            }
        } catch {
            $isOversized = ($_.Exception.Message -eq 'OVERSIZED_CONFIG')
            while ($global:Error.Count -gt 0 -and -not [object]::ReferenceEquals($global:Error[0], $prevTop)) {
                $global:Error.RemoveAt(0)
            }
            if ($isOversized) {
                throw "Cannot verify existing vmlab config at '$configPath' before installing ${Tag}: config.json exceeds $MaxConfigBytes bytes."
            }
            throw "Cannot verify existing vmlab config at '$configPath' before installing ${Tag}: failed to read or parse config.json."
        } finally {
            if ($null -ne $fs) { $fs.Dispose() }
        }

        # On PS 7+, parse directly with System.Text.Json.JsonDocument (avoids ConvertFrom-Json pipeline Module Logging).
        # On PS 5.1, scrub $global:Error up to $prevTop (safe even when the ring buffer is full at $MaximumErrorCount).
        $hasImages = $false
        $badAdminImg = ''
        $badAdminUser = ''
        $prevTop = if ($global:Error.Count -gt 0) { $global:Error[0] } else { $null }
        if ($PSVersionTable.PSVersion.Major -ge 6) {
            $doc = $null
            try {
                $doc = [System.Text.Json.JsonDocument]::Parse($rawJson)
            } catch {
                while ($global:Error.Count -gt 0 -and -not [object]::ReferenceEquals($global:Error[0], $prevTop)) {
                    $global:Error.RemoveAt(0)
                }
                throw "Cannot verify existing vmlab config at '$configPath' before installing ${Tag}: failed to read or parse config.json."
            }
            try {
                if ($doc.RootElement.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) {
                    throw "Cannot verify existing vmlab config at '$configPath' before installing ${Tag}: unexpected JSON root."
                }
                foreach ($prop in $doc.RootElement.EnumerateObject()) {
                    if ($prop.Name.Equals('images', [StringComparison]::OrdinalIgnoreCase)) {
                        $hasImages = $true
                        if ($ver -ge [Version]'0.5.0' -and $prop.Value.ValueKind -eq [System.Text.Json.JsonValueKind]::Object) {
                            foreach ($imgProp in $prop.Value.EnumerateObject()) {
                                if ($imgProp.Value.ValueKind -ne [System.Text.Json.JsonValueKind]::Object) { continue }
                                foreach ($field in $imgProp.Value.EnumerateObject()) {
                                    if ($field.Name.Equals('adminUser', [StringComparison]::OrdinalIgnoreCase) -and $field.Value.ValueKind -eq [System.Text.Json.JsonValueKind]::String) {
                                        $au = $field.Value.GetString().Trim()
                                        if ($au -and -not $au.Equals('vmlab', [StringComparison]::OrdinalIgnoreCase)) {
                                            $badAdminImg = $imgProp.Name
                                            $badAdminUser = $au
                                            break
                                        }
                                    }
                                }
                                if ($badAdminImg) { break }
                            }
                        }
                        break
                    }
                }
            } finally {
                if ($null -ne $doc) { $doc.Dispose() }
            }
        } else {
            try {
                Add-Type -AssemblyName System.Web.Extensions
                $cfg = (New-Object System.Web.Script.Serialization.JavaScriptSerializer).DeserializeObject($rawJson)
            } catch {
                while ($global:Error.Count -gt 0 -and -not [object]::ReferenceEquals($global:Error[0], $prevTop)) {
                    $global:Error.RemoveAt(0)
                }
                throw "Cannot verify existing vmlab config at '$configPath' before installing ${Tag}: failed to read or parse config.json."
            }
            if ($null -eq $cfg -or -not ($cfg -is [System.Collections.IDictionary])) {
                throw "Cannot verify existing vmlab config at '$configPath' before installing ${Tag}: unexpected JSON root."
            }
            $images = $null
            $cfgEnum = ([System.Collections.IDictionary]$cfg).GetEnumerator()
            while ($cfgEnum.MoveNext()) {
                if ([string]$cfgEnum.Key -ieq 'images') {
                    $hasImages = $true
                    $images = $cfgEnum.Value
                    break
                }
            }
            if ($hasImages -and $ver -ge [Version]'0.5.0' -and ($images -is [System.Collections.IDictionary])) {
                $imgEnum = ([System.Collections.IDictionary]$images).GetEnumerator()
                while ($imgEnum.MoveNext()) {
                    $imgKey = [string]$imgEnum.Key
                    $entry = $imgEnum.Value
                    if (-not ($entry -is [System.Collections.IDictionary])) { continue }
                    $entryEnum = ([System.Collections.IDictionary]$entry).GetEnumerator()
                    while ($entryEnum.MoveNext()) {
                        if ([string]$entryEnum.Key -ieq 'adminUser') {
                            $au = if ($null -ne $entryEnum.Value) { ([string]$entryEnum.Value).Trim() } else { '' }
                            if ($au -and -not $au.Equals('vmlab', [StringComparison]::OrdinalIgnoreCase)) {
                                $badAdminImg = $imgKey
                                $badAdminUser = $au
                                break
                            }
                        }
                    }
                    if ($badAdminImg) { break }
                }
            }
        }

        if (-not $hasImages) { return }

        if ($ver -lt [Version]'0.5.0') {
            throw "Refusing to install $Tag over a v0.5+ config at '$configPath': vmlab < v0.5.0 cannot read multi-image config.json and would erase registered images and VM passwords. Upgrade to v0.5.0+ or run 'vmlab uninstall --purge' first."
        }
        if ($badAdminImg) {
            throw "Refusing to install $Tag over a post-v0.5.0 config at '$configPath': image '$badAdminImg' uses adminUser '$badAdminUser', which $Tag would strip from config.json and break PowerShell Direct authentication. Install a newer release or run 'vmlab uninstall --purge' first."
        }
    }

    function New-VmlabAdminDirectorySecurity {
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
        return $acl
    }

    function New-VmlabStagingDir {
        param(
            [AllowEmptyString()]
            [string]$BaseDir = '',
            [System.Security.AccessControl.DirectorySecurity]$Acl = $null
        )

        $root = if (-not [string]::IsNullOrWhiteSpace($BaseDir)) {
            $BaseDir
        } else {
            [IO.Path]::Combine([Environment]::GetFolderPath('Windows'), 'Temp')
        }

        if ((Test-Path -LiteralPath $root) -and (([IO.File]::GetAttributes($root) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
            throw "Refusing to stage installer files in reparse point '$root'."
        }

        $dir = [IO.Path]::Combine($root, 'vmlab-install-' + [guid]::NewGuid().ToString('N'))
        $security = if ($null -ne $Acl) { $Acl } else { New-VmlabAdminDirectorySecurity }

        # Create the staging directory atomically with the protected ACL descriptor (PS 7 and PS 5.1).
        $aclExtType = 'System.IO.FileSystemAclExtensions' -as [type]
        if ($null -ne $aclExtType -and $null -ne $aclExtType.GetMethod('CreateDirectory', [type[]]@([System.Security.AccessControl.DirectorySecurity], [string]))) {
            $null = [System.IO.FileSystemAclExtensions]::CreateDirectory($security, $dir)
        } else {
            $null = [IO.Directory]::CreateDirectory($dir, $security)
        }

        if (([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to use reparse point staging directory '$dir'."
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
    Assert-VmlabSupportedWindowsEdition

    $arch = Get-VmlabArch
    $installDir = Get-VmlabInstallDir
    $installedExePath = [IO.Path]::Combine($installDir, 'vmlab.exe')
    $dataDir = Get-VmlabDataDir
    $isAdmin = Test-VmlabIsAdmin
    # Read elevation bootstrap state only from an in-memory PowerShell hashtable (never OS env vars,
    # which non-elevated processes can pre-populate via HKCU\Environment across split-token UAC).
    $bootstrapVar = Get-Variable -Name '__vmlabBootstrap' -ErrorAction SilentlyContinue
    $bootstrap = if ($null -ne $bootstrapVar -and $bootstrapVar.Value -is [hashtable] -and $bootstrapVar.Value.ContainsKey('Elevated') -and [bool]$bootstrapVar.Value['Elevated']) {
        $bootstrapVar.Value
    } else {
        $null
    }
    $callerUserSid = ''
    if ($isAdmin -and $null -ne $bootstrap -and $bootstrap.ContainsKey('UserSid') -and -not [string]::IsNullOrWhiteSpace([string]$bootstrap['UserSid'])) {
        $callerUserSid = ([string]$bootstrap['UserSid']).Trim()
    }
    $requestedTag = if (-not [string]::IsNullOrWhiteSpace($Version)) { Get-VmlabNormalizedTag -Version $Version } else { '' }
    $hasRemovedImgFlags = $Eval -or (-not [string]::IsNullOrWhiteSpace($Image)) -or (-not [string]::IsNullOrWhiteSpace($Name)) -or $Force
    if ($requestedTag -and (Test-VmlabIsImageLessRelease -Tag $requestedTag)) {
        # Reject v0.7.0+ removed image flags before resolving -Image or validating -Name/-Image combinations.
        Assert-VmlabVersionCompatible -Tag $requestedTag -DataDir $dataDir -Eval:$Eval -Image $Image -Name $Name -Standby $Standby -Force:$Force -RequestedVersion $requestedTag -User $User -AllowUnsigned:$AllowUnsigned -Arch $arch -ScriptUrl $scriptUrl -SkipConfigCheck:(-not $isAdmin)
    }
    $resolvedImage = Resolve-VmlabImagePath -Image $Image
    $setupArgs = @(Get-VmlabSetupArguments -Eval:$Eval -Image $resolvedImage -Name $Name -User $User -UserSid $callerUserSid -Standby $Standby -Force:$Force)
    $rerunCommand = Get-VmlabRerunCommand -Version $requestedTag -Eval:$Eval -Image $resolvedImage -Name $Name -User $User -Standby $Standby -Force:$Force -AllowUnsigned:$AllowUnsigned -Url $scriptUrl
    $hasExistingDataDir = if ($isAdmin) {
        Assert-VmlabDataDirTrusted -DataDir $dataDir
    } else {
        [IO.Directory]::Exists($dataDir)
    }
    $hasExistingInstall = (Test-Path -LiteralPath $installedExePath -PathType Leaf) -or $hasExistingDataDir
    $preCheckTag = $requestedTag
    if (-not $isAdmin -and -not $preCheckTag -and ($hasRemovedImgFlags -or -not $hasExistingInstall)) {
        # Advisory HEAD lookup before UAC so version-specific errors (such as bare iex against <= v0.6.0
        # on a fresh PC or legacy -Eval/-Image against >= v0.7.0) fail fast without popping UAC.
        $preEdition = if ($PSVersionTable.ContainsKey('PSEdition')) {
            [string]$PSVersionTable['PSEdition']
        } elseif ($PSVersionTable.PSVersion.Major -lt 6) {
            'Desktop'
        } else {
            'Core'
        }
        $preOrigProto = [Net.ServicePointManager]::SecurityProtocol
        $preRestoreProto = $false
        try {
            if (Test-VmlabNeedsTls12 -Edition $preEdition -CurrentProtocol ([int]$preOrigProto)) {
                [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
                $preRestoreProto = $true
            }
            $preCheckTag = Resolve-VmlabLatestTag -Repo $repo
        } finally {
            if ($preRestoreProto) {
                [Net.ServicePointManager]::SecurityProtocol = $preOrigProto
            }
        }
    }
    $requiresImagePreCheck = if ($preCheckTag) { -not (Test-VmlabIsImageLessRelease -Tag $preCheckTag) } else { $false }
    if ($preCheckTag) {
        Assert-VmlabVersionCompatible -Tag $preCheckTag -DataDir $dataDir -Eval:$Eval -Image $resolvedImage -Name $Name -Standby $Standby -Force:$Force -RequestedVersion $requestedTag -User $User -AllowUnsigned:$AllowUnsigned -Arch $arch -ScriptUrl $scriptUrl -SkipConfigCheck:(-not $isAdmin)
    }
    Assert-VmlabInstallPreconditions -Arch $arch -Eval:$Eval -Image $resolvedImage -HasExistingInstall $hasExistingInstall -RequiresImage $requiresImagePreCheck -RequestedVersion $requestedTag -User $User -Standby $Standby -AllowUnsigned:$AllowUnsigned -ScriptUrl $scriptUrl
    $needsImageAfterInstall = (-not $hasExistingInstall) -and (-not $Eval) -and [string]::IsNullOrWhiteSpace($resolvedImage)
    $sharedPcNextStep = -not [string]::IsNullOrWhiteSpace($User)

    if (-not $isAdmin) {
        if ($null -ne $bootstrap) {
            throw "Administrator permission is required to install vmlab. Open an Administrator PowerShell terminal and run:`n  $rerunCommand"
        }
        if (-not [string]::IsNullOrWhiteSpace($PSCommandPath)) {
            throw "Refusing to auto-elevate a local install.ps1 file by fetching main/install.ps1 from GitHub. Open an Administrator PowerShell terminal and run this script directly."
        }
        if (-not (Test-VmlabIsInteractive)) {
            throw "Cannot prompt for UAC in a non-interactive session. Run in an Administrator PowerShell terminal:`n  $rerunCommand"
        }
        $callerSid = Get-VmlabCurrentUserSid
        if (-not (Test-VmlabUserSid -Sid $callerSid)) {
            throw "Could not determine the current Windows user SID. Run in an Administrator PowerShell terminal:`n  $rerunCommand"
        }
        $pipeOwnerSid = $callerSid.Trim()
        $elevUserSid = if ([string]::IsNullOrWhiteSpace($User)) { $pipeOwnerSid } else { '' }
        $expectedScriptHash = Get-VmlabCurrentScriptHash
        $callerHadVmms = Test-VmlabHyperVServicePresent
        $elevExitCode = Invoke-VmlabElevation -Version $requestedTag -Eval:$Eval -Image $resolvedImage -Name $Name -User $User -UserSid $elevUserSid -PipeOwnerSid $pipeOwnerSid -Standby $Standby -Force:$Force -AllowUnsigned:$AllowUnsigned -ExpectedScriptHash $expectedScriptHash -RerunCommand $rerunCommand -ScriptUrl $scriptUrl

        if ($elevExitCode -eq 3010) {
            Write-Host (Get-VmlabNextStepMessage -Installed $false -RebootRequired -FileInUseReboot:$callerHadVmms -RerunCommand $rerunCommand)
            $global:LASTEXITCODE = 3010
            if ($DirectFileInvocation) { exit 3010 }
            return
        }

        $global:LASTEXITCODE = 0
        $currentPath = [Environment]::GetEnvironmentVariable('PATH', 'Process')
        if ($null -eq $currentPath) { $currentPath = '' }
        $env:PATH = Add-VmlabPathEntry -CurrentPath $currentPath -Directory $installDir

        Write-Host (Get-VmlabNextStepMessage -Installed $true -Name $Name -Eval:$Eval -NeedsImage $needsImageAfterInstall -Arch $arch -SharedPc $sharedPcNextStep)
        return
    }

    # $PSVersionTable is a hashtable, so use ContainsKey rather than PSObject.Properties.
    $edition = if ($PSVersionTable.ContainsKey('PSEdition')) {
        [string]$PSVersionTable['PSEdition']
    } elseif ($PSVersionTable.PSVersion.Major -lt 6) {
        'Desktop'
    } else {
        'Core'
    }
    $originalSecurityProtocol = [Net.ServicePointManager]::SecurityProtocol
    $restoreSecurityProtocol = $false
    if (Test-VmlabNeedsTls12 -Edition $edition -CurrentProtocol ([int]$originalSecurityProtocol)) {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $restoreSecurityProtocol = $true
    }

    $tempDir = ''
    $assetLock = $null
    $expectedHash = ''
    $installerKind = 'msi'
    $hadVmmsBefore = Test-VmlabHyperVServicePresent
    $needsHyperVRestart = $false
    try {
        $tag = if ($requestedTag) {
            $requestedTag
        } else {
            Write-Host "Resolving latest release from $repo..."
            $resolvedTag = Resolve-VmlabLatestTag -Repo $repo
            Assert-VmlabVersionCompatible -Tag $resolvedTag -DataDir $dataDir -Eval:$Eval -Image $resolvedImage -Name $Name -Standby $Standby -Force:$Force -RequestedVersion $requestedTag -User $User -AllowUnsigned:$AllowUnsigned -Arch $arch -ScriptUrl $scriptUrl
            Assert-VmlabInstallPreconditions -Arch $arch -Eval:$Eval -Image $resolvedImage -HasExistingInstall $hasExistingInstall -RequiresImage (-not (Test-VmlabIsImageLessRelease -Tag $resolvedTag)) -RequestedVersion $requestedTag -User $User -Standby $Standby -AllowUnsigned:$AllowUnsigned -ScriptUrl $scriptUrl
            $resolvedTag
        }

        $sumsUrl = "https://github.com/$repo/releases/download/$tag/SHA256SUMS.txt"

        Write-Host "Fetching SHA256SUMS.txt ($tag)..."
        $sumsContent = Invoke-VmlabDownload -Url $sumsUrl -AsString -Repo $repo -Tag $tag -AssetName 'SHA256SUMS.txt'
        $resolvedAsset = Resolve-VmlabInstallerAsset -SumsContent $sumsContent -Arch $arch
        $assetName = [string]$resolvedAsset['AssetName']
        $installerKind = [string]$resolvedAsset['Kind']
        $expectedHash = [string]$resolvedAsset['ExpectedHash']
        $assetUrl = "https://github.com/$repo/releases/download/$tag/$assetName"

        $tempDir = New-VmlabStagingDir
        $assetPath = [IO.Path]::Combine($tempDir, $assetName)

        Write-Host "Downloading $assetName ($tag)..."
        Invoke-VmlabDownload -Url $assetUrl -OutFile $assetPath -Repo $repo -Tag $tag -AssetName $assetName

        # Hold a read-only handle (blocking write/delete/rename) across hash, signature, and launch.
        $assetLock = [IO.File]::Open($assetPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)

        Write-Host 'Verifying SHA-256 checksum...'
        Assert-VmlabFileHash -FilePath $assetPath -ExpectedHash $expectedHash

        Write-Host 'Verifying Authenticode signature...'
        Assert-VmlabSignature -FilePath $assetPath -AllowUnsigned:$AllowUnsigned

        if ($null -ne $bootstrap -and $bootstrap.ContainsKey('PipeBroken') -and [bool]$bootstrap['PipeBroken']) {
            throw 'Installer output pipe closed before setup started.'
        }

        $sawDism3010 = $false
        $exitCode = 0
        $fileInUseReboot = $false
        if ($installerKind -eq 'msi') {
            $msiUserSid = ''
            if ([string]::IsNullOrWhiteSpace($User)) {
                $candidateSid = if (-not [string]::IsNullOrWhiteSpace($callerUserSid)) { $callerUserSid } else { Get-VmlabCurrentUserSid }
                if (Test-VmlabUserSid -Sid $candidateSid) {
                    $msiUserSid = $candidateSid
                }
            }
            $msiLogPath = [IO.Path]::Combine($tempDir, 'vmlab-msi.log')
            $msiArgs = @(Get-VmlabMsiArguments -MsiPath $assetPath -User $User -UserSid $msiUserSid -Standby $Standby -LogPath $msiLogPath)
            $msiexec = [IO.Path]::Combine([Environment]::GetFolderPath('System'), 'msiexec.exe')
            Write-Host "Installing $assetName..."
            Push-Location -LiteralPath $tempDir
            try {
                $prevEa = $ErrorActionPreference
                $ErrorActionPreference = 'Continue'
                try {
                    $global:LASTEXITCODE = 0
                    $quotedMsiArgs = Format-VmlabMsiArguments -Arguments $msiArgs
                    $proc = Start-Process -FilePath $msiexec -ArgumentList $quotedMsiArgs -WorkingDirectory $tempDir -NoNewWindow -Wait -PassThru
                    $exitCode = [int]$proc.ExitCode
                } finally {
                    $ErrorActionPreference = $prevEa
                }
            } finally {
                Pop-Location
            }
            if ($exitCode -ne 0 -and $exitCode -ne 3010) {
                $detail = Get-VmlabMsiFailureSummary -LogPath $msiLogPath
                if (-not [string]::IsNullOrWhiteSpace($detail)) {
                    throw "msiexec failed while installing $assetName (exit code $exitCode): $detail"
                }
                throw "msiexec failed while installing $assetName (exit code $exitCode)."
            }
            $fileInUseReboot = ($exitCode -eq 3010) -and $hadVmmsBefore
        } else {
            Write-Host "Running $assetName $($setupArgs -join ' ')..."
            # Run with the admin-only staging directory as CWD so bare helper lookups (sc.exe, dism.exe, etc.)
            # in elevated setup can never resolve untrusted binaries from the caller's working directory.
            Push-Location -LiteralPath $tempDir
            try {
                $prevEa = $ErrorActionPreference
                $ErrorActionPreference = 'Continue'
                try {
                    $global:LASTEXITCODE = 0
                    & $assetPath @setupArgs 2>&1 | ForEach-Object {
                        $line = $_.ToString()
                        if ($line -match 'dism\.exe.*Microsoft-Hyper-V-All.*failed \(3010\)') {
                            $sawDism3010 = $true
                        }
                        Write-Host $line
                    }
                    $exitCode = $global:LASTEXITCODE
                } finally {
                    $ErrorActionPreference = $prevEa
                }
            } finally {
                Pop-Location
            }
        }

        $needsHyperVRestart = Test-VmlabSetupRebootRequired -ExitCode $exitCode -HadVmmsBefore $hadVmmsBefore -SawLegacyDism3010 $sawDism3010 -Tag $tag
    } finally {
        if ($null -ne $assetLock) {
            $assetLock.Dispose()
            $assetLock = $null
        }
        Remove-VmlabStagingDir -Path $tempDir
        if ($restoreSecurityProtocol) {
            [Net.ServicePointManager]::SecurityProtocol = $originalSecurityProtocol
        }
    }

    $installedNow = (-not $needsHyperVRestart) -and
                    (Test-Path -LiteralPath $installedExePath -PathType Leaf) -and
                    (($installerKind -eq 'msi') -or ((Get-FileHash -LiteralPath $installedExePath -Algorithm SHA256).Hash.ToLowerInvariant() -eq $expectedHash))
    if (-not $installedNow) {
        if ($null -ne $bootstrap) {
            $bootstrap['Outcome'] = if ($needsHyperVRestart) { 'reboot' } else { 'not-installed' }
            return
        }
        Write-Host (Get-VmlabNextStepMessage -Installed $false -RebootRequired:$needsHyperVRestart -FileInUseReboot:$fileInUseReboot -RerunCommand $rerunCommand)
        if ($needsHyperVRestart) {
            $global:LASTEXITCODE = 3010
            if ($DirectFileInvocation) { exit 3010 }
        }
        return
    }

    if ($null -ne $bootstrap) {
        $bootstrap['Outcome'] = 'installed'
        return
    }

    $currentPath = [Environment]::GetEnvironmentVariable('PATH', 'Process')
    if ($null -eq $currentPath) { $currentPath = '' }
    $env:PATH = Add-VmlabPathEntry -CurrentPath $currentPath -Directory $installDir

    Write-Host (Get-VmlabNextStepMessage -Installed $true -Name $Name -Eval:$Eval -NeedsImage $needsImageAfterInstall -Arch $arch -SharedPc $sharedPcNextStep)
} ((-not [string]::IsNullOrWhiteSpace($PSCommandPath)) -and ($MyInvocation.InvocationName -ne '.'))
