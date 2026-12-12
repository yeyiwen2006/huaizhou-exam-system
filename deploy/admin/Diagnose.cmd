@echo off
chcp 65001 >nul
cd /d "%~dp0"
"%~dp0cli\Exam.Cli.exe" diagnose
set "exam_exit=%errorlevel%"
pause
exit /b %exam_exit%
