$ErrorActionPreference = "Stop"
$baseDir  = Split-Path -Parent $PSScriptRoot
$exePath  = Join-Path $baseDir "bin\olt-connect.exe"
$jsonPath = Join-Path $baseDir "config\olts.json"

if (-not (Test-Path $jsonPath)) {
    Write-Host "config\olts.json not found. Copy config\olts.example.json to config\olts.json first." -ForegroundColor Yellow
    exit 1
}

$olts = Get-Content -Path $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json

Write-Host "=== EDIT OLT CREDENTIALS / PROTOCOL (Windows DPAPI) ===" -ForegroundColor Cyan
foreach ($o in $olts) {
    Write-Host ("  {0:00}  {1,-28} ({2,-15}) [{3,-6}] user={4}" -f $o.Id, $o.Name, $o.Host, $o.Protocol, $o.User)
}
Write-Host ""
$idStr = Read-Host "OLT ID to edit (1-$($olts.Count), or press Enter to exit)"
if ([string]::IsNullOrWhiteSpace($idStr)) { exit 0 }
$target = $olts | Where-Object { $_.Id -eq [int]$idStr } | Select-Object -First 1
if (-not $target) { Write-Host "OLT not found." -ForegroundColor Red; exit 1 }

Write-Host "`nEditing: $($target.Name) ($($target.Host))" -ForegroundColor Yellow
$newUser = Read-Host "Username (Enter to keep '$($target.User)')"
if (-not [string]::IsNullOrWhiteSpace($newUser)) { $target.User = $newUser.Trim() }

$secPass = Read-Host "Password (Enter to keep current)" -AsSecureString
$bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secPass)
$plainPass = [Runtime.InteropServices.Marshal]::PtrToStringAuto($bstr)
[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
if (-not [string]::IsNullOrEmpty($plainPass)) {
    $target.ProtectedPass = (& $exePath encrypt $plainPass | Select-Object -First 1).Trim()
}

$newProto = Read-Host "Protocol SSH / TELNET / AUTO / WEB (Enter to keep '$($target.Protocol)')"
if (-not [string]::IsNullOrWhiteSpace($newProto)) {
    $target.Protocol = $newProto.Trim().ToUpper()
    if ($target.Protocol -eq "SSH") { $target.Port = 22 }
    elseif ($target.Protocol -eq "TELNET") { $target.Port = 23 }
}

$olts | ConvertTo-Json -Depth 4 | Set-Content -Path $jsonPath -Encoding UTF8
Write-Host "`n[OK] Credentials encrypted via Windows DPAPI and saved to $jsonPath" -ForegroundColor Green
