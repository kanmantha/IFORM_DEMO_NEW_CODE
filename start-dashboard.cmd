@echo off
setlocal
cd /d "%~dp0"
echo ==========================================
echo  JobApply Dashboard (Local)
echo ==========================================
echo.
echo Starting local dashboard at http://localhost:5080
echo Keep this window open while using the dashboard.
echo.
dotnet run --project "%~dp0JobApplyDashboard\JobApplyDashboard.csproj" --no-launch-profile --urls "http://localhost:5080"
echo.
echo Dashboard stopped (exit code %ERRORLEVEL%).
pause
