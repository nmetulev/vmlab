<#
.SYNOPSIS
Installs or upgrades vmlab from GitHub Releases.

.DESCRIPTION
Detects the Windows OS CPU architecture (x64 or arm64), downloads the matching
vmlab release binary and SHA256SUMS.txt into a fresh temporary folder, verifies
the SHA-256 checksum and Authenticode signature before running anything, runs
'vmlab setup', cleans up the temporary folder, and refreshes PATH in the
current PowerShell session.

.EXAMPLE
irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1 | iex

.EXAMPLE
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Eval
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

    # Windows PowerShell 5.1 can default to TLS 1.0/1.1; require TLS 1.2+ for GitHub.
    $tls = [Net.SecurityProtocolType]::Tls12
    if ([Enum]::IsDefined([Net.SecurityProtocolType], 'Tls13')) {
        $tls = $tls -bor [Net.SecurityProtocolType]::Tls13
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor $tls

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

        $raw = if ($PSBoundParameters.ContainsKey('OsArchitecture')) {
            $OsArchitecture
        } else {
            try {
                [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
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
        if ($tag -notmatch '^v?[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$') {
            throw "Invalid version '$Version'. Expected a release tag such as v0.5.0."
        }
        if (-not $tag.StartsWith('v')) {
            $tag = "v$tag"
        }
        return "https://api.github.com/repos/$Repo/releases/tags/$tag"
    }

    function Assert-VmlabReleaseUrl {
        param(
            [Parameter(Mandatory)]
            [AllowEmptyString()]
            [string]$Url,
            [string]$Repo = 'nmetulev/vmlab'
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
            $expectedPrefix = "/$Repo/releases/download/"
            if (-not $uri.AbsolutePath.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Refusing GitHub URL outside '$expectedPrefix': '$Url'."
            }
        }
    }

    function Get-VmlabReleaseAssetUrl {
        param(
            [Parameter(Mandatory)]
            $Release,
            [Parameter(Mandatory)]
            [string]$AssetName,
            [string]$Repo = 'nmetulev/vmlab'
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
                Assert-VmlabReleaseUrl -Url $url -Repo $Repo
                return $url
            }
        }

        throw "Release metadata does not contain asset '$AssetName'."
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
            [switch]$AllowUnsigned
        )

        $sig = Get-AuthenticodeSignature -LiteralPath $FilePath
        $leaf = [IO.Path]::GetFileName($FilePath)
        if ($sig.Status -eq 'Valid') {
            return
        }
        if ($sig.Status -eq 'NotSigned' -and $AllowUnsigned) {
            Write-Warning "Skipping Authenticode verification for unsigned binary '$leaf' (-AllowUnsigned)."
            return
        }
        if ($sig.Status -eq 'NotSigned') {
            throw "Authenticode signature check failed for '$leaf' (Status: NotSigned). Pass -AllowUnsigned only when installing an older unsigned release."
        }
        throw "Authenticode signature check failed for '$leaf' (Status: $($sig.Status): $($sig.StatusMessage))."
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

        $standbyValue = $Standby.Trim().ToLowerInvariant()
        if ($standbyValue -and $standbyValue -notin 'on', 'off') {
            throw "-Standby must be 'on' or 'off'."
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

        $target = $Directory.TrimEnd('\')
        foreach ($entry in ($CurrentPath -split ';')) {
            if ([string]::IsNullOrWhiteSpace($entry)) { continue }
            if ($entry.Trim().TrimEnd('\').Equals($target, [StringComparison]::OrdinalIgnoreCase)) {
                return $CurrentPath
            }
        }
        if ([string]::IsNullOrWhiteSpace($CurrentPath)) {
            return $target
        }
        return ($CurrentPath.TrimEnd(';') + ';' + $target)
    }

    function Get-VmlabNextStepMessage {
        param(
            [switch]$HasImageFlag,
            [Parameter(Mandatory)]
            [string]$Arch
        )

        if ($HasImageFlag) {
            return 'vmlab is ready in this terminal. Next: vmlab new'
        }
        if ($Arch -eq 'x64') {
            return "vmlab is installed in this terminal. Next: run 'vmlab new' if a base image is already set up, or 'vmlab setup --eval' to create one."
        }
        return "vmlab is installed in this terminal. Next: run 'vmlab new' if a base image is already set up, or 'vmlab setup --image <windows-arm64.iso>' to create one."
    }

    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        throw 'vmlab requires 64-bit Windows (Hyper-V).'
    }

    $arch = Get-VmlabArch
    $setupArgs = @(Get-VmlabSetupArguments -Eval:$Eval -Image $Image -Name $Name -Standby $Standby -Force:$Force)
    $apiUrl = Get-VmlabReleaseApiUrl -Version $Version -Repo $repo

    $apiHeaders = @{
        'User-Agent' = 'vmlab-installer'
        'Accept'     = 'application/vnd.github+json'
    }
    $downloadHeaders = @{
        'User-Agent' = 'vmlab-installer'
    }

    Write-Host "Fetching release metadata from $repo..."
    $release = Invoke-RestMethod -Uri $apiUrl -Headers $apiHeaders
    if ($null -eq $release) {
        throw "GitHub Releases API returned an empty response for '$apiUrl'."
    }
    $tagProp = $release.PSObject.Properties['tag_name']
    $tag = if ($null -ne $tagProp -and $null -ne $tagProp.Value) { [string]$tagProp.Value } else { 'latest' }

    $assetName = "vmlab-$arch.exe"
    $exeUrl = Get-VmlabReleaseAssetUrl -Release $release -AssetName $assetName -Repo $repo
    $sumsUrl = Get-VmlabReleaseAssetUrl -Release $release -AssetName 'SHA256SUMS.txt' -Repo $repo

    $tempDir = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'vmlab-install-' + [guid]::NewGuid().ToString('N'))
    try {
        New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
        $exePath = Join-Path $tempDir $assetName
        $sumsPath = Join-Path $tempDir 'SHA256SUMS.txt'

        Write-Host "Downloading $assetName ($tag)..."
        Invoke-WebRequest -Uri $sumsUrl -OutFile $sumsPath -Headers $downloadHeaders -UseBasicParsing
        Invoke-WebRequest -Uri $exeUrl -OutFile $exePath -Headers $downloadHeaders -UseBasicParsing

        Write-Host 'Verifying SHA-256 checksum...'
        $sumsContent = [IO.File]::ReadAllText($sumsPath)
        $expectedHash = Get-VmlabExpectedHash -SumsContent $sumsContent -AssetName $assetName
        Assert-VmlabFileHash -FilePath $exePath -ExpectedHash $expectedHash

        Write-Host 'Verifying Authenticode signature...'
        Assert-VmlabSignature -FilePath $exePath -AllowUnsigned:$AllowUnsigned

        Write-Host "Running $assetName $($setupArgs -join ' ')..."
        $global:LASTEXITCODE = 0
        & $exePath @setupArgs
        if ($LASTEXITCODE -ne 0) {
            $exitCode = $LASTEXITCODE
            if (-not $Eval -and [string]::IsNullOrWhiteSpace($Image)) {
                $hint = if ($arch -eq 'x64') {
                    "For a first-time install with Microsoft's 90-day evaluation image, run:`n  & ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Eval"
                } else {
                    "For a first-time install on Arm64, pass a Windows Arm64 ISO or VHDX:`n  & ([scriptblock]::Create((irm https://raw.githubusercontent.com/nmetulev/vmlab/main/install.ps1))) -Image <path-to-windows.iso>"
                }
                throw "vmlab setup failed (exit code $exitCode). $hint"
            }
            throw "vmlab setup failed (exit code $exitCode)."
        }
    } finally {
        if ($tempDir -and (Test-Path -LiteralPath $tempDir)) {
            Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    $installDir = Get-VmlabInstallDir
    $currentPath = [Environment]::GetEnvironmentVariable('PATH', 'Process')
    if ($null -eq $currentPath) { $currentPath = '' }
    $env:PATH = Add-VmlabPathEntry -CurrentPath $currentPath -Directory $installDir

    $hasImageFlag = [bool]($Eval -or -not [string]::IsNullOrWhiteSpace($Image))
    Write-Host (Get-VmlabNextStepMessage -HasImageFlag:$hasImageFlag -Arch $arch)
}
