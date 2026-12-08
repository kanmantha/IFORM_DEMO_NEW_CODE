@echo off
cd /d %~dp0
echo Starting JobApply Dashboard locally...
echo Open http://localhost:5080 in your browser
dotnet run --project JobApplyDashboard --urls http://localhost:5080
pause
