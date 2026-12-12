<#
.SYNOPSIS
Builds vmlab MSIX packages and a universal x64 + Arm64 vmlab.msixbundle using Windows SDK makeappx.exe.

.DESCRIPTION
Packages built vmlab-x64.exe and/or vmlab-arm64.exe into per-architecture MSIX packages and, when both
architectures are present (unless -SingleArch is specified), bundles them into vmlab.msixbundle.
The Publisher attribute in AppxManifest.xml must match the signing certificate Subject exactly.
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$Publisher = 'CN=vmlab-dev',
    [string]$PublisherDisplayName,
    [string]$X64Exe,
    [string]$Arm64Exe,
    [string]$OutDir,
    [string]$WorkDir,
    [switch]$SingleArch,
    [string]$MakeAppxPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function ConvertTo-MsixVersion {
    param([Parameter(Mandatory)][string]$RawVersion)
    $trimmed = $RawVersion.Trim() -replace '^[vV]', ''
    $withoutBuild = ($trimmed -split '\+', 2)[0]
    $splitPre = $withoutBuild -split '-', 2
    $core = $splitPre[0]
    $pre = if ($splitPre.Count -gt 1) { $splitPre[1] } else { $null }

    if ([string]::IsNullOrWhiteSpace($core)) {
        throw "Version '$RawVersion' is empty after stripping prerelease metadata."
    }
    $parts = @($core.Split('.'))
    if ($parts.Count -lt 2 -or $parts.Count -gt 4) {
        throw "Version '$RawVersion' must have 2 to 4 numeric parts (e.g. 0.6.0 or 0.6.0.0)."
    }
    $nums = @()
    foreach ($p in $parts) {
        if ($p -notmatch '^\d+$') {
            throw "Version '$RawVersion' contains non-numeric part '$p'."
        }
        $n = [int]$p
        if ($n -lt 0 -or $n -gt 65535) {
            throw "Version '$RawVersion' part '$p' is outside the MSIX range 0..65535."
        }
        $nums += $n
    }

    if ($null -ne $pre) {
        if ($parts.Count -eq 4) {
            throw "Version '$RawVersion' cannot combine a 4-part version with prerelease label '-$pre'."
        }
        while ($nums.Count -lt 3) { $nums += 0 }
        # Map explicit prerelease labels into strictly ascending revision bands below GA (10000):
        # preview[.<N>]: 1..999, alpha[.<N>]: 1000..1999, beta[.<N>]: 2000..2999, rc[.<N>]: 3000..3999.
        $rev = if ($pre -match '^(?i)preview(?:\.?(\d+))?$') {
            $n = if ($Matches[1]) { [int]$Matches[1] } else { 0 }
            if ($n -gt 998) { throw "Prerelease number '$n' in '$RawVersion' must be <= 998." }
            1 + $n
        } elseif ($pre -match '^(?i)alpha(?:\.?(\d+))?$') {
            $n = if ($Matches[1]) { [int]$Matches[1] } else { 0 }
            if ($n -gt 999) { throw "Prerelease number '$n' in '$RawVersion' must be <= 999." }
            1000 + $n
        } elseif ($pre -match '^(?i)beta(?:\.?(\d+))?$') {
            $n = if ($Matches[1]) { [int]$Matches[1] } else { 0 }
            if ($n -gt 999) { throw "Prerelease number '$n' in '$RawVersion' must be <= 999." }
            2000 + $n
        } elseif ($pre -match '^(?i)rc(?:\.?(\d+))?$') {
            $n = if ($Matches[1]) { [int]$Matches[1] } else { 0 }
            if ($n -gt 999) { throw "Prerelease number '$n' in '$RawVersion' must be <= 999." }
            3000 + $n
        } else {
            throw "Unsupported prerelease label '-$pre' in '$RawVersion'. Supported prerelease formats are preview[.<N>], alpha[.<N>], beta[.<N>], and rc[.<N>]."
        }
        $nums += $rev
    } elseif ($nums.Count -lt 4) {
        while ($nums.Count -lt 3) { $nums += 0 }
        $nums += 10000
    }
    return ($nums -join '.')
}

function Get-PublisherDisplayName {
    param([Parameter(Mandatory)][string]$Subject)
    if ($Subject -match '(?:^|,\s*)CN\s*=\s*(?:"([^"]+)"|([^,]+))') {
        $cn = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
        if (-not [string]::IsNullOrWhiteSpace($cn)) {
            return $cn.Trim()
        }
    }
    return 'vmlab'
}

function Format-AppxManifest {
    param(
        [Parameter(Mandatory)][string]$TemplatePath,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string]$Arch,
        [Parameter(Mandatory)][string]$Publisher,
        [string]$PublisherDisplayName
    )
    if ([string]::IsNullOrWhiteSpace($Publisher)) {
        throw 'Publisher must be a non-empty X.500 subject name (for example CN=vmlab-dev).'
    }
    $msixVersion = ConvertTo-MsixVersion -RawVersion $Version
    $display = if ([string]::IsNullOrWhiteSpace($PublisherDisplayName)) {
        Get-PublisherDisplayName -Subject $Publisher
    } else {
        $PublisherDisplayName.Trim()
    }
    $escapedPublisher = [System.Security.SecurityElement]::Escape($Publisher.Trim())
    $escapedDisplay = [System.Security.SecurityElement]::Escape($display)

    $xml = [IO.File]::ReadAllText($TemplatePath)
    $xml = $xml.Replace('{{PUBLISHER}}', $escapedPublisher)
    $xml = $xml.Replace('{{PUBLISHER_DISPLAY_NAME}}', $escapedDisplay)
    $xml = $xml.Replace('{{VERSION}}', $msixVersion)
    $xml = $xml.Replace('{{ARCH}}', $Arch)

    if ($xml -match '\{\{[^}]+\}\}') {
        throw "Rendered AppxManifest.xml still contains unresolved placeholder '$($Matches[0])'."
    }
    # Validate XML well-formedness.
    [void][xml]$xml
    return $xml
}

function Find-MakeAppx {
    param([string]$ExplicitPath)
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (-not (Test-Path -LiteralPath $ExplicitPath)) {
            throw "makeappx.exe was not found at '$ExplicitPath'."
        }
        return (Resolve-Path -LiteralPath $ExplicitPath).Path
    }

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path -LiteralPath $kitsRoot) {
        $archOrder = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq [System.Runtime.InteropServices.Architecture]::Arm64) {
            @('arm64', 'x64')
        } else {
            @('x64', 'arm64')
        }
        $candidates = @(
            Get-ChildItem -LiteralPath $kitsRoot -Directory -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
                Sort-Object { [version]$_.Name } -Descending |
                ForEach-Object {
                    foreach ($a in $archOrder) {
                        $p = Join-Path $_.FullName "$a\makeappx.exe"
                        if (Test-Path -LiteralPath $p) { $p; break }
                    }
                }
        )
        if ($candidates.Count -gt 0) { return $candidates[0] }
    }

    $cmd = Get-Command makeappx.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    throw "makeappx.exe not found. Install the Windows 10/11 SDK (included with Visual Studio's Desktop development with C++ workload)."
}

function Get-RepoVersion {
    param([Parameter(Mandatory)][string]$RepoRoot)
    $programCs = Join-Path $RepoRoot 'src\Program.cs'
    $m = [regex]::Match([IO.File]::ReadAllText($programCs), 'const string Version = "([^"]+)"')
    if (-not $m.Success) { throw "Could not find Version constant in $programCs." }
    return $m.Groups[1].Value
}

function New-MsixPackage {
    param(
        [Parameter(Mandatory)][string]$MakeAppx,
        [Parameter(Mandatory)][string]$ExePath,
        [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string]$Arch,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$Publisher,
        [string]$PublisherDisplayName,
        [Parameter(Mandatory)][string]$TemplatePath,
        [Parameter(Mandatory)][string]$AssetsDir,
        [Parameter(Mandatory)][string]$StageDir,
        [Parameter(Mandatory)][string]$OutMsix
    )
    $StageDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($StageDir)
    $TemplatePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($TemplatePath)
    $OutMsix = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutMsix)
    if (Test-Path -LiteralPath $StageDir) { Remove-Item -LiteralPath $StageDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Join-Path $StageDir 'Assets') | Out-Null
    Copy-Item -LiteralPath $ExePath -Destination (Join-Path $StageDir 'vmlab.exe') -Force
    Copy-Item -Path (Join-Path $AssetsDir '*.png') -Destination (Join-Path $StageDir 'Assets') -Force

    $manifestXml = Format-AppxManifest -TemplatePath $TemplatePath -Version $Version -Arch $Arch -Publisher $Publisher -PublisherDisplayName $PublisherDisplayName
    [IO.File]::WriteAllText((Join-Path $StageDir 'AppxManifest.xml'), $manifestXml, [System.Text.UTF8Encoding]::new($false))

    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutMsix) | Out-Null
    $output = & $MakeAppx pack /d $StageDir /p $OutMsix /o 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "makeappx pack ($Arch) failed (exit $LASTEXITCODE):`n$($output -join "`n")"
    }
}

function New-MsixBundle {
    param(
        [Parameter(Mandatory)][string]$MakeAppx,
        [Parameter(Mandatory)][string]$PackagesDir,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$OutBundle
    )
    $PackagesDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PackagesDir)
    $OutBundle = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutBundle)
    $msixVersion = ConvertTo-MsixVersion -RawVersion $Version
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutBundle) | Out-Null
    $output = & $MakeAppx bundle /d $PackagesDir /p $OutBundle /bv $msixVersion /o 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "makeappx bundle failed (exit $LASTEXITCODE):`n$($output -join "`n")"
    }
}

function Invoke-MsixBuild {
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
    $templatePath = Join-Path $PSScriptRoot 'AppxManifest.xml'
    $assetsDir = Join-Path $PSScriptRoot 'Assets'

    $resolvedVersion = if ([string]::IsNullOrWhiteSpace($Version)) { Get-RepoVersion -RepoRoot $repoRoot } else { $Version }
    $resolvedOutDir = if ([string]::IsNullOrWhiteSpace($OutDir)) {
        Join-Path $repoRoot 'dist'
    } else {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
    }
    $resolvedWorkDir = if ([string]::IsNullOrWhiteSpace($WorkDir)) {
        Join-Path $repoRoot 'out\msix'
    } else {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WorkDir)
    }

    $inputs = [ordered]@{}
    if (-not [string]::IsNullOrWhiteSpace($X64Exe)) {
        if (-not (Test-Path -LiteralPath $X64Exe)) { throw "x64 executable not found at '$X64Exe'." }
        $inputs['x64'] = (Resolve-Path -LiteralPath $X64Exe).Path
    }
    if (-not [string]::IsNullOrWhiteSpace($Arm64Exe)) {
        if (-not (Test-Path -LiteralPath $Arm64Exe)) { throw "arm64 executable not found at '$Arm64Exe'." }
        $inputs['arm64'] = (Resolve-Path -LiteralPath $Arm64Exe).Path
    }
    if ($inputs.Count -eq 0) {
        $defaultX64 = Join-Path $repoRoot 'dist\vmlab-x64.exe'
        $defaultArm64 = Join-Path $repoRoot 'dist\vmlab-arm64.exe'
        if (Test-Path -LiteralPath $defaultX64) { $inputs['x64'] = $defaultX64 }
        if (Test-Path -LiteralPath $defaultArm64) { $inputs['arm64'] = $defaultArm64 }
    }
    if ($inputs.Count -eq 0) {
        throw 'No vmlab executable found. Build first with .\build.ps1 or pass -X64Exe / -Arm64Exe.'
    }
    if (-not $SingleArch -and $inputs.Count -lt 2) {
        throw 'Universal bundle requires both x64 and arm64 binaries. Pass both -X64Exe and -Arm64Exe, or pass -SingleArch to build a single-architecture .msix.'
    }

    $makeAppx = Find-MakeAppx -ExplicitPath $MakeAppxPath
    $packagesDir = Join-Path $resolvedWorkDir 'packages'
    if (Test-Path -LiteralPath $packagesDir) { Remove-Item -LiteralPath $packagesDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $packagesDir | Out-Null

    foreach ($arch in $inputs.Keys) {
        $stageDir = Join-Path $resolvedWorkDir "stage-$arch"
        $pkgPath = if ($SingleArch) {
            Join-Path $resolvedOutDir "vmlab-$arch.msix"
        } else {
            Join-Path $packagesDir "vmlab-$arch.msix"
        }
        New-MsixPackage `
            -MakeAppx $makeAppx `
            -ExePath $inputs[$arch] `
            -Arch $arch `
            -Version $resolvedVersion `
            -Publisher $Publisher `
            -PublisherDisplayName $PublisherDisplayName `
            -TemplatePath $templatePath `
            -AssetsDir $assetsDir `
            -StageDir $stageDir `
            -OutMsix $pkgPath
    }

    if ($SingleArch) {
        foreach ($arch in $inputs.Keys) {
            Write-Output (Join-Path $resolvedOutDir "vmlab-$arch.msix")
        }
    } else {
        $bundlePath = Join-Path $resolvedOutDir 'vmlab.msixbundle'
        New-MsixBundle -MakeAppx $makeAppx -PackagesDir $packagesDir -Version $resolvedVersion -OutBundle $bundlePath
        Write-Output $bundlePath
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Invoke-MsixBuild
}
