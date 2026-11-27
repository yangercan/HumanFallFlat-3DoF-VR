using BepInEx.Configuration;
using UnityEngine;

namespace HFFVR.Config
{
    public enum VRCameraStyle
    {
        ThirdPersonDiorama,
        FirstPersonExperimental
    }

    public enum VRRuntimeBackend
    {
        VDXR,
        OpenXR,
        SteamVR,
        Auto
    }

    public enum VRTurnMode
    {
        Smooth,
        Snap
    }

    public static class ModConfig
    {
        public static ConfigEntry<bool> EnableVR;
        public static ConfigEntry<VRRuntimeBackend> RuntimeBackend;
        public static ConfigEntry<string> VDXRRuntimeJsonPath;
        public static ConfigEntry<bool> SkipHmdPresenceCheck;
        public static ConfigEntry<bool> ForceVRPatchesWithoutHMD;
        public static ConfigEntry<float> RenderScale;
        public static ConfigEntry<bool> RoomScaleTracking;

        public static ConfigEntry<VRCameraStyle> CameraStyle;
        public static ConfigEntry<float> DistanceMultiplier;
        public static ConfigEntry<float> FixedCameraTiltDeg;
        public static ConfigEntry<float> NearClipPlane;
        public static ConfigEntry<bool> DecoupleArmPitch;
        public static ConfigEntry<bool> InterpolatePhysicsCamera;

        public static ConfigEntry<VRTurnMode> TurnMode;
        public static ConfigEntry<float> SnapTurnAngle;
        public static ConfigEntry<bool> SnapTurnOnMouse;
        public static ConfigEntry<float> SmoothTurnMultiplier;
        public static ConfigEntry<bool> FilterVirtualVRJoysticks;
        public static ConfigEntry<bool> FixControllerTutorials;

        public static ConfigEntry<bool> DisableBlur;
        public static ConfigEntry<bool> DisableDepthOfField;
        public static ConfigEntry<bool> DisableChromaticAberration;
        public static ConfigEntry<bool> DisableVignette;
        public static ConfigEntry<bool> DisableAmbientOcclusion;
        public static ConfigEntry<bool> DisableAutoExposure;
        public static ConfigEntry<bool> ForceMSAA;

        public static ConfigEntry<float> UIDistance;
        public static ConfigEntry<float> UIScale;
        public static ConfigEntry<float> UIHeightOffset;
        public static ConfigEntry<bool> LazyFollowHUD;
        public static ConfigEntry<bool> EnableVRCursor;

        public static ConfigEntry<KeyCode> RecenterKey;
        public static ConfigEntry<KeyCode> ToggleFirstPersonKey;
        public static ConfigEntry<KeyCode> RetryVRKey;
        public static ConfigEntry<KeyCode> SnapTurnLeftKey;
        public static ConfigEntry<KeyCode> SnapTurnRightKey;

        public static void Bind(ConfigFile config)
        {
            EnableVR = config.Bind(
                "General",
                "EnableVR",
                true,
                "Enable VR initialization at startup.");

            RuntimeBackend = config.Bind(
                "General",
                "RuntimeBackend",
                VRRuntimeBackend.Auto,
                "VR runtime preference: Auto (use system active OpenVR/OpenComposite or SteamVR without modifying VR_OVERRIDE/XR_RUNTIME_JSON), VDXR (hint 32-bit Virtual Desktop OpenXR via XR_RUNTIME_JSON for external OpenComposite), OpenXR (respect system OpenXR), or SteamVR (clear VR_OVERRIDE). OpenComposite is NOT bundled.");

            VDXRRuntimeJsonPath = config.Bind(
                "General",
                "VDXRRuntimeJsonPath",
                string.Empty,
                "Optional explicit path to Virtual Desktop's 32-bit OpenXR manifest (virtualdesktop-openxr-32.json), used when RuntimeBackend = VDXR or when specified.");

            SkipHmdPresenceCheck = config.Bind(
                "General",
                "SkipHmdPresenceCheck",
                false,
                "Force calling LoadDeviceByName(\"OpenVR\") even when VR_IsHmdPresent() returns false. Warning: OpenComposite will abort if no HMD is connected to VDXR.");

            ForceVRPatchesWithoutHMD = config.Bind(
                "General",
                "ForceVRPatchesWithoutHMD",
                false,
                "Debug option: apply VR camera and WorldSpace UI patches even if no HMD is active.");

            RenderScale = config.Bind(
                "General",
                "RenderScale",
                1.0f,
                new ConfigDescription(
                    "VR eye texture resolution scale.",
                    new AcceptableValueRange<float>(0.5f, 2.0f)));

            RoomScaleTracking = config.Bind(
                "General",
                "RoomScaleTracking",
                false,
                "Use RoomScale tracking space instead of Stationary (seated) tracking space.");

            CameraStyle = config.Bind(
                "Camera",
                "CameraStyle",
                VRCameraStyle.ThirdPersonDiorama,
                "ThirdPersonDiorama (comfortable Moss-style view) or FirstPersonExperimental.");

            DistanceMultiplier = config.Bind(
                "Camera",
                "DistanceMultiplier",
                0.85f,
                new ConfigDescription(
                    "Multiplier for third-person camera distance to character.",
                    new AcceptableValueRange<float>(0.35f, 2.0f)));

            FixedCameraTiltDeg = config.Bind(
                "Camera",
                "FixedCameraTiltDeg",
                14.0f,
                new ConfigDescription(
                    "Fixed orbit elevation angle (degrees) behind character in third-person VR.",
                    new AcceptableValueRange<float>(-10f, 45f)));

            NearClipPlane = config.Bind(
                "Camera",
                "NearClipPlane",
                0.05f,
                new ConfigDescription(
                    "VR camera near clip plane in meters.",
                    new AcceptableValueRange<float>(0.01f, 0.25f)));

            DecoupleArmPitch = config.Bind(
                "Camera",
                "DecoupleArmPitch",
                true,
                "Keep mouse/stick Y driving character arm height while keeping the VR camera horizon-level.");

            InterpolatePhysicsCamera = config.Bind(
                "Camera",
                "InterpolatePhysicsCamera",
                true,
                "Smoothly interpolate 60Hz camera yaw to match the VR headset refresh rate (90Hz/120Hz), and interpolate head position in FirstPersonExperimental mode (ThirdPersonDiorama position stays physics-locked to prevent ragdoll walking jitter).");

            TurnMode = config.Bind(
                "Input",
                "TurnMode",
                VRTurnMode.Smooth,
                "Horizontal camera rotation mode for controller right stick: Smooth (continuous rotation) or Snap (discrete angle increments).");

            SnapTurnAngle = config.Bind(
                "Input",
                "SnapTurnAngle",
                35.0f,
                new ConfigDescription(
                    "Snap turn increment in degrees (used when TurnMode = Snap or via keyboard snap-turn hotkeys).",
                    new AcceptableValueRange<float>(15f, 90f)));

            SnapTurnOnMouse = config.Bind(
                "Input",
                "SnapTurnOnMouse",
                false,
                "Also convert mouse horizontal movement into snap turns when TurnMode = Snap.");

            SmoothTurnMultiplier = config.Bind(
                "Input",
                "SmoothTurnMultiplier",
                1.0f,
                new ConfigDescription(
                    "Horizontal turning sensitivity multiplier when smooth turning.",
                    new AcceptableValueRange<float>(0.2f, 3.0f)));

            FilterVirtualVRJoysticks = config.Bind(
                "Input",
                "FilterVirtualVRJoysticks",
                true,
                "Ignore OpenVR virtual controller joysticks in InControl so they do not steal focus from Xbox or Virtual Desktop emulated gamepads.");

            FixControllerTutorials = config.Bind(
                "Input",
                "FixControllerTutorials",
                true,
                "Automatically switch in-game tutorial prompts and pause menu tutorial log between controller and keyboard layouts based on active input device.");

            DisableBlur = config.Bind(
                "PostFX",
                "DisableBlur",
                true,
                "Disable full-screen pause menu blur shader (recommended for VR clarity).");

            DisableDepthOfField = config.Bind(
                "PostFX",
                "DisableDepthOfField",
                true,
                "Disable Depth of Field post-processing in VR.");

            DisableChromaticAberration = config.Bind(
                "PostFX",
                "DisableChromaticAberration",
                true,
                "Disable Chromatic Aberration post-processing in VR.");

            DisableVignette = config.Bind(
                "PostFX",
                "DisableVignette",
                true,
                "Disable radial edge Vignette intensity in VR while preserving full-screen menu/fade dimming.");

            DisableAmbientOcclusion = config.Bind(
                "PostFX",
                "DisableAmbientOcclusion",
                true,
                "Disable screen-space Ambient Occlusion (MultiScaleVO) in VR to prevent stereo compute artifacts and improve frame rate.");

            DisableAutoExposure = config.Bind(
                "PostFX",
                "DisableAutoExposure",
                true,
                "Disable Auto Exposure eye adaptation in VR to prevent per-eye brightness mismatch in multi-pass stereo.");

            ForceMSAA = config.Bind(
                "PostFX",
                "ForceMSAA",
                false,
                "Force hardware MSAA in VR (legacy SteamVR only). Automatically skipped when external OpenComposite is detected because invertUsingShaders=true requires non-MSAA eye textures (SampleCount=1).");

            UIDistance = config.Bind(
                "UI",
                "UIDistance",
                2.2f,
                new ConfigDescription(
                    "Distance in meters to place WorldSpace UI panels.",
                    new AcceptableValueRange<float>(0.8f, 6.0f)));

            UIScale = config.Bind(
                "UI",
                "UIScale",
                0.0014f,
                new ConfigDescription(
                    "Base scale factor for WorldSpace UI canvases (normalized to 1080p height).",
                    new AcceptableValueRange<float>(0.0005f, 0.005f)));

            UIHeightOffset = config.Bind(
                "UI",
                "UIHeightOffset",
                0.0f,
                new ConfigDescription(
                    "Vertical offset in meters for WorldSpace UI panels.",
                    new AcceptableValueRange<float>(-1.0f, 1.0f)));

            LazyFollowHUD = config.Bind(
                "UI",
                "LazyFollowHUD",
                true,
                "Gently rotate in-game HUD/subtitles toward the player's horizontal gaze when outside view.");

            EnableVRCursor = config.Bind(
                "UI",
                "EnableVRCursor",
                true,
                "Draw a software pointer dot on WorldSpace menus when using mouse input.");

            RecenterKey = config.Bind(
                "Hotkeys",
                "RecenterKey",
                KeyCode.F5,
                "Recenter VR HMD tracking origin and snap UI in front of view.");

            ToggleFirstPersonKey = config.Bind(
                "Hotkeys",
                "ToggleFirstPersonKey",
                KeyCode.F6,
                "Toggle between ThirdPersonDiorama and FirstPersonExperimental camera modes.");

            RetryVRKey = config.Bind(
                "Hotkeys",
                "RetryVRKey",
                KeyCode.F7,
                "Retry connecting to your VR runtime if the headset was connected after launching the game.");

            SnapTurnLeftKey = config.Bind(
                "Hotkeys",
                "SnapTurnLeftKey",
                KeyCode.Q,
                "Keyboard key to snap turn camera left (set to None to disable).");

            SnapTurnRightKey = config.Bind(
                "Hotkeys",
                "SnapTurnRightKey",
                KeyCode.E,
                "Keyboard key to snap turn camera right (set to None to disable).");
        }
    }
}
