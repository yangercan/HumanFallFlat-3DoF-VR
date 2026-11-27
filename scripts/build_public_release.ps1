param(
    [string]$GameDir = "E:\SteamLibrary\steamapps\common\Human Fall Flat",
    [string]$OutRoot = "",
    [string]$Version = "0.3.0"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutRoot)) {
    $OutRoot = Join-Path $RepoRoot "release"
}

$PackageName = "HFFVR-v$Version-Public"
$PkgDir = Join-Path $OutRoot $PackageName
$ZipPath = Join-Path $OutRoot "$PackageName.zip"
$GameFilesDir = Join-Path $PkgDir "GameFiles"
$PatcherOutDir = Join-Path $PkgDir "Patcher"

function Assert-FileExists {
    param([string]$Path, [string]$Label)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Required $Label not found: $Path"
    }
}

Write-Host "[HFFVR Public Packager] Building HFFVR.Plugin (Release) and HFFVR.Patcher (net48 Release)..."

dotnet build (Join-Path $RepoRoot "src\HFFVR.Plugin\HFFVR.Plugin.csproj") -c Release --no-incremental
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build HFFVR.Plugin (Release) failed!"
}

$pluginDll = Join-Path $RepoRoot "src\HFFVR.Plugin\bin\Release\net46\HFFVR.Plugin.dll"
Assert-FileExists -Path $pluginDll -Label "Release HFFVR.Plugin.dll"

dotnet build (Join-Path $RepoRoot "src\HFFVR.Patcher\HFFVR.Patcher.csproj") -c Release -f net48 --no-incremental
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build HFFVR.Patcher (net48 Release) failed!"
}

$patcherOut = Join-Path $RepoRoot "src\HFFVR.Patcher\bin\Release\net48"
$patcherExe = Join-Path $patcherOut "HFFVR.Patcher.exe"
$assetsToolsDll = Join-Path $patcherOut "AssetsTools.NET.dll"
$classdataTpk = Join-Path $patcherOut "classdata.tpk"
Assert-FileExists -Path $patcherExe -Label "Release HFFVR.Patcher.exe"
Assert-FileExists -Path $assetsToolsDll -Label "AssetsTools.NET.dll"
Assert-FileExists -Path $classdataTpk -Label "classdata.tpk"

# Validate redistributable runtime & loader files (NO copyrighted game files!)
$ReqFiles = @(
    @{ Path = (Join-Path $GameDir "winhttp.dll"); Label = "Doorstop winhttp.dll" },
    @{ Path = (Join-Path $GameDir "doorstop_config.ini"); Label = "doorstop_config.ini" },
    @{ Path = (Join-Path $GameDir ".doorstop_version"); Label = ".doorstop_version" },
    @{ Path = (Join-Path $GameDir "opencomposite.ini"); Label = "opencomposite.ini compat config" },
    @{ Path = (Join-Path $GameDir "Human_Data\Plugins\openvr_api.dll"); Label = "Valve 32-bit openvr_api.dll" },
    @{ Path = (Join-Path $GameDir "BepInEx\core\BepInEx.dll"); Label = "BepInEx.dll" },
    @{ Path = (Join-Path $GameDir "BepInEx\config\com.vrmod.humanfallflat.cfg"); Label = "com.vrmod.humanfallflat.cfg" }
)
foreach ($item in $ReqFiles) {
    Assert-FileExists -Path $item.Path -Label $item.Label
}

if (Test-Path -LiteralPath $PkgDir) {
    Remove-Item -LiteralPath $PkgDir -Recurse -Force
}
if (Test-Path -LiteralPath $ZipPath) {
    Remove-Item -LiteralPath $ZipPath -Force
}

$null = New-Item -ItemType Directory -Path $GameFilesDir -Force
$null = New-Item -ItemType Directory -Path $PatcherOutDir -Force

function Copy-FileToRelative {
    param([string]$SrcFile, [string]$DestRoot, [string]$RelativePath)
    $destPath = Join-Path $DestRoot $RelativePath
    $destParent = Split-Path -Parent $destPath
    if (-not (Test-Path -LiteralPath $destParent)) {
        $null = New-Item -ItemType Directory -Path $destParent -Force
    }
    Copy-Item -LiteralPath $SrcFile -Destination $destPath -Force
}

# Copy non-game-copyrighted files ONLY (explicitly NO UnityPlayer.dll and NO globalgamemanagers)
$DirectCopies = @(
    "winhttp.dll",
    "doorstop_config.ini",
    ".doorstop_version",
    "opencomposite.ini",
    "Human_Data\Plugins\openvr_api.dll"
)
foreach ($rel in $DirectCopies) {
    Copy-FileToRelative -SrcFile (Join-Path $GameDir $rel) -DestRoot $GameFilesDir -RelativePath $rel
}

Copy-FileToRelative -SrcFile $pluginDll -DestRoot $GameFilesDir -RelativePath "BepInEx\plugins\HFFVR\HFFVR.Plugin.dll"

$bepCoreDlls = Get-ChildItem -LiteralPath (Join-Path $GameDir "BepInEx\core") -Filter "*.dll" -File
foreach ($dll in $bepCoreDlls) {
    Copy-FileToRelative -SrcFile $dll.FullName -DestRoot $GameFilesDir -RelativePath ("BepInEx\core\" + $dll.Name)
}

# Copy Patcher + AssetsTools.NET.dll + classdata.tpk (runs on built-in Windows .NET Framework 4.8)
Copy-Item -LiteralPath $patcherExe -Destination (Join-Path $PatcherOutDir "HFFVR.Patcher.exe") -Force
Copy-Item -LiteralPath $assetsToolsDll -Destination (Join-Path $PatcherOutDir "AssetsTools.NET.dll") -Force
Copy-Item -LiteralPath $classdataTpk -Destination (Join-Path $PatcherOutDir "classdata.tpk") -Force

# Guarantee safe defaults in packaged config
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$cfgSrc = Join-Path $GameDir "BepInEx\config\com.vrmod.humanfallflat.cfg"
$cfgText = [System.IO.File]::ReadAllText($cfgSrc, [System.Text.Encoding]::UTF8)
$cfgText = [System.Text.RegularExpressions.Regex]::Replace($cfgText, '(?m)^ForceVRPatchesWithoutHMD\s*=.*$', 'ForceVRPatchesWithoutHMD = false')
$cfgText = [System.Text.RegularExpressions.Regex]::Replace($cfgText, '(?m)^RuntimeBackend\s*=.*$', 'RuntimeBackend = Auto')
if ($cfgText -notmatch '(?m)^ForceVRPatchesWithoutHMD\s*=\s*false\r?$' -or $cfgText -notmatch '(?m)^RuntimeBackend\s*=\s*Auto\r?$') {
    throw "Failed to enforce ForceVRPatchesWithoutHMD = false and RuntimeBackend = Auto!"
}
$cfgDest = Join-Path $GameFilesDir "BepInEx\config\com.vrmod.humanfallflat.cfg"
$null = New-Item -ItemType Directory -Path (Split-Path -Parent $cfgDest) -Force
[System.IO.File]::WriteAllText($cfgDest, $cfgText, $utf8NoBom)

function Write-BatchFile {
    param([string]$Path, [string]$Content)
    $crlf = $Content -replace "`r?`n", "`r`n"
    [System.IO.File]::WriteAllText($Path, $crlf, $utf8NoBom)
}

# Bilingual One-Click Installer (runs HFFVR.Patcher.exe locally on user's own game files)
$InstallBat = @'
@echo off
chcp 65001 >nul
setlocal EnableExtensions DisableDelayedExpansion

set "SCRIPT_DIR=%~dp0"
if "%SCRIPT_DIR:~-1%"=="\" set "SCRIPT_DIR=%SCRIPT_DIR:~0,-1%"

set "AUTO_YES=0"
set "GAME_DIR="

for %%A in (%*) do (
    if /I "%%~A"=="/Y" (
        set "AUTO_YES=1"
    ) else if /I "%%~A"=="-y" (
        set "AUTO_YES=1"
    ) else if not defined GAME_DIR (
        set "GAME_DIR=%%~A"
    )
)

echo ============================================================================
echo   Human: Fall Flat 3DoF VR Mod - 一键安装 / One-Click Installer
echo ============================================================================
echo.

if not defined GAME_DIR if exist "%SCRIPT_DIR%\Human.exe" set "GAME_DIR=%SCRIPT_DIR%"
if not defined GAME_DIR if exist "E:\SteamLibrary\steamapps\common\Human Fall Flat\Human.exe" set "GAME_DIR=E:\SteamLibrary\steamapps\common\Human Fall Flat"
if not defined GAME_DIR if exist "C:\Program Files (x86)\Steam\steamapps\common\Human Fall Flat\Human.exe" set "GAME_DIR=C:\Program Files (x86)\Steam\steamapps\common\Human Fall Flat"
if not defined GAME_DIR if exist "D:\SteamLibrary\steamapps\common\Human Fall Flat\Human.exe" set "GAME_DIR=D:\SteamLibrary\steamapps\common\Human Fall Flat"

if not defined GAME_DIR (
    if "%AUTO_YES%"=="1" (
        echo [错误 / ERROR] 未找到游戏目录，请传入 Human Fall Flat 文件夹路径。
        echo                 Game folder not found. Please pass Human Fall Flat path.
        goto :end_fail
    )
    echo 未自动检测到《人类一败涂地》目录 / Game folder not auto-detected.
    echo 请将游戏文件夹拖入窗口后按回车 / Drag Human Fall Flat folder here and press Enter:
    set /p "GAME_DIR=游戏目录 / Game Path: "
)

if not defined GAME_DIR (
    echo [错误 / ERROR] 未输入有效目录 / No valid path entered.
    goto :end_fail
)
set "GAME_DIR=%GAME_DIR:"=%"
if "%GAME_DIR:~-1%"=="\" set "GAME_DIR=%GAME_DIR:~0,-1%"

if not exist "%GAME_DIR%\Human.exe" (
    echo [错误 / ERROR] 未找到 Human.exe / Human.exe not found in:
    echo                 "%GAME_DIR%"
    goto :end_fail
)
if not exist "%GAME_DIR%\Human_Data\globalgamemanagers" (
    echo [错误 / ERROR] 未找到 Human_Data\globalgamemanagers / File not found in:
    echo                 "%GAME_DIR%"
    goto :end_fail
)
if not exist "%GAME_DIR%\UnityPlayer.dll" (
    echo [错误 / ERROR] 未找到 UnityPlayer.dll / UnityPlayer.dll not found in:
    echo                 "%GAME_DIR%"
    goto :end_fail
)
if not exist "%SCRIPT_DIR%\Patcher\HFFVR.Patcher.exe" (
    echo [错误 / ERROR] 安装包不完整，缺少 Patcher\HFFVR.Patcher.exe / Missing HFFVR.Patcher.exe
    goto :end_fail
)
if not exist "%SCRIPT_DIR%\GameFiles\BepInEx\plugins\HFFVR\HFFVR.Plugin.dll" (
    echo [错误 / ERROR] 安装包不完整，缺少 HFFVR.Plugin.dll / Missing HFFVR.Plugin.dll
    goto :end_fail
)

tasklist /FI "IMAGENAME eq Human.exe" 2>nul | find /I "Human.exe" >nul
if "%ERRORLEVEL%"=="0" (
    echo [错误 / ERROR] 检测到 Human.exe 正在运行，请先关闭游戏。
    echo                 Human.exe is running. Please close the game first.
    goto :end_fail
)

echo [1/3] 目标游戏目录 / Target Game Dir: "%GAME_DIR%"
echo [2/3] 复制 BepInEx 与 VR 插件文件 / Copying BepInEx and VR plugin files...

xcopy "%SCRIPT_DIR%\GameFiles\*" "%GAME_DIR%\" /E /Y /I /Q >nul
if errorlevel 1 (
    echo [错误 / ERROR] 复制文件失败，请检查权限或文件占用。
    echo                 Failed to copy mod files. Check permissions or file locks.
    goto :end_fail
)

echo [3/3] 自动备份原版并打入 VR 适配补丁 / Backing up vanilla files and patching locally...
"%SCRIPT_DIR%\Patcher\HFFVR.Patcher.exe" --game "%GAME_DIR%" --openvr "%GAME_DIR%\Human_Data\Plugins\openvr_api.dll"
if errorlevel 1 (
    echo [错误 / ERROR] 本地补丁执行失败，请检查上述错误信息。
    echo                 Local patcher failed. See error details above.
    goto :end_fail
)

set "VERIFY_OK=1"
if not exist "%GAME_DIR%\winhttp.dll" set "VERIFY_OK=0"
if not exist "%GAME_DIR%\doorstop_config.ini" set "VERIFY_OK=0"
if not exist "%GAME_DIR%\opencomposite.ini" set "VERIFY_OK=0"
if not exist "%GAME_DIR%\Human_Data\Plugins\openvr_api.dll" set "VERIFY_OK=0"
if not exist "%GAME_DIR%\BepInEx\plugins\HFFVR\HFFVR.Plugin.dll" set "VERIFY_OK=0"

if "%VERIFY_OK%"=="0" (
    echo [错误 / ERROR] 安装校验失败，部分核心文件缺失 / Verification failed: missing core files.
    goto :end_fail
)

echo.
echo [完成 / DONE] VR Mod 安装成功！ / VR Mod installed successfully!
echo   - 本 Mod 不集成 OpenComposite，将自动适配系统 SteamVR 或外置 OpenComposite + VDXR
echo     OpenComposite is not bundled; works with active SteamVR or external OpenComposite + VDXR.
echo   - 如需还原原版，运行“一键恢复原版.bat”即可 / To uninstall, run 一键恢复原版.bat.
goto :end_ok

:end_ok
if "%AUTO_YES%"=="0" pause
exit /b 0

:end_fail
if "%AUTO_YES%"=="0" pause
exit /b 1
'@

Write-BatchFile -Path (Join-Path $PkgDir "一键安装VR_Mod.bat") -Content $InstallBat

# Bilingual One-Click Uninstaller
$RestoreBat = @'
@echo off
chcp 65001 >nul
setlocal EnableExtensions DisableDelayedExpansion

set "SCRIPT_DIR=%~dp0"
if "%SCRIPT_DIR:~-1%"=="\" set "SCRIPT_DIR=%SCRIPT_DIR:~0,-1%"

set "AUTO_YES=0"
set "GAME_DIR="

for %%A in (%*) do (
    if /I "%%~A"=="/Y" (
        set "AUTO_YES=1"
    ) else if /I "%%~A"=="-y" (
        set "AUTO_YES=1"
    ) else if not defined GAME_DIR (
        set "GAME_DIR=%%~A"
    )
)

echo ============================================================================
echo   Human: Fall Flat 3DoF VR Mod - 一键恢复原版 / One-Click Restore Vanilla
echo ============================================================================
echo.

if not defined GAME_DIR if exist "%SCRIPT_DIR%\Human.exe" set "GAME_DIR=%SCRIPT_DIR%"
if not defined GAME_DIR if exist "E:\SteamLibrary\steamapps\common\Human Fall Flat\Human.exe" set "GAME_DIR=E:\SteamLibrary\steamapps\common\Human Fall Flat"
if not defined GAME_DIR if exist "C:\Program Files (x86)\Steam\steamapps\common\Human Fall Flat\Human.exe" set "GAME_DIR=C:\Program Files (x86)\Steam\steamapps\common\Human Fall Flat"
if not defined GAME_DIR if exist "D:\SteamLibrary\steamapps\common\Human Fall Flat\Human.exe" set "GAME_DIR=D:\SteamLibrary\steamapps\common\Human Fall Flat"

if not defined GAME_DIR (
    if "%AUTO_YES%"=="1" (
        echo [错误 / ERROR] 未找到游戏目录，请传入 Human Fall Flat 文件夹路径。
        echo                 Game folder not found. Please pass Human Fall Flat path.
        goto :end_fail
    )
    echo 未自动检测到《人类一败涂地》目录 / Game folder not auto-detected.
    echo 请将游戏文件夹拖入窗口后按回车 / Drag Human Fall Flat folder here and press Enter:
    set /p "GAME_DIR=游戏目录 / Game Path: "
)

if not defined GAME_DIR (
    echo [错误 / ERROR] 未输入有效目录 / No valid path entered.
    goto :end_fail
)
set "GAME_DIR=%GAME_DIR:"=%"
if "%GAME_DIR:~-1%"=="\" set "GAME_DIR=%GAME_DIR:~0,-1%"

if not exist "%GAME_DIR%\Human.exe" (
    echo [错误 / ERROR] 未找到 Human.exe / Human.exe not found in:
    echo                 "%GAME_DIR%"
    goto :end_fail
)

tasklist /FI "IMAGENAME eq Human.exe" 2>nul | find /I "Human.exe" >nul
if "%ERRORLEVEL%"=="0" (
    echo [错误 / ERROR] 检测到 Human.exe 正在运行，请先关闭游戏。
    echo                 Human.exe is running. Please close the game first.
    goto :end_fail
)

echo [1/3] 目标游戏目录 / Target Game Dir: "%GAME_DIR%"
echo [2/3] 正在从 .bak 备份恢复原版文件 / Restoring vanilla files from .bak backups...

if exist "%GAME_DIR%\UnityPlayer.dll.bak" (
    copy /Y "%GAME_DIR%\UnityPlayer.dll.bak" "%GAME_DIR%\UnityPlayer.dll" >nul || goto :restore_err
    del /F /Q "%GAME_DIR%\UnityPlayer.dll.bak" >nul
    echo       - 已从 .bak 恢复原版 / Restored from .bak: UnityPlayer.dll
) else (
    echo       - 未找到 UnityPlayer.dll.bak，跳过还原 / No UnityPlayer.dll.bak found, skipped.
)

if exist "%GAME_DIR%\Human_Data\globalgamemanagers.bak" (
    copy /Y "%GAME_DIR%\Human_Data\globalgamemanagers.bak" "%GAME_DIR%\Human_Data\globalgamemanagers" >nul || goto :restore_err
    del /F /Q "%GAME_DIR%\Human_Data\globalgamemanagers.bak" >nul
    echo       - 已从 .bak 恢复原版 / Restored from .bak: Human_Data\globalgamemanagers
) else (
    echo       - 未找到 globalgamemanagers.bak，跳过还原 / No globalgamemanagers.bak found, skipped.
)

echo [3/3] 正在清理 VR Mod 附加文件 / Removing VR Mod files...
if exist "%GAME_DIR%\winhttp.dll" del /F /Q "%GAME_DIR%\winhttp.dll"
if exist "%GAME_DIR%\doorstop_config.ini" del /F /Q "%GAME_DIR%\doorstop_config.ini"
if exist "%GAME_DIR%\.doorstop_version" del /F /Q "%GAME_DIR%\.doorstop_version"
if exist "%GAME_DIR%\opencomposite.ini" del /F /Q "%GAME_DIR%\opencomposite.ini"
if exist "%GAME_DIR%\BepInEx" rmdir /S /Q "%GAME_DIR%\BepInEx"
if exist "%GAME_DIR%\Human_Data\Plugins\openvr_api.dll" del /F /Q "%GAME_DIR%\Human_Data\Plugins\openvr_api.dll"
if exist "%GAME_DIR%\Human_Data\Plugins\VDXR" rmdir /S /Q "%GAME_DIR%\Human_Data\Plugins\VDXR"

set "CLEAN_OK=1"
if exist "%GAME_DIR%\winhttp.dll" set "CLEAN_OK=0"
if exist "%GAME_DIR%\doorstop_config.ini" set "CLEAN_OK=0"
if exist "%GAME_DIR%\opencomposite.ini" set "CLEAN_OK=0"
if exist "%GAME_DIR%\BepInEx" set "CLEAN_OK=0"
if exist "%GAME_DIR%\Human_Data\Plugins\openvr_api.dll" set "CLEAN_OK=0"
if exist "%GAME_DIR%\Human_Data\Plugins\VDXR" set "CLEAN_OK=0"

if "%CLEAN_OK%"=="0" (
    echo [警告 / WARN] 部分文件可能被占用，请关闭游戏相关程序后重试。
    echo                Some files may still be locked; close any running apps and retry.
    goto :end_fail
)

echo.
echo [完成 / DONE] 已成功恢复为纯净原版！ / Vanilla game restored successfully!
goto :end_ok

:restore_err
echo [错误 / ERROR] 恢复原版文件失败，请检查文件占用或权限。
echo                 Restore failed. Check permissions or file locks.
goto :end_fail

:end_ok
if "%AUTO_YES%"=="0" pause
exit /b 0

:end_fail
if "%AUTO_YES%"=="0" pause
exit /b 1
'@

Write-BatchFile -Path (Join-Path $PkgDir "一键恢复原版.bat") -Content $RestoreBat

# Concise Bilingual Guide
$GuideTxt = @'
《人类一败涂地 (Human: Fall Flat)》3DoF VR Mod 使用说明（中英双语）
================================================================================

【中文说明】
适用版本：Steam《Human: Fall Flat》（Unity 2017.4.13f1 x86 32位 Mono）
运行时说明：本 Mod 不集成 OpenComposite，自动适配系统当前 SteamVR 或外置 OpenComposite + VDXR。
说明：本公开包不含任何游戏本体文件；安装脚本会自动备份并本地修补你的正版游戏文件。

1. 一键安装：
   关闭游戏 -> 解压本包 -> 双击运行“一键安装VR_Mod.bat”（未自动找到路径时，将 Human Fall Flat 文件夹拖入窗口回车即可）。
2. 启动游玩：
   - 若用 VDXR（不经过 SteamVR）：在 Virtual Desktop Streamer 将 OpenXR Runtime 设为 VDXR，并用你自己的 OpenComposite Switcher 切换至 OpenComposite。
   - 若用 SteamVR：保持默认直接连头显即可。
   - 戴好头显，从 Steam 或 VD 启动游戏即进入 VR（未连头显自动回退 2D；Steam 启动项加 -novr 可临时用 2D 模式）。
3. 快捷键与配置：
   - F5：视角回中并拉回 UI 面板  |  F6：切换第三人称/实验性第一人称  |  F7：重连 VR  |  Q / E：键盘快速转向
   - 配置文件：<游戏目录>\BepInEx\config\com.vrmod.humanfallflat.cfg
4. 一键恢复原版：
   关闭游戏 -> 双击运行“一键恢复原版.bat”，即可自动从 .bak 还原原版并删除全部 Mod 文件。

--------------------------------------------------------------------------------

[English Guide]
Target Version: Steam "Human: Fall Flat" (Unity 2017.4.13f1 x86 Mono)
Runtime Note: OpenComposite is NOT bundled. Automatically adapts to your active SteamVR or external OpenComposite + VDXR.
Copyright Note: This public release contains NO copyrighted game files; the installer backs up and patches your own Steam files locally.

1. Install:
   Close the game -> extract archive -> run "一键安装VR_Mod.bat" (drag your "Human Fall Flat" folder into the window if not auto-detected).
2. Play:
   - For VDXR (no SteamVR): set Virtual Desktop Streamer OpenXR Runtime = VDXR, and enable OpenComposite in your OpenComposite Switcher.
   - For SteamVR: keep SteamVR active.
   - Connect your headset and launch the game from Steam or VD (falls back to 2D if no HMD is connected; add -novr launch option to force 2D).
3. Hotkeys & Config:
   - F5: Recenter VR & UI  |  F6: Toggle 3rd/1st person  |  F7: Retry VR  |  Q / E: Keyboard snap turn
   - Config: <GameDir>\BepInEx\config\com.vrmod.humanfallflat.cfg
4. Restore Vanilla:
   Close the game -> run "一键恢复原版.bat" to restore .bak backups and remove all mod files.
'@

[System.IO.File]::WriteAllText((Join-Path $PkgDir "安装与使用说明.txt"), ($GuideTxt -replace "`r?`n", "`r`n"), $utf8NoBom)

# Double-check NO copyrighted game files exist inside $PkgDir
$forbidden = Get-ChildItem -LiteralPath $PkgDir -Recurse -File | Where-Object {
    $_.Name -match '^(UnityPlayer\.dll|globalgamemanagers|vrclient\.dll|applist\.json)$'
}
if ($forbidden) {
    throw "Forbidden file found in public release: $($forbidden.FullName -join ', ')"
}

Write-Host "[HFFVR Public Packager] Compressing archive: $ZipPath"
Compress-Archive -Path $PkgDir -DestinationPath $ZipPath -Force

$zipItem = Get-Item -LiteralPath $ZipPath
$pkgFiles = Get-ChildItem -LiteralPath $PkgDir -Recurse -File
Write-Host "[HFFVR Public Packager] Done! Packaged $($pkgFiles.Count) files (ZERO copyrighted game binaries):"
Write-Host "  Folder: $PkgDir"
Write-Host "  Zip:    $ZipPath ($([Math]::Round($zipItem.Length / 1MB, 2)) MB)"
