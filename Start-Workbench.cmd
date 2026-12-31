@echo off
setlocal
rem Open the operator's normal Workbench profile with software rendering available.
if not defined GC_STEAMCMD_ROOT set "GC_STEAMCMD_ROOT=C:\steamCMD"
set "WB="
set "GAME="
for %%L in ("%GC_STEAMCMD_ROOT%" "%ProgramFiles(x86)%\Steam") do (
    if not defined WB if exist "%%~L\steamapps\common\Arma Reforger Tools\Workbench\ArmaReforgerWorkbenchSteamDiag.exe" set "WB=%%~L\steamapps\common\Arma Reforger Tools\Workbench"
    if not defined GAME if exist "%%~L\steamapps\common\Arma Reforger\addons\data\ArmaReforger.gproj" set "GAME=%%~L\steamapps\common\Arma Reforger\addons"
)
if not defined WB (
    echo Cannot find Arma Reforger Tools. Check Steam app 1874910.
    pause
    exit /b 1
)
if not defined GAME (
    echo Cannot find the Arma Reforger game data. Check Steam app 1874880.
    pause
    exit /b 1
)
if not defined GC_WORKSHOP_ADDONS set "GC_WORKSHOP_ADDONS=%USERPROFILE%\Documents\My Games\ArmaReforger\addons"
if exist "%GC_WORKSHOP_ADDONS%\" set "GAME=%GAME%,%GC_WORKSHOP_ADDONS%"
echo Opening "%WB%" with DirectX WARP available.
start "GC Workbench" /D "%WB%" "%WB%\ArmaReforgerWorkbenchSteamDiag.exe" -enableWARP -addonsDir "%GAME%"
