@echo off
setlocal
title SyncGuard

rem Removes the SyncGuard mod: its three files, its settings and the copies of the DLL
rem that the game's mod manager keeps next to it.

set "DST=%USERPROFILE%\AppData\LocalLow\Owlcat Games\Warhammer 40000 Rogue Trader\UnityModManager\SyncGuard"

if not exist "%DST%\" goto notinstalled

tasklist /FI "IMAGENAME eq WH40KRT.exe" 2>nul | find /I "WH40KRT.exe" >nul
if not errorlevel 1 goto running

del /Q "%DST%\SyncGuard.dll" "%DST%\SyncGuard.pdb" "%DST%\Info.json" "%DST%\SyncGuard.update" "%DST%\Settings.xml" >nul 2>nul
del /Q "%DST%\*.new" "%DST%\*.old" "%DST%\SyncGuard.dll.*.cache*" >nul 2>nul
for %%D in (PreviousVersion PreviousVersion.new PreviousVersion.old) do (
    for %%F in (Info.json SyncGuard.dll SyncGuard.pdb Settings.xml SyncGuard.update SHA256SUMS) do del /Q "%DST%\%%D\%%F" >nul 2>nul
    rmdir "%DST%\%%D" >nul 2>nul
)
rmdir "%DST%" >nul 2>nul
if exist "%DST%\SyncGuard.dll" goto removefailed

echo SyncGuard is removed.
goto done

:notinstalled
echo SyncGuard is not installed, there is nothing to remove.
goto done

:running
echo The game is running. Close it and run uninstall.bat again.
goto failed

:removefailed
echo Could not remove the files in:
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
