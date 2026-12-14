@echo off
setlocal
REM ===========================================================================
REM  Pitwall - installer build
REM  Publishes the app (self-contained, as a folder), then compiles the Inno Setup
REM  installer to installer\output\Pitwall-Setup.exe.
REM
REM  Requires: .NET 10 SDK and Inno Setup 6 (https://jrsoftware.org/isdl.php)
REM ===========================================================================

REM Code signing (leave SIGN_CERT blank to skip). See README.md: unsigned builds
REM show a SmartScreen warning to every customer on first run.
REM Optional SIGN_CERT and SIGN_PASS are supplied by the release environment.
set TIMESTAMP_URL=http://timestamp.digicert.com
set SIGNTOOL="C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\signtool.exe"

set ISCC="C:\Program Files (x86)\Inno Setup 6\ISCC.exe"

cd /d "%~dp0.."
echo.
echo  Pitwall - Installer Build
echo  =========================
echo.

echo  [1/4] Cleaning previous publish...
if exist publish rmdir /s /q publish

echo  [2/4] Publishing...
REM A folder, not single-file: the installer already packages everything, and a
REM single-file exe extracts itself on every launch, which slows startup.
dotnet publish src\Pitwall.App\Pitwall.App.csproj -c Release -r win-x64 --self-contained true ^
    -p:PublishSingleFile=false -o publish --verbosity quiet
if errorlevel 1 goto :failed
if not exist "publish\Pitwall.exe" (
    echo  ERROR: publish\Pitwall.exe was not produced.
    goto :failed
)

findstr /L /M /C:"[[" legal\PRIVACY.txt >nul 2>&1
if not errorlevel 1 (
    echo  ERROR: legal\PRIVACY.txt still contains [[placeholders]].
    goto :failed
)

echo  [3/4] Signing application...
if "%SIGN_CERT%"=="" (
    echo         SKIPPED - no certificate configured. See installer\README.md
) else (
    %SIGNTOOL% sign /f "%SIGN_CERT%" /p "%SIGN_PASS%" /tr %TIMESTAMP_URL% /td sha256 /fd sha256 "publish\Pitwall.exe"
    if errorlevel 1 goto :failed
)

echo  [4/4] Building installer...
if not exist %ISCC% (
    echo  ERROR: Inno Setup compiler not found at %ISCC%
    echo  Install Inno Setup 6 from https://jrsoftware.org/isdl.php or edit ISCC above.
    goto :failed
)
%ISCC% /Q "installer\Pitwall.iss"
if errorlevel 1 goto :failed

REM The installer is what customers download and what SmartScreen judges, so sign it too.
if not "%SIGN_CERT%"=="" (
    %SIGNTOOL% sign /f "%SIGN_CERT%" /p "%SIGN_PASS%" /tr %TIMESTAMP_URL% /td sha256 /fd sha256 "installer\output\Pitwall-Setup.exe"
    if errorlevel 1 goto :failed
)

echo.
echo  DONE: installer\output\Pitwall-Setup.exe
echo.
pause
exit /b 0

:failed
echo.
echo  INSTALLER BUILD FAILED
pause
exit /b 1
