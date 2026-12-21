# Builds the release artifacts into .\dist: vmlab-x64.msi, vmlab-arm64.msi (per-machine WiX MSI installers containing
# Native AOT vmlab.exe, scripts, and arch-matching vmlab-ui.exe), and SHA256SUMS.txt with their hashes.
# Needs the .NET 10 SDK and Visual Studio's "Desktop development with C++" with the x64 and ARM64 build tools.
# -Step runs one part, so the release workflow can sign vmlab-ui.exe before it's embedded, vmlab.exe before packing,
# and both .msi installers before hashing:
# Ui (out\ui-<arch>\vmlab-ui.exe), App (out\<arch>\vmlab.exe), Msi (dist\vmlab-<arch>.msi), Sums (dist\SHA256SUMS.txt).
param(
  [ValidateSet('All', 'Ui', 'App', 'Msi', 'Sums')] [string]$Step = 'All',
  [string]$Manufacturer = 'Nikola Metulev',
  [string]$Version
)
$ErrorActionPreference = 'Stop'
if ($Step -in 'All', 'Msi') { Remove-Item "$PSScriptRoot\dist" -Recurse -Force -ErrorAction SilentlyContinue }
foreach ($arch in 'x64', 'arm64') {
  if ($Step -in 'All', 'Ui') {
    dotnet publish "$PSScriptRoot\ui\vmlab-ui.csproj" -c Release -r "win-$arch" -p:DebugType=none -o "$PSScriptRoot\out\ui-$arch" -nologo -v q
    if ($LASTEXITCODE) { throw "Building vmlab-ui for $arch failed. Native AOT needs Visual Studio's C++ build tools for ${arch}: https://aka.ms/nativeaot-prerequisites" }
  }
  if ($Step -in 'All', 'App') {
    dotnet publish "$PSScriptRoot\src\vmlab.csproj" -c Release -r "win-$arch" -p:DebugType=none -p:VmlabUi="$PSScriptRoot\out\ui-$arch\vmlab-ui.exe" -o "$PSScriptRoot\out\$arch" -nologo -v q
    if ($LASTEXITCODE) { throw "Building $arch failed. Native AOT needs Visual Studio's C++ build tools for ${arch}: https://aka.ms/nativeaot-prerequisites" }
  }
}
if ($Step -in 'All', 'Msi') {
  $msiArgs = @{
    Manufacturer = $Manufacturer
    X64Exe = "$PSScriptRoot\out\x64\vmlab.exe"
    Arm64Exe = "$PSScriptRoot\out\arm64\vmlab.exe"
    X64UiExe = "$PSScriptRoot\out\ui-x64\vmlab-ui.exe"
    Arm64UiExe = "$PSScriptRoot\out\ui-arm64\vmlab-ui.exe"
  }
  if (-not [string]::IsNullOrWhiteSpace($Version)) { $msiArgs['Version'] = $Version }
  & "$PSScriptRoot\packaging\msi\Build-Msi.ps1" @msiArgs
}
if ($Step -in 'All', 'Sums') {
  $artifacts = Get-ChildItem "$PSScriptRoot\dist" -File | Where-Object { $_.Extension -eq '.msi' } | Sort-Object Name
  $artifacts | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name } | Set-Content "$PSScriptRoot\dist\SHA256SUMS.txt" -Encoding ascii
  $artifacts | ForEach-Object { '{0}  {1:N0} MB' -f $_.Name, ($_.Length / 1MB) }
  Get-Content "$PSScriptRoot\dist\SHA256SUMS.txt"
}
