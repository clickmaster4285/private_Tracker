@echo off
cd /d "%~dp0"
set SCREENGUARD_OWN_CAMERA=0
python api_server.py
pause
