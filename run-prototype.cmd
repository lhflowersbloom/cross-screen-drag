@echo off
chcp 65001 >nul
cd /d "%~dp0"
if "%~1"=="" if exist "dist\portable\SeamDrag.exe" (
    start "" "dist\portable\SeamDrag.exe"
    exit /b
)
dotnet run --project .\CrossScreenDrag\CrossScreenDrag.csproj -- %*
pause
