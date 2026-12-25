@echo off
setlocal
cd /d "%~dp0"
dotnet publish CrossScreenDrag\CrossScreenDrag.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:OutputType=WinExe -p:DebugType=None -o dist\win-x64
if errorlevel 1 exit /b 1
powershell -NoProfile -Command "Compress-Archive -LiteralPath 'dist\win-x64\CrossScreenDrag.exe','README.md' -DestinationPath 'dist\CrossScreenDrag-win-x64.zip' -Force -ErrorAction Stop"
exit /b %errorlevel%
