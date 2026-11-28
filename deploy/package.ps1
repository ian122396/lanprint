param(
    [Parameter(Mandatory)]
    [ValidatePattern('^v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$')]
    [string]$Version,
    [string]$OutDir
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$OutDir) { $OutDir = Join-Path $root 'build\releases' }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$OutDir = (Resolve-Path -LiteralPath $OutDir).ProviderPath
$portable = Join-Path (Join-Path $root 'build\release-stage') $Version
& (Join-Path $root 'src\build.ps1') -OutDir $portable

$files = @(
    (Join-Path $portable 'LanPrint.exe'),
    (Join-Path $portable 'Start-LAN.cmd'),
    (Join-Path $PSScriptRoot 'README-zh-CN.md')
)
$name = "LanPrint-Windows-$Version.zip"
$zip = Join-Path $OutDir $name
Compress-Archive -LiteralPath $files -DestinationPath $zip -Force
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$zip.sha256" -Value "$hash  $name" -Encoding Ascii
Write-Output $zip
Write-Output "$zip.sha256"
