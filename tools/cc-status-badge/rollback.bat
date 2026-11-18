@echo off
rem Claude Code status badge: Rollback
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0cc-status-badge.ps1" -Action Rollback
if not "%~1"=="/nopause" pause
