# Builds dist\OvergainSetup.exe: the app as one self-contained file that installs itself
# (see Installer.cs). Needs the plugin and the engine helper to be built already
# (plugin\build.bat, engine-setup\build.bat) - their outputs are picked up from the normal build.
# Also writes dist\latest.json, the update manifest for this release (see update-server\README.md).
# -Repo <owner>/<name>: the GitHub repository whose release will carry OvergainSetup.exe.
param([string]$Repo = 'ca-dev03/Overgain')
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

dotnet build src\Overgain.csproj -c Release -nologo -v q
if ($LASTEXITCODE) { throw 'build failed' }

# Everything the app needs next to its exe, apart from .NET code and native libraries (those go into the single file).
$bin = 'bin\Release\net10.0-windows'
$stage = 'src\obj\payload'
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory $stage | Out-Null
Copy-Item "$bin\ui" "$stage\ui" -Recurse
Copy-Item "$bin\engine" "$stage\engine" -Recurse
Copy-Item "$bin\OvergainDyn.dll" $stage
$zip = 'src\obj\payload.zip'  # embedded by src\Overgain.csproj (Dist)
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path "$stage\*" -DestinationPath $zip -CompressionLevel Optimal

dotnet publish src\Overgain.csproj -c Release -r win-x64 -p:Dist=true -o dist\publish -nologo -v q
if ($LASTEXITCODE) { throw 'publish failed' }
Copy-Item dist\publish\Overgain.exe dist\OvergainSetup.exe -Force
Get-Item dist\OvergainSetup.exe | ForEach-Object { '{0}  {1:N1} MB' -f $_.FullName, ($_.Length / 1MB) }

$version = ([xml](Get-Content src\Overgain.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
[ordered]@{
    version = $version
    url     = "https://github.com/$Repo/releases/download/v$version/OvergainSetup.exe"
    sha256  = (Get-FileHash dist\OvergainSetup.exe -Algorithm SHA256).Hash.ToLowerInvariant()
} | ConvertTo-Json -Compress | Set-Content dist\latest.json -Encoding utf8NoBOM
Get-Content dist\latest.json
