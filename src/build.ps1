param([switch]$Test, [string]$OutDir, [ValidateSet('anycpu','x86')] [string]$Platform = 'anycpu')
$ErrorActionPreference = 'Stop'
if (-not $OutDir) { $OutDir = Join-Path $PSScriptRoot '..\dist' }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$fx = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path "$fx\csc.exe")) { $fx = Join-Path $env:windir 'Microsoft.NET\Framework\v4.0.30319' }
$runtime = Get-ChildItem "$env:windir\Microsoft.NET\assembly\GAC_MSIL\System.Runtime" -Recurse -Filter System.Runtime.dll | Select-Object -First 1
$kitRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\UnionMetadata'
$winmd = Get-ChildItem $kitRoot -Directory | Where-Object { $_.Name -match '^10\.' } | Sort-Object { [version]$_.Name } -Descending | ForEach-Object { Join-Path $_.FullName 'Windows.winmd' } | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $winmd -or -not $runtime) { throw 'Install the Windows 10/11 SDK and .NET Framework 4.x on the build computer.' }
$output = Join-Path (Resolve-Path $OutDir) 'LanPrint.exe'
$references = @('System.Web.Extensions.dll','System.Drawing.dll','System.IO.Compression.dll',"$fx\System.Runtime.WindowsRuntime.dll","$fx\System.Runtime.InteropServices.WindowsRuntime.dll",$runtime.FullName,$winmd) | ForEach-Object { "/reference:$_" }
$files = 'App.cs','Store.cs','Printing.cs','Ipp.cs','Office.cs','Access.cs','TextPrinting.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
$assets = 'index.html','app.css','app.js','qr.js' | ForEach-Object { "/resource:$(Join-Path $PSScriptRoot $_),$_" }
$flags = @()
if ($Test) { $flags += '/define:TEST' }
& "$fx\csc.exe" /nologo /optimize+ /codepage:65001 "/platform:$Platform" /target:exe "/out:$output" $flags $references $files $assets
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
if (-not $Test) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\deploy\Start-LAN.cmd') -Destination $OutDir
}
