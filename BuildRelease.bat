@echo off
setlocal EnableExtensions
cd /d "%~dp0"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo dotnet was not found. Install the .NET 8 SDK.
    exit /b 1
)

set "PROJECT=game\Guandan.csproj"
set "PACKDIR=game\publish"
set "STAGE=%TEMP%\guandan-publish-%RANDOM%"

for /f "tokens=3 delims=<>" %%V in ('findstr /C:"<Version>" "%PROJECT%"') do set "APP_VERSION=%%V"
if not defined APP_VERSION set "APP_VERSION=1.0.0"
set "ZIP=%PACKDIR%\Guandan-%APP_VERSION%-win-x64.zip"

if exist "%STAGE%" rmdir /s /q "%STAGE%"
mkdir "%STAGE%" || exit /b 1
if not exist "%PACKDIR%" mkdir "%PACKDIR%" || exit /b 1
if exist "%ZIP%" del /f /q "%ZIP%"

echo Publishing Release win-x64...
dotnet publish "%PROJECT%" -c Release -r win-x64 --self-contained false -o "%STAGE%"
if errorlevel 1 (
    echo Publish failed.
    rmdir /s /q "%STAGE%"
    exit /b 1
)

echo Packing %ZIP% ...
powershell -NoProfile -Command "Compress-Archive -Path '%STAGE%\*' -DestinationPath '%CD%\%ZIP%' -Force"
if errorlevel 1 (
    echo Pack failed.
    rmdir /s /q "%STAGE%"
    exit /b 1
)

rmdir /s /q "%STAGE%"
echo Done: %ZIP%
exit /b 0