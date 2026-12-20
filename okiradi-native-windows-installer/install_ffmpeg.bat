@echo off
chcp 65001 > nul
title FFmpeg インストール (winget)

echo Windows 標準の winget を使用して FFmpeg (ffmpeg.exe / ffplay.exe) をインストールします...
winget install --id Gyan.FFmpeg -e --accept-source-agreements --accept-package-agreements
echo.
echo 完了しました。OkiradiStudio を再起動してください。
pause
