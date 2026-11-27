using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using HFFVR.Config;
using HFFVR.Patches;
using HFFVR.UI;
using HFFVR.VR;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.XR;

namespace HFFVR
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.vrmod.humanfallflat";
        public const string PluginName = "Human Fall Flat VR";
        public const string PluginVersion = "0.3.0";

        private Harmony _harmony;
        private GameObject _runnerObject;
        private bool _loggedFallbackColorSpace;

        internal static ManualLogSource LogSource { get; private set; }

        private void Awake()
        {
            LogSource = Logger;
            ModConfig.Bind(Config);

            // Configure VDXR / OpenComposite environment variables before Unity or OpenVR touches any DLL.
            VRBootstrap.ConfigureRuntimeEnvironment(Logger);
            VRBootstrap.OnVRActivated += HandleVRActivated;

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll();

            WorldSpaceUIPatch.Initialize();
            SceneManager.sceneLoaded += OnSceneLoaded;

            EnsureRunner();
            Logger.LogInfo($"{PluginName} v{PluginVersion} initialized (backend={VRBootstrap.ActiveBackendDescription}).");
        }

        private void EnsureRunner()
        {
            if (_runnerObject != null)
            {
                return;
            }

            _runnerObject = new GameObject("HFFVR_Runner");
            DontDestroyOnLoad(_runnerObject);
            _runnerObject.AddComponent<VRRunner>();
        }

        private void HandleVRActivated()
        {
            if (!VRBootstrap.IsHardwareVRRunning && !_loggedFallbackColorSpace)
            {
                _loggedFallbackColorSpace = true;
                Logger.LogInfo($"VR patches active (non-hardware mode), activeColorSpace={QualitySettings.activeColorSpace}.");
            }

            VRControllerCompatPatch.PurgeVirtualVRControllerDevices();
            WorldSpaceUIPatch.EnsureUICamera();
            VRBootstrap.EnforceVRCameraSetup(force: true);
            VRCameraRigPatch.EnsureActiveCameraHasRigParent();
            WorldSpaceUIPatch.ScanAndConvertCanvases();
            WorldSpaceUIPatch.RecenterUI();
            if (MenuCameraEffects.instance != null)
            {
                PostFXPatch.ApplyVRPostOverrides(MenuCameraEffects.instance);
            }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            Logger.LogInfo($"Scene loaded: {scene.name} ({mode})");
            VRCameraRigPatch.ResetInterpolationState();
            EnsureRunner();
            if (VRBootstrap.IsVRActive)
            {
                HandleVRActivated();
            }
        }

        private void OnDestroy()
        {
            VRBootstrap.OnVRActivated -= HandleVRActivated;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            WorldSpaceUIPatch.Shutdown();
            _harmony?.UnpatchSelf();
        }
    }

    public class VRRunner : MonoBehaviour
    {
        private bool _started;
        private int _frames;
        private int _vrFrames;
        private float _vrActivatedTime = -1f;
        private float _nextHeartbeatTime;

        private void Start()
        {
            if (_started)
            {
                return;
            }
            _started = true;
            Plugin.LogSource.LogInfo("HFFVR_Runner.Start() reached.");
            VRBootstrap.Initialize(this, Plugin.LogSource);
        }

        private void OnDestroy()
        {
            Plugin.LogSource.LogWarning($"HFFVR_Runner.OnDestroy() called at frame {_frames} (vrFrames={_vrFrames})!");
        }

        private void Update()
        {
            _frames++;
            if (_frames == 1)
            {
                Plugin.LogSource.LogInfo("HFFVR_Runner first Update() tick reached.");
            }

            D3D11VRCompat.LogDiagnosticsIfUpdated(Plugin.LogSource);

            bool isTyping = MenuSystem.keyboardState != KeyboardState.None ||
                            Shell.visible ||
                            IsInputFieldFocused();

            if (!VRBootstrap.IsHardwareVRRunning &&
                !isTyping &&
                ModConfig.RetryVRKey.Value != KeyCode.None &&
                Input.GetKeyDown(ModConfig.RetryVRKey.Value))
            {
                VRBootstrap.RetryInitialize(this, Plugin.LogSource);
            }

            if (!VRBootstrap.IsVRActive)
            {
                WorldSpaceUIPatch.Tick();
                return;
            }

            _vrFrames++;
            if (_vrActivatedTime < 0f)
            {
                _vrActivatedTime = Time.realtimeSinceStartup;
                _nextHeartbeatTime = _vrActivatedTime + 5f;
            }

            float vrElapsed = Time.realtimeSinceStartup - _vrActivatedTime;
            if (_vrFrames == 10 || _vrFrames == 60 ||
                (vrElapsed <= 31f && Time.realtimeSinceStartup >= _nextHeartbeatTime))
            {
                if (Time.realtimeSinceStartup >= _nextHeartbeatTime)
                {
                    _nextHeartbeatTime = Time.realtimeSinceStartup + 5f;
                }
                Plugin.LogSource.LogInfo(
                    $"HFFVR VR heartbeat: vrFrames={_vrFrames}, totalFrames={_frames}, elapsed={vrElapsed:F1}s, " +
                    $"active={XRSettings.isDeviceActive}, eyeTex={XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight}, " +
                    $"aa={QualitySettings.antiAliasing}, mtProtected={D3D11VRCompat.IsMultithreadProtected}, srvFixHits={D3D11VRCompat.InterceptCount}");
            }

            WorldSpaceUIPatch.Tick();
            VRBootstrap.EnforceVRCameraSetup();
            VRCameraRigPatch.EnsureActiveCameraHasRigParent();

            if (!isTyping && ModConfig.RecenterKey.Value != KeyCode.None && Input.GetKeyDown(ModConfig.RecenterKey.Value))
            {
                VRBootstrap.Recenter();
                VRCameraRigPatch.CaptureFirstPersonBaseline();
                WorldSpaceUIPatch.RecenterUI();
            }

            if (!isTyping && ModConfig.ToggleFirstPersonKey.Value != KeyCode.None && Input.GetKeyDown(ModConfig.ToggleFirstPersonKey.Value))
            {
                ModConfig.CameraStyle.Value = ModConfig.CameraStyle.Value == VRCameraStyle.ThirdPersonDiorama
                    ? VRCameraStyle.FirstPersonExperimental
                    : VRCameraStyle.ThirdPersonDiorama;
                if (ModConfig.CameraStyle.Value == VRCameraStyle.FirstPersonExperimental)
                {
                    VRCameraRigPatch.CaptureFirstPersonBaseline();
                }
                Plugin.LogSource.LogInfo($"CameraStyle switched to: {ModConfig.CameraStyle.Value}");
            }

            bool menuOpen = (MenuSystem.instance != null && MenuSystem.instance.state != MenuSystemState.Inactive) ||
                            DialogOverlay.IsOnIncludingDelay();

            if (menuOpen || isTyping)
            {
                VRInputPatch.ClearPendingSnapTurn();
            }
            else
            {
                if (ModConfig.SnapTurnLeftKey.Value != KeyCode.None && Input.GetKeyDown(ModConfig.SnapTurnLeftKey.Value))
                {
                    VRInputPatch.QueueSnapTurn(-ModConfig.SnapTurnAngle.Value);
                }

                if (ModConfig.SnapTurnRightKey.Value != KeyCode.None && Input.GetKeyDown(ModConfig.SnapTurnRightKey.Value))
                {
                    VRInputPatch.QueueSnapTurn(ModConfig.SnapTurnAngle.Value);
                }
            }
        }

        private static bool IsInputFieldFocused()
        {
            EventSystem es = EventSystem.current;
            if (es == null || es.currentSelectedGameObject == null)
            {
                return false;
            }

            GameObject go = es.currentSelectedGameObject;
            InputField uguiInput = go.GetComponent<InputField>();
            if (uguiInput != null && uguiInput.isFocused)
            {
                return true;
            }

            TMP_InputField tmpInput = go.GetComponent<TMP_InputField>();
            return tmpInput != null && tmpInput.isFocused;
        }
    }
}
