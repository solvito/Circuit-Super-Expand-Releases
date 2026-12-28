@echo off
setlocal
cd /d "%~dp0..\..\"
set "PYTHONHOME="
set "PYTHONPATH="
".venv\Scripts\python.exe" -E -s "scripts\expand_edition_launcher.py" %*
set "cse_choice_exit=%errorlevel%"
if not "%cse_choice_exit%"=="0" pause
exit /b %cse_choice_exit%
