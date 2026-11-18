@echo off
rem ======================================================================
rem  1210M14R10 Setup.exe builder (Velopack 1.2.161, technical spec 2.1)
rem
rem  1. Refresh ./Publish_Offline via the distribution builder (/nozip)
rem  2. vpk pack -> ./Releases (installer, full nupkg, release feed)
rem  3. Copy the installer as 1210M14R10-<version>-Setup.exe to
rem     ./Releases and ./website/downloads (download site target)
rem
rem  Usage : double-click, or run with /nopause for unattended automation
rem          /skippublish reuses the current ./Publish_Offline as is
rem  Needs : vpk (dotnet tool install -g vpk --version 1.2.161)
rem  Note  : this file is intentionally ASCII only (cmd.exe parses batch
rem          files in the OEM code page; multibyte text can break parsing)
rem ======================================================================
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"

set "M14_NOPAUSE=0"
set "M14_SKIPPUBLISH=0"
for %%A in (%*) do (
    if /i "%%~A"=="/nopause" set "M14_NOPAUSE=1"
    if /i "%%~A"=="/skippublish" set "M14_SKIPPUBLISH=1"
)

set "M14_PROJECT=1210M14R10.csproj"
set "M14_PACKID=1210M14R10"
set "M14_PUBDIR=Publish_Offline"
set "M14_RELDIR=Releases"
set "M14_WEBDL=website\downloads"
set "M14_ICON=app.ico"
set "M14_EXIT_CODE=0"

echo.
echo  1210M14R10 // SETUP BUILDER
echo  ----------------------------------------------------------------

if not exist "%M14_PROJECT%" (
    echo [ FAIL ] %M14_PROJECT% not found in %CD%
    set "M14_EXIT_CODE=1"
    goto :finish
)
if not exist "%M14_ICON%" (
    echo [ FAIL ] %M14_ICON% not found. It is generated from icon.jpg.
    set "M14_EXIT_CODE=1"
    goto :finish
)

where vpk >nul 2>&1
if errorlevel 1 (
    echo [ FAIL ] vpk was not found in PATH.
    echo          dotnet tool install -g vpk --version 1.2.161
    set "M14_EXIT_CODE=1"
    goto :finish
)

rem The package version always follows <Version> in the csproj.
set "M14_VERSION="
for /f "tokens=3 delims=<>" %%V in ('findstr /c:"<Version>" "%M14_PROJECT%"') do (
    if not defined M14_VERSION set "M14_VERSION=%%V"
)
if not defined M14_VERSION (
    echo [ FAIL ] Could not read ^<Version^> from %M14_PROJECT%
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ INFO ] Version: %M14_VERSION%

rem The distribution builder has a Japanese file name, so it is located by
rem its ASCII header line to keep this file ASCII only.
set "M14_DISTBAT="
rem (findstr output garbles non-ASCII file names, so cmd enumerates them.)
for %%B in ("%~dp0*.bat") do (
    if /i not "%%~fB"=="%~f0" if not defined M14_DISTBAT (
        findstr /c:"1210M14R10 offline distribution builder" "%%~fB" >nul 2>&1
        if not errorlevel 1 set "M14_DISTBAT=%%~nxB"
    )
)

if "%M14_SKIPPUBLISH%"=="1" (
    echo [ INFO ] /skippublish: using the current %M14_PUBDIR%
) else (
    if not defined M14_DISTBAT (
        echo [ FAIL ] Distribution builder batch was not found.
        set "M14_EXIT_CODE=1"
        goto :finish
    )
    call "%~dp0!M14_DISTBAT!" /nopause /nozip
    if errorlevel 1 (
        echo [ FAIL ] Distribution builder failed.
        set "M14_EXIT_CODE=1"
        goto :finish
    )
)
if not exist "%M14_PUBDIR%\1210M14R10.exe" (
    echo [ FAIL ] %M14_PUBDIR%\1210M14R10.exe was not found.
    set "M14_EXIT_CODE=1"
    goto :finish
)

rem Runtime logs from local test runs are not packaged.
for %%L in (crash.log vision_engine.log) do if exist "%M14_PUBDIR%\%%L" del /q "%M14_PUBDIR%\%%L"

echo [ WAIT ] vpk pack - %M14_PACKID% %M14_VERSION% ...
vpk pack --packId "%M14_PACKID%" --packVersion "%M14_VERSION%" --packTitle "1210M14R10" --packAuthors "1210M14R10" --packDir "%M14_PUBDIR%" --mainExe "1210M14R10.exe" --icon "%M14_ICON%" --outputDir "%M14_RELDIR%" --runtime win-x64
if errorlevel 1 (
    echo [ FAIL ] vpk pack failed.
    set "M14_EXIT_CODE=1"
    goto :finish
)
if not exist "%M14_RELDIR%\%M14_PACKID%-win-Setup.exe" (
    echo [ FAIL ] %M14_RELDIR%\%M14_PACKID%-win-Setup.exe was not produced.
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] vpk pack completed.

set "M14_SETUPNAME=%M14_PACKID%-%M14_VERSION%-Setup.exe"
copy /y "%M14_RELDIR%\%M14_PACKID%-win-Setup.exe" "%M14_RELDIR%\%M14_SETUPNAME%" >nul
if errorlevel 1 (
    echo [ FAIL ] Could not create %M14_RELDIR%\%M14_SETUPNAME%
    set "M14_EXIT_CODE=1"
    goto :finish
)
if not exist "%M14_WEBDL%" mkdir "%M14_WEBDL%"
copy /y "%M14_RELDIR%\%M14_SETUPNAME%" "%M14_WEBDL%\%M14_SETUPNAME%" >nul
if errorlevel 1 (
    echo [ FAIL ] Could not copy the installer to %M14_WEBDL%
    set "M14_EXIT_CODE=1"
    goto :finish
)
for %%S in ("%M14_RELDIR%\%M14_SETUPNAME%") do set "M14_SETUPSIZE=%%~zS"
echo [ OK ] Installer: %M14_RELDIR%\%M14_SETUPNAME%  -  %M14_SETUPSIZE% bytes
echo [ OK ] Copied to: %M14_WEBDL%\%M14_SETUPNAME%

:finish
echo  ----------------------------------------------------------------
if "%M14_EXIT_CODE%"=="0" (
    echo [ OK ] Done.
) else (
    echo [ FAIL ] Aborted with errors.
)
if "%M14_NOPAUSE%"=="0" pause
exit /b %M14_EXIT_CODE%
