@echo off
rem Compile doang. Hasilnya di folder build\
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1"
pause
