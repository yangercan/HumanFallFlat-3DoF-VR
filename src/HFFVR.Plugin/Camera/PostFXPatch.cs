using System.Collections.Generic;
using HarmonyLib;
using HFFVR.Config;
using HFFVR.VR;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;

namespace HFFVR.Patches
{
    [HarmonyPatch(typeof(MenuCameraEffects))]
    public static class PostFXPatch
    {
        [HarmonyPatch("EnableEffects")]
        [HarmonyPrefix]
        private static void EnableEffects_Prefix(
            ref int antialiasing,
            ref int occlusion,
            ref bool enableExposure,
            ref bool enableDepthOfField,
            ref bool enableChromaticAberration)
        {
            if (!VRBootstrap.IsVRActive)
            {
                return;
            }

            if (VRBootstrap.IsUsingOpenComposite)
            {
                // OpenComposite invertUsingShaders=true requires non-MSAA (SampleCount=1) eye textures,
                // and TemporalAntialiasing causes stereo ghosting in VR. Use FXAA instead.
                if (antialiasing == (int)MenuCameraEffects.AntialiasType.TemporalAntialiasing ||
                    antialiasing == (int)MenuCameraEffects.AntialiasType.MSAA)
                {
                    antialiasing = (int)MenuCameraEffects.AntialiasType.FastApproximateAntialiasing;
                }
            }
            else if (ModConfig.ForceMSAA.Value &&
                antialiasing != (int)MenuCameraEffects.AntialiasType.None &&
                antialiasing != (int)MenuCameraEffects.AntialiasType.MSAA)
            {
                antialiasing = (int)MenuCameraEffects.AntialiasType.MSAA;
            }
            else if (antialiasing == (int)MenuCameraEffects.AntialiasType.TemporalAntialiasing)
            {
                // TemporalAntialiasing causes stereo ghosting on all VR backends.
                antialiasing = (int)MenuCameraEffects.AntialiasType.FastApproximateAntialiasing;
            }

            if (ModConfig.DisableAmbientOcclusion.Value)
            {
                occlusion = (int)MenuCameraEffects.AmbientOcclusionMode.None;
            }

            if (ModConfig.DisableAutoExposure.Value)
            {
                enableExposure = false;
            }

            if (ModConfig.DisableDepthOfField.Value)
            {
                enableDepthOfField = false;
            }

            if (ModConfig.DisableChromaticAberration.Value)
            {
                enableChromaticAberration = false;
            }
        }

        [HarmonyPatch("Step")]
        [HarmonyPostfix]
        private static void Step_Postfix(MenuCameraEffects __instance)
        {
            if (!VRBootstrap.IsVRActive || __instance == null)
            {
                return;
            }

            __instance.cameraCenter = Vector2.zero;
            __instance.cameraZoom = 1.0f;
            __instance.creditsAdjust = 0.0f;
        }

        [HarmonyPatch("ApplyBlur")]
        [HarmonyPrefix]
        private static bool ApplyBlur_Prefix(List<MenuCameraEffects.GameCamera> ___activeCameras)
        {
            if (!VRBootstrap.IsVRActive || !ModConfig.DisableBlur.Value)
            {
                return true;
            }

            if (___activeCameras != null)
            {
                for (int i = 0; i < ___activeCameras.Count; i++)
                {
                    MenuCameraEffects.GameCamera gc = ___activeCameras[i];
                    if (gc != null && gc.blur != null)
                    {
                        gc.blur.enabled = false;
                    }
                }
            }

            return false;
        }

        [HarmonyPatch("SuspendEffects")]
        [HarmonyPostfix]
        private static void SuspendEffects_Postfix(bool suspend)
        {
            if (!VRBootstrap.IsVRActive || MenuCameraEffects.instance == null)
            {
                return;
            }

            ApplyVRPostOverrides(MenuCameraEffects.instance);
        }

        [HarmonyPatch("ApplyEffects")]
        [HarmonyPostfix]
        private static void ApplyEffects_Postfix()
        {
            if (!VRBootstrap.IsVRActive || MenuCameraEffects.instance == null)
            {
                return;
            }

            ApplyVRPostOverrides(MenuCameraEffects.instance);
        }

        [HarmonyPatch("ApplyVignette")]
        [HarmonyPostfix]
        private static void ApplyVignette_Postfix(MenuCameraEffects __instance)
        {
            if (!VRBootstrap.IsVRActive || !ModConfig.DisableVignette.Value || __instance == null)
            {
                return;
            }

            if (__instance.profiles != null)
            {
                PostProcessProfile[] profiles = __instance.profiles;
                for (int i = 0; i < profiles.Length; i++)
                {
                    if (profiles[i] != null && profiles[i].TryGetSettings(out Vignette vig))
                    {
                        vig.intensity.Override(0f);
                    }
                }
            }
        }

        public static void ApplyVRPostOverrides(MenuCameraEffects effects)
        {
            if (effects == null)
            {
                return;
            }

            Traverse effectsTraverse = Traverse.Create(effects);
            MenuCameraEffects.AntialiasType aa = effectsTraverse.Field("antialiasing").GetValue<MenuCameraEffects.AntialiasType>();
            if (VRBootstrap.IsUsingOpenComposite)
            {
                if (aa == MenuCameraEffects.AntialiasType.TemporalAntialiasing ||
                    aa == MenuCameraEffects.AntialiasType.MSAA)
                {
                    effectsTraverse.Field("antialiasing").SetValue(MenuCameraEffects.AntialiasType.FastApproximateAntialiasing);
                }
            }
            else if (aa == MenuCameraEffects.AntialiasType.TemporalAntialiasing)
            {
                effectsTraverse.Field("antialiasing").SetValue(
                    ModConfig.ForceMSAA.Value
                        ? MenuCameraEffects.AntialiasType.MSAA
                        : MenuCameraEffects.AntialiasType.FastApproximateAntialiasing);
            }
            if (ModConfig.DisableAmbientOcclusion.Value)
            {
                effectsTraverse.Field("occlusion").SetValue(MenuCameraEffects.AmbientOcclusionMode.None);
            }
            if (ModConfig.DisableAutoExposure.Value)
            {
                effectsTraverse.Field("allowExposure").SetValue(false);
            }
            if (ModConfig.DisableDepthOfField.Value)
            {
                effectsTraverse.Field("allowDepthOfField").SetValue(false);
            }
            if (ModConfig.DisableChromaticAberration.Value)
            {
                effectsTraverse.Field("allowChromaticAberration").SetValue(false);
            }

            effects.cameraCenter = Vector2.zero;
            effects.cameraZoom = 1.0f;
            effects.creditsAdjust = 0.0f;

            if (effects.profiles != null)
            {
                for (int i = 0; i < effects.profiles.Length; i++)
                {
                    PostProcessProfile profile = effects.profiles[i];
                    if (profile == null)
                    {
                        continue;
                    }

                    if (ModConfig.DisableAmbientOcclusion.Value && profile.TryGetSettings(out AmbientOcclusion ao))
                    {
                        ao.enabled.Override(false);
                    }

                    if (ModConfig.DisableAutoExposure.Value && profile.TryGetSettings(out AutoExposure ae))
                    {
                        ae.enabled.Override(false);
                    }

                    if (ModConfig.DisableDepthOfField.Value && profile.TryGetSettings(out DepthOfField dof))
                    {
                        dof.enabled.Override(false);
                    }

                    if (ModConfig.DisableChromaticAberration.Value && profile.TryGetSettings(out ChromaticAberration ca))
                    {
                        ca.enabled.Override(false);
                    }

                    if (profile.TryGetSettings(out MotionBlur mb))
                    {
                        mb.enabled.Override(false);
                    }

                    if (ModConfig.DisableVignette.Value && profile.TryGetSettings(out Vignette vig))
                    {
                        vig.intensity.Override(0f);
                    }
                }
            }

            List<MenuCameraEffects.GameCamera> activeCameras = Traverse.Create(effects)
                .Field("activeCameras")
                .GetValue<List<MenuCameraEffects.GameCamera>>();

            if (activeCameras == null)
            {
                return;
            }

            for (int i = 0; i < activeCameras.Count; i++)
            {
                MenuCameraEffects.GameCamera gc = activeCameras[i];
                if (gc == null)
                {
                    continue;
                }

                if (ModConfig.DisableDepthOfField.Value && gc.depthOfField != null)
                {
                    gc.depthOfField.enabled.Override(false);
                }

                if (ModConfig.DisableBlur.Value && gc.blur != null)
                {
                    gc.blur.enabled = false;
                }

                if (gc.layer != null)
                {
                    gc.layer.projOffset = Vector2.zero;

                    if (VRBootstrap.IsUsingOpenComposite)
                    {
                        if (gc.layer.antialiasingMode == PostProcessLayer.Antialiasing.TemporalAntialiasing)
                        {
                            gc.layer.antialiasingMode = PostProcessLayer.Antialiasing.FastApproximateAntialiasing;
                        }
                        if (gc.camera != null && gc.camera.allowMSAA)
                        {
                            gc.camera.allowMSAA = false;
                        }
                    }
                    else if (ModConfig.ForceMSAA.Value)
                    {
                        if (gc.layer.antialiasingMode != PostProcessLayer.Antialiasing.None)
                        {
                            gc.layer.antialiasingMode = PostProcessLayer.Antialiasing.None;
                        }
                        if (gc.camera != null)
                        {
                            gc.camera.allowMSAA = true;
                        }
                    }
                    else if (gc.layer.antialiasingMode == PostProcessLayer.Antialiasing.TemporalAntialiasing)
                    {
                        gc.layer.antialiasingMode = PostProcessLayer.Antialiasing.FastApproximateAntialiasing;
                    }
                }
            }
        }
    }

    [HarmonyPatch(typeof(Options), "ApplyAdvancedVideo")]
    public static class OptionsPostFXPatch
    {
        [HarmonyPostfix]
        private static void ApplyAdvancedVideo_Postfix()
        {
            if (!VRBootstrap.IsVRActive)
            {
                return;
            }

            if (MenuCameraEffects.instance != null)
            {
                PostFXPatch.ApplyVRPostOverrides(MenuCameraEffects.instance);
            }
        }
    }
}
