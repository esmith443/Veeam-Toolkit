<#
    Builds VeeamToolkit.exe as a single self-contained file and zips it for release.
    Output: .\dist\VeeamToolkit.exe  +  .\dist\VeeamToolkit-v<version>-<rid>.zip

    Requires the .NET SDK (8 or newer) on the build machine only.
    The resulting exe needs no runtime on the target server.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$OutputDir = (Join-Path $PSScriptRoot 'dist'),
    [ValidateSet('win-x64', 'win-x86', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    [switch]$NoZip
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src\VeeamToolkit.csproj'
if (-not (Test-Path $project)) { throw "Project not found: $project" }

Write-Host "Publishing $Runtime -> $OutputDir" -ForegroundColor Cyan
dotnet publish $project -c $Configuration -r $Runtime -o $OutputDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$exe = Join-Path $OutputDir 'VeeamToolkit.exe'
if (-not (Test-Path $exe)) { throw "Expected exe not produced: $exe" }

$item = Get-Item $exe
$version = $item.VersionInfo.FileVersion
Write-Host ("Built VeeamToolkit.exe  v{0}  {1:N1} MB" -f $version, ($item.Length / 1MB)) -ForegroundColor Green

if (-not $NoZip) {
    $short = ($version -split '\.')[0..2] -join '.'
    $zip = Join-Path $OutputDir "VeeamToolkit-v$short-$Runtime.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path $exe -DestinationPath $zip -CompressionLevel Optimal
    Write-Host ("Packaged {0}  {1:N1} MB" -f (Split-Path $zip -Leaf), ((Get-Item $zip).Length / 1MB)) -ForegroundColor Green
}

Write-Host "Run it elevated on the Veeam server - it prompts for UAC automatically." -ForegroundColor Gray
