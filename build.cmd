@echo off
setlocal
cd /d "%~dp0"

set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FW%\csc.exe" set "FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319"
set "CSC=%FW%\csc.exe"
if not exist "%CSC%" (
  echo .NET Framework 4 compiler not found.
  pause
  exit /b 1
)

rem --- close a running copy, otherwise ReClowns.exe can't be overwritten ---
taskkill /im ReClowns.exe /f >nul 2>&1
timeout /t 1 >nul

set "ICON="
if exist "%~dp0app.ico" set ICON=/win32icon:"%~dp0app.ico"

echo Building ReClowns.exe ...
"%CSC%" /nologo /target:winexe /platform:x64 %ICON% /optimize+ /codepage:65001 /out:"%~dp0ReClowns.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll "%~dp0src\*.cs"
if errorlevel 1 (
  echo.
  echo Build failed. See the errors above.
  pause
  exit /b 1
)

rem --- ffmpeg (screen capture + hardware encoding) ---
if exist "%~dp0ffmpeg.exe" goto check_ffmpeg
:download_ffmpeg
echo.
echo Downloading ffmpeg (once, about 100 MB) ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ProgressPreference='SilentlyContinue'; [Net.ServicePointManager]::SecurityProtocol='Tls12'; $z=Join-Path $env:TEMP 'reclowns_ffmpeg.zip'; $d=Join-Path $env:TEMP 'reclowns_ffmpeg'; Invoke-WebRequest -UseBasicParsing 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-lgpl.zip' -OutFile $z; if (Test-Path $d) { Remove-Item $d -Recurse -Force }; Expand-Archive $z $d; $exe = Get-ChildItem $d -Recurse -Filter ffmpeg.exe | Select-Object -First 1; Copy-Item $exe.FullName '%~dp0ffmpeg.exe'; Remove-Item $z -Force; Remove-Item $d -Recurse -Force"
if not exist "%~dp0ffmpeg.exe" if exist "%~dp0ffmpeg_old.exe" (
  echo Update failed, keeping the old ffmpeg.exe.
  move /y "%~dp0ffmpeg_old.exe" "%~dp0ffmpeg.exe" >nul
  goto check_dda
)
if exist "%~dp0ffmpeg_old.exe" del "%~dp0ffmpeg_old.exe"
if not exist "%~dp0ffmpeg.exe" (
  echo.
  echo Could not download ffmpeg automatically.
  echo Download ffmpeg-master-latest-win64-lgpl.zip from https://github.com/BtbN/FFmpeg-Builds/releases
  echo and put bin\ffmpeg.exe next to ReClowns.exe.
  pause
  exit /b 1
)

:check_ffmpeg
rem Windows Graphics Capture (gfxcapture) gives smooth 60/144 fps; old ffmpeg builds lack it - update once
if defined RECLOWNS_FF_UPDATED goto check_dda
"%~dp0ffmpeg.exe" -hide_banner -filters 2>nul | findstr /c:"gfxcapture" >nul
if errorlevel 1 (
  echo.
  echo This ffmpeg.exe is outdated ^(no gfxcapture^). Updating it...
  set RECLOWNS_FF_UPDATED=1
  move /y "%~dp0ffmpeg.exe" "%~dp0ffmpeg_old.exe" >nul
  goto download_ffmpeg
)
:check_dda
"%~dp0ffmpeg.exe" -hide_banner -filters 2>nul | findstr /c:"ddagrab" >nul
if errorlevel 1 (
  echo.
  echo WARNING: this ffmpeg.exe has no screen capture ^(ddagrab^). Delete ffmpeg.exe and run build.cmd again.
  pause
)

rem --- OBS Studio (portable) - the recording engine: smooth Game Capture like in OBS ---
if exist "%~dp0obs\bin\64bit\obs64.exe" goto obs_ok
echo.
echo Downloading portable OBS Studio (once, about 150 MB) ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ProgressPreference='SilentlyContinue'; [Net.ServicePointManager]::SecurityProtocol='Tls12'; $r=Invoke-RestMethod -UseBasicParsing -Headers @{'User-Agent'='ReClowns'} 'https://api.github.com/repos/obsproject/obs-studio/releases/latest'; $a=$r.assets | Where-Object { $_.name -match 'Windows' -and $_.name -match '\.zip$' -and $_.name -notmatch 'PDB|arm64|ARM64|Installer|Debug' } | Select-Object -First 1; if (-not $a) { throw 'OBS zip not found in the latest release' }; Write-Host ('  ' + $a.name); $z=Join-Path $env:TEMP 'reclowns_obs.zip'; $d=Join-Path $env:TEMP 'reclowns_obs'; Invoke-WebRequest -UseBasicParsing $a.browser_download_url -OutFile $z; if (Test-Path $d) { Remove-Item $d -Recurse -Force }; Expand-Archive $z $d; $exe = Get-ChildItem $d -Recurse -Filter obs64.exe | Select-Object -First 1; $root = $exe.Directory.Parent.Parent.FullName; $dst='%~dp0obs'; if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }; Copy-Item $root $dst -Recurse; Remove-Item $z -Force; Remove-Item $d -Recurse -Force; New-Item -ItemType File -Force (Join-Path $dst 'portable_mode.txt') | Out-Null; Get-ChildItem (Join-Path $dst 'obs-plugins\64bit') -Filter 'obs-browser*' -ErrorAction SilentlyContinue | Remove-Item -Force -Recurse"
if not exist "%~dp0obs\bin\64bit\obs64.exe" (
  echo.
  echo Could not download OBS automatically. ReClowns will use its built-in recorder.
  echo To fix: download the "Windows x64 zip" of OBS Studio from https://github.com/obsproject/obs-studio/releases
  echo and unpack it so that obs\bin\64bit\obs64.exe is next to ReClowns.exe.
  pause
)
:obs_ok

echo Done. Starting ReClowns...
start "" "%~dp0ReClowns.exe"
timeout /t 3 >nul
