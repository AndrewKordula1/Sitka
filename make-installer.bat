@echo off
cd /d "%~dp0"
rem Builds Sitka-Setup.exe: publishes the app self-contained, then
rem compiles Sitka.iss with Inno Setup 6.
rem
rem Usage: make-installer.bat [version]
rem   The version defaults to the one in Sitka.iss. GitHub Actions
rem   passes the release tag's version the same way.

setlocal
set "VERSION_ARG="
if not "%~1"=="" set "VERSION_ARG=/DAppVersion=%~1"

echo Publishing Sitka (self-contained)...
dotnet publish -c Release --self-contained true -o publish
if errorlevel 1 goto :failed

rem The publish step drops the app's own Sitka.pri, the resource
rem file its compiled XAML loads from, even though it copies every
rem dependency .pri file. Without it the installed app crashes at
rem startup, so copy it from the build output, and refuse to build
rem an installer that lacks it.
if not exist "publish\Sitka.pri" if exist "bin\Release\net10.0-windows10.0.19041.0\win-x64\Sitka.pri" (
    echo Copying Sitka.pri into the publish folder...
    copy /y "bin\Release\net10.0-windows10.0.19041.0\win-x64\Sitka.pri" "publish\Sitka.pri" >nul
)
if not exist "publish\Sitka.pri" (
    echo Sitka.pri is missing from both the publish and the build output.
    echo An installer built without it would crash on launch, so stop here.
    goto :failed
)

set "ISCC="
where iscc >nul 2>nul && set "ISCC=iscc"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC (
    echo Inno Setup 6 was not found. Install it with:
    echo   winget install JRSoftware.InnoSetup
    goto :failed
)

echo Compiling the installer...
"%ISCC%" %VERSION_ARG% Sitka.iss
if errorlevel 1 goto :failed

echo.
echo Done: installer-output\Sitka-Setup.exe
pause
exit /b 0

:failed
echo.
echo Installer build failed.
pause
exit /b 1
