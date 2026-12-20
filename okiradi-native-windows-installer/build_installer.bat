@echo off
chcp 65001 > nul
title オキラジ録音スタジオ (.exe インストーラー作成・Python / Node.js 不要)

set "CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  set "CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
)
if not exist "%CSC%" (
  echo [エラー] Windows 標準の .NET Framework コンパイラ (csc.exe) が見つかりませんでした。
  pause
  exit /b 1
)

if not exist "%~dp0build" mkdir "%~dp0build"
if not exist "%~dp0dist" mkdir "%~dp0dist"

echo [1/3] ネイティブ Windows アプリ (OkiradiStudio.exe) をコンパイルしています...
"%CSC%" /nologo /target:winexe /utf8output ^
  /out:"%~dp0build\OkiradiStudio.exe" ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Xml.dll ^
  /reference:System.Web.Extensions.dll ^
  "%~dp0OkiradiStudio.cs"

if errorlevel 1 (
  echo [エラー] コンパイルに失敗しました。
  pause
  exit /b 1
)

echo [2/3] FFmpeg ファイルの確認...
if exist "%~dp0ffmpeg.exe" copy /y "%~dp0ffmpeg.exe" "%~dp0build\ffmpeg.exe" > nul
if exist "%~dp0ffplay.exe" copy /y "%~dp0ffplay.exe" "%~dp0build\ffplay.exe" > nul

echo [3/3] インストーラー (.exe) を作成しています...
set "ISCC="
if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"

if defined ISCC (
  "%ISCC%" "%~dp0installer.iss"
  if errorlevel 1 (
    echo [エラー] Inno Setup のビルドに失敗しました。
    pause
    exit /b 1
  )
) else (
  echo Inno Setup 6 が見つからないため、Windows 標準の IExpress で単体実行パッケージを作成します。
  echo （スタートメニュー／デスクトップ登録付きの正式ウィザードを作成するには Inno Setup 6 を導入してください）
  copy /y "%~dp0build\OkiradiStudio.exe" "%~dp0dist\OkiradiStudio.exe" > nul
  if exist "%~dp0build\ffmpeg.exe" copy /y "%~dp0build\ffmpeg.exe" "%~dp0dist\ffmpeg.exe" > nul
  if exist "%~dp0build\ffplay.exe" copy /y "%~dp0build\ffplay.exe" "%~dp0dist\ffplay.exe" > nul
  iexpress /N "%~dp0iexpress_setup.sed"
)

echo.
echo 完了しました！ dist フォルダを確認してください。
explorer "%~dp0dist"
pause
