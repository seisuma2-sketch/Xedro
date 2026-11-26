@echo off
rem ======================================================================
rem  1210M14R10 Velopack release builder (technical spec section 8.2)
rem
rem  Builds an auto-updating release (Setup.exe, Portable.zip, full and
rem  delta .nupkg) into .\Releases, and optionally uploads it to GitHub
rem  Releases so that installed copies update themselves.
rem
rem  1. dotnet publish (Release / win-x64 / self-contained / single file)
rem     with the given version into .\Publish_Velopack (clean folder:
rem     no logs, received files or trusted peers are ever packaged)
rem  2. Bundle vision_engine.py, settings.json, hand_landmarker.task,
rem     THIRD_PARTY_NOTICES.txt, firewall_allow.bat, README_FIRST.txt and
rem     the embeddable Python runtime (without __pycache__ / *.pyc and
rem     the build stamps), then remove everything else (:prune_dist)
rem  3. /upload only: download the previous release from GitHub so that
rem     vpk can build a small delta package
rem  4. vpk pack  -> .\Releases
rem  5. /upload only: vpk upload github --publish (tag v<version>)
rem  6. /upload only: verify with gh that the release is really published
rem     (not a draft) and has all assets. vpk can exit with 0 even when its
rem     last step (draft -> published) failed, e.g. on a DNS error. A draft
rem     that has all assets is published with gh (up to 5 tries).
rem
rem  Usage : make_velopack_release.bat <version> [/full] [/upload <repo url>] [/nopause]
rem          default: lightweight core installer (Python runtime is built separately
rem                   as Releases\vision-runtime-win-x64.zip for optional download)
rem          /full  : bundle embeddable Python runtime inside the installer
rem          /core  : explicit alias for the default lightweight core mode
rem          example: make_velopack_release.bat 1.0.1
rem          example: make_velopack_release.bat 1.0.1 /full
rem          example: make_velopack_release.bat 1.0.1 /upload https://github.com/owner/name
rem          /upload reads the GitHub token from the GITHUB_TOKEN environment
rem          variable (a token with "contents: write" on that repository).
rem          The token is never written to any file.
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
set "M14_OUTDIR=Publish_Velopack"
set "M14_RELEASEDIR=Releases"
set "M14_VERSION="
set "M14_REPO="
set "M14_UPLOAD=0"
set "M14_NOPAUSE=0"
set "M14_CORE=1"
set "M14_EXIT_CODE=0"

:parse_args
if "%~1"=="" goto :args_done
if /i "%~1"=="/nopause" (
    set "M14_NOPAUSE=1"
    shift
    goto :parse_args
)
if /i "%~1"=="/core" (
    set "M14_CORE=1"
    shift
    goto :parse_args
)
if /i "%~1"=="/full" (
    set "M14_CORE=0"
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
echo  1210M14R10 // VELOPACK RELEASE
echo  ----------------------------------------------------------------

if not defined M14_VERSION (
    echo [ FAIL ] Version is required. Example: make_velopack_release.bat 1.0.1
    set "M14_EXIT_CODE=1"
    goto :finish
)
rem Version must be MAJOR.MINOR.PATCH with decimal digits only.
echo %M14_VERSION%| findstr /r /x "[0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*" >nul
if errorlevel 1 (
    echo [ FAIL ] Version must look like 1.0.1 : %M14_VERSION%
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

if exist "%M14_RELEASEDIR%\%M14_PACKID%-%M14_VERSION%-full.nupkg" (
    echo [ FAIL ] %M14_RELEASEDIR%\%M14_PACKID%-%M14_VERSION%-full.nupkg already exists. Use a newer version.
    set "M14_EXIT_CODE=1"
    goto :finish
)

echo [ WAIT ] Cleaning %M14_OUTDIR% ...
if exist "%M14_OUTDIR%" rmdir /s /q "%M14_OUTDIR%"
if exist "%M14_OUTDIR%" (
    echo [ FAIL ] Could not remove %M14_OUTDIR%.
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] Clean completed.

echo [ WAIT ] dotnet publish %M14_VERSION% - Release / win-x64 / self-contained / single file ...
dotnet publish "%M14_PROJECT%" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:TieredPGO=true -p:Version=%M14_VERSION% -o ./%M14_OUTDIR%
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
if exist "%M14_OUTDIR%\*.pdb" del /q "%M14_OUTDIR%\*.pdb"
echo [ OK ] Publish completed.

echo [ WAIT ] Bundling runtime files ...
for %%F in (vision_engine.py settings.json hand_landmarker.task THIRD_PARTY_NOTICES.txt firewall_allow.bat README_FIRST.txt) do (
    if not exist "%%F" (
        echo [ FAIL ] Required file not found: %%F
        set "M14_EXIT_CODE=1"
        goto :finish
    )
    copy /y "%%F" "%M14_OUTDIR%\" >nul
    if errorlevel 1 (
        echo [ FAIL ] Copy failed: %%F
        set "M14_EXIT_CODE=1"
        goto :finish
    )
    echo [ OK ] Bundled: %%F
)

if "%M14_CORE%"=="1" (
    echo [ INFO ] Core mode ^(default^): omitting bundled Python runtime from the installer ^(separate gesture pack^).
    if exist "%M14_OUTDIR%\hand_landmarker.task" del /q "%M14_OUTDIR%\hand_landmarker.task"
    if not exist "%M14_RELEASEDIR%" mkdir "%M14_RELEASEDIR%"
    call "%M14_SCRIPTDIR%prepare_python_runtime.bat" /nopause /ifneeded
    if not errorlevel 1 (
        echo [ WAIT ] Creating %M14_RELEASEDIR%\vision-runtime-win-x64.zip ...
        if exist "%M14_OUTDIR%_vision_stage" rmdir /s /q "%M14_OUTDIR%_vision_stage"
        robocopy "python_runtime" "%M14_OUTDIR%_vision_stage\python" /E /NFL /NDL /NJH /NJS /NP /XD __pycache__ /XF *.pyc >nul
        if not errorlevel 8 (
            if exist "%M14_OUTDIR%_vision_stage\python\bundle_python_sha256.txt" del /q "%M14_OUTDIR%_vision_stage\python\bundle_python_sha256.txt"
            if exist "%M14_OUTDIR%_vision_stage\python\python_requirements.txt" del /q "%M14_OUTDIR%_vision_stage\python\python_requirements.txt"
            if exist "hand_landmarker.task" copy /y "hand_landmarker.task" "%M14_OUTDIR%_vision_stage\python\" >nul
            tar -a -c -f "%M14_RELEASEDIR%\vision-runtime-win-x64.zip" -C "%M14_OUTDIR%_vision_stage" python
            if not errorlevel 1 echo [ OK ] Created: %M14_RELEASEDIR%\vision-runtime-win-x64.zip
        )
        if exist "%M14_OUTDIR%_vision_stage" rmdir /s /q "%M14_OUTDIR%_vision_stage"
    )
) else (
    call "%M14_SCRIPTDIR%prepare_python_runtime.bat" /nopause /ifneeded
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
    if exist "%M14_OUTDIR%\python\bundle_python_sha256.txt" del /q "%M14_OUTDIR%\python\bundle_python_sha256.txt"
    if exist "%M14_OUTDIR%\python\python_requirements.txt" del /q "%M14_OUTDIR%\python\python_requirements.txt"
    echo [ OK ] Bundled: python ^(embeddable Python runtime^)
)

echo [ WAIT ] Removing files that end users do not need ...
call :prune_dist "%M14_OUTDIR%"
echo [ OK ] Package contents checked.

if not exist "%M14_RELEASEDIR%" mkdir "%M14_RELEASEDIR%"

if "%M14_UPLOAD%"=="1" (
    echo [ WAIT ] Downloading the previous release from %M14_REPO% for the delta package ...
    vpk download github --repoUrl "%M14_REPO%" --token "%GITHUB_TOKEN%" -o "%M14_RELEASEDIR%"
    if errorlevel 1 echo [ WARN ] No previous release downloaded. Only a full package is built.
)

set "M14_ICON_ARGS="
if exist "app.ico" set "M14_ICON_ARGS=-i app.ico"

set "M14_SIGN_ARGS="
if defined M14_SIGN_PARAMS (
    echo [ INFO ] Code signing enabled via M14_SIGN_PARAMS.
    set "M14_SIGN_ARGS=--signParams "%M14_SIGN_PARAMS%""
)

echo [ WAIT ] vpk pack %M14_PACKID% %M14_VERSION% ...
vpk pack -u %M14_PACKID% -v %M14_VERSION% -p "%M14_OUTDIR%" -e 1210M14R10.exe -r win-x64 -o "%M14_RELEASEDIR%" --packTitle 1210M14R10 %M14_ICON_ARGS% %M14_SIGN_ARGS%
if errorlevel 1 (
    echo [ FAIL ] vpk pack failed.
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] Release %M14_VERSION% created in %M14_RELEASEDIR%

if "%M14_UPLOAD%"=="1" (
    echo [ WAIT ] Uploading v%M14_VERSION% to %M14_REPO% ...
    vpk upload github --repoUrl "%M14_REPO%" --token "%GITHUB_TOKEN%" -o "%M14_RELEASEDIR%" --publish --releaseName "1210M14R10 %M14_VERSION%" --tag "v%M14_VERSION%"
    if errorlevel 1 (
        echo [ FAIL ] vpk upload failed.
        set "M14_EXIT_CODE=1"
        goto :finish
    )
    if "%M14_CORE%"=="1" (
        call :upload_vision_pack
        if errorlevel 1 (
            echo [ FAIL ] Failed to upload vision-runtime-win-x64.zip to GitHub Releases.
            set "M14_EXIT_CODE=1"
            goto :finish
        )
    )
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
rem :verify_release
rem  Reads the release v<version> with gh and checks that it is not a draft
rem  and has at least M14_MIN_ASSETS assets (Setup.exe, Portable.zip, full
rem  and delta .nupkg). A complete draft is published with gh release edit.
rem  A draft with missing assets is never published. Network errors are
rem  retried up to 5 times, about 5 seconds apart.
rem  Returns 0 when published, 1 otherwise.
rem ----------------------------------------------------------------------
:verify_release
set "M14_MIN_ASSETS=4"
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

rem ----------------------------------------------------------------------
rem :upload_vision_pack
rem  Attaches Releases\vision-runtime-win-x64.zip to the GitHub Release
rem  v<version> via gh CLI so the lightweight core installer can download
rem  the optional gesture pack on demand.
rem ----------------------------------------------------------------------
:upload_vision_pack
set "M14_VISION_ZIP=%M14_RELEASEDIR%\vision-runtime-win-x64.zip"
if not exist "%M14_VISION_ZIP%" (
    echo [ WARN ] %M14_VISION_ZIP% not found. Skipping separate gesture pack upload.
    exit /b 0
)
set "M14_REPO_SLUG=%M14_REPO:https://github.com/=%"
where gh >nul 2>&1
if errorlevel 1 (
    echo [ FAIL ] gh - GitHub CLI - not found. Cannot upload vision-runtime-win-x64.zip.
    exit /b 1
)
echo [ WAIT ] Uploading %M14_VISION_ZIP% to v%M14_VERSION% ...
gh release upload "v%M14_VERSION%" "%M14_VISION_ZIP%" -R "%M14_REPO_SLUG%" --clobber
if errorlevel 1 exit /b 1
echo [ OK ] Uploaded: vision-runtime-win-x64.zip
exit /b 0
