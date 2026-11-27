using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HFFVR.Config;
using HFFVR.Patches;
using HFFVR.VR;
using Multiplayer;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace HFFVR.UI
{
    public static class WorldSpaceUIPatch
    {
        private class TrackedCanvas
        {
            public Canvas Canvas;
            public RectTransform Rect;
            public RenderMode OriginalRenderMode;
            public UnityEngine.Camera OriginalWorldCamera;
            public float OriginalPlaneDistance;
            public int LastChildCount;
        }

        private struct OriginalCameraState
        {
            public bool Valid;
            public CameraClearFlags ClearFlags;
            public Color BackgroundColor;
            public int CullingMask;
            public float Depth;
            public StereoTargetEyeMask StereoTargetEye;
            public bool AllowHDR;
            public bool AllowMSAA;
            public RenderTexture TargetTexture;
            public Rect Rect;
            public bool HadPostProcessLayer;
            public bool WasPostProcessEnabled;
        }

        private struct RaycastRestoreState
        {
            public bool Entered;
            public bool Modified;
            public Vector2 OriginalPosition;
        }

        private static readonly Dictionary<int, TrackedCanvas> TrackedCanvases = new Dictionary<int, TrackedCanvas>();
        private static readonly List<TrackedCanvas> SortedCanvases = new List<TrackedCanvas>();

        private const int UiRenderWidth = 1920;
        private const int UiRenderHeight = 1080;

        private static UnityEngine.Camera _uiCamera;
        private static OriginalCameraState _origCamState;
        private static RenderTexture _uiRenderTexture;
        private static Material _uiCompositeMaterial;
        private static Mesh _uiQuadMesh;
        private static CommandBuffer _uiCompositeCmd;
        private static readonly List<UnityEngine.Camera> AttachedCmdCameras = new List<UnityEngine.Camera>();
        private static Matrix4x4 _lastQuadTrs = Matrix4x4.identity;
        private static bool _hasLastQuadTrs;

        private static readonly FieldInfo CanvasScalerCanvasField =
            AccessTools.Field(typeof(CanvasScaler), "m_Canvas");
        private static readonly MethodInfo CanvasScalerSetScaleFactorMethod =
            AccessTools.Method(typeof(CanvasScaler), "SetScaleFactor", new[] { typeof(float) });
        private static readonly MethodInfo CanvasScalerSetRefPpuMethod =
            AccessTools.Method(typeof(CanvasScaler), "SetReferencePixelsPerUnit", new[] { typeof(float) });
        private static readonly MethodInfo CanvasScalerHandleMethod =
            AccessTools.Method(typeof(CanvasScaler), "Handle");

        private static float _nextScanTime;
        private static float _uiLocalYaw;
        private static bool _hasUiAnchor;
        private static int _recenterFramesPending;
        private static int _lastUpdateFrame = -1;
        private static MenuSystemState _lastMenuState = MenuSystemState.Inactive;
        private static bool _subscribedCameraCallbacks;
        private static int _mappedRaycastDepth;

        private static GameObject _cursorObj;
        private static RectTransform _cursorRect;
        private static Sprite _cursorSprite;
        private static Canvas _primaryMenuCanvas;

        public static UnityEngine.Camera UICamera => HasActiveUICamera ? _uiCamera : null;

        public static bool HasActiveUICamera =>
            _uiCamera != null &&
            _uiRenderTexture != null &&
            _uiCamera.enabled &&
            _uiCamera.gameObject.activeInHierarchy &&
            _uiCamera.targetTexture == _uiRenderTexture;

        public static bool IsAdoptedUICamera(UnityEngine.Camera cam)
        {
            return cam != null && _uiCamera != null && cam == _uiCamera;
        }

        public static bool IsMenuOrStartupActive()
        {
            return (MenuSystem.instance != null && MenuSystem.instance.state != MenuSystemState.Inactive) ||
                   DialogOverlay.IsOnIncludingDelay() ||
                   App.state == AppSate.Startup;
        }

        private static bool IsPrimaryMenuCanvas(Canvas c)
        {
            if (c == null)
            {
                return false;
            }

            if (_primaryMenuCanvas != null)
            {
                return c == _primaryMenuCanvas;
            }

            if (c.GetComponentInChildren<MenuSystem>(true) != null ||
                string.Equals(c.name, "Menu", StringComparison.Ordinal))
            {
                _primaryMenuCanvas = c;
                return true;
            }

            return false;
        }

        public static void Initialize()
        {
            if (!_subscribedCameraCallbacks)
            {
                UnityEngine.Camera.onPreCull += OnCameraPreCull;
                UnityEngine.Camera.onPreRender += OnCameraPreRender;
                _subscribedCameraCallbacks = true;
            }
        }

        public static void Shutdown()
        {
            if (_subscribedCameraCallbacks)
            {
                UnityEngine.Camera.onPreCull -= OnCameraPreCull;
                UnityEngine.Camera.onPreRender -= OnCameraPreRender;
                _subscribedCameraCallbacks = false;
            }

            DetachAllCompositeCommandBuffers();
            RestoreAdoptedUICamera();

            if (_uiCompositeCmd != null)
            {
                _uiCompositeCmd.Dispose();
                _uiCompositeCmd = null;
            }

            if (_uiRenderTexture != null)
            {
                _uiRenderTexture.Release();
                Object.Destroy(_uiRenderTexture);
                _uiRenderTexture = null;
            }

            if (_uiCompositeMaterial != null)
            {
                Object.Destroy(_uiCompositeMaterial);
                _uiCompositeMaterial = null;
            }

            if (_uiQuadMesh != null)
            {
                Object.Destroy(_uiQuadMesh);
                _uiQuadMesh = null;
            }

            TrackedCanvases.Clear();
            SortedCanvases.Clear();
            _primaryMenuCanvas = null;
            _hasLastQuadTrs = false;
            _hasUiAnchor = false;
        }

        private static void RestoreAdoptedUICamera()
        {
            if (_uiCamera != null && _origCamState.Valid)
            {
                _uiCamera.targetTexture = _origCamState.TargetTexture;
                _uiCamera.clearFlags = _origCamState.ClearFlags;
                _uiCamera.backgroundColor = _origCamState.BackgroundColor;
                _uiCamera.cullingMask = _origCamState.CullingMask;
                _uiCamera.depth = _origCamState.Depth;
                _uiCamera.stereoTargetEye = _origCamState.StereoTargetEye;
                _uiCamera.allowHDR = _origCamState.AllowHDR;
                _uiCamera.allowMSAA = _origCamState.AllowMSAA;
                _uiCamera.rect = _origCamState.Rect;
                _uiCamera.ResetAspect();

                if (_origCamState.HadPostProcessLayer)
                {
                    PostProcessLayer ppl = _uiCamera.GetComponent<PostProcessLayer>();
                    if (ppl != null)
                    {
                        ppl.enabled = _origCamState.WasPostProcessEnabled;
                    }
                }
            }

            _uiCamera = null;
            _origCamState = default;
        }

        private static void EnsureUIRenderResources()
        {
            if (_uiRenderTexture == null)
            {
                _uiRenderTexture = new RenderTexture(
                    UiRenderWidth,
                    UiRenderHeight,
                    24,
                    RenderTextureFormat.ARGB32,
                    RenderTextureReadWrite.sRGB)
                {
                    name = "HFFVR_UIOverlayRT",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                    antiAliasing = 1,
                    hideFlags = HideFlags.DontSave
                };
                _uiRenderTexture.Create();
            }

            if (_uiQuadMesh == null)
            {
                _uiQuadMesh = new Mesh
                {
                    name = "HFFVR_UIQuad",
                    hideFlags = HideFlags.DontSave
                };
                _uiQuadMesh.vertices = new[]
                {
                    new Vector3(-0.5f, -0.5f, 0f),
                    new Vector3(0.5f, -0.5f, 0f),
                    new Vector3(0.5f, 0.5f, 0f),
                    new Vector3(-0.5f, 0.5f, 0f)
                };
                _uiQuadMesh.uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(1f, 0f),
                    new Vector2(1f, 1f),
                    new Vector2(0f, 1f)
                };
                _uiQuadMesh.colors = new[]
                {
                    Color.white,
                    Color.white,
                    Color.white,
                    Color.white
                };
                _uiQuadMesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
                _uiQuadMesh.bounds = new Bounds(Vector3.zero, new Vector3(2f, 2f, 2f));
                _uiQuadMesh.UploadMeshData(false);
            }

            if (_uiCompositeMaterial == null)
            {
                Shader shader = Shader.Find("Particles/Alpha Blended Premultiply");
                if (shader == null)
                {
                    shader = Shader.Find("UI/Default");
                }
                if (shader == null)
                {
                    Material defaultUiMat = Canvas.GetDefaultCanvasMaterial();
                    shader = defaultUiMat != null ? defaultUiMat.shader : null;
                }
                if (shader == null)
                {
                    shader = Shader.Find("Sprites/Default");
                }
                if (shader == null)
                {
                    shader = Shader.Find("Unlit/Transparent");
                }

                if (shader != null)
                {
                    _uiCompositeMaterial = new Material(shader)
                    {
                        name = "HFFVR_UICompositeMat",
                        hideFlags = HideFlags.DontSave
                    };
                    _uiCompositeMaterial.mainTexture = _uiRenderTexture;
                    if (_uiCompositeMaterial.HasProperty("_Color"))
                    {
                        _uiCompositeMaterial.SetColor("_Color", Color.white);
                    }
                    if (_uiCompositeMaterial.HasProperty("unity_GUIZTestMode"))
                    {
                        _uiCompositeMaterial.SetInt("unity_GUIZTestMode", (int)CompareFunction.Always);
                    }
                }
                else
                {
                    Plugin.LogSource?.LogError("Failed to locate a transparent UI composite shader for HFFVR_UIQuad!");
                }
            }

            if (_uiCompositeCmd == null)
            {
                _uiCompositeCmd = new CommandBuffer
                {
                    name = "HFFVR_UIOverlayComposite"
                };
            }
        }

        private static void DetachAllCompositeCommandBuffers()
        {
            if (_uiCompositeCmd == null)
            {
                AttachedCmdCameras.Clear();
                return;
            }

            for (int i = 0; i < AttachedCmdCameras.Count; i++)
            {
                UnityEngine.Camera cam = AttachedCmdCameras[i];
                if (cam != null)
                {
                    cam.RemoveCommandBuffer(CameraEvent.AfterImageEffects, _uiCompositeCmd);
                }
            }
            AttachedCmdCameras.Clear();
        }

        private static void ApplyOffscreenCameraSettings(UnityEngine.Camera cam)
        {
            if (cam == null)
            {
                return;
            }

            EnsureUIRenderResources();

            if (!cam.enabled)
            {
                cam.enabled = true;
            }

            if (cam.targetTexture != _uiRenderTexture)
            {
                cam.targetTexture = _uiRenderTexture;
            }

            if (cam.clearFlags != CameraClearFlags.SolidColor)
            {
                cam.clearFlags = CameraClearFlags.SolidColor;
            }

            Color clearColor = new Color(0f, 0f, 0f, 0f);
            if (cam.backgroundColor != clearColor)
            {
                cam.backgroundColor = clearColor;
            }

            const int uiMask = 1 << 5;
            if (cam.cullingMask != uiMask)
            {
                cam.cullingMask = uiMask;
            }

            if (!Mathf.Approximately(cam.depth, -100f))
            {
                cam.depth = -100f;
            }

            if (cam.stereoTargetEye != StereoTargetEyeMask.None)
            {
                cam.stereoTargetEye = StereoTargetEyeMask.None;
            }

            if (cam.allowHDR)
            {
                cam.allowHDR = false;
            }

            if (cam.allowMSAA)
            {
                cam.allowMSAA = false;
            }

            Rect fullRect = new Rect(0f, 0f, 1f, 1f);
            if (cam.rect != fullRect)
            {
                cam.rect = fullRect;
            }

            PostProcessLayer ppl = cam.GetComponent<PostProcessLayer>();
            if (ppl != null && ppl.enabled)
            {
                ppl.enabled = false;
            }

            cam.ResetAspect();
        }

        public static void AdoptVanillaUICamera(UnityEngine.Camera cam)
        {
            if (!VRBootstrap.IsVRActive || cam == null || !cam.gameObject.activeInHierarchy)
            {
                return;
            }

            if (_uiCamera != null && _uiCamera != cam)
            {
                // Prefer the canonical "Menu Camera" if an earlier fallback camera was held.
                if (string.Equals(_uiCamera.name, "Menu Camera", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(cam.name, "Menu Camera", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                RestoreAdoptedUICamera();
            }

            bool newlyAdopted = _uiCamera != cam;
            if (newlyAdopted)
            {
                PostProcessLayer ppl = cam.GetComponent<PostProcessLayer>();
                _origCamState = new OriginalCameraState
                {
                    Valid = true,
                    ClearFlags = cam.clearFlags,
                    BackgroundColor = cam.backgroundColor,
                    CullingMask = cam.cullingMask,
                    Depth = cam.depth,
                    StereoTargetEye = cam.stereoTargetEye,
                    AllowHDR = cam.allowHDR,
                    AllowMSAA = cam.allowMSAA,
                    TargetTexture = cam.targetTexture,
                    Rect = cam.rect,
                    HadPostProcessLayer = ppl != null,
                    WasPostProcessEnabled = ppl != null && ppl.enabled
                };
                _uiCamera = cam;
            }

            ApplyOffscreenCameraSettings(cam);

            if (newlyAdopted)
            {
                Plugin.LogSource?.LogInfo(
                    $"Adopted vanilla UI camera '{cam.name}' -> RenderTexture ({UiRenderWidth}x{UiRenderHeight} sRGB ARGB32, " +
                    $"depth=-100, fov={cam.fieldOfView:F1}, near={cam.nearClipPlane:F2}, far={cam.farClipPlane:F1}, " +
                    $"shader={_uiCompositeMaterial?.shader?.name ?? "null"}).");

                AssignWorldCameraToTrackedCanvases(cam);
                ScanAndConvertCanvases();
                RecenterUI();
            }
        }

        private static UnityEngine.Camera FindVanillaUICamera()
        {
            if (UICanvas.camera != null &&
                UICanvas.camera.gameObject.activeInHierarchy &&
                UICanvas.camera != VRBootstrap.GetActiveMainCamera() &&
                (string.Equals(UICanvas.camera.name, "Menu Camera", StringComparison.OrdinalIgnoreCase) ||
                 (UICanvas.camera.cullingMask & ~(1 << 5)) == 0))
            {
                return UICanvas.camera;
            }

            UnityEngine.Camera[] cams = UnityEngine.Camera.allCameras;
            for (int i = 0; i < cams.Length; i++)
            {
                UnityEngine.Camera c = cams[i];
                if (c != null && string.Equals(c.name, "Menu Camera", StringComparison.OrdinalIgnoreCase))
                {
                    return c;
                }
            }

            GameObject menuCamGo = GameObject.Find("Menu Camera");
            if (menuCamGo != null && menuCamGo.activeInHierarchy)
            {
                UnityEngine.Camera c = menuCamGo.GetComponent<UnityEngine.Camera>();
                if (c != null)
                {
                    return c;
                }
            }

            for (int i = 0; i < cams.Length; i++)
            {
                UnityEngine.Camera c = cams[i];
                if (c != null &&
                    c.targetTexture == null &&
                    c.clearFlags == CameraClearFlags.Depth &&
                    (c.cullingMask & ~(1 << 5)) == 0)
                {
                    return c;
                }
            }

            return null;
        }

        private static void AssignWorldCameraToTrackedCanvases(UnityEngine.Camera uiCam)
        {
            if (uiCam == null)
            {
                return;
            }

            foreach (KeyValuePair<int, TrackedCanvas> kvp in TrackedCanvases)
            {
                TrackedCanvas tc = kvp.Value;
                if (tc.Canvas == null)
                {
                    continue;
                }

                if (tc.Canvas.renderMode != RenderMode.ScreenSpaceCamera)
                {
                    tc.Canvas.renderMode = RenderMode.ScreenSpaceCamera;
                }

                tc.Canvas.worldCamera = uiCam;
                ClampCanvasPlaneDistance(tc.Canvas, uiCam, fallbackDistance: 90f);
                RefreshCanvasScaler(tc.Canvas);
                if (tc.Canvas.GetComponent<UICanvas>() != null)
                {
                    UICanvas.camera = uiCam;
                }
            }
        }

        private static void RefreshCanvasScaler(Canvas canvas)
        {
            if (canvas == null || CanvasScalerHandleMethod == null)
            {
                return;
            }

            CanvasScaler scaler = canvas.GetComponent<CanvasScaler>();
            if (scaler != null && scaler.enabled)
            {
                CanvasScalerHandleMethod.Invoke(scaler, null);
            }
        }

        private static void ClampCanvasPlaneDistance(Canvas canvas, UnityEngine.Camera uiCam, float fallbackDistance)
        {
            if (canvas == null || uiCam == null)
            {
                return;
            }

            float minDist = uiCam.nearClipPlane + 1f;
            float maxDist = Mathf.Max(minDist + 1f, uiCam.farClipPlane - 1f);
            if (canvas.planeDistance < minDist || canvas.planeDistance > maxDist)
            {
                canvas.planeDistance = Mathf.Clamp(fallbackDistance, minDist, maxDist);
            }
        }

        public static UnityEngine.Camera EnsureUICamera()
        {
            if (!VRBootstrap.IsVRActive)
            {
                return null;
            }

            if (_uiCamera != null && _uiCamera.gameObject.activeInHierarchy)
            {
                ApplyOffscreenCameraSettings(_uiCamera);
                return _uiCamera;
            }

            if (_uiCamera != null && !_uiCamera.gameObject.activeInHierarchy)
            {
                _uiCamera = null;
                _origCamState = default;
            }

            UnityEngine.Camera found = FindVanillaUICamera();
            if (found != null)
            {
                AdoptVanillaUICamera(found);
                VRBootstrap.EnforceVRCameraSetup(force: true);
            }

            return _uiCamera;
        }

        public static void RecenterUI()
        {
            CaptureUiAnchorNow();
            if (VRBootstrap.IsHardwareVRRunning)
            {
                // Re-capture after software recenter yaw offset settles on the next rendered frames.
                _recenterFramesPending = 2;
            }
        }

        private static void CaptureUiAnchorNow()
        {
            UnityEngine.Camera activeMain = VRBootstrap.GetActiveMainCamera();
            if (activeMain != null)
            {
                _uiLocalYaw = activeMain.transform.parent != null
                    ? activeMain.transform.localEulerAngles.y
                    : 0f;
                _hasUiAnchor = true;
            }
        }

        public static void Tick()
        {
            if (!VRBootstrap.IsVRActive)
            {
                DetachAllCompositeCommandBuffers();
                RestoreAdoptedUICamera();
                return;
            }

            EnsureUICamera();

            if (Time.unscaledTime >= _nextScanTime)
            {
                _nextScanTime = Time.unscaledTime + 0.5f;
                ScanAndConvertCanvases();
            }

            MenuSystemState currentState = MenuSystem.instance != null
                ? MenuSystem.instance.state
                : MenuSystemState.Inactive;

            if (currentState != _lastMenuState)
            {
                if (currentState != MenuSystemState.Inactive)
                {
                    RecenterUI();
                }
                _lastMenuState = currentState;
            }
        }

        public static void ScanAndConvertCanvases()
        {
            if (!HasActiveUICamera)
            {
                return;
            }

            // Re-sync existing tracked canvases so dynamically spawned menu pages/TMP_SubMeshUI stay on Layer 5.
            PrepareSortedCanvases();
            for (int i = 0; i < SortedCanvases.Count; i++)
            {
                TrackedCanvas tc = SortedCanvases[i];
                if (tc.Canvas == null || !tc.Canvas.gameObject.activeInHierarchy)
                {
                    continue;
                }

                if (tc.Canvas.renderMode != RenderMode.ScreenSpaceCamera)
                {
                    tc.Canvas.renderMode = RenderMode.ScreenSpaceCamera;
                }

                if (tc.Canvas.worldCamera != _uiCamera)
                {
                    tc.Canvas.worldCamera = _uiCamera;
                    if (tc.Canvas.GetComponent<UICanvas>() != null)
                    {
                        UICanvas.camera = _uiCamera;
                    }
                }

                ClampCanvasPlaneDistance(tc.Canvas, _uiCamera, fallbackDistance: 90f);
                RefreshCanvasScaler(tc.Canvas);
                SetLayerRecursively(tc.Canvas.gameObject, 5);
                tc.LastChildCount = tc.Canvas.transform.childCount;
            }

            Canvas[] canvases = Object.FindObjectsOfType<Canvas>();
            for (int i = 0; i < canvases.Length; i++)
            {
                Canvas c = canvases[i];
                if (c == null || !c.isRootCanvas)
                {
                    continue;
                }

                int id = c.GetInstanceID();
                if (TrackedCanvases.ContainsKey(id))
                {
                    continue;
                }

                if (ShouldIgnoreCanvas(c))
                {
                    continue;
                }

                if (c.renderMode != RenderMode.ScreenSpaceOverlay &&
                    c.renderMode != RenderMode.ScreenSpaceCamera)
                {
                    continue;
                }

                TrackedCanvas tc = new TrackedCanvas
                {
                    Canvas = c,
                    Rect = c.GetComponent<RectTransform>(),
                    OriginalRenderMode = c.renderMode,
                    OriginalWorldCamera = c.worldCamera,
                    OriginalPlaneDistance = c.planeDistance,
                    LastChildCount = c.transform.childCount
                };

                if (c.renderMode == RenderMode.ScreenSpaceOverlay)
                {
                    c.renderMode = RenderMode.ScreenSpaceCamera;
                    c.worldCamera = _uiCamera;
                    c.planeDistance = Mathf.Clamp(90f, _uiCamera.nearClipPlane + 1f, _uiCamera.farClipPlane - 1f);
                }
                else
                {
                    c.worldCamera = _uiCamera;
                    ClampCanvasPlaneDistance(c, _uiCamera, fallbackDistance: 90f);
                }

                RefreshCanvasScaler(c);
                SetLayerRecursively(c.gameObject, 5);
                TrackedCanvases[id] = tc;

                Vector2 rectSize = tc.Rect != null ? tc.Rect.rect.size : Vector2.zero;
                Plugin.LogSource?.LogInfo(
                    $"Bound Canvas '{c.name}' (from {tc.OriginalRenderMode}, size={rectSize.x:F0}x{rectSize.y:F0}, " +
                    $"planeDist={c.planeDistance:F1}) -> ScreenSpaceCamera (Layer 5 / {_uiCamera.name})");

                if (c.GetComponent<UICanvas>() != null)
                {
                    UICanvas.camera = _uiCamera;
                }

                if (IsPrimaryMenuCanvas(c))
                {
                    EnsureVRCursor(c);
                }
            }
        }

        private static void SetLayerRecursively(GameObject go, int layer)
        {
            if (go == null)
            {
                return;
            }

            if (go.layer != layer)
            {
                go.layer = layer;
            }

            Transform t = go.transform;
            int childCount = t.childCount;
            for (int i = 0; i < childCount; i++)
            {
                SetLayerRecursively(t.GetChild(i).gameObject, layer);
            }
        }

        private static bool ShouldIgnoreCanvas(Canvas c)
        {
            string n = c.name ?? string.Empty;
            return n.Contains("Explorer") || n.Contains("BepInEx") || n.Contains("Sinai");
        }

        private static void OnCameraPreCull(UnityEngine.Camera cam)
        {
            if (!VRBootstrap.IsVRActive || cam == null)
            {
                return;
            }

            if (_uiCamera == null &&
                (string.Equals(cam.name, "Menu Camera", StringComparison.OrdinalIgnoreCase) ||
                 (cam.targetTexture == null && cam.clearFlags == CameraClearFlags.Depth && (cam.cullingMask & ~(1 << 5)) == 0)))
            {
                AdoptVanillaUICamera(cam);
            }

            if (cam == _uiCamera)
            {
                ApplyOffscreenCameraSettings(_uiCamera);

                Canvas primary = GetPrimaryUICanvas();
                if (primary != null)
                {
                    if (primary.transform.childCount != GetTrackedChildCount(primary))
                    {
                        SetLayerRecursively(primary.gameObject, 5);
                        SetTrackedChildCount(primary, primary.transform.childCount);
                    }
                    UpdateVRCursor(primary.GetComponent<RectTransform>(), _uiCamera);
                }
                return;
            }

            UnityEngine.Camera activeCam = VRBootstrap.GetActiveMainCamera();
            if (activeCam == null || cam != activeCam)
            {
                return;
            }

            bool activeCamHasUiLayer = (activeCam.cullingMask & (1 << 5)) != 0;
            bool activeCamShouldRenderUi = !HasActiveUICamera;
            VRBootstrap.EnforceVRCameraSetup(force: activeCamHasUiLayer != activeCamShouldRenderUi);
            VRCameraRigPatch.MaintainRigHorizon(activeCam);
            activeCam.nearClipPlane = Mathf.Clamp(ModConfig.NearClipPlane.Value, 0.01f, 0.25f);

            if (HasActiveUICamera)
            {
                AttachAndPositionCompositeQuad(activeCam);
            }
            else
            {
                _hasLastQuadTrs = false;
                DetachAllCompositeCommandBuffers();
            }
        }

        private static int GetTrackedChildCount(Canvas c)
        {
            if (c != null && TrackedCanvases.TryGetValue(c.GetInstanceID(), out TrackedCanvas tc))
            {
                return tc.LastChildCount;
            }
            return -1;
        }

        private static void SetTrackedChildCount(Canvas c, int count)
        {
            if (c != null && TrackedCanvases.TryGetValue(c.GetInstanceID(), out TrackedCanvas tc))
            {
                tc.LastChildCount = count;
            }
        }

        private static void OnCameraPreRender(UnityEngine.Camera cam)
        {
            if (!VRBootstrap.IsVRActive || !HasActiveUICamera || !_hasLastQuadTrs || cam == null || cam == _uiCamera)
            {
                return;
            }

            UnityEngine.Camera activeCam = VRBootstrap.GetActiveMainCamera();
            if (activeCam == null || cam != activeCam || _uiCompositeCmd == null || _uiQuadMesh == null || _uiCompositeMaterial == null || _uiRenderTexture == null)
            {
                return;
            }

            Matrix4x4 view;
            Matrix4x4 proj;
            if (cam.stereoEnabled)
            {
                UnityEngine.Camera.StereoscopicEye eye = cam.stereoActiveEye == UnityEngine.Camera.MonoOrStereoscopicEye.Right
                    ? UnityEngine.Camera.StereoscopicEye.Right
                    : UnityEngine.Camera.StereoscopicEye.Left;
                view = cam.GetStereoViewMatrix(eye);
                proj = cam.GetStereoProjectionMatrix(eye);
            }
            else
            {
                view = cam.worldToCameraMatrix;
                proj = cam.projectionMatrix;
            }

            _uiCompositeMaterial.mainTexture = _uiRenderTexture;
            _uiCompositeCmd.Clear();
            _uiCompositeCmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            _uiCompositeCmd.ClearRenderTarget(true, false, Color.clear);
            _uiCompositeCmd.SetViewProjectionMatrices(view, proj);
            _uiCompositeCmd.DrawMesh(_uiQuadMesh, _lastQuadTrs, _uiCompositeMaterial, 0, 0);
        }

        private static Quaternion ComputeUiWorldRotation(UnityEngine.Camera activeMain)
        {
            Transform rigTransform = activeMain.transform.parent;
            float rigYaw = rigTransform != null
                ? rigTransform.eulerAngles.y
                : activeMain.transform.eulerAngles.y;
            float headLocalYaw = rigTransform != null
                ? activeMain.transform.localEulerAngles.y
                : 0f;

            bool isNewFrame = _lastUpdateFrame != Time.frameCount;
            if (isNewFrame)
            {
                _lastUpdateFrame = Time.frameCount;
                if (_recenterFramesPending > 0)
                {
                    _recenterFramesPending--;
                    CaptureUiAnchorNow();
                }
            }

            if (!_hasUiAnchor)
            {
                _uiLocalYaw = headLocalYaw;
                _hasUiAnchor = true;
            }

            bool isMenuOpen = IsMenuOrStartupActive();
            if (isNewFrame)
            {
                float yawDiff = Mathf.DeltaAngle(_uiLocalYaw, headLocalYaw);
                if (!isMenuOpen && ModConfig.LazyFollowHUD.Value)
                {
                    if (Mathf.Abs(yawDiff) > 30f)
                    {
                        _uiLocalYaw = Mathf.MoveTowardsAngle(_uiLocalYaw, headLocalYaw, Time.unscaledDeltaTime * 90f);
                    }
                }
                else if (Mathf.Abs(yawDiff) > 85f)
                {
                    _uiLocalYaw = Mathf.MoveTowardsAngle(_uiLocalYaw, headLocalYaw, Time.unscaledDeltaTime * 140f);
                }
            }

            return Quaternion.Euler(0f, rigYaw + _uiLocalYaw, 0f);
        }

        private static void AttachAndPositionCompositeQuad(UnityEngine.Camera activeMain)
        {
            EnsureUIRenderResources();
            if (_uiCompositeCmd == null || _uiQuadMesh == null || _uiCompositeMaterial == null || _uiRenderTexture == null)
            {
                return;
            }

            // Ensure only the currently active main camera carries our AfterImageEffects composite pass.
            for (int i = AttachedCmdCameras.Count - 1; i >= 0; i--)
            {
                UnityEngine.Camera existing = AttachedCmdCameras[i];
                if (existing == null || existing != activeMain)
                {
                    if (existing != null)
                    {
                        existing.RemoveCommandBuffer(CameraEvent.AfterImageEffects, _uiCompositeCmd);
                    }
                    AttachedCmdCameras.RemoveAt(i);
                }
            }

            if (!AttachedCmdCameras.Contains(activeMain))
            {
                activeMain.AddCommandBuffer(CameraEvent.AfterImageEffects, _uiCompositeCmd);
                AttachedCmdCameras.Add(activeMain);
            }

            Quaternion uiRot = ComputeUiWorldRotation(activeMain);
            Vector3 forward = uiRot * Vector3.forward;
            float desiredDist = Mathf.Clamp(ModConfig.UIDistance.Value, 0.8f, 6.0f);
            Vector3 quadPos = activeMain.transform.position + forward * desiredDist + Vector3.up * ModConfig.UIHeightOffset.Value;

            float quadHeight = UiRenderHeight * ModConfig.UIScale.Value;
            float quadWidth = UiRenderWidth * ModConfig.UIScale.Value;
            _lastQuadTrs = Matrix4x4.TRS(quadPos, uiRot, new Vector3(quadWidth, quadHeight, 1f));
            _hasLastQuadTrs = true;
        }

        private static void PrepareSortedCanvases()
        {
            SortedCanvases.Clear();
            List<int> deadIds = null;
            foreach (KeyValuePair<int, TrackedCanvas> kvp in TrackedCanvases)
            {
                TrackedCanvas tc = kvp.Value;
                if (tc.Canvas == null || tc.Rect == null)
                {
                    if (deadIds == null) deadIds = new List<int>();
                    deadIds.Add(kvp.Key);
                    continue;
                }
                SortedCanvases.Add(tc);
            }

            if (deadIds != null)
            {
                for (int i = 0; i < deadIds.Count; i++)
                {
                    TrackedCanvases.Remove(deadIds[i]);
                }
            }

            SortedCanvases.Sort((a, b) =>
            {
                int cmp = a.Canvas.sortingOrder.CompareTo(b.Canvas.sortingOrder);
                if (cmp != 0) return cmp;
                cmp = GetCanvasSortPriority(a.Canvas).CompareTo(GetCanvasSortPriority(b.Canvas));
                if (cmp != 0) return cmp;
                return a.Canvas.GetInstanceID().CompareTo(b.Canvas.GetInstanceID());
            });
        }

        private static int GetCanvasSortPriority(Canvas c)
        {
            if (c == null) return 0;
            string n = c.name ?? string.Empty;
            if (n.IndexOf("NetChat", StringComparison.OrdinalIgnoreCase) >= 0) return 20;
            if (IsPrimaryMenuCanvas(c)) return 10;
            if (c.GetComponent<UICanvas>() != null) return 5;
            return 0;
        }

        private static Canvas GetPrimaryUICanvas()
        {
            if (_primaryMenuCanvas != null)
            {
                return _primaryMenuCanvas;
            }

            if (UICanvas.instance != null)
            {
                Canvas c = UICanvas.instance.GetComponent<Canvas>();
                if (c != null) return c;
            }

            for (int i = SortedCanvases.Count - 1; i >= 0; i--)
            {
                if (SortedCanvases[i].Canvas != null)
                {
                    return SortedCanvases[i].Canvas;
                }
            }

            return null;
        }

        public static Vector2 MapScreenToCameraPoint(Vector2 screenPos, UnityEngine.Camera cam)
        {
            return MapDesktopToCanvasScreenPoint(screenPos, GetPrimaryUICanvas(), cam);
        }

        public static Vector2 MapDesktopToCanvasScreenPoint(Vector2 desktopPos, Canvas canvas, UnityEngine.Camera cam)
        {
            return MapDesktopToCanvasScreenPoint(desktopPos, canvas, cam, null);
        }

        public static Vector2 MapDesktopToCanvasScreenPoint(Vector2 desktopPos, Canvas canvas, UnityEngine.Camera cam, RectTransform planeOverride)
        {
            if (cam == null || !VRBootstrap.IsVRActive)
            {
                return desktopPos;
            }

            Canvas root = canvas != null ? (canvas.rootCanvas ?? canvas) : GetPrimaryUICanvas();
            if (root != null && root.renderMode == RenderMode.WorldSpace)
            {
                RectTransform rootRect = root.GetComponent<RectTransform>();
                RectTransform canvasRect = planeOverride != null ? planeOverride : GetProjectionPlaneRect(root, rootRect);
                if (canvasRect != null && canvasRect.rect.width > 1f && canvasRect.rect.height > 1f)
                {
                    float sw = Mathf.Max(1, Screen.width);
                    float sh = Mathf.Max(1, Screen.height);
                    float u = desktopPos.x / sw;
                    float v = desktopPos.y / sh;

                    Rect r = canvasRect.rect;
                    Vector3 localPt = new Vector3(r.xMin + u * r.width, r.yMin + v * r.height, 0f);
                    Vector3 worldPt = canvasRect.TransformPoint(localPt);
                    Vector3 projected = cam.WorldToScreenPoint(worldPt);
                    if (projected.z > 0.01f)
                    {
                        return new Vector2(projected.x, projected.y);
                    }
                }
            }

            int fsw = Screen.width;
            int fsh = Screen.height;
            int cw = cam.pixelWidth;
            int ch = cam.pixelHeight;
            if (fsw <= 0 || fsh <= 0 || cw <= 0 || ch <= 0 || (fsw == cw && fsh == ch))
            {
                return desktopPos;
            }

            return new Vector2(
                desktopPos.x * cw / fsw,
                desktopPos.y * ch / fsh);
        }

        private static RectTransform GetProjectionPlaneRect(Canvas root, RectTransform rootRect)
        {
            if (root != null &&
                rootRect != null &&
                IsPrimaryMenuCanvas(root) &&
                !DialogOverlay.IsOn() &&
                MenuSystem.instance != null &&
                MenuSystem.instance.activeMenu != null &&
                MenuSystem.instance.activeMenu.gameObject.activeInHierarchy)
            {
                RectTransform activeRect = MenuSystem.instance.activeMenu.transform as RectTransform;
                if (activeRect != null &&
                    activeRect.IsChildOf(root.transform) &&
                    activeRect.rect.width >= rootRect.rect.width * 0.9f &&
                    activeRect.rect.height >= rootRect.rect.height * 0.9f)
                {
                    return activeRect;
                }
            }

            return rootRect;
        }

        private static void EnsureVRCursor(Canvas parentCanvas)
        {
            if (_cursorObj != null)
            {
                return;
            }

            if (_cursorSprite == null)
            {
                _cursorSprite = CreateCircleSprite();
            }

            _cursorObj = new GameObject("HFFVR_MouseCursor");
            _cursorObj.layer = 5;
            _cursorObj.transform.SetParent(parentCanvas.transform, false);

            _cursorRect = _cursorObj.AddComponent<RectTransform>();
            _cursorRect.anchorMin = new Vector2(0.5f, 0.5f);
            _cursorRect.anchorMax = new Vector2(0.5f, 0.5f);
            _cursorRect.pivot = new Vector2(0.5f, 0.5f);
            _cursorRect.sizeDelta = new Vector2(18f, 18f);

            Image img = _cursorObj.AddComponent<Image>();
            img.sprite = _cursorSprite;
            img.color = new Color(1f, 0.92f, 0.25f, 0.95f);
            img.raycastTarget = false;

            _cursorObj.SetActive(false);
        }

        private static void UpdateVRCursor(RectTransform canvasRect, UnityEngine.Camera cam)
        {
            if (_cursorObj == null || _cursorRect == null || canvasRect == null)
            {
                return;
            }

            bool controllerInMenu = MenuSystem.instance != null &&
                                    MenuSystem.instance.GetCurrentInputDevice() == MenuSystem.eInputDeviceType.Controller;

            bool showCursor = ModConfig.EnableVRCursor.Value &&
                              !controllerInMenu &&
                              Cursor.visible &&
                              Cursor.lockState != CursorLockMode.Locked &&
                              ((MenuSystem.instance != null && MenuSystem.instance.state != MenuSystemState.Inactive) ||
                               DialogOverlay.IsOnIncludingDelay());

            if (!showCursor)
            {
                if (_cursorObj.activeSelf)
                {
                    _cursorObj.SetActive(false);
                }
                return;
            }

            if (!_cursorObj.activeSelf)
            {
                _cursorObj.SetActive(true);
            }

            _cursorObj.transform.SetAsLastSibling();

            float sw = Mathf.Max(1, Screen.width);
            float sh = Mathf.Max(1, Screen.height);
            float u = Mathf.Clamp01(Input.mousePosition.x / sw);
            float v = Mathf.Clamp01(Input.mousePosition.y / sh);
            Rect r = canvasRect.rect;
            _cursorRect.localPosition = new Vector3(r.xMin + u * r.width, r.yMin + v * r.height, -2f);
        }

        private static Sprite CreateCircleSprite()
        {
            const int size = 32;
            Texture2D tex = new Texture2D(size, size, TextureFormat.ARGB32, false);
            float center = (size - 1) * 0.5f;
            float outerR = size * 0.45f;
            float innerR = size * 0.25f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float d = Vector2.Distance(new Vector2(x, y), new Vector2(center, center));
                    if (d <= innerR)
                    {
                        tex.SetPixel(x, y, Color.white);
                    }
                    else if (d <= outerR)
                    {
                        tex.SetPixel(x, y, new Color(0.1f, 0.1f, 0.1f, 0.9f));
                    }
                    else
                    {
                        tex.SetPixel(x, y, Color.clear);
                    }
                }
            }

            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
        }

        private static Canvas GetTrackedRootCanvas(RectTransform rect)
        {
            if (rect == null)
            {
                return null;
            }

            Canvas c = rect.GetComponentInParent<Canvas>();
            if (c == null)
            {
                return null;
            }

            Canvas root = c.rootCanvas ?? c;
            if ((root.renderMode != RenderMode.WorldSpace && root.renderMode != RenderMode.ScreenSpaceCamera) ||
                !TrackedCanvases.ContainsKey(root.GetInstanceID()))
            {
                return null;
            }

            return root;
        }

        private static void TryMapWidgetScreenPoint(RectTransform rect, UnityEngine.Camera cam, ref Vector2 screenPoint)
        {
            if (_mappedRaycastDepth > 0 || !VRBootstrap.IsVRActive || rect == null || cam == null)
            {
                return;
            }

            Canvas root = GetTrackedRootCanvas(rect);
            if (root != null)
            {
                RectTransform planeOverride = null;
                RectTransform rootRect = root.GetComponent<RectTransform>();
                MenuTransition mt = rect.GetComponentInParent<MenuTransition>();
                if (mt != null && rootRect != null)
                {
                    RectTransform mtRect = mt.transform as RectTransform;
                    if (mtRect != null &&
                        mtRect.rect.width >= rootRect.rect.width * 0.9f &&
                        mtRect.rect.height >= rootRect.rect.height * 0.9f)
                    {
                        planeOverride = mtRect;
                    }
                }

                screenPoint = MapDesktopToCanvasScreenPoint(screenPoint, root, cam, planeOverride);
            }
        }

        [HarmonyPatch]
        private static class UIRaycastPatches
        {
            [HarmonyPatch(typeof(Display), "RelativeMouseAt", new[] { typeof(Vector3) })]
            [HarmonyPrefix]
            private static bool Display_RelativeMouseAt_Prefix(ref Vector3 __result)
            {
                if (_mappedRaycastDepth > 0)
                {
                    __result = Vector3.zero;
                    return false;
                }
                return true;
            }

            [HarmonyPatch(typeof(GraphicRaycaster), "Raycast", new[] { typeof(PointerEventData), typeof(List<RaycastResult>) })]
            [HarmonyPrefix]
            private static void GraphicRaycaster_Raycast_Prefix(
                GraphicRaycaster __instance,
                PointerEventData eventData,
                out RaycastRestoreState __state)
            {
                __state = default;
                if (!VRBootstrap.IsVRActive || __instance == null || eventData == null)
                {
                    return;
                }

                Canvas canvas = __instance.GetComponent<Canvas>();
                if (canvas == null ||
                    (canvas.renderMode != RenderMode.WorldSpace && canvas.renderMode != RenderMode.ScreenSpaceCamera))
                {
                    return;
                }

                Canvas root = canvas.rootCanvas ?? canvas;
                if (!TrackedCanvases.ContainsKey(root.GetInstanceID()))
                {
                    return;
                }

                UnityEngine.Camera cam = __instance.eventCamera;
                if (cam == null)
                {
                    return;
                }

                _mappedRaycastDepth++;
                __state.Entered = true;
                __state.OriginalPosition = eventData.position;
                Vector2 mapped = MapDesktopToCanvasScreenPoint(eventData.position, root, cam);
                if (mapped != eventData.position)
                {
                    __state.Modified = true;
                    eventData.position = mapped;
                }
            }

            [HarmonyPatch(typeof(GraphicRaycaster), "Raycast", new[] { typeof(PointerEventData), typeof(List<RaycastResult>) })]
            [HarmonyFinalizer]
            private static Exception GraphicRaycaster_Raycast_Finalizer(
                Exception __exception,
                PointerEventData eventData,
                RaycastRestoreState __state)
            {
                if (__state.Modified && eventData != null)
                {
                    eventData.position = __state.OriginalPosition;
                }

                if (__state.Entered)
                {
                    _mappedRaycastDepth = Math.Max(0, _mappedRaycastDepth - 1);
                }

                return __exception;
            }

            [HarmonyPatch(typeof(RectTransformUtility), "RectangleContainsScreenPoint", new[] { typeof(RectTransform), typeof(Vector2), typeof(UnityEngine.Camera) })]
            [HarmonyPrefix]
            private static void RectTransformUtility_RectangleContainsScreenPoint_Prefix(
                RectTransform rect,
                ref Vector2 screenPoint,
                UnityEngine.Camera cam)
            {
                TryMapWidgetScreenPoint(rect, cam, ref screenPoint);
            }

            [HarmonyPatch(typeof(RectTransformUtility), "ScreenPointToWorldPointInRectangle", new[] { typeof(RectTransform), typeof(Vector2), typeof(UnityEngine.Camera), typeof(Vector3) }, new[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out })]
            [HarmonyPrefix]
            private static void RectTransformUtility_ScreenPointToWorldPointInRectangle_Prefix(
                RectTransform rect,
                ref Vector2 screenPoint,
                UnityEngine.Camera cam)
            {
                TryMapWidgetScreenPoint(rect, cam, ref screenPoint);
            }

            [HarmonyPatch(typeof(CanvasScaler), "HandleScaleWithScreenSize")]
            [HarmonyPrefix]
            private static bool CanvasScaler_HandleScaleWithScreenSize_Prefix(CanvasScaler __instance)
            {
                if (!VRBootstrap.IsVRActive || !HasActiveUICamera || __instance == null || _uiRenderTexture == null)
                {
                    return true;
                }

                Canvas canvas = (CanvasScalerCanvasField?.GetValue(__instance) as Canvas) ?? __instance.GetComponent<Canvas>();
                if (canvas == null ||
                    canvas.renderMode != RenderMode.ScreenSpaceCamera ||
                    canvas.worldCamera != _uiCamera)
                {
                    return true;
                }

                float rtW = Mathf.Max(1f, _uiCamera.pixelWidth);
                float rtH = Mathf.Max(1f, _uiCamera.pixelHeight);
                Vector2 refRes = __instance.referenceResolution;
                float refX = Mathf.Max(1f, refRes.x);
                float refY = Mathf.Max(1f, refRes.y);

                float scaleFactor = 1f;
                switch (__instance.screenMatchMode)
                {
                    case CanvasScaler.ScreenMatchMode.MatchWidthOrHeight:
                    {
                        float logW = Mathf.Log(rtW / refX, 2f);
                        float logH = Mathf.Log(rtH / refY, 2f);
                        float weighted = Mathf.Lerp(logW, logH, __instance.matchWidthOrHeight);
                        scaleFactor = Mathf.Pow(2f, weighted);
                        break;
                    }
                    case CanvasScaler.ScreenMatchMode.Expand:
                        scaleFactor = Mathf.Min(rtW / refX, rtH / refY);
                        break;
                    case CanvasScaler.ScreenMatchMode.Shrink:
                        scaleFactor = Mathf.Max(rtW / refX, rtH / refY);
                        break;
                }

                CanvasScalerSetScaleFactorMethod?.Invoke(__instance, new object[] { scaleFactor });
                CanvasScalerSetRefPpuMethod?.Invoke(__instance, new object[] { __instance.referencePixelsPerUnit });
                return false;
            }
        }
    }
}
