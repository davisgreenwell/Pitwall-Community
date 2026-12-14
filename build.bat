@echo off
cd /d "%~dp0"
echo ============================================
echo   Pitwall - Green Delta Systems
echo   Build Script
echo ============================================
echo.

:: Check for the stable .NET 10 SDK selected by global.json
dotnet --version >nul 2>&1
if errorlevel 1 (
    echo ERROR: A stable .NET 10 SDK is required.
    echo Download from: https://dotnet.microsoft.com/download/dotnet/10.0
    pause
    exit /b 1
)

echo [1/2] Restoring NuGet packages...
dotnet restore Pitwall.sln --verbosity quiet
if errorlevel 1 (
    echo ERROR: Package restore failed.
    pause
    exit /b 1
)

:: Reusing an older output folder must not include the paid agreement.
if exist "build\Pitwall\EULA.txt" del /q "build\Pitwall\EULA.txt"
echo [2/2] Publishing Pitwall (self-contained single file)...
dotnet publish src\Pitwall.App\Pitwall.App.csproj -c Release -o build\Pitwall --verbosity quiet
if errorlevel 1 (
    echo ERROR: Build/publish failed. Check output above for errors.
    pause
    exit /b 1
)

echo.
echo ============================================
echo   Build succeeded!
echo   Output: build\Pitwall\Pitwall.exe
echo.
echo   Self-contained - copy Pitwall.exe and the
echo   PRIVACY and THIRD-PARTY-NOTICES
echo   files beside it to any Windows x64 PC.
echo   No .NET install needed.
echo ============================================

:: Legal documents must be finished before a customer release.
findstr /L /M /C:"[[" legal\PRIVACY.txt >nul 2>&1
if not errorlevel 1 (
    echo.
    echo WARNING: legal\PRIVACY.txt still contains [[placeholders]].
    echo          Fill them in before releasing this build to customers.
)
echo.
pause
