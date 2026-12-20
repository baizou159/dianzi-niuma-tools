# ============================================
#  Universal Video Downloader - Auto Mode
#  Copy any video URL or share text, auto downloads. Loop.
#  Press Ctrl+C to exit.
# ============================================

$YTDLP = Join-Path $PSScriptRoot "yt-dlp.exe"
$WORK_DIR = Join-Path $PSScriptRoot "downloads"
if (-not (Test-Path $WORK_DIR)) { New-Item -ItemType Directory -Path $WORK_DIR -Force | Out-Null }
$lastUrl = ""

# Copy Chrome cookies to temp file (bypasses Chrome lock)
$chromeCookies = "$env:LOCALAPPDATA\Google\Chrome\User Data\Default\Network\Cookies"
$tempCookies = "$env:TEMP\yt_dlp_cookies.sqlite"
if (Test-Path $chromeCookies) {
    Copy-Item $chromeCookies $tempCookies -Force
    Write-Host "[info] Chrome cookies loaded" -ForegroundColor DarkGray
}

Write-Host ""
Write-Host "============================================" -ForegroundColor Cyan
Write-Host "  Universal Downloader - Auto Mode" -ForegroundColor Cyan
Write-Host "  Copy any video URL or share text, it auto-downloads" -ForegroundColor Cyan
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

    # Extract URL from clipboard text (handles share text with descriptions)
    $url = ""
    if ($raw -match 'https?://[^\s<>""]+') {
        $url = $Matches[0]
        $url = $url.TrimEnd('}', ')', ']', ',', '.', "'", '`')
    }

    if ($url -ne "" -and $url -ne $lastUrl) {
        # Skip Bilibili (use BBDown for that)
        if ($url -match 'bilibili\.com' -or $url -match '(BV\w{10})') {
            Start-Sleep -Milliseconds 800
            continue
        }
        $lastUrl = $url
        Write-Host "[download] $url" -ForegroundColor Yellow
        Write-Host ""

        # Refresh cookies from Chrome before each download
        if (Test-Path $chromeCookies) {
            Copy-Item $chromeCookies $tempCookies -Force
        }

        & $YTDLP $url -f "best[ext=mp4]/best" -o "$WORK_DIR\%(title)s.%(ext)s" --ffmpeg-location "$PSScriptRoot\ffmpeg.exe" --no-playlist --cookies-from-browser "chrome:Default"
        Write-Host ""
        Write-Host "[done] Waiting for next URL..." -ForegroundColor Green
        Write-Host ""
    }
    Start-Sleep -Milliseconds 800
}