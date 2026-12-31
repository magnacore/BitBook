@rem SPDX-License-Identifier: GPL-3.0-or-later
@echo off
rem Starts BitBook @VERSION@ from the folder this file is in.
if not exist "%~dp0app\BitBook.Desktop.exe" goto notunpacked
if not exist "%SystemRoot%\System32\vcruntime140.dll" goto needsruntime
start "" "%~dp0app\BitBook.Desktop.exe" %*
exit /b 0

:notunpacked
echo.
echo   BitBook has to be unpacked first.
echo   Right-click the zip file, choose "Extract All...", and start BitBook from the new folder.
echo.
pause
exit /b 1

:needsruntime
echo.
echo   BitBook needs a free component from Microsoft that this computer doesn't have:
echo   the Visual C++ Redistributable. Download and install it, then start BitBook again:
echo.
echo     https://aka.ms/vs/17/release/vc_redist.x64.exe
echo.
pause
exit /b 1
