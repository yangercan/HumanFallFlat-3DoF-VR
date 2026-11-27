param(
    [string]$GameDir = "E:\SteamLibrary\steamapps\common\Human Fall Flat",
    [string]$OutRoot = "",
    [string]$PackageName = "HFFVR-Quest3-VDXR"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutRoot)) {
    $OutRoot = Join-Path $RepoRoot "release"
}

$PkgDir = Join-Path $OutRoot $PackageName
$ZipPath = Join-Path $OutRoot "$PackageName.zip"
$GameFilesDir = Join-Path $PkgDir "GameFiles"
$OriginalBackupDir = Join-Path $PkgDir "OriginalBackup"

function Assert-FileExists {
    param([string]$Path, [string]$Label)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Required $Label not found: $Path"
    }
}

Write-Host "[HFFVR Packager] Source game directory: $GameDir"
Write-Host "[HFFVR Packager] Output package folder: $PkgDir"

# 1. Validate required source files in the live game directory
$ReqFiles = @(
    @{ Path = (Join-Path $GameDir "winhttp.dll"); Label = "Doorstop winhttp.dll" },
    @{ Path = (Join-Path $GameDir "doorstop_config.ini"); Label = "doorstop_config.ini" },
    @{ Path = (Join-Path $GameDir ".doorstop_version"); Label = ".doorstop_version" },
    @{ Path = (Join-Path $GameDir "UnityPlayer.dll"); Label = "Patched UnityPlayer.dll" },
    @{ Path = (Join-Path $GameDir "UnityPlayer.dll.bak"); Label = "Original UnityPlayer.dll.bak" },
    @{ Path = (Join-Path $GameDir "Human_Data\globalgamemanagers"); Label = "Patched globalgamemanagers" },
    @{ Path = (Join-Path $GameDir "Human_Data\globalgamemanagers.bak"); Label = "Original globalgamemanagers.bak" },
    @{ Path = (Join-Path $GameDir "Human_Data\Plugins\openvr_api.dll"); Label = "32-bit openvr_api.dll" },
    @{ Path = (Join-Path $GameDir "opencomposite.ini"); Label = "opencomposite.ini compat config" },
    @{ Path = (Join-Path $GameDir "BepInEx\core\BepInEx.dll"); Label = "BepInEx.dll" },
    @{ Path = (Join-Path $GameDir "BepInEx\plugins\HFFVR\HFFVR.Plugin.dll"); Label = "HFFVR.Plugin.dll" },
    @{ Path = (Join-Path $GameDir "BepInEx\config\com.vrmod.humanfallflat.cfg"); Label = "com.vrmod.humanfallflat.cfg" }
)

foreach ($item in $ReqFiles) {
    Assert-FileExists -Path $item.Path -Label $item.Label
}

# Ensure .bak files actually differ from the patched files
$unityPatchedHash = (Get-FileHash -LiteralPath (Join-Path $GameDir "UnityPlayer.dll") -Algorithm SHA256).Hash
$unityBakHash = (Get-FileHash -LiteralPath (Join-Path $GameDir "UnityPlayer.dll.bak") -Algorithm SHA256).Hash
if ($unityPatchedHash -eq $unityBakHash) {
    throw "UnityPlayer.dll and UnityPlayer.dll.bak have identical SHA256 ($unityPatchedHash)! Refusing to package without a clean original backup."
}

$ggmPatchedHash = (Get-FileHash -LiteralPath (Join-Path $GameDir "Human_Data\globalgamemanagers") -Algorithm SHA256).Hash
$ggmBakHash = (Get-FileHash -LiteralPath (Join-Path $GameDir "Human_Data\globalgamemanagers.bak") -Algorithm SHA256).Hash
if ($ggmPatchedHash -eq $ggmBakHash) {
    throw "globalgamemanagers and globalgamemanagers.bak have identical SHA256 ($ggmPatchedHash)! Refusing to package without a clean original backup."
}

Write-Host "[HFFVR Packager] Verified patched vs original SHA256 distinct:"
Write-Host "  UnityPlayer.dll      patched=$unityPatchedHash"
Write-Host "  UnityPlayer.dll.bak  vanilla=$unityBakHash"
Write-Host "  globalgamemanagers   patched=$ggmPatchedHash"
Write-Host "  globalgamemanagers.bak vanilla=$ggmBakHash"

# 2. Clean target output directories
if (Test-Path -LiteralPath $PkgDir) {
    Remove-Item -LiteralPath $PkgDir -Recurse -Force
}
if (Test-Path -LiteralPath $ZipPath) {
    Remove-Item -LiteralPath $ZipPath -Force
}

$null = New-Item -ItemType Directory -Path $GameFilesDir -Force
$null = New-Item -ItemType Directory -Path $OriginalBackupDir -Force

function Copy-FileToRelative {
    param(
        [string]$SrcFile,
        [string]$DestRoot,
        [string]$RelativePath
    )
    $destPath = Join-Path $DestRoot $RelativePath
    $destParent = Split-Path -Parent $destPath
    if (-not (Test-Path -LiteralPath $destParent)) {
        $null = New-Item -ItemType Directory -Path $destParent -Force
    }
    Copy-Item -LiteralPath $SrcFile -Destination $destPath -Force
}

# 3. Populate GameFiles\ (direct drop-in mirror of the game root)
$DirectCopies = @(
    "winhttp.dll",
    "doorstop_config.ini",
    ".doorstop_version",
    "UnityPlayer.dll",
    "opencomposite.ini",
    "Human_Data\globalgamemanagers",
    "Human_Data\Plugins\openvr_api.dll",
    "BepInEx\plugins\HFFVR\HFFVR.Plugin.dll"
)

foreach ($rel in $DirectCopies) {
    Copy-FileToRelative -SrcFile (Join-Path $GameDir $rel) -DestRoot $GameFilesDir -RelativePath $rel
}

# Copy all BepInEx core DLLs (excluding XML doc comments)
$bepCoreSrc = Join-Path $GameDir "BepInEx\core"
$bepCoreDlls = Get-ChildItem -LiteralPath $bepCoreSrc -Filter "*.dll" -File
if ($bepCoreDlls.Count -eq 0) {
    throw "No DLLs found in $bepCoreSrc"
}
foreach ($dll in $bepCoreDlls) {
    Copy-FileToRelative -SrcFile $dll.FullName -DestRoot $GameFilesDir -RelativePath ("BepInEx\core\" + $dll.Name)
}

# Copy config and guarantee ForceVRPatchesWithoutHMD = false and RuntimeBackend = Auto
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$cfgSrc = Join-Path $GameDir "BepInEx\config\com.vrmod.humanfallflat.cfg"
$cfgText = [System.IO.File]::ReadAllText($cfgSrc, [System.Text.Encoding]::UTF8)
if ($cfgText -match '(?m)^ForceVRPatchesWithoutHMD\s*=') {
    $cfgText = [System.Text.RegularExpressions.Regex]::Replace(
        $cfgText,
        '(?m)^ForceVRPatchesWithoutHMD\s*=.*$',
        'ForceVRPatchesWithoutHMD = false'
    )
} else {
    throw "ForceVRPatchesWithoutHMD setting not found in $cfgSrc"
}
if ($cfgText -match '(?m)^RuntimeBackend\s*=') {
    $cfgText = [System.Text.RegularExpressions.Regex]::Replace(
        $cfgText,
        '(?m)^RuntimeBackend\s*=.*$',
        'RuntimeBackend = Auto'
    )
} else {
    throw "RuntimeBackend setting not found in $cfgSrc"
}
if ($cfgText -notmatch '(?m)^ForceVRPatchesWithoutHMD\s*=\s*false\r?$') {
    throw "Failed to enforce ForceVRPatchesWithoutHMD = false in packaged config!"
}
if ($cfgText -notmatch '(?m)^RuntimeBackend\s*=\s*Auto\r?$') {
    throw "Failed to enforce RuntimeBackend = Auto in packaged config!"
}
$cfgDest = Join-Path $GameFilesDir "BepInEx\config\com.vrmod.humanfallflat.cfg"
$null = New-Item -ItemType Directory -Path (Split-Path -Parent $cfgDest) -Force
[System.IO.File]::WriteAllText($cfgDest, $cfgText, $utf8NoBom)

# Explicitly ensure no bundled OpenComposite runtime directory exists in GameFiles
$vdxrDirInPkg = Join-Path $GameFilesDir "Human_Data\Plugins\VDXR"
if (Test-Path -LiteralPath $vdxrDirInPkg) {
    Remove-Item -LiteralPath $vdxrDirInPkg -Recurse -Force
}

# 4. Populate OriginalBackup\ (vanilla overwritten files)
Copy-FileToRelative -SrcFile (Join-Path $GameDir "UnityPlayer.dll.bak") -DestRoot $OriginalBackupDir -RelativePath "UnityPlayer.dll"
Copy-FileToRelative -SrcFile (Join-Path $GameDir "Human_Data\globalgamemanagers.bak") -DestRoot $OriginalBackupDir -RelativePath "Human_Data\globalgamemanagers"

# Helper to normalize CRLF and write UTF-8 without BOM (required for cmd.exe batch files with chcp 65001)
function Write-BatchFile {
    param([string]$Path, [string]$Content)
    $crlf = $Content -replace "`r?`n", "`r`n"
    [System.IO.File]::WriteAllText($Path, $crlf, $utf8NoBom)
}

# 5. Generate 一键安装VR_Mod.bat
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

if not exist "%SCRIPT_DIR%\GameFiles\winhttp.dll" (
    echo [错误 / ERROR] 安装包不完整，缺少 GameFiles\winhttp.dll / Incomplete package: missing GameFiles\winhttp.dll
    goto :end_fail
)
if not exist "%SCRIPT_DIR%\GameFiles\BepInEx\plugins\HFFVR\HFFVR.Plugin.dll" (
    echo [错误 / ERROR] 安装包不完整，缺少 HFFVR.Plugin.dll / Incomplete package: missing HFFVR.Plugin.dll
    goto :end_fail
)

tasklist /FI "IMAGENAME eq Human.exe" 2>nul | find /I "Human.exe" >nul
if "%ERRORLEVEL%"=="0" (
    echo [错误 / ERROR] 检测到 Human.exe 正在运行，请先关闭游戏。
    echo                 Human.exe is running. Please close the game first.
    goto :end_fail
)

echo [1/3] 目标游戏目录 / Target Game Dir: "%GAME_DIR%"
echo [2/3] 检查并备份原版文件 / Checking and backing up vanilla files...

call :backup_one "%GAME_DIR%\UnityPlayer.dll" "%GAME_DIR%\UnityPlayer.dll.bak" "%SCRIPT_DIR%\GameFiles\UnityPlayer.dll" "%SCRIPT_DIR%\OriginalBackup\UnityPlayer.dll" "UnityPlayer.dll"
if errorlevel 1 goto :backup_err

call :backup_one "%GAME_DIR%\Human_Data\globalgamemanagers" "%GAME_DIR%\Human_Data\globalgamemanagers.bak" "%SCRIPT_DIR%\GameFiles\Human_Data\globalgamemanagers" "%SCRIPT_DIR%\OriginalBackup\Human_Data\globalgamemanagers" "Human_Data\globalgamemanagers"
if errorlevel 1 goto :backup_err

echo [3/3] 正在安装 VR Mod 文件 / Installing VR Mod files...
xcopy "%SCRIPT_DIR%\GameFiles\*" "%GAME_DIR%\" /E /Y /I /Q >nul
if errorlevel 1 (
    echo [错误 / ERROR] 复制 Mod 文件失败，请检查权限或文件占用。
    echo                 Failed to copy mod files. Check permissions or file locks.
    goto :end_fail
)

set "VERIFY_OK=1"
if not exist "%GAME_DIR%\winhttp.dll" set "VERIFY_OK=0"
if not exist "%GAME_DIR%\doorstop_config.ini" set "VERIFY_OK=0"
if not exist "%GAME_DIR%\UnityPlayer.dll" set "VERIFY_OK=0"
if not exist "%GAME_DIR%\opencomposite.ini" set "VERIFY_OK=0"
if not exist "%GAME_DIR%\Human_Data\globalgamemanagers" set "VERIFY_OK=0"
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

:backup_err
echo [错误 / ERROR] 备份原版文件失败，请检查权限或杀毒软件拦截。
echo                 Backup failed. Check file permissions or antivirus.
goto :end_fail

:backup_one
set "B_TARGET=%~1"
set "B_BAK=%~2"
set "B_PATCHED=%~3"
set "B_ORIG=%~4"
set "B_LABEL=%~5"
if exist "%B_BAK%" (
    echo       - 保留已有原版备份 / Kept existing backup: %B_LABEL%.bak
    exit /b 0
)
fc /B "%B_TARGET%" "%B_PATCHED%" >nul 2>&1
if not errorlevel 1 (
    if exist "%B_ORIG%" (
        copy /Y "%B_ORIG%" "%B_BAK%" >nul
        if errorlevel 1 exit /b 1
        echo       - 检测到已打补丁，已从 OriginalBackup 补全备份 / Populated backup from OriginalBackup: %B_LABEL%.bak
        exit /b 0
    ) else (
        echo [错误 / ERROR] 无法备份 %B_LABEL%，目标已是补丁版且缺少 OriginalBackup。
        echo                 Cannot back up %B_LABEL%: already patched and OriginalBackup missing.
        exit /b 1
    )
)
copy /Y "%B_TARGET%" "%B_BAK%" >nul
if errorlevel 1 exit /b 1
echo       - 已备份原版 / Backed up vanilla: %B_LABEL% -^> %B_LABEL%.bak
exit /b 0

:end_ok
if "%AUTO_YES%"=="0" pause
exit /b 0

:end_fail
if "%AUTO_YES%"=="0" pause
exit /b 1
'@

Write-BatchFile -Path (Join-Path $PkgDir "一键安装VR_Mod.bat") -Content $InstallBat

# 6. Generate 一键恢复原版.bat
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
echo [2/3] 正在恢复原版引擎文件 / Restoring vanilla files...

if exist "%GAME_DIR%\UnityPlayer.dll.bak" (
    copy /Y "%GAME_DIR%\UnityPlayer.dll.bak" "%GAME_DIR%\UnityPlayer.dll" >nul || goto :restore_err
    del /F /Q "%GAME_DIR%\UnityPlayer.dll.bak" >nul
    echo       - 已从 .bak 恢复原版 / Restored from .bak: UnityPlayer.dll
) else if exist "%SCRIPT_DIR%\OriginalBackup\UnityPlayer.dll" (
    copy /Y "%SCRIPT_DIR%\OriginalBackup\UnityPlayer.dll" "%GAME_DIR%\UnityPlayer.dll" >nul || goto :restore_err
    echo       - 已从 OriginalBackup 恢复原版 / Restored from OriginalBackup: UnityPlayer.dll
) else (
    echo [错误 / ERROR] 缺少 UnityPlayer.dll.bak 与 OriginalBackup\UnityPlayer.dll，无法恢复。
    echo                 Missing UnityPlayer.dll.bak and OriginalBackup\UnityPlayer.dll.
    goto :end_fail
)

if exist "%GAME_DIR%\Human_Data\globalgamemanagers.bak" (
    copy /Y "%GAME_DIR%\Human_Data\globalgamemanagers.bak" "%GAME_DIR%\Human_Data\globalgamemanagers" >nul || goto :restore_err
    del /F /Q "%GAME_DIR%\Human_Data\globalgamemanagers.bak" >nul
    echo       - 已从 .bak 恢复原版 / Restored from .bak: Human_Data\globalgamemanagers
) else if exist "%SCRIPT_DIR%\OriginalBackup\Human_Data\globalgamemanagers" (
    copy /Y "%SCRIPT_DIR%\OriginalBackup\Human_Data\globalgamemanagers" "%GAME_DIR%\Human_Data\globalgamemanagers" >nul || goto :restore_err
    echo       - 已从 OriginalBackup 恢复原版 / Restored from OriginalBackup: Human_Data\globalgamemanagers
) else (
    echo [错误 / ERROR] 缺少 globalgamemanagers.bak 与 OriginalBackup，无法恢复。
    echo                 Missing globalgamemanagers.bak and OriginalBackup copy.
    goto :end_fail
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
if not exist "%GAME_DIR%\UnityPlayer.dll" set "CLEAN_OK=0"
if not exist "%GAME_DIR%\Human_Data\globalgamemanagers" set "CLEAN_OK=0"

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

# 7. Generate 安装与使用说明.txt (Concise Bilingual ZH + EN)
$GuideTxt = @'
《人类一败涂地 (Human: Fall Flat)》3DoF VR Mod 使用说明（中英双语）
================================================================================

【中文说明】
适用版本：Steam《Human: Fall Flat》（Unity 2017.4.13f1 x86 32位 Mono）
运行时说明：本 Mod 不集成 OpenComposite，自动适配系统当前 SteamVR 或外置 OpenComposite + VDXR。

1. 一键安装：
   关闭游戏 -> 双击运行“一键安装VR_Mod.bat”（未自动找到路径时，将 Human Fall Flat 文件夹拖入窗口回车即可）。
2. 启动游玩：
   - 若用 VDXR（不经过 SteamVR）：在 Virtual Desktop Streamer 将 OpenXR Runtime 设为 VDXR，并用你自己的 OpenComposite Switcher 切换至 OpenComposite。
   - 若用 SteamVR：保持默认直接连头显即可。
   - 戴好头显，从 Steam 或 VD 启动游戏即进入 VR（未连头显自动回退 2D；Steam 启动项加 -novr 可临时用 2D 模式）。
3. 快捷键与配置：
   - F5：视角回中并拉回 UI 面板  |  F6：切换第三人称/实验性第一人称  |  F7：重连 VR  |  Q / E：键盘快速转向
   - 配置文件：<游戏目录>\BepInEx\config\com.vrmod.humanfallflat.cfg
4. 一键恢复原版：
   关闭游戏 -> 双击运行“一键恢复原版.bat”，即可自动还原原版并删除全部 Mod 文件。

--------------------------------------------------------------------------------

[English Guide]
Target Version: Steam "Human: Fall Flat" (Unity 2017.4.13f1 x86 Mono)
Runtime Note: OpenComposite is NOT bundled. Automatically adapts to your active SteamVR or external OpenComposite + VDXR.

1. Install:
   Close the game -> run "一键安装VR_Mod.bat" (if not auto-detected, drag your "Human Fall Flat" folder into the window and press Enter).
2. Play:
   - For VDXR (no SteamVR): set Virtual Desktop Streamer OpenXR Runtime = VDXR, and enable OpenComposite in your OpenComposite Switcher.
   - For SteamVR: keep SteamVR active.
   - Connect your headset and launch the game from Steam or VD (falls back to 2D if no HMD is connected; add -novr launch option to force 2D).
3. Hotkeys & Config:
   - F5: Recenter VR & UI  |  F6: Toggle 3rd/1st person  |  F7: Retry VR  |  Q / E: Keyboard snap turn
   - Config: <GameDir>\BepInEx\config\com.vrmod.humanfallflat.cfg
4. Restore Vanilla:
   Close the game -> run "一键恢复原版.bat" to restore original files and remove all mod files.
'@

[System.IO.File]::WriteAllText((Join-Path $PkgDir "安装与使用说明.txt"), ($GuideTxt -replace "`r?`n", "`r`n"), $utf8NoBom)

# 8. Create distributable .zip archive
Write-Host "[HFFVR Packager] Compressing release archive: $ZipPath"
Compress-Archive -Path $PkgDir -DestinationPath $ZipPath -Force

# 9. Print summary & sanity checks
$zipItem = Get-Item -LiteralPath $ZipPath
$pkgFiles = Get-ChildItem -LiteralPath $PkgDir -Recurse -File
Write-Host "[HFFVR Packager] Done! Packaged $($pkgFiles.Count) files into:"
Write-Host "  Folder: $PkgDir"
Write-Host "  Zip:    $ZipPath ($([Math]::Round($zipItem.Length / 1MB, 2)) MB)"
