# Builds the release artifacts into .\dist: vmlab-x64.exe, vmlab-arm64.exe (Native AOT: one small exe, no .NET install
# needed; each carries vmlab-ui.exe for 'vmlab ui', built first for the same CPU), vmlab-x64.msix and vmlab-arm64.msix
# (per-architecture MSIX installers with AppExecutionAlias), and SHA256SUMS.txt with their hashes.
# Needs the .NET 10 SDK and Visual Studio's "Desktop development with C++" with the x64 and ARM64 build tools (and
# Windows SDK makeappx.exe for the Msix step).
# -Step runs one part, so the release workflow can sign vmlab-ui.exe before it's embedded, vmlab.exe before packaging,
# and both .msix packages before hashing:
# Ui (out\ui-<arch>\vmlab-ui.exe), App (dist\vmlab-<arch>.exe), Msix (dist\vmlab-<arch>.msix), Sums (dist\SHA256SUMS.txt).
param(
  [ValidateSet('All', 'Ui', 'App', 'Msix', 'Sums')] [string]$Step = 'All',
  [string]$Publisher = 'CN=vmlab-dev',
  [string]$Version
)
$ErrorActionPreference = 'Stop'
if ($Step -in 'All', 'App') { Remove-Item "$PSScriptRoot\dist" -Recurse -Force -ErrorAction SilentlyContinue }
foreach ($arch in 'x64', 'arm64') {
  if ($Step -in 'All', 'Ui') {
    dotnet publish "$PSScriptRoot\ui\vmlab-ui.csproj" -c Release -r "win-$arch" -p:DebugType=none -o "$PSScriptRoot\out\ui-$arch" -nologo -v q
    if ($LASTEXITCODE) { throw "Building vmlab-ui for $arch failed. Native AOT needs Visual Studio's C++ build tools for ${arch}: https://aka.ms/nativeaot-prerequisites" }
  }
  if ($Step -in 'All', 'App') {
    dotnet publish "$PSScriptRoot\src\vmlab.csproj" -c Release -r "win-$arch" -p:DebugType=none -p:VmlabUi="$PSScriptRoot\out\ui-$arch\vmlab-ui.exe" -o "$PSScriptRoot\out\$arch" -nologo -v q
    if ($LASTEXITCODE) { throw "Building $arch failed. Native AOT needs Visual Studio's C++ build tools for ${arch}: https://aka.ms/nativeaot-prerequisites" }
    New-Item -ItemType Directory -Force "$PSScriptRoot\dist" | Out-Null
    Copy-Item "$PSScriptRoot\out\$arch\vmlab.exe" "$PSScriptRoot\dist\vmlab-$arch.exe"
  }
}
if ($Step -in 'All', 'Msix') {
  $msixArgs = @{
    Publisher = $Publisher
    X64Exe = "$PSScriptRoot\dist\vmlab-x64.exe"
    Arm64Exe = "$PSScriptRoot\dist\vmlab-arm64.exe"
  }
  if (-not [string]::IsNullOrWhiteSpace($Version)) { $msixArgs['Version'] = $Version }
  & "$PSScriptRoot\packaging\msix\Build-Msix.ps1" @msixArgs
}
if ($Step -in 'All', 'Sums') {
  $artifacts = Get-ChildItem "$PSScriptRoot\dist" -File | Where-Object { $_.Extension -in '.exe', '.msix' } | Sort-Object Name
  $artifacts | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name } | Set-Content "$PSScriptRoot\dist\SHA256SUMS.txt" -Encoding ascii
  $artifacts | ForEach-Object { '{0}  {1:N0} MB' -f $_.Name, ($_.Length / 1MB) }
  Get-Content "$PSScriptRoot\dist\SHA256SUMS.txt"
}
