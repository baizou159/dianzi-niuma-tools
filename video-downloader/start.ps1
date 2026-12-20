$ErrorActionPreference = 'Stop'
$Host.UI.RawUI.WindowTitle = 'Video Downloader'

$bili = Join-Path $PSScriptRoot 'bilibili\download.ps1'
$gen  = Join-Path $PSScriptRoot 'generic\download.ps1'

while ($true) {
    Clear-Host
    Write-Host ''
    Write-Host '  ================================================' -ForegroundColor Cyan
    Write-Host '    Video Downloader' -ForegroundColor Cyan
    Write-Host '  ================================================' -ForegroundColor Cyan
    Write-Host ''
    Write-Host '      [1]  Bilibili        (BBDown)'
    Write-Host '      [2]  Other sites     (yt-dlp)'
    Write-Host '      [3]  Exit'
    Write-Host ''
    Write-Host '  Copy a video URL or share text, it downloads automatically.' -ForegroundColor DarkGray
    Write-Host '  Ctrl+C stops the current session.' -ForegroundColor DarkGray
    Write-Host ''

    $k = Read-Host '  Select 1-3'
    switch ($k.Trim()) {
        '1' {
            if (-not (Test-Path $bili)) { Write-Host "Missing: $bili" -ForegroundColor Red; Start-Sleep 2; break }
            Start-Process powershell -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-NoExit','-File', $bili) -Wait
        }
        '2' {
            if (-not (Test-Path $gen)) { Write-Host "Missing: $gen" -ForegroundColor Red; Start-Sleep 2; break }
            Start-Process powershell -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-NoExit','-File', $gen) -Wait
        }
        '3' { return }
        default { }
    }
}
