@echo off
setlocal EnableExtensions DisableDelayedExpansion
title Delta NFD - Personal Color Workshop
if not defined LOCALAPPDATA goto :nohome
set "CW_DATA=%LOCALAPPDATA%\DeltaNFD-ColorWorkshop\instance"
set "CW_ENTRY=%~dp0workshop.py"
echo Personal workshop: http://127.0.0.1:18742/api/color-workshop/v1/
echo Local uploads appear immediately. No service is installed. Ctrl+C stops this window.
echo In the color workshop in Delta NFD, select the local workshop and refresh.
if exist "%~dp0runtime\python.exe" goto :bundled
py -3 -I -B -c "import sqlite3,sys;sys.exit(sys.version_info[:2]<(3,10))" >nul 2>nul
if not errorlevel 1 goto :py
python -I -B -c "import sqlite3,sys;sys.exit(sys.version_info[:2]<(3,10))" >nul 2>nul
if errorlevel 1 goto :missing
python -I -B "%CW_ENTRY%" --data-dir "%CW_DATA%" serve --publish-immediately
goto :done
:py
py -3 -I -B "%CW_ENTRY%" --data-dir "%CW_DATA%" serve --publish-immediately
goto :done
:bundled
"%~dp0runtime\python.exe" -I -B "%CW_ENTRY%" --data-dir "%CW_DATA%" serve --publish-immediately
:done
if not errorlevel 1 exit /b 0
echo Workshop did not start or exited with an error. Check the message above.
echo If port 18742 is occupied, check the existing workshop window; do not close unrelated processes.
goto :fail
:missing
echo Source-only setup: Python 3.10+ with SQLite is required. See README.md.
goto :fail
:nohome
echo A per-user LOCALAPPDATA directory is required.
:fail
pause
exit /b 1
