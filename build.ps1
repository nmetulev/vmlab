# Builds the release binaries into .\dist: vmlab-x64.exe and vmlab-arm64.exe (single file, no .NET install needed).
$ErrorActionPreference = 'Stop'
Remove-Item "$PSScriptRoot\dist" -Recurse -Force -ErrorAction SilentlyContinue
foreach ($arch in 'x64', 'arm64') {
  dotnet publish "$PSScriptRoot\src\vmlab.csproj" -c Release -r "win-$arch" --self-contained -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o "$PSScriptRoot\out\$arch" -nologo -v q
  New-Item -ItemType Directory -Force "$PSScriptRoot\dist" | Out-Null
  Copy-Item "$PSScriptRoot\out\$arch\vmlab.exe" "$PSScriptRoot\dist\vmlab-$arch.exe"
}
Get-ChildItem "$PSScriptRoot\dist" | ForEach-Object { '{0}  {1:N0} MB' -f $_.Name, ($_.Length / 1MB) }
