@echo off
rem ======================================================================
rem  1210M14R10 Velopack dual-edition release builder (technical spec 8.2)
rem
rem  Builds auto-updating releases into .\Releases\<channel> and optionally
rem  uploads them to the same GitHub Release tag (v<version>):
rem    - Standard Edition (channel: win)         : Lightweight, no camera UI
rem      -> Releases\win\1210M14R10-win-Setup.exe
rem    - Gesture Edition  (channel: win-gesture) : Full, bundles Python + model
rem      -> Releases\win-gesture\1210M14R10-win-gesture-Setup.exe
rem
rem  Usage : make_velopack_release.bat <version> [/both | /standard | /gesture] [/upload <repo url>] [/nopause]
rem          default   : /both (builds both Standard and Gesture editions)
rem          /standard : Standard Edition only (alias: /core)
rem          /gesture  : Gesture Edition only  (alias: /full)
rem          /upload   : upload to GitHub Releases using GITHUB_TOKEN
rem          example   : make_velopack_release.bat 1.6.5
rem          example   : make_velopack_release.bat 1.6.5 /standard
rem          example   : make_velopack_release.bat 1.6.5 /gesture
rem          example   : make_velopack_release.bat 1.6.5 /upload https://github.com/owner/name
rem  Note  : this file is intentionally ASCII only (cmd.exe parses batch
rem          files in the OEM code page; multibyte text can break parsing)
rem ======================================================================
rem All variables use the M14_ prefix: cmd variables are inherited as
rem environment variables, and MSBuild reads them as properties.
setlocal EnableExtensions
cd /d "%~dp0"
rem Captured before the argument loop: shift also shifts %0, which changes %~dp0.
set "M14_SCRIPTDIR=%~dp0"

set "M14_PROJECT=1210M14R10.csproj"
set "M14_PACKID=1210M14R10"
set "M14_OUTBASE=Publish_Velopack"
set "M14_RELEASEBASE=Releases"
set "M14_VERSION="
set "M14_REPO="
set "M14_UPLOAD=0"
set "M14_NOPAUSE=0"
set "M14_BUILD_STANDARD=1"
set "M14_BUILD_GESTURE=1"
set "M14_EXIT_CODE=0"

:parse_args
if "%~1"=="" goto :args_done
if /i "%~1"=="/nopause" (
    set "M14_NOPAUSE=1"
    shift
    goto :parse_args
)
if /i "%~1"=="/both" (
    set "M14_BUILD_STANDARD=1"
    set "M14_BUILD_GESTURE=1"
    shift
    goto :parse_args
)
if /i "%~1"=="/standard" (
    set "M14_BUILD_STANDARD=1"
    set "M14_BUILD_GESTURE=0"
    shift
    goto :parse_args
)
if /i "%~1"=="/core" (
    set "M14_BUILD_STANDARD=1"
    set "M14_BUILD_GESTURE=0"
    shift
    goto :parse_args
)
if /i "%~1"=="/gesture" (
    set "M14_BUILD_STANDARD=0"
    set "M14_BUILD_GESTURE=1"
    shift
    goto :parse_args
)
if /i "%~1"=="/full" (
    set "M14_BUILD_STANDARD=0"
    set "M14_BUILD_GESTURE=1"
    shift
    goto :parse_args
)
if /i "%~1"=="/upload" (
    set "M14_UPLOAD=1"
    set "M14_REPO=%~2"
    shift
    shift
    goto :parse_args
)
if not defined M14_VERSION (
    set "M14_VERSION=%~1"
    shift
    goto :parse_args
)
echo [ FAIL ] Unknown argument: %~1
set "M14_EXIT_CODE=1"
goto :finish
:args_done

echo.
echo  1210M14R10 // VELOPACK DUAL-EDITION RELEASE
echo  ----------------------------------------------------------------

if not defined M14_VERSION (
    echo [ FAIL ] Version is required. Example: make_velopack_release.bat 1.6.5
    set "M14_EXIT_CODE=1"
    goto :finish
)
rem Version must be MAJOR.MINOR.PATCH with decimal digits only.
echo %M14_VERSION%| findstr /r /x "[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*" >nul
if errorlevel 1 (
    echo [ FAIL ] Version must look like 1.6.5 : %M14_VERSION%
    set "M14_EXIT_CODE=1"
    goto :finish
)

if "%M14_UPLOAD%"=="1" (
    if not defined M14_REPO (
        echo [ FAIL ] /upload needs the repository URL. Example: /upload https://github.com/owner/name
        set "M14_EXIT_CODE=1"
        goto :finish
    )
    if not defined GITHUB_TOKEN (
        echo [ FAIL ] /upload needs the GITHUB_TOKEN environment variable.
        set "M14_EXIT_CODE=1"
        goto :finish
    )
)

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

where vpk >nul 2>&1
if errorlevel 1 (
    echo [ FAIL ] vpk was not found. Install it with: dotnet tool install -g vpk
    set "M14_EXIT_CODE=1"
    goto :finish
)

set "M14_ICON_ARGS="
if exist "app.ico" set "M14_ICON_ARGS=-i app.ico"

set "M14_SIGN_ARGS="
if defined M14_SIGN_PARAMS (
    echo [ INFO ] Code signing enabled via M14_SIGN_PARAMS.
    set "M14_SIGN_ARGS=--signParams "%M14_SIGN_PARAMS%""
)

if "%M14_BUILD_STANDARD%"=="1" (
    call :build_edition Standard win
    if errorlevel 1 (
        set "M14_EXIT_CODE=1"
        goto :finish
    )
)

if "%M14_BUILD_GESTURE%"=="1" (
    call :build_edition Gesture win-gesture
    if errorlevel 1 (
        set "M14_EXIT_CODE=1"
        goto :finish
    )
)

if "%M14_UPLOAD%"=="1" (
    set "M14_MIN_ASSETS=4"
    if "%M14_BUILD_STANDARD%"=="1" if "%M14_BUILD_GESTURE%"=="1" set "M14_MIN_ASSETS=8"
    call :verify_release
    if errorlevel 1 (
        echo [ FAIL ] v%M14_VERSION% is not published on GitHub Releases. Check the release page.
        set "M14_EXIT_CODE=1"
        goto :finish
    )
    echo [ OK ] Published v%M14_VERSION% on GitHub Releases.
) else (
    echo [ INFO ] Not uploaded. Run again with /upload, or attach the Releases files to a GitHub release by hand.
)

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
rem  :build_edition <Standard|Gesture> <win|win-gesture>
rem ----------------------------------------------------------------------
:build_edition
set "M14_EDITION=%~1"
set "M14_CHANNEL=%~2"
set "M14_OUTDIR=%M14_OUTBASE%\%M14_CHANNEL%"
set "M14_RELEASEDIR=%M14_RELEASEBASE%\%M14_CHANNEL%"

echo.
echo  ================================================================
echo  Building %M14_EDITION% Edition  [channel: %M14_CHANNEL%]
echo  ================================================================

if /i "%M14_CHANNEL%"=="win" (
    set "M14_FULL_NUPKG=%M14_RELEASEDIR%\%M14_PACKID%-%M14_VERSION%-full.nupkg"
) else (
    set "M14_FULL_NUPKG=%M14_RELEASEDIR%\%M14_PACKID%-%M14_VERSION%-%M14_CHANNEL%-full.nupkg"
)
if exist "%M14_FULL_NUPKG%" (
    echo [ FAIL ] %M14_FULL_NUPKG% already exists. Use a newer version or clean %M14_RELEASEDIR%.
    exit /b 1
)

echo [ WAIT ] Cleaning %M14_OUTDIR% ...
if exist "%M14_OUTDIR%" rmdir /s /q "%M14_OUTDIR%"
if exist "%M14_OUTDIR%" (
    echo [ FAIL ] Could not remove %M14_OUTDIR%.
    exit /b 1
)
echo [ OK ] Clean completed.

echo [ WAIT ] dotnet publish %M14_VERSION% (%M14_EDITION%) - Release / win-x64 / self-contained / single file ...
dotnet publish "%M14_PROJECT%" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:TieredPGO=true -p:AppEdition=%M14_EDITION% -p:Version=%M14_VERSION% -o "%M14_OUTDIR%"
if errorlevel 1 (
    echo [ FAIL ] dotnet publish failed for %M14_EDITION%.
    exit /b 1
)
if not exist "%M14_OUTDIR%\1210M14R10.exe" (
    echo [ FAIL ] %M14_OUTDIR%\1210M14R10.exe was not produced.
    exit /b 1
)
if exist "%M14_OUTDIR%\*.pdb" del /q "%M14_OUTDIR%\*.pdb"
echo [ OK ] Publish completed.

echo [ WAIT ] Bundling runtime files for %M14_EDITION% Edition ...
for %%F in (settings.json THIRD_PARTY_NOTICES.txt firewall_allow.bat README_FIRST.txt) do (
    if not exist "%%F" (
        echo [ FAIL ] Required file not found: %%F
        exit /b 1
    )
    copy /y "%%F" "%M14_OUTDIR%\" >nul
    if errorlevel 1 (
        echo [ FAIL ] Copy failed: %%F
        exit /b 1
    )
    echo [ OK ] Bundled: %%F
)

if /i "%M14_EDITION%"=="Gesture" (
    for %%F in (vision_engine.py hand_landmarker.task) do (
        if not exist "%%F" (
            echo [ FAIL ] Required gesture file not found: %%F
            exit /b 1
        )
        copy /y "%%F" "%M14_OUTDIR%\" >nul
        if errorlevel 1 (
            echo [ FAIL ] Copy failed: %%F
            exit /b 1
        )
        echo [ OK ] Bundled: %%F
    )
    call "%M14_SCRIPTDIR%prepare_python_runtime.bat" /nopause /ifneeded
    if errorlevel 1 (
        echo [ FAIL ] prepare_python_runtime.bat failed.
        exit /b 1
    )
    rem robocopy exit codes 0-7 are success (8 or higher means a copy failure).
    robocopy "python_runtime" "%M14_OUTDIR%\python" /E /NFL /NDL /NJH /NJS /NP /XD __pycache__ /XF *.pyc >nul
    if errorlevel 8 (
        echo [ FAIL ] Could not copy python_runtime to %M14_OUTDIR%\python
        exit /b 1
    )
    if exist "%M14_OUTDIR%\python\bundle_python_sha256.txt" del /q "%M14_OUTDIR%\python\bundle_python_sha256.txt"
    if exist "%M14_OUTDIR%\python\python_requirements.txt" del /q "%M14_OUTDIR%\python\python_requirements.txt"
    echo [ OK ] Bundled: python ^(embeddable Python runtime^)
    rem Enable vision.enabled = true in Gesture Edition default settings.json (UTF-8 without BOM)
    powershell -NoProfile -Command "$p = '%M14_OUTDIR%\settings.json'; $j = Get-Content -Raw -Encoding UTF8 $p | ConvertFrom-Json; $j.vision.enabled = $true; $json = $j | ConvertTo-Json -Depth 10; [System.IO.File]::WriteAllText((Resolve-Path $p), $json + [Environment]::NewLine, (New-Object System.Text.UTF8Encoding $false))"
    if errorlevel 1 (
        echo [ WARN ] Could not enable vision.enabled in Gesture Edition settings.json
    ) else (
        echo [ OK ] Set vision.enabled = true in Gesture Edition settings.json
    )
) else (
    echo [ INFO ] Standard Edition: omitting vision_engine.py, hand_landmarker.task and Python runtime.
    if exist "%M14_OUTDIR%\vision_engine.py" del /q "%M14_OUTDIR%\vision_engine.py"
    if exist "%M14_OUTDIR%\hand_landmarker.task" del /q "%M14_OUTDIR%\hand_landmarker.task"
    if exist "%M14_OUTDIR%\python" rmdir /s /q "%M14_OUTDIR%\python"
)

echo [ WAIT ] Removing files that end users do not need ...
call :prune_dist "%M14_OUTDIR%" "%M14_EDITION%"
echo [ OK ] Package contents checked.

if not exist "%M14_RELEASEDIR%" mkdir "%M14_RELEASEDIR%"

if "%M14_UPLOAD%"=="1" (
    echo [ WAIT ] Downloading the previous %M14_CHANNEL% release from %M14_REPO% for delta package ...
    vpk download github --channel "%M14_CHANNEL%" --repoUrl "%M14_REPO%" --token "%GITHUB_TOKEN%" -o "%M14_RELEASEDIR%"
    if errorlevel 1 echo [ WARN ] No previous %M14_CHANNEL% release downloaded. Only a full package is built.
)

echo [ WAIT ] vpk pack %M14_PACKID% %M14_VERSION% [channel: %M14_CHANNEL%] ...
vpk pack -u %M14_PACKID% -v %M14_VERSION% -c "%M14_CHANNEL%" -p "%M14_OUTDIR%" -e 1210M14R10.exe -r win-x64 -o "%M14_RELEASEDIR%" --packTitle 1210M14R10 %M14_ICON_ARGS% %M14_SIGN_ARGS%
if errorlevel 1 (
    echo [ FAIL ] vpk pack failed for %M14_EDITION%.
    exit /b 1
)
echo [ OK ] %M14_EDITION% Edition %M14_VERSION% created in %M14_RELEASEDIR%

set "M14_SETUP_EXE=%M14_RELEASEDIR%\%M14_PACKID%-%M14_CHANNEL%-Setup.exe"
if exist "%M14_SETUP_EXE%" (
    powershell -NoProfile -Command "$f = Get-Item '%M14_SETUP_EXE%'; $h = (Get-FileHash -Algorithm SHA256 $f.FullName).Hash.ToLowerInvariant(); Write-Host ('[ INFO ] ' + $f.Name + ' : ' + [math]::Round($f.Length / 1MB, 1) + ' MB (' + $f.Length + ' bytes)'); Write-Host ('[ INFO ] SHA-256 : ' + $h)"
)

if "%M14_UPLOAD%"=="1" (
    echo [ WAIT ] Uploading %M14_EDITION% Edition [channel: %M14_CHANNEL%] to %M14_REPO% ...
    vpk upload github --channel "%M14_CHANNEL%" --repoUrl "%M14_REPO%" --token "%GITHUB_TOKEN%" -o "%M14_RELEASEDIR%" --publish --merge --releaseName "1210M14R10 %M14_VERSION%" --tag "v%M14_VERSION%"
    if errorlevel 1 (
        echo [ FAIL ] vpk upload failed for %M14_EDITION%.
        exit /b 1
    )
    echo [ OK ] Uploaded %M14_EDITION% Edition [channel: %M14_CHANNEL%].
)
exit /b 0

rem ----------------------------------------------------------------------
rem  :prune_dist <folder> <Standard|Gesture>
rem ----------------------------------------------------------------------
:prune_dist
set "M14_PRUNEDIR=%~1"
set "M14_PRUNE_EDITION=%~2"
for /f "delims=" %%E in ('dir /b /a "%M14_PRUNEDIR%" 2^>nul') do call :prune_entry "%M14_PRUNEDIR%" "%%E"
exit /b 0

:prune_entry
set "M14_KEEP=0"
for %%K in (1210M14R10.exe settings.json THIRD_PARTY_NOTICES.txt firewall_allow.bat README_FIRST.txt) do if /i "%~2"=="%%K" set "M14_KEEP=1"
if /i "%M14_PRUNE_EDITION%"=="Gesture" (
    for %%K in (vision_engine.py hand_landmarker.task python) do if /i "%~2"=="%%K" set "M14_KEEP=1"
)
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
rem :verify_release
rem  Reads the release v<version> with gh and checks that it is not a draft
rem  and has at least M14_MIN_ASSETS assets.
rem ----------------------------------------------------------------------
:verify_release
set "M14_REPO_SLUG=%M14_REPO:https://github.com/=%"
set "M14_TRY=0"
where gh >nul 2>&1
if errorlevel 1 (
    echo [ FAIL ] gh - GitHub CLI - not found. Cannot verify the release.
    exit /b 1
)
:verify_loop
set /a M14_TRY+=1
set "M14_DRAFT="
set "M14_ASSETS="
for /f "usebackq delims=" %%A in (`gh release view "v%M14_VERSION%" -R "%M14_REPO_SLUG%" --json isDraft --jq ".isDraft" 2^>nul`) do set "M14_DRAFT=%%A"
for /f "usebackq delims=" %%A in (`gh release view "v%M14_VERSION%" -R "%M14_REPO_SLUG%" --json assets --jq ".assets | length" 2^>nul`) do set "M14_ASSETS=%%A"
if not defined M14_DRAFT goto :verify_retry
if not defined M14_ASSETS goto :verify_retry
if %M14_ASSETS% LSS %M14_MIN_ASSETS% (
    echo [ FAIL ] v%M14_VERSION% has only %M14_ASSETS% asset[s] - expected at least %M14_MIN_ASSETS%. Not publishing.
    exit /b 1
)
if "%M14_DRAFT%"=="false" (
    echo [ OK ] Verified with gh: v%M14_VERSION% is published, %M14_ASSETS% assets.
    exit /b 0
)
echo [ WARN ] v%M14_VERSION% is still a draft. Publishing it with gh - try %M14_TRY% of 5 ...
gh release edit "v%M14_VERSION%" -R "%M14_REPO_SLUG%" --draft=false --latest >nul 2>&1
:verify_retry
if %M14_TRY% GEQ 5 (
    echo [ FAIL ] Could not confirm that v%M14_VERSION% is published after 5 tries.
    exit /b 1
)
if not defined M14_DRAFT echo [ WARN ] Could not read v%M14_VERSION% from GitHub - try %M14_TRY% of 5. Retrying ...
rem About 5 seconds. timeout.exe is not used: it fails when the input is redirected.
ping -n 6 127.0.0.1 >nul
goto :verify_loop
