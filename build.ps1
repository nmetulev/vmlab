# Builds the release binaries into .\dist: vmlab-x64.exe and vmlab-arm64.exe (Native AOT: one small exe, no .NET install needed;
# each carries vmlab-ui.exe for 'vmlab ui', built first for the same CPU),
# and SHA256SUMS.txt with their hashes, for the release notes and for users to check their download.
# Needs the .NET 10 SDK and Visual Studio's "Desktop development with C++" with the x64 and ARM64 build tools.
$ErrorActionPreference = 'Stop'
Remove-Item "$PSScriptRoot\dist" -Recurse -Force -ErrorAction SilentlyContinue
foreach ($arch in 'x64', 'arm64') {
  dotnet publish "$PSScriptRoot\ui\vmlab-ui.csproj" -c Release -r "win-$arch" -p:DebugType=none -o "$PSScriptRoot\out\ui-$arch" -nologo -v q
  if ($LASTEXITCODE) { throw "Building vmlab-ui for $arch failed. Native AOT needs Visual Studio's C++ build tools for ${arch}: https://aka.ms/nativeaot-prerequisites" }
  dotnet publish "$PSScriptRoot\src\vmlab.csproj" -c Release -r "win-$arch" -p:DebugType=none -p:VmlabUi="$PSScriptRoot\out\ui-$arch\vmlab-ui.exe" -o "$PSScriptRoot\out\$arch" -nologo -v q
  if ($LASTEXITCODE) { throw "Building $arch failed. Native AOT needs Visual Studio's C++ build tools for ${arch}: https://aka.ms/nativeaot-prerequisites" }
  New-Item -ItemType Directory -Force "$PSScriptRoot\dist" | Out-Null
  Copy-Item "$PSScriptRoot\out\$arch\vmlab.exe" "$PSScriptRoot\dist\vmlab-$arch.exe"
}
$exes = Get-ChildItem "$PSScriptRoot\dist\*.exe"
$exes | ForEach-Object { '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name } | Set-Content "$PSScriptRoot\dist\SHA256SUMS.txt" -Encoding ascii
$exes | ForEach-Object { '{0}  {1:N0} MB' -f $_.Name, ($_.Length / 1MB) }
Get-Content "$PSScriptRoot\dist\SHA256SUMS.txt"
