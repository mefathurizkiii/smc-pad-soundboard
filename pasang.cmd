@echo off
rem Compile + pasang ke aplikasi Soundboard yang lagi dipakai (ditutup & dibuka lagi otomatis).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -Install
pause
