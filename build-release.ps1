param(
    [string]$Version = "1.0.0",
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"

$stageDir = Join-Path $PSScriptRoot "release\HS2_ModVault_v$Version"
$zipPath  = Join-Path $PSScriptRoot "release\HS2_ModVault_v$Version.zip"

if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
if (Test-Path $zipPath)  { Remove-Item $zipPath -Force }
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

$scFlag = if ($SelfContained) { "true" } else { "false" }

Write-Host "Publishing HS2ModVault GUI (SelfContained=$scFlag)..." -ForegroundColor Cyan
dotnet publish src\HS2ModVault.Gui\HS2ModVault.Gui.csproj `
    -c Release -r win-x64 --self-contained $scFlag `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { throw "GUI publish failed." }

Write-Host "Publishing HS2ModVault CLI (SelfContained=$scFlag)..." -ForegroundColor Cyan
dotnet publish src\HS2ModVault.Cli\HS2ModVault.Cli.csproj `
    -c Release -r win-x64 --self-contained $scFlag `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { throw "CLI publish failed." }

foreach ($doc in @("README.md", "LICENSE")) {
    if (Test-Path $doc) { Copy-Item $doc -Destination $stageDir }
}

Compress-Archive -Path "$stageDir\*" -DestinationPath $zipPath -CompressionLevel Optimal
Write-Host "`nRelease archive ready: $zipPath" -ForegroundColor Green
