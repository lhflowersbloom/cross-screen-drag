@echo off
setlocal
cd /d "%~dp0"
dotnet publish CrossScreenDrag\CrossScreenDrag.csproj -c Release -r win-x64 --self-contained true -p:AssemblyName=SeamDrag -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:OutputType=WinExe -p:DebugType=None -o dist\portable
exit /b %errorlevel%
