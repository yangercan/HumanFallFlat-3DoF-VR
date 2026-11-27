using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using HFFVR.Config;
using HFFVR.VR;
using Multiplayer;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.XR;

namespace HFFVR.Patches
{
    [HarmonyPatch]
    public static class VRCameraRigPatch
    {
        public static UnityEngine.Camera CurrentPrimaryCamera { get; private set; }
        private static bool _loggedTakeover;
        private static bool _hasFirstPersonBaseline;
        private static float _firstPersonBaselineY;

        private static int _interpCamInstanceId;
        private static bool _hasFixedHeadRawSample;
        private static Vector3 _prevFixedHeadRaw;
        private static Vector3 _currFixedHeadRaw;

        private static int _interpControlsInstanceId;
        private static bool _hasFixedYawSample;
        private static float _prevFixedYaw;
        private static float _currFixedYaw;
        private static float _posInterpWeight = 1f;

        private static readonly FieldInfo CutoutTimerField = AccessTools.Field(typeof(RagdollTransparency), "cutoutTimer");
        private static int _lastTransparencyFrame = -1;
        private static float _frameTransparencyCutoutTimer;

        private struct TransparencyState
        {
            public bool Active;
            public float Offset;
            public CameraMode Mode;
        }

        public static void ResetInterpolationState()
        {
            _hasFixedHeadRawSample = false;
            _hasFixedYawSample = false;
            _interpCamInstanceId = 0;
            _interpControlsInstanceId = 0;
            _posInterpWeight = 0f;
            _lastTransparencyFrame = -1;
        }

        public static void SafeSetFieldOfView(UnityEngine.Camera cam, float fov)
        {
            if (cam == null)
            {
                return;
            }

            if (XRSettings.enabled && cam.stereoTargetEye != StereoTargetEyeMask.None)
            {
                return;
            }

            cam.fieldOfView = fov;
        }

        public static void CaptureFirstPersonBaseline()
        {
            if (VRBootstrap.IsHardwareVRRunning)
            {
                _firstPersonBaselineY = InputTracking.GetLocalPosition(XRNode.CenterEye).y;
                _hasFirstPersonBaseline = true;
            }
            else
            {
                _firstPersonBaselineY = 0f;
                _hasFirstPersonBaseline = false;
            }
        }

        [HarmonyPatch(typeof(CameraController3), "PostSimulate")]
        [HarmonyPostfix]
        private static void CameraController3_PostSimulate_Postfix(CameraController3 __instance)
        {
            if (!VRBootstrap.IsVRActive || !IsPrimaryCamera(__instance))
            {
                return;
            }

            if (!__instance.enabled || NetGame.isClient || ReplayRecorder.isPlaying)
            {
                _hasFixedHeadRawSample = false;
                return;
            }

            int id = __instance.GetInstanceID();
            bool hasRawHead = __instance.human != null &&
                              __instance.human.ragdoll != null &&
                              __instance.human.ragdoll.partHead != null;
            if (!hasRawHead)
            {
                _hasFixedHeadRawSample = false;
                return;
            }

            Vector3 rawHead = __instance.human.ragdoll.partHead.transform.position;
            if (!_hasFixedHeadRawSample || _interpCamInstanceId != id)
            {
                _interpCamInstanceId = id;
                _prevFixedHeadRaw = rawHead;
                _currFixedHeadRaw = rawHead;
                _hasFixedHeadRawSample = true;
                return;
            }

            _prevFixedHeadRaw = _currFixedHeadRaw;
            _currFixedHeadRaw = rawHead;
            if ((_currFixedHeadRaw - _prevFixedHeadRaw).sqrMagnitude > 4f)
            {
                _prevFixedHeadRaw = _currFixedHeadRaw;
            }
        }

        [HarmonyPatch(typeof(CameraController3), "Scroll")]
        [HarmonyPostfix]
        private static void CameraController3_Scroll_Postfix(CameraController3 __instance, Vector3 offset)
        {
            if (__instance != null && __instance.GetInstanceID() == _interpCamInstanceId && _hasFixedHeadRawSample)
            {
                _prevFixedHeadRaw += offset;
                _currFixedHeadRaw += offset;
            }
        }

        [HarmonyPatch(typeof(HumanControls), "HandleInput")]
        [HarmonyPostfix]
        private static void HumanControls_HandleInput_Postfix(HumanControls __instance, Human ___humanScript)
        {
            if (!VRBootstrap.IsVRActive || __instance == null || !IsPrimaryControls(___humanScript))
            {
                return;
            }

            bool snapped = VRInputPatch.ConsumeSnapTurnedFlag();
            int id = __instance.GetInstanceID();
            if (!_hasFixedYawSample || _interpControlsInstanceId != id)
            {
                _interpControlsInstanceId = id;
                _prevFixedYaw = __instance.cameraYawAngle;
                _currFixedYaw = __instance.cameraYawAngle;
                _hasFixedYawSample = true;
                return;
            }

            _prevFixedYaw = _currFixedYaw;
            _currFixedYaw = __instance.cameraYawAngle;
            if (snapped || Mathf.Abs(Mathf.DeltaAngle(_prevFixedYaw, _currFixedYaw)) > 45f)
            {
                _prevFixedYaw = _currFixedYaw;
            }
        }

        [HarmonyPatch(typeof(CameraController3), "LateUpdate")]
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> CameraController3_LateUpdate_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo setFovMethod = AccessTools.PropertySetter(typeof(UnityEngine.Camera), nameof(UnityEngine.Camera.fieldOfView));
            MethodInfo safeSetFovMethod = AccessTools.Method(typeof(VRCameraRigPatch), nameof(SafeSetFieldOfView));

            foreach (CodeInstruction inst in instructions)
            {
                if (setFovMethod != null &&
                    safeSetFovMethod != null &&
                    (inst.opcode == OpCodes.Callvirt || inst.opcode == OpCodes.Call) &&
                    Equals(inst.operand, setFovMethod))
                {
                    CodeInstruction replacement = new CodeInstruction(OpCodes.Call, safeSetFovMethod);
                    replacement.labels.AddRange(inst.labels);
                    replacement.blocks.AddRange(inst.blocks);
                    yield return replacement;
                }
                else
                {
                    yield return inst;
                }
            }
        }

        [HarmonyPatch(typeof(CameraController3), "LateUpdate")]
        [HarmonyPrefix]
        private static void CameraController3_LateUpdate_Prefix(CameraController3 __instance, out float __state)
        {
            __state = 0f;
            if (!VRBootstrap.IsVRActive || !ModConfig.DecoupleArmPitch.Value)
            {
                return;
            }

            if (__instance.human != null && __instance.human.controls != null && IsPrimaryCamera(__instance))
            {
                __state = __instance.human.controls.cameraPitchAngle;
                __instance.human.controls.cameraPitchAngle = ModConfig.FixedCameraTiltDeg.Value;
            }
        }

        [HarmonyPatch(typeof(CameraController3), "LateUpdate")]
        [HarmonyPostfix]
        private static void CameraController3_LateUpdate_Postfix(CameraController3 __instance, float __state)
        {
            if (!VRBootstrap.IsVRActive || !ModConfig.DecoupleArmPitch.Value)
            {
                return;
            }

            if (__instance.human != null && __instance.human.controls != null && IsPrimaryCamera(__instance))
            {
                __instance.human.controls.cameraPitchAngle = __state;
            }
        }

        [HarmonyPatch(typeof(CameraController3), "ApplyCamera")]
        [HarmonyPrefix]
        private static bool CameraController3_ApplyCamera_Prefix(
            CameraController3 __instance,
            Vector3 target,
            Vector3 position,
            Quaternion rotation,
            float fov)
        {
            if (!VRBootstrap.IsVRActive || !IsPrimaryCamera(__instance))
            {
                return true;
            }

            CurrentPrimaryCamera = __instance.gameCam;
            if (!_loggedTakeover)
            {
                _loggedTakeover = true;
                Plugin.LogSource?.LogInfo($"VRCameraRigPatch active on camera '{__instance.gameCam?.name ?? "null"}' (style={ModConfig.CameraStyle.Value}).");
            }

            bool canInterpolate = ModConfig.InterpolatePhysicsCamera.Value &&
                                  Time.timeScale > 0.0001f &&
                                  Time.fixedDeltaTime > 0.0001f &&
                                  !NetGame.isClient &&
                                  !ReplayRecorder.isPlaying;
            float alpha = canInterpolate
                ? Mathf.Clamp01((Time.time - Time.fixedTime) / Time.fixedDeltaTime)
                : 1f;

            float rawYaw = __instance.human != null && __instance.human.controls != null
                ? __instance.human.controls.cameraYawAngle
                : rotation.eulerAngles.y;

            float renderYaw = rawYaw;
            if (canInterpolate &&
                _hasFixedYawSample &&
                __instance.human != null &&
                __instance.human.controls != null &&
                __instance.human.controls.GetInstanceID() == _interpControlsInstanceId)
            {
                renderYaw = Mathf.LerpAngle(_prevFixedYaw, _currFixedYaw, alpha);
            }

            float yaw = renderYaw + VRBootstrap.SoftwareRecenterYawOffset;

            // Keep the VR rig strictly horizon-level to prevent pitch/roll motion sickness.
            Quaternion horizonRot = Quaternion.Euler(0f, yaw, 0f);
            __instance.transform.rotation = horizonRot;

            Vector3 recenterWorldShift = VRBootstrap.IsHardwareVRRunning
                ? horizonRot * new Vector3(
                    VRBootstrap.SoftwareRecenterLocalPosOffset.x,
                    0f,
                    VRBootstrap.SoftwareRecenterLocalPosOffset.z)
                : Vector3.zero;

            if (ModConfig.CameraStyle.Value == VRCameraStyle.FirstPersonExperimental &&
                __instance.human != null &&
                __instance.human.ragdoll != null &&
                __instance.human.ragdoll.partHead != null)
            {
                // Keep 90Hz head-position interpolation active only during calm grounded gameplay
                // in first person (where the player's own ragdoll is hidden by RagdollTransparency).
                bool inLevel = Game.instance != null && Game.instance.state == GameState.PlayingLevel;
                if (!canInterpolate || !inLevel)
                {
                    _posInterpWeight = 0f;
                }
                else
                {
                    Human h = __instance.human;
                    bool isFallingOrAirborne = !h.onGround ||
                                               h.state == HumanState.Fall ||
                                               h.state == HumanState.FreeFall ||
                                               h.state == HumanState.Spawning ||
                                               Mathf.Abs(h.velocity.y) > 2.5f;

                    float fixedStepDist = _hasFixedHeadRawSample
                        ? (_currFixedHeadRaw - _prevFixedHeadRaw).magnitude
                        : 0f;
                    float fixedVertSpeed = _hasFixedHeadRawSample && Time.fixedDeltaTime > 0.0001f
                        ? Mathf.Abs(_currFixedHeadRaw.y - _prevFixedHeadRaw.y) / Time.fixedDeltaTime
                        : 0f;
                    bool fastMotion = fixedVertSpeed > 2.5f ||
                                      (Time.fixedDeltaTime > 0.0001f && fixedStepDist / Time.fixedDeltaTime > 6.5f);

                    float targetPosInterpWeight = (isFallingOrAirborne || fastMotion) ? 0f : 1f;
                    if (fixedVertSpeed > 4.0f)
                    {
                        _posInterpWeight = 0f;
                    }
                    else
                    {
                        _posInterpWeight = Mathf.MoveTowards(_posInterpWeight, targetPosInterpWeight, Time.unscaledDeltaTime * 10f);
                    }
                }

                if (VRBootstrap.IsHardwareVRRunning && !_hasFirstPersonBaseline)
                {
                    CaptureFirstPersonBaseline();
                }

                Vector3 headPos = __instance.human.ragdoll.partHead.transform.position;
                if (canInterpolate &&
                    _hasFixedHeadRawSample &&
                    _posInterpWeight > 0.001f &&
                    __instance.GetInstanceID() == _interpCamInstanceId)
                {
                    Vector3 interpHead = Vector3.Lerp(_prevFixedHeadRaw, _currFixedHeadRaw, alpha);
                    headPos = Vector3.Lerp(_currFixedHeadRaw, interpHead, _posInterpWeight);
                }
                float baselineY = VRBootstrap.IsHardwareVRRunning ? _firstPersonBaselineY : 0f;
                __instance.transform.position = headPos + Vector3.up * (0.05f - baselineY) - recenterWorldShift;
            }
            else
            {
                // Human.rigidbodies use uninterpolated 60Hz discrete physics steps (RigidbodyInterpolation.None).
                // Locking third-person camera position 1:1 to CameraController3's physics-synced target
                // eliminates 90Hz-vs-60Hz ragdoll sawtooth jitter across standing, walking, jumping, and falling,
                // while smooth yaw interpolation (renderYaw) keeps right-stick turning running at full VR refresh rate.
                _posInterpWeight = 0f;
                float distMul = Mathf.Clamp(ModConfig.DistanceMultiplier.Value, 0.35f, 2.0f);
                Vector3 orbitOffset = position - target;
                float yawDelta = Mathf.DeltaAngle(rawYaw, renderYaw);
                if (Mathf.Abs(yawDelta) > 0.0001f)
                {
                    orbitOffset = Quaternion.Euler(0f, yawDelta, 0f) * orbitOffset;
                }

                Vector3 scaledPos = target + orbitOffset * distMul;
                __instance.transform.position = scaledPos - recenterWorldShift;
            }

            if (__instance.gameCam != null)
            {
                __instance.gameCam.nearClipPlane = Mathf.Clamp(ModConfig.NearClipPlane.Value, 0.01f, 0.25f);
                if (!VRBootstrap.IsHardwareVRRunning)
                {
                    __instance.gameCam.fieldOfView = fov;
                }
            }

            return false;
        }

        [HarmonyPatch(typeof(RagdollTransparency), "OnPreRender")]
        [HarmonyPrefix]
        private static void RagdollTransparency_OnPreRender_Prefix(
            RagdollTransparency __instance,
            ref CameraController3 ___cameraController,
            out TransparencyState __state)
        {
            __state = default(TransparencyState);
            if (!VRBootstrap.IsVRActive || __instance == null || ___cameraController == null || !IsPrimaryCamera(___cameraController))
            {
                return;
            }

            // Keep multi-pass stereo Left/Right eyes synchronized on the exact same cutoutTimer per frame.
            if (CutoutTimerField != null)
            {
                if (Time.frameCount != _lastTransparencyFrame)
                {
                    _lastTransparencyFrame = Time.frameCount;
                    _frameTransparencyCutoutTimer = (float)CutoutTimerField.GetValue(__instance);
                }
                else
                {
                    CutoutTimerField.SetValue(__instance, _frameTransparencyCutoutTimer);
                }
            }

            __state.Active = true;
            __state.Offset = ___cameraController.offset;
            __state.Mode = ___cameraController.mode;

            if (ModConfig.CameraStyle.Value == VRCameraStyle.FirstPersonExperimental)
            {
                ___cameraController.offset = 0f;
                ___cameraController.mode = CameraMode.FirstPerson;
            }
            else
            {
                float distMul = Mathf.Clamp(ModConfig.DistanceMultiplier.Value, 0.35f, 2.0f);
                ___cameraController.offset *= distMul;
            }
        }

        [HarmonyPatch(typeof(RagdollTransparency), "OnPreRender")]
        [HarmonyPostfix]
        private static void RagdollTransparency_OnPreRender_Postfix(
            ref CameraController3 ___cameraController,
            TransparencyState __state)
        {
            if (__state.Active && ___cameraController != null)
            {
                ___cameraController.offset = __state.Offset;
                ___cameraController.mode = __state.Mode;
            }
        }

        [HarmonyPatch(typeof(GameCamera), "ApplyCameraOffset")]
        [HarmonyPrefix]
        private static bool GameCamera_ApplyCameraOffset_Prefix()
        {
            // CRITICAL: Vanilla offsets projectionMatrix[0,2]/[1,2] for menu framing
            // and calls ResetProjectionMatrix(), which breaks VR stereo eye projections.
            return !VRBootstrap.IsVRActive;
        }

        [HarmonyPatch(typeof(GameCamera), "OffsetCenter")]
        [HarmonyPrefix]
        private static bool GameCamera_OffsetCenter_Prefix()
        {
            return !VRBootstrap.IsVRActive;
        }

        [HarmonyPatch(typeof(GameCamera), "ResetCenterOffset")]
        [HarmonyPrefix]
        private static bool GameCamera_ResetCenterOffset_Prefix()
        {
            return !VRBootstrap.IsVRActive;
        }

        [HarmonyPatch(typeof(PostProcessLayer), "OnPreCull")]
        [HarmonyPrefix]
        private static void PostProcessLayer_OnPreCull_Prefix(PostProcessLayer __instance)
        {
            if (VRBootstrap.IsVRActive && __instance != null)
            {
                __instance.projOffset = Vector2.zero;
            }
        }

        [HarmonyPatch(typeof(CustomizationCameraController), "Update")]
        [HarmonyPostfix]
        private static void CustomizationCameraController_Update_Postfix(CustomizationCameraController __instance)
        {
            if (!VRBootstrap.IsVRActive || __instance.cameraArm == null)
            {
                return;
            }

            Vector3 euler = __instance.cameraArm.rotation.eulerAngles;
            __instance.cameraArm.rotation = Quaternion.Euler(0f, euler.y, 0f);
        }

        [HarmonyPatch(typeof(Listener), "Update")]
        [HarmonyPostfix]
        private static void Listener_Update_Postfix(Listener __instance)
        {
            SyncAudioListener(__instance, VRBootstrap.GetActiveMainCamera());
        }

        [HarmonyPatch(typeof(FreeRoamCam), "Update")]
        [HarmonyPrefix]
        private static bool FreeRoamCam_Update_Prefix(out float __state)
        {
            __state = Time.timeScale;
            if (!VRBootstrap.IsVRActive && (!ModConfig.EnableVR.Value || VRBootstrap.HasNoVrLaunchArgument()))
            {
                return true;
            }

            bool collidesToggle = ModConfig.ToggleFirstPersonKey.Value == KeyCode.F6 && Input.GetKeyDown(KeyCode.F6);
            bool collidesRetry = ModConfig.RetryVRKey.Value == KeyCode.F7 && Input.GetKeyDown(KeyCode.F7);
            bool collidesRecenter = ModConfig.RecenterKey.Value == KeyCode.F6 && Input.GetKeyDown(KeyCode.F6);
            bool collidesRecenterF7 = ModConfig.RecenterKey.Value == KeyCode.F7 && Input.GetKeyDown(KeyCode.F7);

            if (collidesToggle || collidesRetry || collidesRecenter || collidesRecenterF7)
            {
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(FreeRoamCam), "Update")]
        [HarmonyPostfix]
        private static void FreeRoamCam_Update_Postfix(float __state)
        {
            if ((VRBootstrap.IsVRActive || (ModConfig.EnableVR.Value && !VRBootstrap.HasNoVrLaunchArgument())) &&
                ModConfig.ToggleFirstPersonKey.Value == KeyCode.F6 &&
                Input.GetKeyDown(KeyCode.F6))
            {
                Time.timeScale = __state;
            }
        }

        public static void SyncAudioListener(Listener listener, UnityEngine.Camera cam)
        {
            if (!VRBootstrap.IsVRActive || listener == null || cam == null)
            {
                return;
            }

            listener.transform.position = cam.transform.position;
            listener.transform.rotation = cam.transform.rotation;
        }

        public static void MaintainRigHorizon(UnityEngine.Camera cam)
        {
            if (!VRBootstrap.IsVRActive || cam == null)
            {
                return;
            }

            CameraController3 cc = cam.GetComponentInParent<CameraController3>();
            if (cc != null)
            {
                if (!cc.enabled && IsPrimaryCamera(cc))
                {
                    Vector3 euler = cc.transform.rotation.eulerAngles;
                    if (Mathf.Abs(Mathf.DeltaAngle(euler.x, 0f)) > 0.01f ||
                        Mathf.Abs(Mathf.DeltaAngle(euler.z, 0f)) > 0.01f)
                    {
                        cc.transform.rotation = Quaternion.Euler(0f, euler.y, 0f);
                    }
                }
            }
            else if (cam.transform.parent != null)
            {
                if (cam.transform.parent.name == "HFFVR_AutoRig" ||
                    (Multiplayer.MultiplayerLobbyController.instance != null &&
                     Multiplayer.MultiplayerLobbyController.instance.gameCamera != null &&
                     Multiplayer.MultiplayerLobbyController.instance.gameCamera.GetComponent<UnityEngine.Camera>() == cam))
                {
                    Vector3 euler = cam.transform.parent.rotation.eulerAngles;
                    if (Mathf.Abs(Mathf.DeltaAngle(euler.x, 0f)) > 0.01f ||
                        Mathf.Abs(Mathf.DeltaAngle(euler.z, 0f)) > 0.01f)
                    {
                        cam.transform.parent.rotation = Quaternion.Euler(0f, euler.y, 0f);
                    }
                }
            }

            if (Listener.instance != null)
            {
                SyncAudioListener(Listener.instance, cam);
            }
        }

        public static void EnsureActiveCameraHasRigParent()
        {
            if (!VRBootstrap.IsHardwareVRRunning)
            {
                return;
            }

            UnityEngine.Camera cam = VRBootstrap.GetActiveMainCamera();
            if (cam == null || cam.transform.parent != null)
            {
                return;
            }

            var rig = new GameObject("HFFVR_AutoRig");
            rig.transform.position = cam.transform.position;
            rig.transform.rotation = Quaternion.Euler(0f, cam.transform.eulerAngles.y, 0f);
            cam.transform.SetParent(rig.transform, false);
            cam.transform.localPosition = Vector3.zero;
            cam.transform.localRotation = Quaternion.identity;
            Plugin.LogSource?.LogInfo($"Wrapped unparented camera '{cam.name}' in HFFVR_AutoRig.");
        }

        private static bool IsPrimaryCamera(CameraController3 cc)
        {
            if (cc == null)
            {
                return false;
            }

            if (cc.human != null && cc.human.player != null)
            {
                return cc.human.player.isLocalPlayer && cc.human.player.localCoopIndex == 0;
            }

            return true;
        }

        private static bool IsPrimaryControls(Human humanScript)
        {
            if (humanScript != null && humanScript.player != null)
            {
                return humanScript.player.isLocalPlayer && humanScript.player.localCoopIndex == 0;
            }

            return true;
        }
    }
}
