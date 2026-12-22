<#
.SYNOPSIS
Builds per-architecture vmlab WiX MSI installers (vmlab-x64.msi and/or vmlab-arm64.msi).

.DESCRIPTION
Packages built vmlab.exe, embedded scripts, and arch-matching vmlab-ui.exe into per-machine
Windows Installer (.msi) packages using the pinned local WiX .NET tool (.config\dotnet-tools.json).
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$Manufacturer = 'Nikola Metulev',
    [string]$X64Exe,
    [string]$Arm64Exe,
    [string]$X64UiExe,
    [string]$Arm64UiExe,
    [string]$OutDir,
    [string]$WorkDir,
    [switch]$SkipToolRestore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Maps SemVer (e.g. 0.8.0, 0.9.0-rc1, 1.0.0-beta2) to a valid MSI ProductVersion (max 255.255.65535).
# Windows Installer MajorUpgrade compares only the first 3 fields (major.minor.build):
# - GA M.m.P -> M.m.P (with P in 0..49999; 0.0.0 is rejected)
# - Prerelease on M.m.0 -> M.(m-1).<band> (or (M-1).255.<band> when m == 0 and M > 0) so every
#   prerelease compares strictly below its GA release and strictly above previous releases.
#   Bands in 50001..53999: preview 50001..50999, alpha 51000..51999, beta 52000..52999, rc 53000..53999.
# - Prereleases on M.m.P where P > 0 (or 0.0.0-*) are rejected because Windows Installer ignores the 4th
#   version field during MajorUpgrade and cannot strictly order them below M.m.P.
function ConvertTo-MsiVersion {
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
        throw "Version '$RawVersion' must have 2 to 4 numeric parts (e.g. 0.8.0)."
    }
    $nums = @()
    foreach ($p in $parts) {
        if ($p -notmatch '^\d+$') {
            throw "Version '$RawVersion' contains non-numeric part '$p'."
        }
        $nums += [int]$p
    }
    if ($nums[0] -lt 0 -or $nums[0] -gt 255) {
        throw "Version '$RawVersion' major part '$($nums[0])' is outside the MSI range 0..255."
    }
    if ($nums[1] -lt 0 -or $nums[1] -gt 255) {
        throw "Version '$RawVersion' minor part '$($nums[1])' is outside the MSI range 0..255."
    }
    if ($nums.Count -ge 3 -and ($nums[2] -lt 0 -or $nums[2] -gt 65535)) {
        throw "Version '$RawVersion' build part '$($nums[2])' is outside the MSI range 0..65535."
    }
    if ($nums.Count -eq 4 -and ($nums[3] -lt 0 -or $nums[3] -gt 65535)) {
        throw "Version '$RawVersion' revision part '$($nums[3])' is outside the MSI range 0..65535."
    }

    $patchOrZero = if ($nums.Count -ge 3) { $nums[2] } else { 0 }
    if ($nums[0] -eq 0 -and $nums[1] -eq 0 -and $patchOrZero -eq 0) {
        throw "Version '$RawVersion' cannot be 0.0.0."
    }

    if ($null -ne $pre) {
        if ($parts.Count -eq 4) {
            throw "Version '$RawVersion' cannot combine a 4-part version with prerelease label '-$pre'."
        }
        while ($nums.Count -lt 3) { $nums += 0 }
        $band = if ($pre -match '^(?i)preview(?:\.?(\d+))?$') {
            $n = if ($Matches[1]) { [int]$Matches[1] } else { 0 }
            if ($n -gt 998) { throw "Prerelease number '$n' in '$RawVersion' must be <= 998." }
            50001 + $n
        } elseif ($pre -match '^(?i)alpha(?:\.?(\d+))?$') {
            $n = if ($Matches[1]) { [int]$Matches[1] } else { 0 }
            if ($n -gt 999) { throw "Prerelease number '$n' in '$RawVersion' must be <= 999." }
            51000 + $n
        } elseif ($pre -match '^(?i)beta(?:\.?(\d+))?$') {
            $n = if ($Matches[1]) { [int]$Matches[1] } else { 0 }
            if ($n -gt 999) { throw "Prerelease number '$n' in '$RawVersion' must be <= 999." }
            52000 + $n
        } elseif ($pre -match '^(?i)rc(?:\.?(\d+))?$') {
            $n = if ($Matches[1]) { [int]$Matches[1] } else { 0 }
            if ($n -gt 999) { throw "Prerelease number '$n' in '$RawVersion' must be <= 999." }
            53000 + $n
        } else {
            throw "Unsupported prerelease label '-$pre' in '$RawVersion'. Supported prerelease formats are preview[.<N>], alpha[.<N>], beta[.<N>], and rc[.<N>]."
        }

        if ($nums[2] -ne 0) {
            throw "Prerelease version '$RawVersion' is not supported on non-zero patch versions because Windows Installer MajorUpgrade compares only major.minor.build. Use a x.y.0 prerelease (e.g. 0.9.0-rc1)."
        }
        if ($nums[1] -gt 0) {
            return "$($nums[0]).$($nums[1] - 1).$band"
        }
        return "$($nums[0] - 1).255.$band"
    }

    if ($nums.Count -eq 2) {
        return "$($nums[0]).$($nums[1]).0"
    }
    if ($nums[2] -gt 49999) {
        throw "Version '$RawVersion' build/patch part '$($nums[2])' must be <= 49999."
    }
    if ($nums.Count -eq 3) {
        return "$($nums[0]).$($nums[1]).$($nums[2])"
    }
    return ($nums -join '.')
}

function Get-RepoVersion {
    param([Parameter(Mandatory)][string]$RepoRoot)
    $programCs = Join-Path $RepoRoot 'src\Program.cs'
    $m = [regex]::Match([IO.File]::ReadAllText($programCs), 'const string Version = "([^"]+)"')
    if (-not $m.Success) { throw "Could not find Version constant in $programCs." }
    return $m.Groups[1].Value
}

function Restore-WixTool {
    param([Parameter(Mandatory)][string]$RepoRoot)
    Push-Location -LiteralPath $RepoRoot
    try {
        $out = & dotnet tool restore --verbosity quiet 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet tool restore failed (exit $LASTEXITCODE):`n$($out -join "`n")"
        }
    } finally {
        Pop-Location
    }
}

function New-MsiPackage {
    param(
        [Parameter(Mandatory)][string]$RepoRoot,
        [Parameter(Mandatory)][string]$WxsPath,
        [Parameter(Mandatory)][string]$ExePath,
        [string]$UiExePath,
        [Parameter(Mandatory)][string]$SourceScriptsDir,
        [Parameter(Mandatory)][ValidateSet('x64', 'arm64')][string]$Arch,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$Manufacturer,
        [Parameter(Mandatory)][string]$StageDir,
        [Parameter(Mandatory)][string]$OutMsi
    )
    if ([string]::IsNullOrWhiteSpace($Manufacturer)) {
        throw 'Manufacturer must be non-empty.'
    }
    $msiVersion = ConvertTo-MsiVersion -RawVersion $Version
    $StageDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($StageDir)
    $OutMsi = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutMsi)
    $WxsPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WxsPath)
    $SourceScriptsDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SourceScriptsDir)

    if (Test-Path -LiteralPath $StageDir) { Remove-Item -LiteralPath $StageDir -Recurse -Force }
    $stagedScriptsDir = Join-Path $StageDir 'scripts'
    New-Item -ItemType Directory -Force -Path $stagedScriptsDir | Out-Null

    $stagedExe = Join-Path $StageDir 'vmlab.exe'
    Copy-Item -LiteralPath $ExePath -Destination $stagedExe -Force
    Copy-Item -Path (Join-Path $SourceScriptsDir '*') -Destination $stagedScriptsDir -Force
    $stagedUiExe = ''
    if (-not [string]::IsNullOrWhiteSpace($UiExePath)) {
        if (-not (Test-Path -LiteralPath $UiExePath -PathType Leaf)) {
            throw "$Arch vmlab-ui executable not found at '$UiExePath'."
        }
        $stagedUiExe = Join-Path $stagedScriptsDir 'vmlab-ui.exe'
        Copy-Item -LiteralPath $UiExePath -Destination $stagedUiExe -Force
    }

    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutMsi) | Out-Null
    $wixIntermediate = Join-Path $StageDir 'wix-obj'
    New-Item -ItemType Directory -Force -Path $wixIntermediate | Out-Null

    Push-Location -LiteralPath $RepoRoot
    try {
        $wixArgs = @(
            'wix', 'build', $WxsPath,
            '-arch', $Arch,
            '-pdbType', 'none',
            '-intermediateFolder', $wixIntermediate,
            '-d', "ExePath=$stagedExe",
            '-d', "ScriptsDir=$stagedScriptsDir",
            '-d', "MsiVersion=$msiVersion",
            '-d', "Manufacturer=$($Manufacturer.Trim())",
            '-o', $OutMsi
        )
        if ($stagedUiExe) {
            $wixArgs += @('-d', "UiExePath=$stagedUiExe")
        }
        $output = & dotnet @wixArgs 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet wix build ($Arch) failed (exit $LASTEXITCODE):`n$($output -join "`n")"
        }
    } finally {
        Pop-Location
    }
}

function Invoke-MsiBuild {
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
    $wxsPath = Join-Path $PSScriptRoot 'vmlab.wxs'
    $sourceScriptsDir = Join-Path $repoRoot 'src\scripts'
    if (-not (Test-Path -LiteralPath $sourceScriptsDir -PathType Container)) {
        throw "Source scripts directory not found at '$sourceScriptsDir'."
    }

    $resolvedVersion = if ([string]::IsNullOrWhiteSpace($Version)) { Get-RepoVersion -RepoRoot $repoRoot } else { $Version }
    $resolvedOutDir = if ([string]::IsNullOrWhiteSpace($OutDir)) {
        Join-Path $repoRoot 'dist'
    } else {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
    }
    $resolvedWorkDir = if ([string]::IsNullOrWhiteSpace($WorkDir)) {
        Join-Path $repoRoot 'out\msi'
    } else {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WorkDir)
    }

    $inputs = [ordered]@{}
    $uiInputs = @{}
    if (-not [string]::IsNullOrWhiteSpace($X64Exe)) {
        if (-not (Test-Path -LiteralPath $X64Exe -PathType Leaf)) { throw "x64 executable not found at '$X64Exe'." }
        $inputs['x64'] = (Resolve-Path -LiteralPath $X64Exe).Path
        if (-not [string]::IsNullOrWhiteSpace($X64UiExe)) {
            if (-not (Test-Path -LiteralPath $X64UiExe -PathType Leaf)) { throw "x64 vmlab-ui executable not found at '$X64UiExe'." }
            $uiInputs['x64'] = (Resolve-Path -LiteralPath $X64UiExe).Path
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($Arm64Exe)) {
        if (-not (Test-Path -LiteralPath $Arm64Exe -PathType Leaf)) { throw "arm64 executable not found at '$Arm64Exe'." }
        $inputs['arm64'] = (Resolve-Path -LiteralPath $Arm64Exe).Path
        if (-not [string]::IsNullOrWhiteSpace($Arm64UiExe)) {
            if (-not (Test-Path -LiteralPath $Arm64UiExe -PathType Leaf)) { throw "arm64 vmlab-ui executable not found at '$Arm64UiExe'." }
            $uiInputs['arm64'] = (Resolve-Path -LiteralPath $Arm64UiExe).Path
        }
    }
    if ($inputs.Count -eq 0) {
        $defaultX64 = Join-Path $repoRoot 'out\x64\vmlab.exe'
        $defaultArm64 = Join-Path $repoRoot 'out\arm64\vmlab.exe'
        if (Test-Path -LiteralPath $defaultX64 -PathType Leaf) { $inputs['x64'] = $defaultX64 }
        if (Test-Path -LiteralPath $defaultArm64 -PathType Leaf) { $inputs['arm64'] = $defaultArm64 }
    }
    if ($inputs.Count -eq 0) {
        throw 'No vmlab executable found. Build first with .\build.ps1 or pass -X64Exe / -Arm64Exe.'
    }
    foreach ($arch in @($inputs.Keys)) {
        if (-not $uiInputs.ContainsKey($arch)) {
            $defaultUi = Join-Path $repoRoot "out\ui-$arch\vmlab-ui.exe"
            if (Test-Path -LiteralPath $defaultUi -PathType Leaf) {
                $uiInputs[$arch] = $defaultUi
            }
        }
    }

    if (-not $SkipToolRestore) {
        Restore-WixTool -RepoRoot $repoRoot
    }

    foreach ($arch in $inputs.Keys) {
        $stageDir = Join-Path $resolvedWorkDir "stage-$arch"
        $msiPath = Join-Path $resolvedOutDir "vmlab-$arch.msi"
        New-MsiPackage `
            -RepoRoot $repoRoot `
            -WxsPath $wxsPath `
            -ExePath $inputs[$arch] `
            -UiExePath $(if ($uiInputs.ContainsKey($arch)) { $uiInputs[$arch] } else { '' }) `
            -SourceScriptsDir $sourceScriptsDir `
            -Arch $arch `
            -Version $resolvedVersion `
            -Manufacturer $Manufacturer `
            -StageDir $stageDir `
            -OutMsi $msiPath
        Write-Output $msiPath
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Invoke-MsiBuild
}
