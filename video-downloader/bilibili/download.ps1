# ============================================
#  Bilibili Video Downloader (Auto mode)
#  Copy BV/Bilibili URL or share text, auto downloads. Loop.
#  Press Ctrl+C to exit.
# ============================================

$BBDOWN = Join-Path $PSScriptRoot "BBDown.exe"
$WORK_DIR = Join-Path $PSScriptRoot "downloads"
if (-not (Test-Path $WORK_DIR)) { New-Item -ItemType Directory -Path $WORK_DIR -Force | Out-Null }
$lastUrl = ""

Write-Host ""
Write-Host "============================================" -ForegroundColor Cyan
Write-Host "  Bilibili Downloader - Auto Mode" -ForegroundColor Cyan
Write-Host "  Just copy a Bilibili URL or share text, it auto-downloads" -ForegroundColor Cyan
Write-Host "  Press Ctrl+C to exit" -ForegroundColor Cyan
Write-Host "============================================" -ForegroundColor Cyan
Write-Host ""

while ($true) {
    try {
        $raw = Get-Clipboard -Raw
    } catch {
        $raw = ""
    }
    if ($null -eq $raw) { $raw = "" }

    # Extract URL from clipboard text
    $url = ""
    if ($raw -match 'https?://[^\s<>""]+') {
        $url = $Matches[0]
        $url = $url.TrimEnd('}', ')', ']', ',', '.', "'", '`')
    }

    $isBili = $false
    $cleanUrl = ""
    if ($url -match '(BV\w+)') {
        $cleanUrl = "https://www.bilibili.com/video/$($Matches[1])"
        $isBili = $true
    } elseif ($url -match 'bilibili\.com') {
        $cleanUrl = $url
        $isBili = $true
    }

    if ($isBili -and $cleanUrl -ne $lastUrl) {
        $lastUrl = $cleanUrl
        Write-Host "[download] $cleanUrl" -ForegroundColor Yellow
        Write-Host ""
        & $BBDOWN $cleanUrl --work-dir $WORK_DIR --skip-cover -F "<videoTitle>"
        Write-Host ""
        Write-Host "[done] Waiting for next URL..." -ForegroundColor Green
        Write-Host ""
    }
    Start-Sleep -Milliseconds 800
}