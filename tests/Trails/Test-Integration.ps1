# Run after building APIShared and APIShared.Content locally.
[CmdletBinding()]
param(
    [string]$GameDir = $env:SHCDE_GAME_DIR,
    [string]$MSBuild = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$api = Join-Path $root 'BepInEx\plugins\APIShared_Serp'
if (-not $GameDir) { throw 'Pass -GameDir or set SHCDE_GAME_DIR.' }
$extender = $env:SHCDESE_EXTENDER_DIR
if (-not $extender) { $extender = Join-Path $GameDir 'BepInEx\plugins\000shcdese' }
& (Join-Path $PSScriptRoot 'Test-RuntimePreflight.ps1') -GameDir $GameDir
& dotnet run --project (Join-Path $PSScriptRoot 'ExtendedData.Tests') -c Release "-p:GameDir=$GameDir" "-p:ExtenderDir=$extender" "-p:ApiSharedDir=$api" -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw "Trail regression tests failed ($LASTEXITCODE)." }
foreach ($name in 'ExtendedData.Upload.Tests','ExtendedData.JsonUpload.Tests') {
    $dir = Join-Path $PSScriptRoot $name
    $project = Join-Path $dir ((Split-Path $dir -Leaf) + '.csproj')
    & $MSBuild $project /nologo /v:q /p:Configuration=Debug /p:OutputPath=bin/Debug "-p:GameDir=$GameDir" "-p:ApiSharedDir=$api"
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $name ($LASTEXITCODE)." }
    & (Join-Path $dir "bin\Debug\$name.exe")
    if ($LASTEXITCODE -ne 0) { throw "Tests failed for $name ($LASTEXITCODE)." }
}
