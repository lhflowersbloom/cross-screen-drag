@echo off
chcp 65001 >nul
cd /d "%~dp0"
dotnet run --project .\Step1Verify\Step1Verify.csproj --no-build
pause
