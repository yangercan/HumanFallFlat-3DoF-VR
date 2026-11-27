# Human: Fall Flat VR Mod (`HFFVR`)

《人类一败涂地》（Unity 2017.4.13f1 Mono x86）的独立 3DoF VR Mod 工程。**本 Mod 不集成/不内置 OpenComposite**，仅对外部运行时（系统全局 OpenComposite Switcher、单游戏替换版 `openvr_api.dll` 或 SteamVR）与 Virtual Desktop（VDXR OpenXR）提供完整兼容适配。

## 运行时适配原理

Unity 2017.4 原生仅支持 `OpenVR` / `Oculus` 后端。本 Mod 在尊重玩家自身 VR 运行时环境的前提下完成以下适配：
1. `HFFVR.Patcher` 在 `Human_Data/globalgamemanagers` 启用 `["None", "OpenVR"]`（自动备份 `.bak`），对 `UnityPlayer.dll` 执行 1 字节补丁移除默认 `D3D11_CREATE_DEVICE_SINGLETHREADED` 标志（自动备份 `UnityPlayer.dll.bak`，`--restore` 可一键还原），部署标准 32 位 Valve `Human_Data/Plugins/openvr_api.dll`，并在游戏根目录生成 `opencomposite.ini` 兼容配置（`invertUsingShaders=true`，SteamVR 下会被忽略，外置 OpenComposite 下自动生效）。
2. `HFFVR.Plugin` 默认使用 `RuntimeBackend = Auto`：**不篡改 `VR_OVERRIDE` 或全局 `openvrpaths.vrpath`**，在运行时自动识别玩家当前激活的是 SteamVR 还是外置 OpenComposite（支持全局 Switcher、`VR_OVERRIDE`、单游戏 `openvr_api.dll` 替换以及 OpenXR 模块检测），并在检测到 OpenComposite 时自动启用 `D3D11` 多线程锁与 `R8G8B8A8_TYPELESS` 眼缓冲着色器兼容（避免 VDXR `XR_ERROR_SWAPCHAIN_RECT_INVALID`）及禁用冲突的 MSAA/TAA。
3. 启动时先通过当前 OpenVR loader 检测头显连接状态：若未连入头显，自动安全回退为桌面 2D 模式；连接后可按 `F7` 重试连接或重启游戏直接进入 VR。

## 工程结构

- `src/HFFVR.Patcher/` — .NET 控制台补丁工具，使用 `AssetsTools.NET` 自动备份 `Human_Data/globalgamemanagers` 与 `UnityPlayer.dll`（`.bak`）、写入 `enabledVRDevices = ["None", "OpenVR"]`，部署标准 32 位 `openvr_api.dll` 与根目录 `opencomposite.ini` 兼容配置（支持 `--inspect` / `--patch` / `--restore`，还原时一并清理旧版遗留目录）。
- `src/HFFVR.Plugin/` — BepInEx 5 插件（目标框架 `net46`，编译后自动部署至游戏 `BepInEx/plugins/HFFVR/`）：
  - `VR/VRBootstrap.cs` & `VR/D3D11VRCompat.cs` — 运行时识别外置 OpenComposite / SteamVR（不强制修改 `VR_OVERRIDE`；可选 `RuntimeBackend = VDXR` 仅提示 `XR_RUNTIME_JSON`）、启用 D3D11 多线程保护（防止 OpenComposite 会话重启与渲染线程竞争导致驱动崩溃）、原生 x86 修复 `R8G8B8A8_TYPELESS` 眼缓冲 SRV 以便兼容 `invertUsingShaders=true`、检测头显状态、设置渲染倍率与追踪空间（支持 `-novr` 跳过 VR，`F7` 重试连接）。
  - `Camera/VRCameraRigPatch.cs` — 保持 VR 相机 Rig（含开场动画与大厅视角）绝对水平防晕、第三人称相机位置与 60Hz 物理帧 1:1 锁定以消除行走轻微抖动与小人下落闪烁、仅对平滑转向角与实验性第一人称冷静地面阶段执行高刷插值（匹配头显 90Hz/120Hz）、同步双目每帧一致的 `RagdollTransparency` 裁剪计时、移除 VR 下 `Camera.fieldOfView` 刷屏警告、解耦小人举手俯仰角与头显视角、屏蔽与 `F6`/`F7` 冲突的原版自由相机调试快捷键、拦截 `GameCamera` / `PostProcessLayer.projOffset` 非对称投影偏移、同步 3D 空间音频监听。
  - `Camera/PostFXPatch.cs` — 屏蔽破坏双目体验的模糊 / 景深 / 边缘暗角（保留黑屏渐变）/ 动态模糊 / 环境光遮蔽（AO）/ 自动曝光 / TAA，并在 VDXR 下保持非 MSAA 单采样眼缓冲以兼容着色器垂直翻转。
  - `Input/VRInputPatch.cs` — 默认平滑转向（可在配置 `TurnMode` 切换 `Smooth` / `Snap`）、过滤 Unity OpenVR 虚拟手柄以防抢占 InControl `ActiveDevice`、同步逐帧直读 XInput（消除 InControl 后台线程 `Thread.Sleep(16)` + 环形队列导致的 GameSir 盖世小鸡 / Xbox 手柄移动卡顿）、VR 下免疫失焦清零手柄输入与微弱鼠标抖动抢占、`SuspendInBackground = false`，并修复原版 PC 教程提示未按当前输入设备切换手柄/键鼠键位的问题。
  - `UI/WorldSpaceUIPatch.cs` — 直接接管原版 `Menu Camera`（关闭其 `PostProcessLayer`、保留原生 `ScreenSpaceCamera` 与 `CanvasScaler` 1080p 缩放修正）渲染至 `1920x1080` sRGB `ARGB32` `RenderTexture`，并挂接主相机 `CameraEvent.AfterImageEffects` 通过预乘透明立体 Quad 合成单一静止高亮 UI，彻底消除 UI 消失、随小人下落重影与发灰问题，同时精准映射桌面鼠标指针射线（手柄模式下自动隐藏光标）。

## 编译与部署

```powershell
# 1. 编译插件与补丁器（插件自动部署到游戏 BepInEx/plugins/HFFVR/）
dotnet build HFFVR.sln -c Debug

# 2. 对游戏应用 globalgamemanagers + UnityPlayer.dll + openvr_api.dll 适配补丁（首次会自动生成 .bak 备份）
dotnet run --project src/HFFVR.Patcher -- --patch

# 检查当前游戏补丁与系统 OpenVR/OpenXR 状态
dotnet run --project src/HFFVR.Patcher -- --inspect

# 如需还原原版引擎文件与清理补丁
dotnet run --project src/HFFVR.Patcher -- --restore

# 3. 打包生成可直接覆盖替换与一键恢复的发布包（输出到 release/HFFVR-Quest3-VDXR/ 与 .zip）
powershell -ExecutionPolicy Bypass -File scripts/build_release_package.ps1
```

## 独立替换与一键恢复发布包

运行 `scripts/build_release_package.ps1` 后，将在 `release/HFFVR-Quest3-VDXR/`（及同级 `.zip`）生成完整的可直接替换/恢复目录（**不含任何 OpenComposite 二进制**）：
- `GameFiles/`：包含全部 VR Mod 与引擎补丁文件（`winhttp.dll`、`doorstop_config.ini`、`.doorstop_version`、1 字节多线程补丁后的 `UnityPlayer.dll`、开启 OpenVR 的 `Human_Data/globalgamemanagers`、标准 32 位 `openvr_api.dll`、根目录 `opencomposite.ini` 兼容配置及 `BepInEx/`），可直接拖入游戏根目录覆盖使用。
- `OriginalBackup/`：被替换的 2 个原版文件（`UnityPlayer.dll`、`Human_Data/globalgamemanagers`），用于手动还原。
- `一键安装VR_Mod.bat` / `一键恢复原版.bat` / `安装与使用说明.txt`：支持自动识别或拖入游戏目录，自动生成/保护 `.bak` 备份并在恢复时清理全部 Mod 附加文件。

## Quest 3 + Virtual Desktop（SteamVR 或外置 OpenComposite + VDXR）游玩步骤

1. **若希望使用 OpenComposite + VDXR（不经过 SteamVR）**：
   - 在 **Virtual Desktop Streamer** 中将 **OpenXR Runtime** 设为 **VDXR**；
   - 在您电脑自己的 **OpenComposite Switcher** 中切换为 **OpenComposite**（或自行将 OpenComposite 的 32 位 `openvr_api.dll` 放到 `Human_Data/Plugins/` 覆盖）。
2. **若希望使用 SteamVR**：保持系统默认 SteamVR 运行时即可，无需额外切换。
3. （可选）推荐在 Virtual Desktop 开启 **Use touch controllers as gamepad**，也可使用 GameSir / Xbox 手柄或键鼠游玩。
4. 在 Steam 或 VD 中直接启动 **《人类一败涂地》**（若需桌面 2D 游玩，可在 Steam 启动选项填入 `-novr`）。
5. 可用配置文件：`<游戏目录>\BepInEx\config\com.vrmod.humanfallflat.cfg`（默认 `RuntimeBackend = Auto`）

## 默认快捷键

- `F5`：重置头显坐姿朝向并将 3D UI 面板拉回正前方
- `F6`：在「第三人称立体微缩视角」与「实验性第一人称视角」之间切换
- `F7`：若启动游戏后才连接头显，按此键重连当前 VR 运行时
- `Q` / `E`：键盘左/右分段转向（可在配置文件中更改或设为 `None`；注：原版 `E` 也对应烟花动作）

---

## English Overview

Standalone **3DoF VR Mod (`HFFVR`)** for Steam **Human: Fall Flat** (Unity 2017.4.13f1, 32-bit x86 Mono).

- **No Bundled OpenComposite**: Does not ship `vrclient.dll` or hijack your global `VR_OVERRIDE`. Automatically adapts to **SteamVR** or your external **OpenComposite + Virtual Desktop (VDXR)** runtime (`invertUsingShaders=true`, D3D11 multithread safety patch, and native x86 `TYPELESS` eye-buffer SRV fix).
- **Comfortable 3DoF VR**: Horizon-locked third-person diorama camera (physics-locked position to eliminate ragdoll jitter + smooth high-refresh yaw turning), experimental first-person toggle (`F6`), and stationary high-contrast WorldSpace UI compositing.
- **Input Polish**: Smooth right-stick turning (`TurnMode = Smooth` / `Snap`), virtual VR joystick filtering, synchronous XInput polling for GameSir / Xbox gamepads, and auto-switching controller/keyboard tutorial prompts.
- **Public Releases**: Pre-built GitHub Releases exclude all copyrighted game binaries (`UnityPlayer.dll` / `globalgamemanagers`); the included one-click installer backs up and patches your own Steam files locally (`一键恢复原版.bat` restores clean vanilla state).
