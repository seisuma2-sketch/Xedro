@echo off
rem ======================================================================
rem  1210M14R10 bundled Python runtime builder (technical spec section 8.2)
rem
rem  Builds .\python_runtime : the official Windows embeddable Python
rem  (x64) plus the packages pinned in python_requirements.txt, so that
rem  the distributed app runs vision_engine.py without any Python
rem  installation on the target PC.
rem
rem  1. Download python-<version>-embed-amd64.zip from python.org
rem     (cached in .\python_runtime_cache) and verify its SHA-256
rem  2. Extract to .\python_runtime and enable site-packages in ._pth
rem  3. Install the pinned wheels into python_runtime\Lib\site-packages
rem     with the build PC's Python (pip --target, cp313 / win_amd64)
rem  4. Verify that the bundled python.exe imports cv2 and mediapipe
rem  5. Record the Python SHA-256 and a copy of python_requirements.txt in
rem     python_runtime (used by /ifneeded to detect a stale runtime)
rem
rem  Usage : double-click, or run with /nopause for unattended automation
rem          /ifneeded rebuilds only when python_runtime is missing or was
rem          built from a different Python version / requirements list
rem          (called this way by the offline distribution builder)
rem  Note  : this file is intentionally ASCII only (cmd.exe parses batch
rem          files in the OEM code page; multibyte text can break parsing)
rem ======================================================================
setlocal EnableExtensions
cd /d "%~dp0"

set "M14_NOPAUSE=0"
set "M14_IFNEEDED=0"
for %%A in (%*) do (
    if /i "%%~A"=="/nopause" set "M14_NOPAUSE=1"
    if /i "%%~A"=="/ifneeded" set "M14_IFNEEDED=1"
)

rem Python version, embeddable package SHA-256 (python.org release file list) and ._pth name.
set "M14_PYVER=3.13.17"
set "M14_PYTAG=313"
set "M14_PYSHA256=9e35319bffedab8b36ad44d8f377cb4f1733bcec257a0b6d04d94f01486ddb38"
set "M14_PYZIP=python-%M14_PYVER%-embed-amd64.zip"
set "M14_PYURL=https://www.python.org/ftp/python/%M14_PYVER%/%M14_PYZIP%"
set "M14_CACHE=python_runtime_cache"
set "M14_RUNTIME=python_runtime"
set "M14_REQUIREMENTS=python_requirements.txt"
set "M14_STAMP=%M14_RUNTIME%\bundle_python_sha256.txt"
set "M14_EXIT_CODE=0"

echo.
echo  1210M14R10 // BUNDLED PYTHON RUNTIME  (Python %M14_PYVER% x64)
echo  ----------------------------------------------------------------

if not exist "%M14_REQUIREMENTS%" (
    echo [ FAIL ] %M14_REQUIREMENTS% not found in %CD%
    set "M14_EXIT_CODE=1"
    goto :finish
)

if "%M14_IFNEEDED%"=="1" (
    if exist "%M14_RUNTIME%\python.exe" if exist "%M14_STAMP%" if exist "%M14_RUNTIME%\%M14_REQUIREMENTS%" (
        findstr /x /i /c:"%M14_PYSHA256%" "%M14_STAMP%" >nul 2>&1
        if not errorlevel 1 (
            fc /b "%M14_REQUIREMENTS%" "%M14_RUNTIME%\%M14_REQUIREMENTS%" >nul 2>&1
            if not errorlevel 1 (
                echo [ OK ] %M14_RUNTIME% is up to date, nothing to do.
                goto :finish
            )
        )
    )
    echo [ INFO ] %M14_RUNTIME% is missing or outdated, rebuilding.
)

where curl >nul 2>&1
if errorlevel 1 (
    echo [ FAIL ] curl was not found. Windows 10 1803 or later is required.
    set "M14_EXIT_CODE=1"
    goto :finish
)

where tar >nul 2>&1
if errorlevel 1 (
    echo [ FAIL ] tar was not found. Windows 10 1803 or later is required.
    set "M14_EXIT_CODE=1"
    goto :finish
)

rem The build PC's Python runs pip only (wheels are chosen for cp313 / win_amd64, not for the host).
set "M14_HOSTPY="
for /f "delims=" %%P in ('where python 2^>nul') do (
    if not defined M14_HOSTPY (
        echo %%P | findstr /i "\\WindowsApps\\" >nul
        if errorlevel 1 set "M14_HOSTPY=%%P"
    )
)
if not defined M14_HOSTPY (
    echo [ FAIL ] Python with pip is required on the build PC to download the wheels.
    set "M14_EXIT_CODE=1"
    goto :finish
)
"%M14_HOSTPY%" -m pip --version >nul 2>&1
if errorlevel 1 (
    echo [ FAIL ] pip is not available for %M14_HOSTPY%
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] Build PC Python: %M14_HOSTPY%

if not exist "%M14_CACHE%" mkdir "%M14_CACHE%"
if not exist "%M14_CACHE%\%M14_PYZIP%" (
    echo [ WAIT ] Downloading %M14_PYURL% ...
    curl -L --fail --silent --show-error -o "%M14_CACHE%\%M14_PYZIP%.part" "%M14_PYURL%"
    if errorlevel 1 (
        echo [ FAIL ] Download failed: %M14_PYURL%
        if exist "%M14_CACHE%\%M14_PYZIP%.part" del /q "%M14_CACHE%\%M14_PYZIP%.part"
        set "M14_EXIT_CODE=1"
        goto :finish
    )
    move /y "%M14_CACHE%\%M14_PYZIP%.part" "%M14_CACHE%\%M14_PYZIP%" >nul
)

echo [ WAIT ] Verifying SHA-256 of %M14_PYZIP% ...
set "M14_ACTUAL="
for /f "skip=1 delims=" %%H in ('certutil -hashfile "%M14_CACHE%\%M14_PYZIP%" SHA256') do (
    if not defined M14_ACTUAL set "M14_ACTUAL=%%H"
)
set "M14_ACTUAL=%M14_ACTUAL: =%"
if /i not "%M14_ACTUAL%"=="%M14_PYSHA256%" (
    echo [ FAIL ] SHA-256 mismatch: %M14_ACTUAL%
    echo          expected       : %M14_PYSHA256%
    del /q "%M14_CACHE%\%M14_PYZIP%"
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] SHA-256 verified.

echo [ WAIT ] Extracting to %M14_RUNTIME% ...
if exist "%M14_RUNTIME%" rmdir /s /q "%M14_RUNTIME%"
if exist "%M14_RUNTIME%" (
    echo [ FAIL ] Could not remove %M14_RUNTIME%. Close 1210M14R10.exe and retry.
    set "M14_EXIT_CODE=1"
    goto :finish
)
mkdir "%M14_RUNTIME%"
tar -x -f "%M14_CACHE%\%M14_PYZIP%" -C "%M14_RUNTIME%"
if errorlevel 1 (
    echo [ FAIL ] Could not extract %M14_PYZIP%
    set "M14_EXIT_CODE=1"
    goto :finish
)
if not exist "%M14_RUNTIME%\python.exe" (
    echo [ FAIL ] python.exe is missing after extraction.
    set "M14_EXIT_CODE=1"
    goto :finish
)

rem ._pth: isolated search path (PYTHONPATH and the user site are ignored), plus Lib\site-packages.
(
    echo python%M14_PYTAG%.zip
    echo .
    echo Lib\site-packages
    echo import site
) > "%M14_RUNTIME%\python%M14_PYTAG%._pth"
mkdir "%M14_RUNTIME%\Lib\site-packages"
echo [ OK ] Embeddable Python extracted.

echo [ WAIT ] Installing pinned packages from %M14_REQUIREMENTS% ...
"%M14_HOSTPY%" -m pip install --disable-pip-version-check --no-warn-script-location --no-deps --no-compile --only-binary=:all: --platform win_amd64 --python-version %M14_PYVER% --implementation cp --abi cp%M14_PYTAG% --target "%M14_RUNTIME%\Lib\site-packages" -r "%M14_REQUIREMENTS%"
if errorlevel 1 (
    echo [ FAIL ] pip install failed.
    set "M14_EXIT_CODE=1"
    goto :finish
)

rem Console scripts (f2py.exe etc.) are not used by the app.
if exist "%M14_RUNTIME%\Lib\site-packages\bin" rmdir /s /q "%M14_RUNTIME%\Lib\site-packages\bin"
echo [ OK ] Packages installed.

echo [ WAIT ] Verifying the bundled runtime ...
"%M14_RUNTIME%\python.exe" -c "import importlib.util, sys, types; m = types.ModuleType('matplotlib'); p = types.ModuleType('matplotlib.pyplot'); m.pyplot = p; (sys.modules.setdefault('matplotlib', m), sys.modules.setdefault('matplotlib.pyplot', p)) if importlib.util.find_spec('matplotlib') is None else None; import cv2, mediapipe, numpy; print('[ OK ] Python', sys.version.split()[0], '/ cv2', cv2.__version__, '/ mediapipe', mediapipe.__version__)"
if errorlevel 1 (
    echo [ FAIL ] The bundled python.exe could not import cv2 / mediapipe.
    set "M14_EXIT_CODE=1"
    goto :finish
)

rem The requirements copy is also shipped as the list of bundled package versions.
copy /y "%M14_REQUIREMENTS%" "%M14_RUNTIME%\%M14_REQUIREMENTS%" >nul
if errorlevel 1 (
    echo [ FAIL ] Could not copy %M14_REQUIREMENTS% into %M14_RUNTIME%
    set "M14_EXIT_CODE=1"
    goto :finish
)
> "%M14_STAMP%" echo %M14_PYSHA256%

:finish
echo  ----------------------------------------------------------------
if "%M14_EXIT_CODE%"=="0" (
    echo [ OK ] Bundled Python runtime is ready: %M14_RUNTIME%
) else (
    echo [ FAIL ] Aborted with errors.
)
if "%M14_NOPAUSE%"=="0" pause
exit /b %M14_EXIT_CODE%
