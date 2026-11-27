using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HFFVR.Config;
using HFFVR.UI;
using HFFVR.VR;
using I2.Loc;
using InControl;
using Multiplayer;
using UnityEngine;
using XInputDotNetPure;

namespace HFFVR.Patches
{
    [HarmonyPatch(typeof(HumanControls))]
    public static class VRInputPatch
    {
        private struct ReadInputState
        {
            public float YawAngle;
            public bool WasMouseControl;
        }

        private static readonly Dictionary<int, bool> StickLatched = new Dictionary<int, bool>();
        private static float _mouseAccum;
        private static float _pendingKeyboardSnapYaw;
        private static bool _didSnapTurnThisTick;
        private static bool _hasLastMouseControl;
        private static bool _lastMouseControl;

        public static void QueueSnapTurn(float degrees)
        {
            _pendingKeyboardSnapYaw += degrees;
        }

        public static void ClearPendingSnapTurn()
        {
            _pendingKeyboardSnapYaw = 0f;
        }

        internal static bool ConsumeSnapTurnedFlag()
        {
            bool snapped = _didSnapTurnThisTick;
            _didSnapTurnThisTick = false;
            return snapped;
        }

        [HarmonyPatch("OnEnable")]
        [HarmonyPostfix]
        private static void OnEnable_Postfix(HumanControls __instance)
        {
            if (__instance != null &&
                ModConfig.FixControllerTutorials.Value &&
                MenuSystem.instance != null &&
                MenuSystem.instance.GetCurrentInputDevice() == MenuSystem.eInputDeviceType.Controller)
            {
                __instance.mouseControl = false;
            }
        }

        [HarmonyPatch("ReadInput")]
        [HarmonyPrefix]
        private static void ReadInput_Prefix(HumanControls __instance, Human ___humanScript, out ReadInputState __state)
        {
            __state = new ReadInputState
            {
                YawAngle = __instance != null ? __instance.cameraYawAngle : 0f,
                WasMouseControl = __instance != null && __instance.mouseControl
            };
            bool isPrimary = ___humanScript == null ||
                             ___humanScript.player == null ||
                             (___humanScript.player.isLocalPlayer && ___humanScript.player.localCoopIndex == 0);
            if (isPrimary)
            {
                _didSnapTurnThisTick = false;
            }
        }

        [HarmonyPatch("ReadInput")]
        [HarmonyPostfix]
        private static void ReadInput_Postfix(
            HumanControls __instance,
            PlayerActions ___controllerBindings,
            Human ___humanScript,
            ReadInputState __state,
            ref float cameraYaw)
        {
            if (__instance == null)
            {
                return;
            }

            bool isPrimary = ___humanScript == null ||
                             ___humanScript.player == null ||
                             (___humanScript.player.isLocalPlayer && ___humanScript.player.localCoopIndex == 0);

            // Prevent tiny mouse micro-jitter on the desk from interrupting controller mode.
            if (VRBootstrap.IsVRActive &&
                !__state.WasMouseControl &&
                __instance.mouseControl &&
                __instance.calc_keyWalk.sqrMagnitude < 0.001f &&
                !Input.GetMouseButton(0) &&
                !Input.GetMouseButton(1) &&
                __instance.calc_keyLook.sqrMagnitude < 0.04f)
            {
                __instance.mouseControl = false;
            }

            if (ModConfig.FixControllerTutorials.Value && ___controllerBindings != null)
            {
                if (___controllerBindings.LeftHand.Value > 0.05f ||
                    ___controllerBindings.RightHand.Value > 0.05f ||
                    ___controllerBindings.Jump.IsPressed ||
                    ___controllerBindings.Unconscious.IsPressed ||
                    ___controllerBindings.ShootFireworks.IsPressed)
                {
                    __instance.mouseControl = false;
                }
            }

            if (isPrimary && ModConfig.FixControllerTutorials.Value)
            {
                if (!_hasLastMouseControl || _lastMouseControl != __instance.mouseControl)
                {
                    _hasLastMouseControl = true;
                    _lastMouseControl = __instance.mouseControl;
                    if (TutorialRepository.instance != null && SubtitleManager.instance != null)
                    {
                        TutorialBlock.RefreshTextOnAllBlocks();
                    }
                }
            }

            if (!VRBootstrap.IsVRActive)
            {
                return;
            }

            // Do not let mouse/stick menu navigation rotate the VR camera in MainMenu or overlays.
            if (WorldSpaceUIPatch.IsMenuOrStartupActive())
            {
                cameraYaw = __state.YawAngle;
                if (isPrimary)
                {
                    _mouseAccum = 0f;
                    _pendingKeyboardSnapYaw = 0f;
                }
                return;
            }

            float delta = cameraYaw - __state.YawAngle;
            bool snapMode = ModConfig.TurnMode.Value == VRTurnMode.Snap;

            if (__instance.mouseControl)
            {
                if (snapMode && ModConfig.SnapTurnOnMouse.Value)
                {
                    cameraYaw = __state.YawAngle;
                    _mouseAccum += delta;
                    const float mouseSnapThreshold = 15f;
                    if (Mathf.Abs(_mouseAccum) >= mouseSnapThreshold)
                    {
                        cameraYaw += Mathf.Sign(_mouseAccum) * ModConfig.SnapTurnAngle.Value;
                        _mouseAccum = 0f;
                        if (isPrimary)
                        {
                            _didSnapTurnThisTick = true;
                        }
                    }
                }
                else
                {
                    cameraYaw = __state.YawAngle + delta * ModConfig.SmoothTurnMultiplier.Value;
                }
            }
            else
            {
                if (snapMode)
                {
                    cameraYaw = __state.YawAngle;
                    float joyX = ___controllerBindings != null ? ___controllerBindings.LookX : __instance.calc_joyLook.x;
                    int id = __instance.GetInstanceID();
                    StickLatched.TryGetValue(id, out bool latched);

                    if (Mathf.Abs(joyX) >= 0.55f)
                    {
                        if (!latched)
                        {
                            cameraYaw += Mathf.Sign(joyX) * ModConfig.SnapTurnAngle.Value;
                            StickLatched[id] = true;
                            if (isPrimary)
                            {
                                _didSnapTurnThisTick = true;
                            }
                        }
                    }
                    else if (Mathf.Abs(joyX) <= 0.30f)
                    {
                        StickLatched[id] = false;
                    }
                }
                else
                {
                    cameraYaw = __state.YawAngle + delta * ModConfig.SmoothTurnMultiplier.Value;
                }
            }

            if (isPrimary && Mathf.Abs(_pendingKeyboardSnapYaw) > 0.01f)
            {
                cameraYaw += _pendingKeyboardSnapYaw;
                _pendingKeyboardSnapYaw = 0f;
                _didSnapTurnThisTick = true;
            }
        }
    }

    /// <summary>
    /// Prevents Unity's OpenVR virtual controller joysticks (e.g.
    /// "OpenVR Controller(Oculus Quest (Left Controller)) - Left") from attaching as
    /// unknown active InControl devices and stealing InputManager.ActiveDevice away
    /// from real Xbox / Virtual Desktop emulated gamepads.
    /// </summary>
    [HarmonyPatch]
    public static class VRControllerCompatPatch
    {
        private static readonly HashSet<string> LoggedIgnoredJoysticks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly FieldInfo ActiveDeviceField = AccessTools.Field(typeof(InputManager), "activeDevice");
        private static readonly MethodInfo SuspendInBackgroundSetter =
            AccessTools.Property(typeof(InputManager), "SuspendInBackground")?.GetSetMethod(true);

        private static readonly string[] RealGamepadTokens =
        {
            "Xbox",
            "GameSir",
            "Xiaoji",
            "DualShock",
            "DualSense",
            "PlayStation",
            "Pro Controller",
            "Logitech",
            "8BitDo"
        };

        private static readonly string[] VirtualVRJoystickTokens =
        {
            "OpenVR Controller",
            "OpenVR",
            "OpenXR",
            "Oculus",
            "Meta Quest",
            "HTC Vive",
            "Vive Controller",
            "Valve Index",
            "Knuckles",
            "WindowsMR",
            "Mixed Reality",
            "VR Controller",
            "XR Controller"
        };

        public static bool IsVirtualVRControllerJoystick(string nameOrMeta)
        {
            if (string.IsNullOrEmpty(nameOrMeta))
            {
                return false;
            }

            for (int i = 0; i < RealGamepadTokens.Length; i++)
            {
                if (nameOrMeta.IndexOf(RealGamepadTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }
            }

            for (int i = 0; i < VirtualVRJoystickTokens.Length; i++)
            {
                if (nameOrMeta.IndexOf(VirtualVRJoystickTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsVirtualVRDevice(InputDevice dev)
        {
            return dev != null &&
                   (IsVirtualVRControllerJoystick(dev.Meta) || IsVirtualVRControllerJoystick(dev.Name));
        }

        private static void EnsureBackgroundPollingEnabled()
        {
            if (VRBootstrap.IsVRActive && InputManager.IsSetup && InputManager.SuspendInBackground)
            {
                SuspendInBackgroundSetter?.Invoke(null, new object[] { false });
            }
        }

        public static void PurgeVirtualVRControllerDevices()
        {
            EnsureBackgroundPollingEnabled();
            if (!ModConfig.FilterVirtualVRJoysticks.Value || !InputManager.IsSetup || InputManager.Devices == null)
            {
                return;
            }

            List<InputDevice> toDetach = null;
            for (int i = 0; i < InputManager.Devices.Count; i++)
            {
                InputDevice dev = InputManager.Devices[i];
                if (dev != null && dev.IsUnknown && IsVirtualVRDevice(dev))
                {
                    dev.Passive = true;
                    if (toDetach == null)
                    {
                        toDetach = new List<InputDevice>();
                    }
                    toDetach.Add(dev);
                }
            }

            if (toDetach != null)
            {
                for (int i = 0; i < toDetach.Count; i++)
                {
                    InputManager.DetachDevice(toDetach[i]);
                    Plugin.LogSource?.LogInfo($"Detached virtual VR joystick from InControl: {toDetach[i].Meta}");
                }
            }

            EnsureValidActiveController();
        }

        private static InputDevice FindFirstKnownController()
        {
            if (!InputManager.IsSetup || InputManager.Devices == null)
            {
                return null;
            }

            for (int i = 0; i < InputManager.Devices.Count; i++)
            {
                InputDevice dev = InputManager.Devices[i];
                if (dev != null &&
                    dev != InputDevice.Null &&
                    dev.IsKnown &&
                    !dev.Passive &&
                    dev.DeviceClass == InputDeviceClass.Controller)
                {
                    return dev;
                }
            }

            return null;
        }

        private static void EnsureValidActiveController()
        {
            if (!InputManager.IsSetup || ActiveDeviceField == null)
            {
                return;
            }

            InputDevice current = InputManager.ActiveDevice;
            bool currentIsInvalidVirtual = current != null &&
                                           current != InputDevice.Null &&
                                           current.IsUnknown &&
                                           IsVirtualVRDevice(current);

            if (currentIsInvalidVirtual)
            {
                current.Passive = true;
                InputDevice fallback = FindFirstKnownController() ?? InputDevice.Null;
                ActiveDeviceField.SetValue(null, fallback);
                return;
            }

            // Unknown InControl devices have no mapped LeftStick/RightStick/Trigger/Action controls in HFF;
            // never let an unknown device override a connected known controller.
            if (current == null || current == InputDevice.Null || current.IsUnknown)
            {
                InputDevice known = FindFirstKnownController();
                if (known != null)
                {
                    if (current != null && current != InputDevice.Null && current.IsUnknown)
                    {
                        current.Passive = true;
                    }
                    ActiveDeviceField.SetValue(null, known);
                }
            }
        }

        private static bool HasRealControllerActivity(InputDevice dev)
        {
            if (dev == null ||
                dev == InputDevice.Null ||
                !dev.IsKnown ||
                dev.Passive ||
                dev.DeviceClass != InputDeviceClass.Controller)
            {
                return false;
            }

            return dev.AnyButton.IsPressed ||
                   dev.CommandIsPressed ||
                   dev.Direction.Vector.magnitude > 0.2f ||
                   dev.LeftStick.Vector.magnitude > 0.2f ||
                   dev.RightStick.Vector.magnitude > 0.2f ||
                   dev.LeftTrigger.Value > 0.2f ||
                   dev.RightTrigger.Value > 0.2f;
        }

        [HarmonyPatch(typeof(UnityInputDeviceManager), "DetectJoystickDevice")]
        [HarmonyPrefix]
        private static bool UnityInputDeviceManager_DetectJoystickDevice_Prefix(int unityJoystickId, string unityJoystickName)
        {
            if (!ModConfig.FilterVirtualVRJoysticks.Value)
            {
                return true;
            }

            if (IsVirtualVRControllerJoystick(unityJoystickName))
            {
                if (LoggedIgnoredJoysticks.Add(unityJoystickName))
                {
                    Plugin.LogSource?.LogInfo($"Ignoring virtual VR joystick #{unityJoystickId} ('{unityJoystickName}') in InControl so gamepad input stays stable.");
                }
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(InputManager), "AttachDevice")]
        [HarmonyPrefix]
        private static bool InputManager_AttachDevice_Prefix(InputDevice inputDevice)
        {
            if (!ModConfig.FilterVirtualVRJoysticks.Value || inputDevice == null)
            {
                return true;
            }

            if (inputDevice.IsUnknown && IsVirtualVRDevice(inputDevice))
            {
                inputDevice.Passive = true;
                string key = !string.IsNullOrEmpty(inputDevice.Meta) ? inputDevice.Meta : (inputDevice.Name ?? "UnknownOpenVR");
                if (LoggedIgnoredJoysticks.Add(key))
                {
                    Plugin.LogSource?.LogInfo($"Blocked unknown virtual VR device '{key}' from attaching to InControl.");
                }
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(InputManager), "UpdateActiveDevice")]
        [HarmonyPostfix]
        private static void InputManager_UpdateActiveDevice_Postfix()
        {
            EnsureBackgroundPollingEnabled();
            if (!ModConfig.FilterVirtualVRJoysticks.Value)
            {
                return;
            }

            EnsureValidActiveController();
        }

        /// <summary>
        /// Replaces InControl's Thread.Sleep(16) background worker + RingBuffer queue (~32Hz on default
        /// Windows timer resolution) with direct synchronous XInput polling so 90Hz VR gameplay gets fresh
        /// GameSir / Xbox stick and trigger samples every frame without walking stutters.
        /// </summary>
        [HarmonyPatch(typeof(XInputDeviceManager), "GetState", new[] { typeof(int) })]
        [HarmonyPrefix]
        private static bool XInputDeviceManager_GetState_Prefix(int deviceIndex, ref GamePadState __result)
        {
            if (!VRBootstrap.IsVRActive || deviceIndex < 0 || deviceIndex > 3)
            {
                return true;
            }

            try
            {
                __result = GamePad.GetState((PlayerIndex)deviceIndex);
                return false;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// Prevents Windows window-focus losses while streaming over Virtual Desktop / OpenXR
        /// from clearing active controller state or resetting stick ticks mid-walk.
        /// </summary>
        [HarmonyPatch(typeof(InputManager), "OnApplicationFocus", new[] { typeof(bool) })]
        [HarmonyPrefix]
        private static bool InputManager_OnApplicationFocus_Prefix(bool focusState)
        {
            if (VRBootstrap.IsVRActive && !focusState)
            {
                EnsureBackgroundPollingEnabled();
                return false;
            }

            return true;
        }

        /// <summary>
        /// Vanilla MenuSystem.ControlerInput() bypasses InControl and directly polls raw
        /// "joystick 1 analog 0..19" and JoystickButton0..19. In VR, joystick 1 is the
        /// OpenVR Left Controller, whose resting trigger/axis values can lock MenuSystem
        /// into Controller mode even when using Mouse & Keyboard (hiding the VR cursor).
        /// </summary>
        [HarmonyPatch(typeof(MenuSystem), "ControlerInput")]
        [HarmonyPrefix]
        private static bool MenuSystem_ControlerInput_Prefix(ref bool __result)
        {
            if (!ModConfig.FilterVirtualVRJoysticks.Value || !InputManager.IsSetup)
            {
                return true;
            }

            if (HasRealControllerActivity(InputManager.ActiveDevice))
            {
                __result = true;
                return false;
            }

            if (InputManager.Devices != null)
            {
                for (int i = 0; i < InputManager.Devices.Count; i++)
                {
                    if (HasRealControllerActivity(InputManager.Devices[i]))
                    {
                        __result = true;
                        return false;
                    }
                }
            }

            __result = false;
            return false;
        }
    }

    /// <summary>
    /// Fixes vanilla PC Human: Fall Flat's TutorialRepositoryItem.GetText() bug where
    /// controller prompts only appeared if ControllerJumpPressed() or MenuWasPressed
    /// happened on the exact frame GetText() was evaluated.
    /// </summary>
    [HarmonyPatch]
    public static class VRTutorialPromptPatch
    {
        private static readonly MethodInfo ReplaceKeyboardControlsMethod =
            AccessTools.Method(typeof(TutorialRepositoryItem), "ReplaceKeyboardControls", new[] { typeof(string) });
        private static readonly FieldInfo MenuSystemDeviceField =
            AccessTools.Field(typeof(MenuSystem), "mDevice");

        private static bool IsControllerCommandPressed()
        {
            InputDevice activeDevice = InputManager.ActiveDevice;
            return activeDevice != null &&
                   activeDevice != InputDevice.Null &&
                   activeDevice.IsKnown &&
                   activeDevice.DeviceClass == InputDeviceClass.Controller &&
                   activeDevice.CommandWasPressed &&
                   !Input.GetKeyDown(KeyCode.Escape);
        }

        private static bool IsLocalPlayerUsingController()
        {
            if (NetGame.instance != null && NetGame.instance.players != null)
            {
                for (int i = 0; i < NetGame.instance.players.Count; i++)
                {
                    NetPlayer player = NetGame.instance.players[i];
                    if (player != null && player.isLocalPlayer && player.controls != null)
                    {
                        if (!player.controls.mouseControl || player.controls.ControllerJumpPressed())
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private static bool IsControllerActiveForTutorials()
        {
            if (IsControllerCommandPressed())
            {
                return true;
            }

            bool menuOpen = MenuSystem.instance != null && MenuSystem.instance.state != MenuSystemState.Inactive;
            if (menuOpen)
            {
                MenuSystem.eInputDeviceType devType = MenuSystem.instance.GetCurrentInputDevice();
                if (devType == MenuSystem.eInputDeviceType.Controller)
                {
                    return true;
                }
                if (devType == MenuSystem.eInputDeviceType.Keyboard || devType == MenuSystem.eInputDeviceType.Mouse)
                {
                    return false;
                }
            }

            return IsLocalPlayerUsingController();
        }

        private static void SyncLocalPlayersMouseControl(bool useMouseControl)
        {
            if (NetGame.instance == null || NetGame.instance.players == null)
            {
                return;
            }

            for (int i = 0; i < NetGame.instance.players.Count; i++)
            {
                NetPlayer player = NetGame.instance.players[i];
                if (player != null && player.isLocalPlayer && player.controls != null)
                {
                    player.controls.mouseControl = useMouseControl;
                }
            }
        }

        private static void RefreshOpenTutorialMenus()
        {
            if (MenuSystem.instance == null || MenuSystem.instance.activeMenu == null || TutorialRepository.instance == null)
            {
                return;
            }

            if (MenuSystem.instance.activeMenu is PauseMenu pauseMenu &&
                pauseMenu.textArea != null &&
                Game.instance != null &&
                Game.instance.workshopLevel == null)
            {
                List<string> list = TutorialRepository.instance.ListShownItems(
                    Game.instance.currentLevelNumber,
                    Game.instance.currentCheckpointNumber + 1);
                while (list.Count > 5)
                {
                    list.RemoveAt(0);
                }
                pauseMenu.textArea.text = string.Join("\r\n-----\r\n", list.ToArray());
            }
            else if (MenuSystem.instance.activeMenu is TutorialLogMenu tutLog &&
                     tutLog.textArea != null)
            {
                GameSave.GetProgress(out int levelNumber, out int checkpoint);
                List<string> list = TutorialRepository.instance.ListShownItems(levelNumber, checkpoint);
                tutLog.textArea.text = string.Join("\r\n-----\r\n", list.ToArray());
            }
        }

        [HarmonyPatch(typeof(MenuSystem), "ShowPauseMenu")]
        [HarmonyPrefix]
        private static void MenuSystem_ShowPauseMenu_Prefix(MenuSystem __instance)
        {
            if (!ModConfig.FixControllerTutorials.Value || __instance == null || MenuSystemDeviceField == null)
            {
                return;
            }

            // ShowPauseMenu() runs inside FixedUpdate before OnGUI updates MenuSystem.mDevice.
            // Sync mDevice up front so PauseMenu.OnGotFocus() renders the matching tutorial layout.
            if (IsControllerCommandPressed() || (IsLocalPlayerUsingController() && !Input.GetKeyDown(KeyCode.Escape)))
            {
                if (__instance.GetCurrentInputDevice() != MenuSystem.eInputDeviceType.Controller)
                {
                    MenuSystemDeviceField.SetValue(__instance, MenuSystem.eInputDeviceType.Controller);
                    __instance.InputDeviceChange?.Invoke(MenuSystem.eInputDeviceType.Controller);
                }
            }
            else if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (__instance.GetCurrentInputDevice() == MenuSystem.eInputDeviceType.Controller)
                {
                    MenuSystemDeviceField.SetValue(__instance, MenuSystem.eInputDeviceType.Keyboard);
                    __instance.InputDeviceChange?.Invoke(MenuSystem.eInputDeviceType.Keyboard);
                }
            }
        }

        [HarmonyPatch(typeof(TutorialRepositoryItem), "GetText")]
        [HarmonyPrefix]
        private static bool TutorialRepositoryItem_GetText_Prefix(TutorialRepositoryItem __instance, ref string __result)
        {
            if (!ModConfig.FixControllerTutorials.Value || __instance == null)
            {
                return true;
            }

            bool useController = IsControllerActiveForTutorials();
            if (useController)
            {
                if (!string.IsNullOrEmpty(__instance.term))
                {
                    string localizedController = ScriptLocalization.Get(__instance.term);
                    if (!string.IsNullOrEmpty(localizedController))
                    {
                        __result = localizedController;
                        return false;
                    }
                }
                if (!string.IsNullOrEmpty(__instance.controllerText))
                {
                    __result = __instance.controllerText;
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(__instance.keyboardTerm))
            {
                string localized = ScriptLocalization.Get(__instance.keyboardTerm);
                if (!string.IsNullOrEmpty(localized))
                {
                    if (ReplaceKeyboardControlsMethod != null && Options.keyboardBindings != null)
                    {
                        __result = (string)ReplaceKeyboardControlsMethod.Invoke(__instance, new object[] { localized });
                    }
                    else
                    {
                        __result = localized;
                    }
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(__instance.term))
            {
                string fallback = ScriptLocalization.Get(__instance.term);
                if (!string.IsNullOrEmpty(fallback))
                {
                    __result = fallback;
                    return false;
                }
            }

            return true;
        }

        [HarmonyPatch(typeof(MenuSystem), "SetInputDevice")]
        [HarmonyPostfix]
        private static void MenuSystem_SetInputDevice_Postfix(MenuSystem.eInputDeviceType device)
        {
            if (!ModConfig.FixControllerTutorials.Value)
            {
                return;
            }

            SyncLocalPlayersMouseControl(device != MenuSystem.eInputDeviceType.Controller);

            if (TutorialRepository.instance != null && SubtitleManager.instance != null)
            {
                TutorialBlock.RefreshTextOnAllBlocks();
            }

            RefreshOpenTutorialMenus();
        }
    }
}
