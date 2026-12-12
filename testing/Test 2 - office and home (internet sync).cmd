@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start-Test.ps1" -Scenario Internet
pause
