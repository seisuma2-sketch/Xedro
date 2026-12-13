@echo off
rem ======================================================================
rem  1210M14R10 Windows Firewall setup (technical spec section 5.3)
rem
rem  Wi-Fi Direct links (192.168.137.x) are always placed in the PUBLIC
rem  network profile by Windows. If 1210M14R10 is not allowed on public
rem  networks, the Wi-Fi Direct link comes up but TCP 50055 / 50056 never
rem  answer and large files cannot be sent.
rem
rem  This script registers (or repairs) two inbound allow rules for all
rem  profiles (Domain, Private and Public):
rem    "1210M14R10 P2P" : TCP 50055,50056 for the 1210M14R10.exe only
rem                       (other programs that bind these ports are not allowed)
rem    "1210M14R10 App" : the 1210M14R10.exe next to this script
rem  Existing inbound rules for the same exe (including the Block rules that
rem  Windows creates when its firewall prompt was cancelled) are removed
rem  first, because a Block rule always wins over an Allow rule.
rem
rem  This is run by the user, not by the app: the app itself never starts
rem  netsh (CLAUDE.md section 5). Administrator rights are required; the
rem  script asks for them (UAC) when started normally.
rem
rem  Usage : double-click firewall_allow.bat  [/nopause]
rem  Note  : this file is intentionally ASCII only (cmd.exe parses batch
rem          files in the OEM code page; multibyte text can break parsing)
rem ======================================================================
setlocal EnableExtensions
set "M14_NOPAUSE=0"
if /i "%~1"=="/nopause" set "M14_NOPAUSE=1"
set "M14_EXIT_CODE=0"

echo.
echo  Xedro // FIREWALL SETUP
echo  ----------------------------------------------------------------

rem Administrator check: "net session" succeeds only in an elevated prompt.
net session >nul 2>&1
if errorlevel 1 (
    echo [ WAIT ] Administrator rights are required. Asking Windows ...
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -ArgumentList '%~1' -Verb RunAs" >nul 2>&1
    if errorlevel 1 (
        echo [ FAIL ] Could not start as administrator. Right-click this file and choose "Run as administrator".
        set "M14_EXIT_CODE=1"
    ) else (
        echo [ INFO ] Continued in the administrator window.
    )
    goto :finish
)

rem Installed copy (Velopack): this script sits next to Xedro.exe in ...\Xedro\current.
set "M14_EXE=%~dp0Xedro.exe"
if not exist "%M14_EXE%" set "M14_EXE=%LOCALAPPDATA%\Xedro\current\Xedro.exe"
if not exist "%M14_EXE%" (
    echo [ FAIL ] Xedro.exe was not found next to this script or in %LOCALAPPDATA%\Xedro\current
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ INFO ] Program: %M14_EXE%

echo [ WAIT ] Removing old Xedro / 1210M14R10 rules ...
rem Remove both current Xedro rules and legacy 1210M14R10 rules for clean migration.
netsh advfirewall firewall delete rule name="Xedro P2P" >nul 2>&1
netsh advfirewall firewall delete rule name="Xedro App" >nul 2>&1
netsh advfirewall firewall delete rule name="1210M14R10 P2P" >nul 2>&1
netsh advfirewall firewall delete rule name="1210M14R10 App" >nul 2>&1
rem Rules that Windows created from its own prompt for this exe (Allow or Block, any name).
netsh advfirewall firewall delete rule name=all dir=in program="%M14_EXE%" >nul 2>&1
echo [ OK ] Old rules removed (if any).

echo [ WAIT ] Adding inbound rules for all profiles ...
netsh advfirewall firewall add rule name="Xedro P2P" dir=in action=allow program="%M14_EXE%" protocol=TCP localport=50055,50056 profile=any enable=yes >nul
if errorlevel 1 (
    echo [ FAIL ] Could not add the rule "Xedro P2P".
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] Added: Xedro P2P  (TCP 50055,50056, Xedro.exe only, all profiles)

netsh advfirewall firewall add rule name="Xedro App" dir=in action=allow program="%M14_EXE%" profile=any enable=yes >nul
if errorlevel 1 (
    echo [ FAIL ] Could not add the rule "Xedro App".
    set "M14_EXIT_CODE=1"
    goto :finish
)
echo [ OK ] Added: Xedro App  (program, all profiles)
echo [ OK ] Done. Wi-Fi Direct transfers can now reach this PC.

:finish
echo  ----------------------------------------------------------------
if "%M14_NOPAUSE%"=="0" pause
exit /b %M14_EXIT_CODE%
