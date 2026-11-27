using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BepInEx.Logging;
using HFFVR.Config;
using HFFVR.UI;
using Microsoft.Win32;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.XR;

namespace HFFVR.VR
{
    public static class VRBootstrap
    {
        [DllImport("kernel32", EntryPoint = "LoadLibraryW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryW(string lpFileName);

        [DllImport("kernel32", EntryPoint = "GetModuleHandleW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("openvr_api", EntryPoint = "VR_IsHmdPresent", CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool NativeIsHmdPresent();

        [DllImport("openvr_api", EntryPoint = "VR_RuntimePath", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr NativeRuntimePath();

        private static ManualLogSource _log;
        private static bool _envConfigured;
        private static bool _initialEnvCaptured;
        private static string _initialVrOverride;
        private static string _initialXrRuntimeJson;
        private static bool _initStarted;
        private static bool _initRunning;
        private static bool _xrLoaded;
        private static bool _openvrLibraryPinned;
        private static string _activeBackendDescription = "Uninitialized";
        private static float _softwareRecenterYawOffset;
        private static Vector3 _softwareRecenterLocalPosOffset;
        private static UnityEngine.Camera[] _cameraBuffer = new UnityEngine.Camera[16];
        private static int _lastEnforceFrame = -1;

        public static event Action OnVRActivated;

        public static float SoftwareRecenterYawOffset => _softwareRecenterYawOffset;
        public static Vector3 SoftwareRecenterLocalPosOffset => _softwareRecenterLocalPosOffset;

        public static bool IsVRActive =>
            (_xrLoaded && XRSettings.enabled && XRSettings.isDeviceActive) ||
            ModConfig.ForceVRPatchesWithoutHMD.Value;

        public static bool IsHardwareVRRunning =>
            _xrLoaded && XRSettings.enabled && XRSettings.isDeviceActive;

        public static bool IsUsingOpenComposite { get; private set; }

        public static string ActiveBackendDescription => _activeBackendDescription;

        public static bool HasNoVrLaunchArgument()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "-novr", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static void ConfigureRuntimeEnvironment(ManualLogSource log, bool forceReconfigure = false)
        {
            _log = log;
            if (_envConfigured && !forceReconfigure)
            {
                return;
            }
            _envConfigured = true;

            if (!_initialEnvCaptured)
            {
                _initialEnvCaptured = true;
                _initialVrOverride = Environment.GetEnvironmentVariable("VR_OVERRIDE");
                _initialXrRuntimeJson = Environment.GetEnvironmentVariable("XR_RUNTIME_JSON");
            }

            if (HasNoVrLaunchArgument() || !ModConfig.EnableVR.Value)
            {
                IsUsingOpenComposite = false;
                _activeBackendDescription = "Disabled";
                return;
            }

            VRRuntimeBackend backend = ModConfig.RuntimeBackend.Value;

            if (backend == VRRuntimeBackend.SteamVR)
            {
                IsUsingOpenComposite = false;
                Environment.SetEnvironmentVariable("VR_OVERRIDE", null);
                Environment.SetEnvironmentVariable("XR_RUNTIME_JSON", _initialXrRuntimeJson);
                _activeBackendDescription = "SteamVR (VR_OVERRIDE cleared)";
                _log?.LogInfo($"VR runtime backend: {_activeBackendDescription}.");
                return;
            }

            // Never override VR_OVERRIDE with a bundled runtime; respect whatever the user or Steam/OpenComposite Switcher configured.
            Environment.SetEnvironmentVariable("VR_OVERRIDE", _initialVrOverride);

            string vdxrJson = null;
            if (backend == VRRuntimeBackend.VDXR || !string.IsNullOrEmpty(ModConfig.VDXRRuntimeJsonPath.Value))
            {
                vdxrJson = FindVdxrJson32();
                if (!string.IsNullOrEmpty(vdxrJson))
                {
                    vdxrJson = Path.GetFullPath(vdxrJson);
                    Environment.SetEnvironmentVariable("XR_RUNTIME_JSON", vdxrJson);
                }
                else
                {
                    Environment.SetEnvironmentVariable("XR_RUNTIME_JSON", _initialXrRuntimeJson);
                    _log?.LogWarning("Virtual Desktop 32-bit OpenXR manifest (virtualdesktop-openxr-32.json) not found; keeping system active OpenXR runtime.");
                }
            }
            else
            {
                Environment.SetEnvironmentVariable("XR_RUNTIME_JSON", _initialXrRuntimeJson);
            }

            IsUsingOpenComposite = DetectOpenCompositeActive(null, GetOpenVrDllPath());
            if (IsUsingOpenComposite)
            {
                EnsureGameRootOpenCompositeIni();
            }

            string runtimeKind = IsUsingOpenComposite ? "OpenComposite (external/system)" : "SteamVR / OpenVR";
            string activeXrJson = Environment.GetEnvironmentVariable("XR_RUNTIME_JSON");
            if (!string.IsNullOrEmpty(activeXrJson))
            {
                _activeBackendDescription = $"{runtimeKind} + OpenXR('{activeXrJson}')";
            }
            else if (!string.IsNullOrEmpty(_initialVrOverride))
            {
                _activeBackendDescription = $"{runtimeKind} (VR_OVERRIDE='{_initialVrOverride}')";
            }
            else
            {
                _activeBackendDescription = $"{runtimeKind} ({backend})";
            }

            _log?.LogInfo($"Configured VR runtime environment: {_activeBackendDescription}");
        }

        public static void Initialize(MonoBehaviour host, ManualLogSource log)
        {
            _log = log;
            if (HasNoVrLaunchArgument())
            {
                _log.LogInfo("VR disabled via -novr launch argument.");
                return;
            }

            if (!ModConfig.EnableVR.Value)
            {
                _log.LogInfo("VR disabled in config (EnableVR = false).");
                return;
            }

            ConfigureRuntimeEnvironment(log);

            if (_initStarted)
            {
                return;
            }
            _initStarted = true;

            _log.LogInfo($"Startup XR state: enabled={XRSettings.enabled}, active={XRSettings.isDeviceActive}, loaded='{XRSettings.loadedDeviceName}'");

            if (XRSettings.enabled &&
                XRSettings.isDeviceActive &&
                string.Equals(XRSettings.loadedDeviceName, "OpenVR", StringComparison.OrdinalIgnoreCase))
            {
                D3D11VRCompat.Install(_log);
                _xrLoaded = true;
                ApplyXRSettings();
                _log.LogInfo($"VR already active at startup via {_activeBackendDescription} (device='{XRDevice.model}', refresh={XRDevice.refreshRate:F1}Hz, activeColorSpace={QualitySettings.activeColorSpace}).");
                OnVRActivated?.Invoke();
                return;
            }

            host.StartCoroutine(InitOpenVRCoroutine());
        }

        public static void RetryInitialize(MonoBehaviour host, ManualLogSource log)
        {
            _log = log;
            if (HasNoVrLaunchArgument() || !ModConfig.EnableVR.Value || IsHardwareVRRunning || _initRunning)
            {
                return;
            }

            _log.LogInfo("Retrying VDXR / VR headset connection...");
            ConfigureRuntimeEnvironment(log, forceReconfigure: true);
            host.StartCoroutine(InitOpenVRCoroutine());
        }

        private static IEnumerator InitOpenVRCoroutine()
        {
            _initRunning = true;
            try
            {
                // Wait until the first scene has completed at least one rendered frame.
                yield return null;
                yield return null;

                string[] supported = XRSettings.supportedDevices;
                _log.LogInfo("Supported XR devices: [" + string.Join(", ", supported ?? new string[0]) + "]");

                bool supportsOpenVR = false;
                if (supported != null)
                {
                    for (int i = 0; i < supported.Length; i++)
                    {
                        if (string.Equals(supported[i], "OpenVR", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsOpenVR = true;
                            break;
                        }
                    }
                }

                if (!supportsOpenVR)
                {
                    _log.LogWarning("OpenVR is NOT listed in XRSettings.supportedDevices! Run HFFVR.Patcher --patch on the game folder first.");
                    yield break;
                }

                string openvrDllPath = GetOpenVrDllPath();
                if (!File.Exists(openvrDllPath))
                {
                    _log.LogWarning($"Missing {openvrDllPath}! Run HFFVR.Patcher --patch first.");
                    yield break;
                }

                if (!_openvrLibraryPinned)
                {
                    IntPtr mod = LoadLibraryW(openvrDllPath);
                    if (mod == IntPtr.Zero)
                    {
                        int err = Marshal.GetLastWin32Error();
                        _log.LogWarning($"LoadLibraryW('{openvrDllPath}') failed (Win32 error {err}).");
                    }
                    else
                    {
                        _openvrLibraryPinned = true;
                    }
                }

                string resolvedRuntime = null;
                try
                {
                    IntPtr runtimePtr = NativeRuntimePath();
                    resolvedRuntime = runtimePtr != IntPtr.Zero ? Marshal.PtrToStringAnsi(runtimePtr) : null;
                    _log.LogInfo($"OpenVR loader active runtime path: '{resolvedRuntime ?? "<null>"}'");
                }
                catch (Exception ex)
                {
                    _log.LogWarning($"VR_RuntimePath() probe failed: {ex.Message}");
                }

                if (!ModConfig.SkipHmdPresenceCheck.Value)
                {
                    bool hmdPresent = false;
                    try
                    {
                        hmdPresent = NativeIsHmdPresent();
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning($"VR_IsHmdPresent() check failed ({ex.Message}); skipping VR init.");
                        yield break;
                    }

                    _log.LogInfo($"VR_IsHmdPresent() = {hmdPresent}");
                    if (!hmdPresent)
                    {
                        _log.LogInfo($"No active VR headset detected via {_activeBackendDescription}. Connect your VR headset (or Virtual Desktop Streamer) before launching (or press {ModConfig.RetryVRKey.Value} after connecting). Running in normal desktop mode.");
                        yield break;
                    }
                }

                bool detectedOc = DetectOpenCompositeActive(resolvedRuntime, openvrDllPath);
                if (detectedOc != IsUsingOpenComposite)
                {
                    IsUsingOpenComposite = detectedOc;
                    _log.LogInfo($"Runtime detection updated: IsUsingOpenComposite={IsUsingOpenComposite} (runtime='{resolvedRuntime ?? "<null>"}').");
                }
                if (IsUsingOpenComposite)
                {
                    EnsureGameRootOpenCompositeIni();
                }

                // Install D3D11 multithread protection and typeless SRV compatibility BEFORE OpenVR/OpenComposite starts.
                D3D11VRCompat.Install(_log);

                // Configure MSAA strictly BEFORE XRSettings.LoadDeviceByName("OpenVR").
                // Mutating QualitySettings.antiAliasing AFTER XRSettings.enabled=true forces mid-session
                // eye texture reallocation during OpenComposite's MaybeRestartForInputs window.
                // Furthermore, OpenComposite's invertUsingShaders=true requires SampleCount=1 eye textures.
                if (IsUsingOpenComposite)
                {
                    if (QualitySettings.antiAliasing != 0)
                    {
                        _log.LogInfo($"Setting QualitySettings.antiAliasing = 0 (was {QualitySettings.antiAliasing}) before OpenVR init for OpenComposite/VDXR compatibility.");
                        QualitySettings.antiAliasing = 0;
                    }
                    if (ModConfig.ForceMSAA.Value)
                    {
                        _log.LogInfo("ForceMSAA is enabled in config, but skipped under VDXR/OpenComposite because invertUsingShaders=true requires non-MSAA (SampleCount=1) eye textures.");
                    }
                }
                else if (ModConfig.ForceMSAA.Value && QualitySettings.antiAliasing < 2)
                {
                    QualitySettings.antiAliasing = 4;
                }

                _log.LogInfo($"Requesting XRSettings.LoadDeviceByName(\"OpenVR\") via {_activeBackendDescription}...");
                try
                {
                    XRSettings.LoadDeviceByName("OpenVR");
                    _log.LogInfo("XRSettings.LoadDeviceByName(\"OpenVR\") returned; waiting for device load...");
                }
                catch (Exception ex)
                {
                    _log.LogError($"Exception in LoadDeviceByName: {ex}");
                    yield break;
                }

                yield return null;
                for (int wait = 0; wait < 15 && string.IsNullOrEmpty(XRSettings.loadedDeviceName); wait++)
                {
                    yield return null;
                }

                _log.LogInfo($"Post-LoadDeviceByName: loaded='{XRSettings.loadedDeviceName}', enabled={XRSettings.enabled}, active={XRSettings.isDeviceActive}");

                if (!string.Equals(XRSettings.loadedDeviceName, "OpenVR", StringComparison.OrdinalIgnoreCase))
                {
                    _log.LogWarning($"VR runtime failed to load (loadedDeviceName='{XRSettings.loadedDeviceName}'). Make sure your VR runtime (SteamVR or OpenComposite + OpenXR/VDXR) and headset are connected.");
                    yield break;
                }

                XRSettings.enabled = true;
                yield return null;
                for (int wait = 0; wait < 5 && !XRSettings.isDeviceActive; wait++)
                {
                    yield return null;
                }

                _log.LogInfo($"Post-Enable: loaded='{XRSettings.loadedDeviceName}', enabled={XRSettings.enabled}, active={XRSettings.isDeviceActive}");
                if (!XRSettings.isDeviceActive)
                {
                    _log.LogWarning("OpenVR device loaded, but XRSettings.isDeviceActive is false.");
                    yield break;
                }

                _xrLoaded = true;
                ApplyXRSettings();
                _log.LogInfo($"VR initialized via {_activeBackendDescription}! HMD='{XRDevice.model}', EyeTex={XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight}, Refresh={XRDevice.refreshRate:F1}Hz, activeColorSpace={QualitySettings.activeColorSpace}");
                OnVRActivated?.Invoke();
            }
            finally
            {
                _initRunning = false;
            }
        }

        public static void ApplyXRSettings()
        {
            if (!_xrLoaded)
            {
                return;
            }

            TrackingSpaceType spaceType = ModConfig.RoomScaleTracking.Value
                ? TrackingSpaceType.RoomScale
                : TrackingSpaceType.Stationary;

            XRDevice.SetTrackingSpaceType(spaceType);

            float targetScale = Mathf.Clamp(ModConfig.RenderScale.Value, 0.5f, 2.0f);
            if (Mathf.Abs(XRSettings.eyeTextureResolutionScale - targetScale) > 0.001f)
            {
                XRSettings.eyeTextureResolutionScale = targetScale;
            }

            XRSettings.showDeviceView = true;

            Recenter();
        }

        public static void Recenter()
        {
            if (_xrLoaded && XRSettings.isDeviceActive)
            {
                // NOTE: Do NOT call UnityEngine.XR.InputTracking.Recenter() here!
                // On Unity 2017.4 + OpenComposite (VDXR), InputTracking.Recenter() calls
                // IVRSystem_015::ResetSeatedZeroPose() which triggers a native crash/SEH unwind
                // in vrclient.dll, causing Unity's PlayerLoop to fail recursively (0 FPS black screen).
                // Instead, perform a pure software recenter offset applied to the VR camera rig.
                Vector3 headLocalPos = InputTracking.GetLocalPosition(XRNode.CenterEye);
                Quaternion headLocalRot = InputTracking.GetLocalRotation(XRNode.CenterEye);
                _softwareRecenterYawOffset = -headLocalRot.eulerAngles.y;
                _softwareRecenterLocalPosOffset = headLocalPos;
                _log?.LogInfo($"VR software recentered (yawOffset={_softwareRecenterYawOffset:F1}°, posOffset={_softwareRecenterLocalPosOffset}).");
            }
        }

        private static int FillAllCameras()
        {
            int count = UnityEngine.Camera.allCamerasCount;
            if (count <= 0)
            {
                return 0;
            }

            if (_cameraBuffer.Length < count)
            {
                _cameraBuffer = new UnityEngine.Camera[Math.Max(count, _cameraBuffer.Length * 2)];
            }

            return UnityEngine.Camera.GetAllCameras(_cameraBuffer);
        }

        public static UnityEngine.Camera GetActiveMainCamera()
        {
            UnityEngine.Camera main = UnityEngine.Camera.main;
            if (IsRenderableMainCamera(main))
            {
                return main;
            }

            int count = FillAllCameras();
            for (int i = 0; i < count; i++)
            {
                if (IsRenderableMainCamera(_cameraBuffer[i]) && _cameraBuffer[i].CompareTag("MainCamera"))
                {
                    return _cameraBuffer[i];
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (IsRenderableMainCamera(_cameraBuffer[i]))
                {
                    return _cameraBuffer[i];
                }
            }

            return null;
        }

        public const string VRUICameraName = "HFFVR_UICamera";

        public static bool IsVRUICamera(UnityEngine.Camera cam)
        {
            return cam != null &&
                   (WorldSpaceUIPatch.IsAdoptedUICamera(cam) ||
                    string.Equals(cam.name, "Menu Camera", StringComparison.OrdinalIgnoreCase));
        }

        public static void EnforceVRCameraSetup(bool force = false)
        {
            if (!IsVRActive)
            {
                return;
            }

            if (!force && _lastEnforceFrame == Time.frameCount)
            {
                return;
            }
            _lastEnforceFrame = Time.frameCount;

            int count = FillAllCameras();
            for (int i = 0; i < count; i++)
            {
                UnityEngine.Camera cam = _cameraBuffer[i];
                if (cam == null)
                {
                    continue;
                }

                if (IsUIOverlayCamera(cam))
                {
                    WorldSpaceUIPatch.AdoptVanillaUICamera(cam);
                }
            }

            bool useDedicatedUiCam = WorldSpaceUIPatch.HasActiveUICamera;
            for (int i = 0; i < count; i++)
            {
                UnityEngine.Camera cam = _cameraBuffer[i];
                if (cam == null)
                {
                    continue;
                }

                if (IsRenderableMainCamera(cam))
                {
                    const int uiLayerBit = 1 << 5;
                    if (useDedicatedUiCam)
                    {
                        if ((cam.cullingMask & uiLayerBit) != 0)
                        {
                            cam.cullingMask &= ~uiLayerBit;
                        }
                    }
                    else
                    {
                        if ((cam.cullingMask & uiLayerBit) == 0)
                        {
                            cam.cullingMask |= uiLayerBit;
                        }
                    }
                }
            }
        }

        private static bool IsUIOverlayCamera(UnityEngine.Camera cam)
        {
            if (cam == null)
            {
                return false;
            }

            if (WorldSpaceUIPatch.IsAdoptedUICamera(cam) ||
                string.Equals(cam.name, "Menu Camera", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (cam.targetTexture != null)
            {
                return false;
            }

            const int uiLayerBit = 1 << 5;
            return cam.clearFlags == CameraClearFlags.Depth && (cam.cullingMask & ~uiLayerBit) == 0;
        }

        private static bool IsRenderableMainCamera(UnityEngine.Camera cam)
        {
            return cam != null &&
                   cam.enabled &&
                   cam.gameObject.activeInHierarchy &&
                   cam.targetTexture == null &&
                   !cam.orthographic &&
                   !IsVRUICamera(cam) &&
                   !IsUIOverlayCamera(cam);
        }

        private static string GetOpenVrDllPath()
        {
            return Path.Combine(Path.Combine(Application.dataPath, "Plugins"), "openvr_api.dll");
        }

        private static bool DetectOpenCompositeActive(string resolvedRuntimePath, string openvrDllPath)
        {
            if (ModConfig.RuntimeBackend.Value == VRRuntimeBackend.SteamVR)
            {
                return false;
            }

            if (IsOpenCompositePath(resolvedRuntimePath) ||
                IsOpenCompositePath(Environment.GetEnvironmentVariable("VR_OVERRIDE")))
            {
                return true;
            }

            if (IsOpenCompositeDropInDll(openvrDllPath))
            {
                return true;
            }

            if (IsOpenCompositeVrPathRuntime())
            {
                return true;
            }

            try
            {
                if (GetModuleHandleW("openxr_loader.dll") != IntPtr.Zero ||
                    GetModuleHandleW("virtualdesktop-openxr-32.dll") != IntPtr.Zero)
                {
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool IsOpenCompositePath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            string normalized = path.Trim().Trim('"');
            if (normalized.IndexOf("steamvr", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            if (normalized.IndexOf("opencomposite", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            try
            {
                if (Directory.Exists(normalized))
                {
                    if (File.Exists(Path.Combine(normalized, "apps-config.json")) ||
                        File.Exists(Path.Combine(normalized, "opencomposite.ini")) ||
                        File.Exists(Path.Combine(Path.Combine(normalized, "bin"), "apps-config.json")) ||
                        File.Exists(Path.Combine(Path.Combine(normalized, "bin"), "opencomposite.ini")))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool IsOpenCompositeDropInDll(string openvrDllPath)
        {
            if (string.IsNullOrEmpty(openvrDllPath) || !File.Exists(openvrDllPath))
            {
                return false;
            }

            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(openvrDllPath);
                if ((!string.IsNullOrEmpty(info.FileDescription) &&
                     info.FileDescription.IndexOf("OpenComposite", StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(info.ProductName) &&
                     info.ProductName.IndexOf("OpenComposite", StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (!string.IsNullOrEmpty(info.OriginalFilename) &&
                     info.OriginalFilename.IndexOf("OpenComposite", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }

                if (string.IsNullOrEmpty(info.CompanyName) ||
                    info.CompanyName.IndexOf("Valve", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool IsOpenCompositeVrPathRuntime()
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(localAppData))
                {
                    return false;
                }

                string vrpathFile = Path.Combine(Path.Combine(localAppData, "openvr"), "openvrpaths.vrpath");
                if (!File.Exists(vrpathFile))
                {
                    return false;
                }

                string json = File.ReadAllText(vrpathFile);
                Match runtimeArr = Regex.Match(json, @"""runtime""\s*:\s*\[(?<arr>[^\]]*)\]", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (!runtimeArr.Success)
                {
                    return false;
                }

                MatchCollection items = Regex.Matches(runtimeArr.Groups["arr"].Value, @"""(?<val>(?:[^""\\]|\\.)*)""");
                for (int i = 0; i < items.Count; i++)
                {
                    string entry = items[i].Groups["val"].Value.Replace(@"\\", @"\");
                    if (IsOpenCompositePath(entry))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        private static string FindVdxrJson32()
        {
            string custom = ModConfig.VDXRRuntimeJsonPath.Value;
            if (!string.IsNullOrEmpty(custom) && File.Exists(custom))
            {
                return custom;
            }

            string programW6432 = Environment.GetEnvironmentVariable("ProgramW6432");
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string[] candidates =
            {
                @"C:\Program Files\Virtual Desktop Streamer\OpenXR\virtualdesktop-openxr-32.json",
                !string.IsNullOrEmpty(programW6432)
                    ? Path.Combine(programW6432, @"Virtual Desktop Streamer\OpenXR\virtualdesktop-openxr-32.json")
                    : null,
                !string.IsNullOrEmpty(programFiles)
                    ? Path.Combine(programFiles, @"Virtual Desktop Streamer\OpenXR\virtualdesktop-openxr-32.json")
                    : null,
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                if (!string.IsNullOrEmpty(candidates[i]) && File.Exists(candidates[i]))
                {
                    return candidates[i];
                }
            }

            try
            {
                Process[] vdProcs = Process.GetProcessesByName("VirtualDesktop.Streamer");
                for (int i = 0; i < vdProcs.Length; i++)
                {
                    Process proc = vdProcs[i];
                    try
                    {
                        string exe = proc.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exe))
                        {
                            string p = Path.Combine(Path.GetDirectoryName(exe) ?? string.Empty, @"OpenXR\virtualdesktop-openxr-32.json");
                            if (File.Exists(p))
                            {
                                return p;
                            }
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch
            {
            }

            try
            {
                RegistryView[] views = { RegistryView.Registry64, RegistryView.Registry32 };
                for (int v = 0; v < views.Length; v++)
                {
                    using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, views[v]))
                    {
                        using (RegistryKey oxrKey = hklm.OpenSubKey(@"SOFTWARE\Khronos\OpenXR\1"))
                        {
                            string active = oxrKey?.GetValue("ActiveRuntime") as string;
                            if (!string.IsNullOrEmpty(active) &&
                                active.IndexOf("virtualdesktop-openxr", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                string dir = Path.GetDirectoryName(active);
                                string candidate32 = dir != null ? Path.Combine(dir, "virtualdesktop-openxr-32.json") : null;
                                if (!string.IsNullOrEmpty(candidate32) && File.Exists(candidate32))
                                {
                                    return candidate32;
                                }
                                if (File.Exists(active))
                                {
                                    return active;
                                }
                            }
                        }

                        using (RegistryKey availKey = hklm.OpenSubKey(@"SOFTWARE\Khronos\OpenXR\1\AvailableRuntimes"))
                        {
                            if (availKey != null)
                            {
                                string[] names = availKey.GetValueNames();
                                for (int i = 0; i < names.Length; i++)
                                {
                                    if (names[i].IndexOf("virtualdesktop-openxr-32.json", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                        File.Exists(names[i]))
                                    {
                                        return names[i];
                                    }
                                }
                            }
                        }

                        using (RegistryKey svcKey = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Virtual Desktop Service"))
                        {
                            string imagePath = svcKey?.GetValue("ImagePath") as string;
                            if (!string.IsNullOrEmpty(imagePath))
                            {
                                string trimmed = imagePath.Trim().Trim('"');
                                string dir = Path.GetDirectoryName(trimmed);
                                if (!string.IsNullOrEmpty(dir))
                                {
                                    string p = Path.Combine(dir, @"OpenXR\virtualdesktop-openxr-32.json");
                                    if (File.Exists(p))
                                    {
                                        return p;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"Registry lookup for VDXR OpenXR manifest failed: {ex.Message}");
            }

            return null;
        }

        private static void EnsureGameRootOpenCompositeIni()
        {
            try
            {
                string gameDir = Path.GetDirectoryName(Application.dataPath);
                if (string.IsNullOrEmpty(gameDir))
                {
                    return;
                }

                string iniPath = Path.Combine(gameDir, "opencomposite.ini");
                if (File.Exists(iniPath))
                {
                    string[] lines = File.ReadAllLines(iniPath);
                    bool foundInvert = false;
                    bool updated = false;
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string trimmed = lines[i].Trim();
                        if (trimmed.StartsWith("invertUsingShaders", StringComparison.OrdinalIgnoreCase))
                        {
                            int eq = trimmed.IndexOf('=');
                            if (eq > 0 && trimmed.Substring(0, eq).Trim().Equals("invertUsingShaders", StringComparison.OrdinalIgnoreCase))
                            {
                                foundInvert = true;
                                string val = trimmed.Substring(eq + 1).Trim();
                                if (!val.Equals("true", StringComparison.OrdinalIgnoreCase) && val != "1")
                                {
                                    lines[i] = "invertUsingShaders=true";
                                    updated = true;
                                }
                            }
                        }
                    }

                    if (!foundInvert)
                    {
                        string[] extended = new string[lines.Length + 1];
                        Array.Copy(lines, extended, lines.Length);
                        extended[lines.Length] = "invertUsingShaders=true";
                        lines = extended;
                        updated = true;
                    }

                    if (updated)
                    {
                        File.WriteAllText(iniPath, string.Join(Environment.NewLine, lines) + Environment.NewLine);
                        _log?.LogInfo($"Updated '{iniPath}' with invertUsingShaders=true for OpenComposite/VDXR swapchain rect compatibility.");
                    }
                    return;
                }

                string content = string.Join(Environment.NewLine, new[]
                {
                    "; HFFVR compatibility defaults when running under OpenComposite + OpenXR (VDXR)",
                    "renderCustomHands=false",
                    "supersampleRatio=1.0",
                    "invertUsingShaders=true",
                    "enableHiddenMeshFix=true",
                    "admitUnknownProps=true",
                    "haptics=true",
                    "stopOnSoftAbort=false",
                    string.Empty
                });
                File.WriteAllText(iniPath, content);
                _log?.LogInfo($"Created OpenComposite compatibility config at '{iniPath}' (invertUsingShaders=true).");
            }
            catch (Exception ex)
            {
                _log?.LogWarning($"EnsureGameRootOpenCompositeIni failed: {ex.Message}");
            }
        }
    }
}
