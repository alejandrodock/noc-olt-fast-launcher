$ErrorActionPreference = "Stop"
$baseDir = Split-Path -Parent $PSScriptRoot
$binDir  = Join-Path $baseDir "bin"
New-Item -ItemType Directory -Force -Path $binDir | Out-Null

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe (.NET Framework 4.x x64) not found at $csc"
}

$outCli = Join-Path $binDir "olt-connect.exe"
$srcCli = Join-Path $baseDir "src\OltConnect.cs"
Write-Host "Compiling $outCli ..." -ForegroundColor Cyan
& $csc /nologo /optimize+ /platform:x64 /target:exe "/out:$outCli" `
    /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Windows.Forms.dll `
    "$srcCli"
if ($LASTEXITCODE -ne 0) { throw "Failed compiling OltConnect.cs" }

$outGui = Join-Path $binDir "NOC_OLT_Panel.exe"
$srcGui = Join-Path $baseDir "src\NocPanel.cs"
Write-Host "Compiling $outGui ..." -ForegroundColor Cyan
& $csc /nologo /optimize+ /platform:x64 /target:winexe "/out:$outGui" `
    /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    "$srcGui"
if ($LASTEXITCODE -ne 0) { throw "Failed compiling NocPanel.cs" }

Write-Host "[OK] Build complete -> $binDir" -ForegroundColor Green
