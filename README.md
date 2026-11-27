# Human: Fall Flat 3DoF VR Mod (`HFFVR`)

**English** | [中文说明](#中文说明)

A standalone **3DoF VR Mod** for Steam **Human: Fall Flat** (Unity 2017.4.13f1, 32-bit x86 Mono), built with BepInEx 5 + Harmony.

**OpenComposite is NOT bundled.** This mod respects your existing VR setup and automatically adapts to **SteamVR** or your external **OpenComposite + Virtual Desktop (VDXR / OpenXR)** runtime.

---

## Features & Runtime Adaptation

Unity 2017.4 natively supports `OpenVR` / `Oculus` rather than OpenXR. `HFFVR` bridges and polishes 3DoF VR gameplay without hijacking your global environment:

- **External OpenComposite / SteamVR Adaptation**:
  - `RuntimeBackend = Auto` by default: does **not** overwrite `VR_OVERRIDE`, `XR_RUNTIME_JSON`, or global `openvrpaths.vrpath`.
  - Automatically detects whether SteamVR or an external OpenComposite runtime (`OpenComposite Switcher`, `VR_OVERRIDE`, per-game 32-bit `openvr_api.dll`, or loaded OpenXR modules) is active.
  - `HFFVR.Patcher` enables `enabledVRDevices = ["None", "OpenVR"]` in `Human_Data/globalgamemanagers` (with `.bak` backup) and applies a 1-byte patch to `UnityPlayer.dll` (removing `D3D11_CREATE_DEVICE_SINGLETHREADED` with `.bak` backup) so `ID3D10Multithread` protection can run safely alongside OpenComposite/VDXR.
  - `D3D11VRCompat` installs a native x86 `ID3D11Device::CreateShaderResourceView` hook to resolve `R8G8B8A8_TYPELESS` VR eye textures for `invertUsingShaders=true` (preventing VDXR `XR_ERROR_SWAPCHAIN_RECT_INVALID` and inverted frames).
  - Safely falls back to flat 2D desktop mode if no VR headset is detected at startup (press `F7` to retry connecting after putting on your headset, or add `-novr` to Steam Launch Options to force 2D).
- **3DoF Camera Rig & Comfort (`Camera/VRCameraRigPatch.cs` & `PostFXPatch.cs`)**:
  - Strictly horizon-level VR camera rig across menus, lobby, and levels to prevent pitch/roll motion sickness.
  - Locks third-person diorama camera position 1:1 to `CameraController3`'s 60Hz physics target to eliminate ragdoll walking jitter and falling flicker, while interpolating smooth right-stick yaw rotation to match headset refresh rate (90Hz / 120Hz).
  - Experimental first-person mode toggle (`F6`), synchronized multi-pass `RagdollTransparency` cutout timers, decoupled arm aiming pitch, and disabled VR-unfriendly post-processing (blur, DoF, vignette edge darkening, AO, auto-exposure, motion blur, TAA).
- **Stationary WorldSpace UI (`UI/WorldSpaceUIPatch.cs`)**:
  - Adopts vanilla `Menu Camera` into a `1920x1080` sRGB `ARGB32` `RenderTexture` with `CanvasScaler` normalization and `CameraEvent.AfterImageEffects` stereo quad compositing—preventing missing UI, washed-out colors, and falling menu ghosting.
  - Maps desktop mouse cursor rays cleanly onto the VR UI quad and auto-hides the cursor in gamepad mode.
- **Gamepad & Input Polish (`Input/VRInputPatch.cs`)**:
  - Smooth right-stick turning by default (`TurnMode = Smooth` or `Snap`), virtual OpenVR joystick filtering, synchronous XInput polling (fixing movement stutter on GameSir Nova 2 Lite / Xbox controllers caused by InControl's background ring buffer), focus-loss guard, and automatic controller/keyboard tutorial switching.

## Quick Start (Pre-built GitHub Release)

> Public GitHub Releases contain **no copyrighted game binaries** (`UnityPlayer.dll` or `globalgamemanagers`). The bundled installer backs up and patches your own Steam files locally.

1. Download **`HFFVR-v0.3.0-Public.zip`** from [Releases](https://github.com/yangercan/HumanFallFlat-3DoF-VR/releases) and extract it.
2. Close **Human: Fall Flat** if running, then run **`一键安装VR_Mod.bat`** (auto-detects Steam path or accepts dragging your `Human Fall Flat` folder into the terminal).
3. **Choose your VR runtime**:
   - **OpenComposite + VDXR (no SteamVR)**: Set **Virtual Desktop Streamer** OpenXR Runtime to **VDXR**, and switch to **OpenComposite** using your external OpenComposite Switcher (or place a 32-bit OpenComposite `openvr_api.dll` in `Human_Data/Plugins/`).
   - **SteamVR**: Keep SteamVR active as your OpenVR runtime.
   - *(Optional)* Enable **Use touch controllers as gamepad** in Virtual Desktop if playing directly with Quest Touch controllers; Xbox / GameSir XInput controllers and keyboard & mouse also work out of the box.
4. Launch **Human: Fall Flat** from Steam or Virtual Desktop.
5. To uninstall and restore clean vanilla game files, close the game and run **`一键恢复原版.bat`**.

## Default Hotkeys & Configuration

- `F5`: Recenter seated VR view and bring the UI panel in front of you
- `F6`: Toggle between `ThirdPersonDiorama` (default) and `FirstPersonExperimental`
- `F7`: Retry connecting to your VR runtime if the headset was connected after launch
- `Q` / `E`: Keyboard snap turn left / right (configurable or set to `None`)
- Config file: `<GameDir>\BepInEx\config\com.vrmod.humanfallflat.cfg`

## Project Structure & Building from Source

- `src/HFFVR.Patcher/` — Multi-targeted (`net11.0;net48`) CLI patcher using `AssetsTools.NET` (`--inspect`, `--patch`, `--restore`).
- `src/HFFVR.Plugin/` — BepInEx 5 plugin (`net46`), auto-deploys to `BepInEx/plugins/HFFVR/` when `GameDir` exists.
- `scripts/build_public_release.ps1` — Builds `Release` plugin + `net48` patcher and packages the copyright-safe public zip into `release/`.
- `scripts/build_release_package.ps1` — Local-only packager creating a full drop-in mirror (`GameFiles/` + `OriginalBackup/`) from your already-patched local game folder.

```powershell
# 1. Build plugin and patcher
dotnet build HFFVR.sln -c Debug

# 2. Patch local game files (auto-creates .bak backups)
dotnet run --project src/HFFVR.Patcher --framework net11.0 -- --patch

# Inspect patch & OpenVR/OpenXR environment status
dotnet run --project src/HFFVR.Patcher --framework net11.0 -- --inspect

# Restore original game files and remove mod binaries
dotnet run --project src/HFFVR.Patcher --framework net11.0 -- --restore

# 3. Build redistributable copyright-safe public release zip
powershell -ExecutionPolicy Bypass -File scripts/build_public_release.ps1
```

---

## 中文说明

[Back to English](#human-fall-flat-3dof-vr-mod-hffvr)

《人类一败涂地》（Unity 2017.4.13f1 Mono x86）的独立 **3DoF VR Mod** 工程。**本 Mod 不集成/不内置 OpenComposite**，仅对外部运行时（系统全局 OpenComposite Switcher、单游戏替换版 `openvr_api.dll` 或 SteamVR）与 Virtual Desktop（VDXR OpenXR）提供完整兼容适配。

### 核心特性与运行时适配

Unity 2017.4 原生仅支持 `OpenVR` / `Oculus` 后端。本 Mod 在不篡改系统全局配置的前提下提供完整 3DoF VR 支持：

1. **外部 OpenComposite / SteamVR 自动适配（不内置 `vrclient.dll`）**：
   - `RuntimeBackend` 默认为 `Auto`，**不强制修改 `VR_OVERRIDE`、`XR_RUNTIME_JSON` 或全局 `openvrpaths.vrpath`**。
   - 运行时自动识别当前激活的是 SteamVR 还是外置 OpenComposite，自动启用 `D3D11` 多线程锁（`UnityPlayer.dll` 1 字节安全补丁，自动备份 `.bak`）、原生 x86 `R8G8B8A8_TYPELESS` 眼缓冲 SRV 兼容（配合 `opencomposite.ini` 的 `invertUsingShaders=true` 解决 VDXR 黑屏/报错/画面倒置）并关闭冲突 MSAA/TAA。
   - 未连接头显启动时自动安全回退至桌面 2D 模式（戴好头显后可按 `F7` 重试连接；在 Steam 启动选项填入 `-novr` 可临时强制 2D）。
2. **舒适 3DoF 立体视角与后处理净化（`VRCameraRigPatch.cs` / `PostFXPatch.cs`）**：
   - 保持开场、大厅与关卡相机 Rig 绝对水平防晕；第三人称相机位置与 60Hz 物理帧 1:1 锁定消除行走轻微抖动与下落闪烁，同时保留高刷平滑转向；支持 `F6` 切换实验性第一人称，屏蔽破坏双目体验的模糊 / 景深 / 暗角 / AO / 自动曝光 / TAA。
3. **静止高亮立体 UI（`WorldSpaceUIPatch.cs`）**：
   - 直接接管原版 `Menu Camera` 渲染至 `1920x1080` sRGB `RenderTexture`，挂接 `AfterImageEffects` 合成静止立体 UI，彻底解决 UI 消失、发灰与随小人下落重影问题，支持桌面鼠标射线交互与手柄下自动隐藏指针。
4. **手柄与键鼠体验优化（`VRInputPatch.cs`）**：
   - 默认平滑转向（支持切换 `Smooth` / `Snap`）、屏蔽虚拟 VR 手柄抢占、同步逐帧直读 XInput（修复 GameSir 盖世小鸡启明星2 / Xbox 手柄移动卡顿）、自动切换手柄/键鼠教程提示。

### 快速安装与使用（Releases 成品包）

> GitHub 公开 Release **不包含任何受版权保护的游戏本体文件**（不含 `UnityPlayer.dll` 与 `globalgamemanagers`），安装脚本会在本地为你自己的正版文件生成 `.bak` 备份并完成修补。

1. 前往 [Releases](https://github.com/yangercan/HumanFallFlat-3DoF-VR/releases) 下载 **`HFFVR-v0.3.0-Public.zip`** 并解压。
2. 确保游戏未在运行，双击运行 **`一键安装VR_Mod.bat`**（支持自动识别常见 Steam 目录或直接拖入 `Human Fall Flat` 文件夹）。
3. **选择你的 VR 运行时方案**：
   - **OpenComposite + VDXR（不经过 SteamVR）**：在 **Virtual Desktop Streamer** 将 **OpenXR Runtime** 设为 **VDXR**，并用你自己的 **OpenComposite Switcher** 切换为 **OpenComposite**（或自行把 32 位 OpenComposite `openvr_api.dll` 放到 `Human_Data/Plugins/`）。
   - **SteamVR**：保持 SteamVR 为当前激活的 OpenVR 运行时即可。
   - *(可选)* 直接用 Quest 3 手柄可在 VD 勾选 **Use touch controllers as gamepad**；外接 GameSir / Xbox 手柄或键鼠也可直接游玩。
4. 通过 Steam 或 Virtual Desktop 启动 **《人类一败涂地》**。
5. 如需彻底还原纯净原版，关闭游戏后双击运行 **`一键恢复原版.bat`** 即可。

### 默认快捷键与源码编译

- `F5`：重置头显坐姿朝向并将 UI 面板拉回正前方
- `F6`：切换「第三人称立体微缩视角」与「实验性第一人称视角」
- `F7`：游戏启动后再连接头显时，重连当前 VR 运行时
- `Q` / `E`：键盘左/右分段转向（可在 `<游戏目录>\BepInEx\config\com.vrmod.humanfallflat.cfg` 修改或设为 `None`）

```powershell
# 1. 编译插件与补丁器
dotnet build HFFVR.sln -c Debug

# 2. 为本地游戏应用补丁（自动生成 .bak 备份）
dotnet run --project src/HFFVR.Patcher --framework net11.0 -- --patch

# 检查当前补丁与系统 OpenVR/OpenXR 状态
dotnet run --project src/HFFVR.Patcher --framework net11.0 -- --inspect

# 还原原版引擎文件并清理 Mod 补丁
dotnet run --project src/HFFVR.Patcher --framework net11.0 -- --restore

# 3. 打包不含游戏本体版权文件的公开 Release 压缩包（输出至 release/）
powershell -ExecutionPolicy Bypass -File scripts/build_public_release.ps1
```
