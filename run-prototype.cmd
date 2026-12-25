@echo off
chcp 65001 >nul
cd /d "%~dp0"
dotnet run --project .\CrossScreenDrag\CrossScreenDrag.csproj --no-build
pause
