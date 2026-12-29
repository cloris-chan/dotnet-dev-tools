@echo off
setlocal
dotnet.exe "%~dp0DotNetDevTools.Installer.dll"
set "DOTNET_DEV_TOOLS_EXIT=%ERRORLEVEL%"
if "%DOTNET_DEV_TOOLS_EXIT%"=="9009" echo Install the Windows x64 .NET 11 SDK and reopen this installer.
if /i not "%~1"=="--no-pause" pause
exit /b %DOTNET_DEV_TOOLS_EXIT%
