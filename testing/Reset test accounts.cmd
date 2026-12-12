@echo off
echo This closes all TEST accounts and deletes their chats. Your real LanChat is not touched.
pause
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Reset-Test.ps1"
pause
