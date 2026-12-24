@echo off
setlocal
title SyncGuard

rem Installs or updates the SyncGuard mod for Warhammer 40,000: Rogue Trader.
rem It only copies three files into the game's mod folder of the current user.

set "SRC=%~dp0SyncGuard"
set "GAMEDATA=%USERPROFILE%\AppData\LocalLow\Owlcat Games\Warhammer 40000 Rogue Trader"
set "DST=%GAMEDATA%\UnityModManager\SyncGuard"

if not exist "%SRC%\SyncGuard.dll" goto notunpacked
if not exist "%GAMEDATA%\" goto nogame

set "RUNNING="
tasklist /FI "IMAGENAME eq WH40KRT.exe" 2>nul | find /I "WH40KRT.exe" >nul
if not errorlevel 1 set "RUNNING=1"

if not exist "%DST%\" mkdir "%DST%"
if not exist "%DST%\" goto copyfailed
copy /Y "%SRC%\Info.json" "%DST%\" >nul
if errorlevel 1 goto copyfailed
copy /Y "%SRC%\SyncGuard.pdb" "%DST%\" >nul
if errorlevel 1 goto copyfailed
del /Q "%DST%\SyncGuard.update" >nul 2>nul
if exist "%SRC%\SyncGuard.update" (
    copy /Y "%SRC%\SyncGuard.update" "%DST%\" >nul
    if errorlevel 1 goto copyfailed
)
copy /Y "%SRC%\SyncGuard.dll" "%DST%\" >nul
if errorlevel 1 goto copyfailed
del /Q "%DST%\SyncGuard.dll.*.cache*" >nul 2>nul

echo SyncGuard is installed in:
echo   "%DST%"
echo.
if defined RUNNING goto whilerunning
echo It loads the next time the game starts.
goto everyone

:whilerunning
echo The game is running. A mod of version 0.6.3 or newer loads the new files
echo by itself within a few seconds, or as soon as you leave the co-op room.
echo If the mod in the game is older than that, restart the game.

:everyone
echo Every player of the session needs the mod.
goto done

:notunpacked
echo Unpack the whole archive into a folder first, then run install.bat from that folder.
goto failed

:nogame
echo The game's data folder was not found:
echo   "%GAMEDATA%"
echo.
echo Start Warhammer 40,000: Rogue Trader once, close it and run install.bat again.
goto failed

:copyfailed
echo Could not copy the files to:
echo   "%DST%"
goto failed

:done
echo.
pause
exit /b 0

:failed
echo.
pause
exit /b 1
