@echo off
cd /d "%~dp0"
:: Opens the built Pitwall.exe on a separate folder of simulated sessions, leaving your real data alone.
:: "demo.bat regen" rebuilds the demo data from scratch.
set "DEMO_ROOT=%LOCALAPPDATA%\GreenDelta\Pitwall-Demo"
set "FORCE="
if /i "%~1"=="regen" set "FORCE=--force"

if not exist build\Pitwall\Pitwall.exe (
    echo Build Pitwall first with build.bat.
    pause
    exit /b 1
)
if not exist "%DEMO_ROOT%\pitwall.db" goto generate
if defined FORCE goto generate
goto launch

:generate
echo Generating demo data in %DEMO_ROOT% ...
dotnet run --project tools\Pitwall.DemoData -c Release -- "%DEMO_ROOT%" %FORCE%
if errorlevel 1 (
    pause
    exit /b 1
)

:launch
set "PITWALL_DATA_ROOT=%DEMO_ROOT%"
start "" build\Pitwall\Pitwall.exe
