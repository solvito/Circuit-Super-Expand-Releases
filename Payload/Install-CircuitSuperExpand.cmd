@echo off
setlocal
cd /d "%~dp0"
set "PYTHONHOME="
set "PYTHONPATH="
"%~dp0.venv\Scripts\python.exe" "%~dp0scripts\install_expand_patch.py" %*
set "result=%errorlevel%"
pause
exit /b %result%
