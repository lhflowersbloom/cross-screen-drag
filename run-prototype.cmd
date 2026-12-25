@echo off
chcp 65001 >nul
cd /d "%~dp0"
if "%~1"=="" if exist "dist\win-x64\CrossScreenDrag.exe" (
    start "" "dist\win-x64\CrossScreenDrag.exe"
    exit /b
)
dotnet run --project .\CrossScreenDrag\CrossScreenDrag.csproj -- %*
pause
