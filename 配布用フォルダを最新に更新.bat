@echo off
rem ======================================================================
rem  1210M14R10 offline distribution builder (technical spec section 8.2)
rem
rem  1. Clean ./Publish_Offline
rem  2. dotnet publish (Release / win-x64 / self-contained / single file / TieredPGO)
rem  3. Bundle vision_engine.py, settings.json, hand_landmarker.task,
rem     THIRD_PARTY_NOTICES.txt, firewall_allow.bat, README_FIRST.txt
rem  4. Bundle the embeddable Python runtime as .\python (built or refreshed
rem     by prepare_python_runtime.bat /ifneeded; downloads on first use)
rem     without __pycache__ / *.pyc and without the build stamps
rem  5. Remove everything that an end user does not need (:prune_dist)
rem  6. Detect the highest existing Publish_OfflineN.zip and create N+1
rem     (only the contents of Publish_Offline are archived: older archives,
rem     caches and development files in this folder are never included)
rem
rem  Usage : double-click, or run with /nopause for unattended automation
rem          /nozip stops after step 4 (used by the Setup.exe builder)
rem  Note  : this file is intentionally ASCII only (cmd.exe parses batch
rem          files in the OEM code page; multibyte text can break parsing)
rem ======================================================================
rem All variables use the M14_ prefix: cmd variables are inherited as
rem environment variables, and MSBuild reads them as properties
rem (for example OUTDIR would silently override OutDir).
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"

set "M14_NOPAUSE=0"
set "M14_NOZIP=0"
for %%A in (%*) do (
    if /i "%%~A"=="/nopause" set "M14_NOPAUSE=1"
    if /i "%%~A"=="/nozip" set "M14_NOZIP=1"
)

set "M14_PROJECT=1210M14R10.csproj"
set "M14_OUTDIR=Publish_Offline"
set "M14_ZIPPREFIX=Publish_Offline"
set "M14_EXIT_CODE=0"
set "M14_WARNINGS=0"

echo.
echo  1210M14R10 // OFFLINE PUBLISH
echo  ----------------------------------------------------------------

if not exist "%M14_PROJECT%" (
    echo [ FAIL ] %M14_PROJECT% not found in %CD%
    set "M14_EXIT_CODE=1"
    goto :finish
)

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [ FAIL ] dotnet SDK was not found in PATH.
    set "M14_EXIT_CODE=1"
    goto :finish
)

echo [ WAIT ] Cleaning %M14_OUTDIR% ...
if exist "%M14_OUTDIR%" rmdir /s /q "%M14_OUTDIR%"
if exist "%M14_OUTDIR%" (
    echo [ FAIL ] Could not remove %M14_OUTDIR%. Close 1210M14R10.exe and retry.
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] Clean completed.

echo [ WAIT ] dotnet publish - Release / win-x64 / self-contained / single file ...
dotnet publish "%M14_PROJECT%" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:TieredPGO=true -o ./%M14_OUTDIR%
if errorlevel 1 (
    echo [ FAIL ] dotnet publish failed.
    set "M14_EXIT_CODE=1"
    goto :finish
)
if not exist "%M14_OUTDIR%\1210M14R10.exe" (
    echo [ FAIL ] %M14_OUTDIR%\1210M14R10.exe was not produced.
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] Publish completed.

rem Debug symbols are not distributed.
if exist "%M14_OUTDIR%\*.pdb" del /q "%M14_OUTDIR%\*.pdb"

echo [ WAIT ] Bundling runtime files ...
for %%F in (vision_engine.py settings.json hand_landmarker.task THIRD_PARTY_NOTICES.txt firewall_allow.bat README_FIRST.txt) do (
    if exist "%%F" (
        copy /y "%%F" "%M14_OUTDIR%\" >nul
        if errorlevel 1 (
            echo [ FAIL ] Copy failed: %%F
            set "M14_EXIT_CODE=1"
            goto :finish
        )
        echo [ OK ] Bundled: %%F
    ) else (
        echo [ WARN ] Not found, skipped: %%F
        set /a M14_WARNINGS+=1
    )
)

rem The target PC needs no Python: the app prefers python\python.exe next to 1210M14R10.exe.
echo [ WAIT ] Preparing the bundled Python runtime ...
call "%~dp0prepare_python_runtime.bat" /nopause /ifneeded
if errorlevel 1 (
    echo [ FAIL ] prepare_python_runtime.bat failed.
    set "M14_EXIT_CODE=1"
    goto :finish
)
rem robocopy exit codes 0-7 are success (8 or higher means a copy failure).
robocopy "python_runtime" "%M14_OUTDIR%\python" /E /NFL /NDL /NJH /NJS /NP /XD __pycache__ /XF *.pyc >nul
if errorlevel 8 (
    echo [ FAIL ] Could not copy python_runtime to %M14_OUTDIR%\python
    set "M14_EXIT_CODE=1"
    goto :finish
)
rem The build stamps are only for /ifneeded.
if exist "%M14_OUTDIR%\python\bundle_python_sha256.txt" del /q "%M14_OUTDIR%\python\bundle_python_sha256.txt"
if exist "%M14_OUTDIR%\python\python_requirements.txt" del /q "%M14_OUTDIR%\python\python_requirements.txt"
echo [ OK ] Bundled: python (embeddable Python runtime)

echo [ WAIT ] Removing files that end users do not need ...
call :prune_dist "%M14_OUTDIR%"
echo [ OK ] Distribution contents checked.

if "%M14_NOZIP%"=="1" (
    echo [ INFO ] /nozip: archive creation skipped.
    goto :finish
)

echo [ WAIT ] Detecting archive sequence number ...
set "M14_MAXN=0"
for %%Z in ("%M14_ZIPPREFIX%*.zip") do (
    set "M14_CANDIDATE=%%~nZ"
    set "M14_CANDIDATE=!M14_CANDIDATE:%M14_ZIPPREFIX%=!"
    call :consider_number "!M14_CANDIDATE!"
)
set /a M14_NEXTN=M14_MAXN+1
set "M14_ZIPNAME=%M14_ZIPPREFIX%%M14_NEXTN%.zip"
if exist "%M14_ZIPNAME%" (
    echo [ FAIL ] %M14_ZIPNAME% already exists.
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] Latest sequence: %M14_MAXN%  -  next archive: %M14_ZIPNAME%

echo [ WAIT ] Creating %M14_ZIPNAME% ...
set "M14_ENTRIES="
for /f "delims=" %%E in ('dir /b "%M14_OUTDIR%"') do set M14_ENTRIES=!M14_ENTRIES! "%%E"
if not defined M14_ENTRIES (
    echo [ FAIL ] %M14_OUTDIR% is empty.
    set "M14_EXIT_CODE=1"
    goto :finish
)

where tar >nul 2>&1
if errorlevel 1 goto :zip_with_powershell
tar -a -c -f "%CD%\%M14_ZIPNAME%" -C "%M14_OUTDIR%" !M14_ENTRIES!
if errorlevel 1 (
    echo [ FAIL ] tar could not create %M14_ZIPNAME%.
    if exist "%M14_ZIPNAME%" del /q "%M14_ZIPNAME%"
    set "M14_EXIT_CODE=1"
    goto :finish
)
goto :zip_done

:zip_with_powershell
powershell -NoProfile -ExecutionPolicy Bypass -Command "Compress-Archive -Path '%M14_OUTDIR%\*' -DestinationPath '%M14_ZIPNAME%'"
if errorlevel 1 (
    echo [ FAIL ] Compress-Archive could not create %M14_ZIPNAME%.
    set "M14_EXIT_CODE=1"
    goto :finish
)

:zip_done
for %%S in ("%M14_ZIPNAME%") do set "M14_ZIPSIZE=%%~zS"
echo [ OK ] Archive created: %M14_ZIPNAME%  -  %M14_ZIPSIZE% bytes
if not "%M14_WARNINGS%"=="0" echo [ WARN ] %M14_WARNINGS% runtime files were missing. See the WARN lines above.

:finish
echo  ----------------------------------------------------------------
if "%M14_EXIT_CODE%"=="0" (
    echo [ OK ] Done.
) else (
    echo [ FAIL ] Aborted with errors.
)
if "%M14_NOPAUSE%"=="0" pause
exit /b %M14_EXIT_CODE%

rem ----------------------------------------------------------------------
rem  :prune_dist <folder>
rem  Keeps only the files an end user needs at the top level of <folder>:
rem  1210M14R10.exe, settings.json, vision_engine.py, hand_landmarker.task,
rem  THIRD_PARTY_NOTICES.txt, firewall_allow.bat, README_FIRST.txt and the
rem  python folder. Anything else (logs, received files, trusted peers,
rem  old archives, caches) is removed. An unexpected .dll is kept with a
rem  WARN, because removing a native library could break the app.
rem ----------------------------------------------------------------------
:prune_dist
set "M14_PRUNEDIR=%~1"
for /f "delims=" %%E in ('dir /b /a "%M14_PRUNEDIR%" 2^>nul') do call :prune_entry "%M14_PRUNEDIR%" "%%E"
exit /b 0

:prune_entry
set "M14_KEEP=0"
for %%K in (1210M14R10.exe settings.json vision_engine.py hand_landmarker.task THIRD_PARTY_NOTICES.txt firewall_allow.bat README_FIRST.txt python) do if /i "%~2"=="%%K" set "M14_KEEP=1"
if "%M14_KEEP%"=="1" exit /b 0
rem No parenthesized blocks below: a name such as "old (1).zip" would end a block early.
if /i "%~x2"==".dll" goto :prune_keep_dll
if exist "%~1\%~2\" goto :prune_remove_dir
del /f /q "%~1\%~2"
goto :prune_removed
:prune_remove_dir
rmdir /s /q "%~1\%~2"
:prune_removed
echo [ INFO ] Removed non-distribution item: "%~2"
exit /b 0
:prune_keep_dll
echo [ WARN ] Unexpected library kept: "%~2"
exit /b 0

rem ----------------------------------------------------------------------
rem  :consider_number <text>
rem  Updates M14_MAXN when <text> is a non-empty run of decimal digits.
rem  Leading zeros are stripped so that set /a does not read octal.
rem ----------------------------------------------------------------------
:consider_number
set "M14_NUMTEXT=%~1"
if not defined M14_NUMTEXT exit /b 0
for /f "delims=0123456789" %%X in ("%M14_NUMTEXT%") do exit /b 0
for /f "tokens=* delims=0" %%Y in ("%M14_NUMTEXT%") do set "M14_NUMTEXT=%%Y"
if not defined M14_NUMTEXT set "M14_NUMTEXT=0"
if %M14_NUMTEXT% GTR %M14_MAXN% set "M14_MAXN=%M14_NUMTEXT%"
exit /b 0
