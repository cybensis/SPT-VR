using Comfort.Common;
using EFT.Settings;
using EFT.Settings.Graphics;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.XR;
using static SSAAImpl;

namespace TarkovVR.Patches.Visuals
{
    [HarmonyPatch]
    internal class Rendering
    {
        private static Dictionary<string, Queue<RenderTexture>> _renderTargetPool = new Dictionary<string, Queue<RenderTexture>>();
        public static Material _fxaaMat;

        // Vanilla returns the screen resolution setting from these, which makes the game very blurry in the headset
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAAImpl), "GetOutputHeight")]
        private static bool ReturnVROutputHeight(SSAAImpl __instance, ref int __result)
        {
            __result = XRSettings.eyeTextureHeight;
            return false;
        }
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAAImpl), "GetOutputWidth")]
        private static bool ReturnVROutputWidth(SSAAImpl __instance, ref int __result)
        {
            __result = XRSettings.eyeTextureWidth;
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAA), "GetOutputHeight")]
        private static bool SSAAVROutputHeight(SSAAImpl __instance, ref int __result)
        {
            __result = XRSettings.eyeTextureHeight;
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAA), "GetOutputWidth")]
        private static bool SSAAVROutputWidth(SSAAImpl __instance, ref int __result)
        {
            __result = XRSettings.eyeTextureWidth;
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAAImpl), "ApplySwitch")]
        private static bool SSAAVROutputWidth(SSAAImpl __instance)
        {
            __instance._cmdBufAfterForwardAlpha.Clear();
            __instance._cmdBufAfterForwardOpaque.Clear();
            __instance._currentCamera.GetCommandBuffers(CameraEvent.AfterDepthNormalsTexture);
            if (__instance._currentRT != null)
            {
                __instance._currentCamera.targetTexture = null;
                __instance._currentRT.Release();
                UnityEngine.Object.DestroyImmediate(__instance._currentRT);
                __instance._currentRT = null;
            }
            if (__instance._currentSSRatio == 1f)
            {
                __instance._currentCamera.targetTexture = null;
                __instance.CurrentState = SSState.NOSCALE;
            }
            else
            {
                if (__instance._currentSSRatio < 1f)
                {
                    __instance.CurrentState = SSState.UPSCALE;
                }
                if (__instance._dlssWrapper != null)
                {
                    __instance._dlssWrapper.Quality = __instance._DLSSCurrentQuality;
                }
            }
            return false;
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------

        [HarmonyPostfix]
        [HarmonyPatch(typeof(SSAA), "Awake")]
        private static void DisableSSAA(SSAA __instance)
        {
            __instance.FlippedV = true;
        }

        // The game camera's last step (SSAAImpl.OnRenderImage) draws its image as a full-screen quad directly in clip space,
        // Y-flipped while FlippedV is set. Its destination is the eye image every frame, and a headset camera drawing into the
        // eye image after it (uiCam) flips the image once more. So when drawing into the eye image, flip only if another headset
        // camera draws after it this frame (UiCameraGate can skip uiCam). When drawing into its own texture, always flip.
        private static readonly List<XRDisplaySubsystem> xrDisplays = new List<XRDisplaySubsystem>();
        private static Camera[] cameraList = new Camera[16];

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAAImpl), "OnRenderImage")]
        private static void FlipForDestination(SSAAImpl __instance, RenderTexture destination)
        {
            Camera camera = __instance._currentCamera;
            bool intoEyeImage = destination == null || IsEyeImage(destination);
            Camera drawnOverBy = intoEyeImage && camera != null ? LaterEyeCamera(camera) : null;
            __instance.FlippedV = !intoEyeImage || drawnOverBy != null;
        }

        // Right after the game camera's image is finished: alternate eyes keep it and draw the skipped eye (AlternateEyes), then the
        // desktop window is drawn when nothing draws over it (DesktopMirror)
        [HarmonyPostfix]
        [HarmonyPatch(typeof(SSAAImpl), "OnRenderImage")]
        private static void DesktopWindowAfterFinalImage(SSAAImpl __instance, RenderTexture destination)
        {
            TarkovVR.Source.Graphics.AlternateEyes.AfterFinalImage(__instance._currentCamera, destination, __instance.FlippedV);
            TarkovVR.Source.Graphics.DesktopMirror.AfterFinalImage(__instance._currentCamera, destination);
        }

        // The game camera's upscale (DLSS / FSR / FSR2 / FSR3, and FSR4 Bridge inside TryRenderFSR3): alternate eyes hand the upscaler
        // motion vectors that span the eye's last drawing for its duration (AlternateEyes.BeforeUpscale)
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAAImpl), nameof(SSAAImpl.RenderImage), new Type[] { typeof(RenderTexture), typeof(RenderTexture), typeof(bool), typeof(CommandBuffer) })]
        private static void AlternateEyesBeforeUpscale(SSAAImpl __instance)
        {
            TarkovVR.Source.Graphics.AlternateEyes.BeforeUpscale(__instance._currentCamera);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(SSAAImpl), nameof(SSAAImpl.RenderImage), new Type[] { typeof(RenderTexture), typeof(RenderTexture), typeof(bool), typeof(CommandBuffer) })]
        private static void AlternateEyesAfterUpscale()
        {
            TarkovVR.Source.Graphics.AlternateEyes.AfterUpscale();
        }

        // True when another headset camera (uiCam) draws into the eye images after this one this frame: the eye image then holds the
        // picture upside down until that camera turns it back
        internal static bool EyeImageDrawnOver(Camera camera)
        {
            return camera != null && LaterEyeCamera(camera) != null;
        }

        // Finds an enabled headset camera that draws into the eye images after this one (higher depth, no target texture), i.e. uiCam
        private static Camera LaterEyeCamera(Camera current)
        {
            int count = Camera.allCamerasCount;
            if (cameraList.Length < count)
                cameraList = new Camera[count * 2];
            count = Camera.GetAllCameras(cameraList);
            Camera found = null;
            for (int index = 0; index < count; index++)
            {
                Camera camera = cameraList[index];
                if (found == null && camera != null && camera != current && camera.depth > current.depth && camera.targetTexture == null
                    && camera.stereoTargetEye != StereoTargetEyeMask.None && camera.stereoEnabled)
                    found = camera;
                cameraList[index] = null;
            }
            return found;
        }

        private static bool IsEyeImage(RenderTexture texture)
        {
#pragma warning disable CS0618 // GetInstances is obsolete in Unity 2022 but still works
            SubsystemManager.GetInstances(xrDisplays);
#pragma warning restore CS0618
            foreach (XRDisplaySubsystem display in xrDisplays)
            {
                if (!display.running)
                    continue;
                int passes = display.GetRenderPassCount();
                for (int pass = 0; pass < passes; pass++)
                {
                    if (display.GetRenderTextureForRenderPass(pass) == texture)
                        return true;
                }
            }
            return texture.name != null && texture.name.StartsWith("XR Texture");
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        private static int scaledWidth;
        private static int scaledHeight;
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAAPropagator), "OnRenderImage")]
        private static bool ProcessImageRendering(SSAAPropagator __instance, RenderTexture source, RenderTexture destination)
        {

            if (__instance._postProcessLayer != null)
            {
                Graphics.Blit(source, destination);
                return false;
            }

            int nativeWidth = XRSettings.eyeTextureWidth;
            int nativeHeight = XRSettings.eyeTextureHeight;
            
            float resolutionScale = VRGlobals.upscalingMultiplier;
            if (resolutionScale > 1.0f)
            {
                scaledWidth = (int)(nativeWidth * resolutionScale);
                scaledHeight = (int)(nativeHeight * resolutionScale);
            } 
            else
            {
                scaledWidth = nativeWidth;
                scaledHeight = nativeHeight;
            }

            // Unity's own occlusion culling stays off: it culls from one point, so objects flash in and out in one eye
            VRGlobals.VRCam.useOcclusionCulling = false;
            // Re-applied every frame: the camera is reconfigured across raids, so a one-time set silently reverts.
            // The array is cached, so no per-frame GC.
            ApplyCullDistances(VRGlobals.VRCam);

            ResetRenderingState(__instance);
            InitializeOptimizedHDRRenderTargets(__instance, scaledWidth, scaledHeight);
            InitializeOptimizedLDRRenderTargets(__instance, scaledWidth, scaledHeight);

            __instance.m_ssaa.RenderImage(source, __instance._resampledColorTargetHDR[0], true, null);

            if (__instance._cmdBuf == null)
            {
                __instance._cmdBuf = new CommandBuffer { name = "SSAAPropagator" };
            }

            __instance._cmdBuf.Clear();

            if (!__instance._thermalVisionIsOn && HasOpticalRenderers(__instance))
            {
                InitializeOptimizedDepthRenderTarget(__instance, scaledWidth, scaledHeight);
                RenderOpticalEffects(__instance);
            }

            ApplyVisionEffects(__instance);
            Graphics.ExecuteCommandBuffer(__instance._cmdBuf);            
            return false;
        }

        private static void ResetRenderingState(SSAAPropagator __instance)
        {
            __instance._currentDestinationHDR = 0;
            __instance._currentDestinationLDR = 0;
            __instance._HDRSourceDestination = true;
        }

        private static void InitializeOptimizedHDRRenderTargets(SSAAPropagator __instance, int width, int height)
        {
            var format = RenderTextureFormat.ARGBHalf;

            bool needsUpdate = __instance._resampledColorTargetHDR[0] == null ||
                              __instance._resampledColorTargetHDR[0].width != width ||
                              __instance._resampledColorTargetHDR[0].height != height ||
                              __instance._resampledColorTargetHDR[0].format != format;

            if (!needsUpdate) return;

            for (int i = 0; i < 2; i++)
            {
                if (__instance._resampledColorTargetHDR[i] != null)
                {
                    ReturnToPool(__instance._resampledColorTargetHDR[i]);
                    __instance._resampledColorTargetHDR[i] = null;
                }
            }

            for (int i = 0; i < 2; i++)
            {
                __instance._resampledColorTargetHDR[i] = GetFromPoolOrCreate(
                    width, height, 0, format, $"SSAAPropagator{i}HDR",
                    renderTexture => {
                        renderTexture.enableRandomWrite = true;
                        renderTexture.filterMode = VRGlobals.upscalingMultiplier > 1.0f ? FilterMode.Point : FilterMode.Bilinear;
                        renderTexture.wrapMode = TextureWrapMode.Clamp;
                        renderTexture.useMipMap = false;
                        renderTexture.autoGenerateMips = false;
                        renderTexture.anisoLevel = 0;
                    }
                );
            }
        }

        private static void InitializeOptimizedLDRRenderTargets(SSAAPropagator __instance, int width, int height)
        {
            bool needsUpdate = __instance._resampledColorTargetLDR[0] == null ||
                              __instance._resampledColorTargetLDR[0].width != width ||
                              __instance._resampledColorTargetLDR[0].height != height;

            if (!needsUpdate) return;

            for (int i = 0; i < 3; i++)
            {
                if (__instance._resampledColorTargetLDR[i] != null)
                {
                    ReturnToPool(__instance._resampledColorTargetLDR[i]);
                    __instance._resampledColorTargetLDR[i] = null;
                }
            }

            var format = RenderTextureFormat.ARGB32;

            __instance._resampledColorTargetLDR[0] = GetFromPoolOrCreate(
                width, height, 0, format, "SSAAPropagator0LDR",
                renderTexture => renderTexture.filterMode = FilterMode.Bilinear
            );

            __instance._resampledColorTargetLDR[1] = GetFromPoolOrCreate(
                width, height, 0, format, "SSAAPropagator1LDR",
                renderTexture => renderTexture.filterMode = FilterMode.Bilinear
            );

            __instance._resampledColorTargetLDR[2] = GetFromPoolOrCreate(
                width, height, 0, RenderTextureFormat.R8, "Stub",
                renderTexture => renderTexture.filterMode = FilterMode.Point
            );
        }

        private static bool HasOpticalRenderers(SSAAPropagator __instance)
        {
            return __instance._opticLensRenderer != null || __instance._collimatorRenderer != null;
        }

        private static void InitializeOptimizedDepthRenderTarget(SSAAPropagator __instance, int width, int height)
        {
            bool needsUpdate = __instance._resampledDepthTarget == null ||
                              __instance._resampledDepthTarget.width != width ||
                              __instance._resampledDepthTarget.height != height;

            if (!needsUpdate) return;

            if (__instance._resampledDepthTarget != null)
            {
                ReturnToPool(__instance._resampledDepthTarget);
                __instance._resampledDepthTarget = null;
            }

            __instance._resampledDepthTarget = GetFromPoolOrCreate(
                width, height, 24, RenderTextureFormat.Depth, "SSAAPropagatorDepth",
                renderTexture => renderTexture.filterMode = FilterMode.Point
            );
        }

        private static RenderTexture GetFromPoolOrCreate(int width, int height, int depth, RenderTextureFormat format, string name, System.Action<RenderTexture> configure = null)
        {
            string key = $"{width}x{height}_{depth}_{format}";

            if (_renderTargetPool.TryGetValue(key, out var pool) && pool.Count > 0)
            {
                var renderTexture = pool.Dequeue();
                if (renderTexture != null && renderTexture.IsCreated())
                {
                    renderTexture.name = name;
                    return renderTexture;
                }
            }
            var newRT = new RenderTexture(width, height, depth, format)
            {
                name = name,
                filterMode = VRGlobals.upscalingMultiplier > 1.0f ? FilterMode.Point : FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false,
                anisoLevel = 0
            };

            configure?.Invoke(newRT);
            newRT.Create();
            return newRT;
        }
        private static void ReturnToPool(RenderTexture rt)
        {
            if (rt == null) return;

            rt.Release();
            RuntimeUtilities.SafeDestroy(rt);
        }
        public static void ClearRenderTargetPool()
        {
            foreach (var pool in _renderTargetPool.Values)
            {
                while (pool.Count > 0)
                {
                    var renderTexture = pool.Dequeue();
                    if (renderTexture != null)
                    {
                        renderTexture.Release();
                        RuntimeUtilities.SafeDestroy(renderTexture);
                    }
                }
            }
            _renderTargetPool.Clear();
        }

        private static void RenderOpticalEffects(SSAAPropagator __instance)
        {
            var commandBuffer = __instance._cmdBuf;
            commandBuffer.BeginSample("OutputOptic");

            commandBuffer.EnableShaderKeyword(SSAAPropagator.KWRD_TAA);
            commandBuffer.EnableShaderKeyword(SSAAPropagator.KWRD_NON_JITTERED);

            commandBuffer.SetGlobalMatrix(
                SSAAPropagator.ID_NONJITTEREDPROJ,
                GL.GetGPUProjectionMatrix(__instance._camera.nonJitteredProjectionMatrix, true)
            );

            commandBuffer.SetRenderTarget(__instance._resampledColorTargetHDR[0], __instance._resampledDepthTarget);
            commandBuffer.ClearRenderTarget(true, false, Color.black);

            if (__instance._opticLensRenderer == null && __instance._collimatorRenderer != null)
            {
                commandBuffer.DrawRenderer(__instance._collimatorRenderer, __instance._collimatorMaterial);
            }

            if (__instance._opticLensRenderer != null)
            {
                DrawLens(__instance, __instance._resampledColorTargetHDR[0]);
                DrawSkippedEyeLens(__instance);
            }

            commandBuffer.DisableShaderKeyword(SSAAPropagator.KWRD_NON_JITTERED);
            commandBuffer.DisableShaderKeyword(SSAAPropagator.KWRD_TAA);
            commandBuffer.EndSample("OutputOptic");
        }

        // The lens, behind whatever of the sight and the gun is in front of it
        private static void DrawLens(SSAAPropagator __instance, RenderTexture target)
        {
            RenderSightComponents(__instance);
            __instance._cmdBuf.SetRenderTarget(target, __instance._resampledDepthTarget);
            __instance._cmdBuf.DrawRenderer(__instance._opticLensRenderer, __instance._opticLensMaterial);
        }

        // Alternate eyes: the lens as the eye left out of this frame sees it, into a texture of its own (ScopeLensReplay)
        private static void DrawSkippedEyeLens(SSAAPropagator __instance)
        {
            if (!TarkovVR.Source.Graphics.AlternateEyes.SkippedEyeLensView(__instance._camera, out Matrix4x4 skippedView, out Matrix4x4 skippedProjection,
                    out Matrix4x4 drawnView, out Matrix4x4 drawnProjection))
                return;
            RenderTexture lens = TarkovVR.Source.Graphics.ScopeLensReplay.Begin(__instance);
            if (lens == null)
                return;
            CommandBuffer commandBuffer = __instance._cmdBuf;
            commandBuffer.SetRenderTarget(lens, __instance._resampledDepthTarget);
            commandBuffer.ClearRenderTarget(true, true, Color.clear);
            TarkovVR.Source.Graphics.ScopeLensReplay.SetView(commandBuffer, skippedView, skippedProjection);
            DrawLens(__instance, lens);
            TarkovVR.Source.Graphics.ScopeLensReplay.SetView(commandBuffer, drawnView, drawnProjection);
        }

        private static void RenderSightComponents(SSAAPropagator __instance)
        {
            if (__instance._sightNonLensRenderers == null || __instance._sightNonLensRenderers.Length == 0) return;

            var commandBuffer = __instance._cmdBuf;
            commandBuffer.BeginSample("DEPTH_PREPASS");
            commandBuffer.SetRenderTarget(__instance._resampledColorTargetLDR[2], __instance._resampledDepthTarget);

            var validSightRenderers = new List<(Renderer renderer, Material material)>(__instance._sightNonLensRenderers.Length);
            var validWeaponRenderers = new List<(Renderer renderer, Material material)>(__instance._otherWeaponRenderers.Length);

            for (int i = 0; i < __instance._sightNonLensRenderers.Length; i++)
            {
                if (IsRendererValid(__instance._sightNonLensRenderers[i], __instance._sightNonLensRenderersMaterials[i]))
                {
                    validSightRenderers.Add((__instance._sightNonLensRenderers[i], __instance._sightNonLensRenderersMaterials[i]));
                }
            }

            for (int i = 0; i < __instance._otherWeaponRenderers.Length; i++)
            {
                if (IsRendererValid(__instance._otherWeaponRenderers[i], __instance._otherWeaponRenderersMaterials[i]))
                {
                    validWeaponRenderers.Add((__instance._otherWeaponRenderers[i], __instance._otherWeaponRenderersMaterials[i]));
                }
            }

            if (validSightRenderers.Count > 0)
            {
                commandBuffer.BeginSample("SIGHT_DEPTH");
                foreach (var (renderer, material) in validSightRenderers)
                {
                    commandBuffer.DrawRenderer(renderer, material);
                }
                commandBuffer.EndSample("SIGHT_DEPTH");
            }

            if (validWeaponRenderers.Count > 0)
            {
                commandBuffer.BeginSample("WEAPON_DEPTH");
                foreach (var (renderer, material) in validWeaponRenderers)
                {
                    commandBuffer.DrawRenderer(renderer, material);
                }
                commandBuffer.EndSample("WEAPON_DEPTH");
            }

            commandBuffer.EndSample("DEPTH_PREPASS");
        }

        private static bool IsRendererValid(Renderer renderer, Material material)
        {
            return renderer != null && material != null && renderer.gameObject.activeSelf;
        }

        private static void ApplyVisionEffects(SSAAPropagator __instance)
        {
            if (__instance._nightVisionMaterial)
            {
                __instance._cmdBuf.EnableShaderKeyword(SSAAPropagator.KWRD_NIGHTVISION_NOISE);
                __instance._cmdBuf.Blit(
                    __instance._resampledColorTargetHDR[0],
                    __instance._resampledColorTargetHDR[1],
                    __instance._nightVisionMaterial
                );
                TarkovVR.Source.Graphics.ScopeLensReplay.NightVision(__instance._cmdBuf, __instance);
                __instance._cmdBuf.DisableShaderKeyword(SSAAPropagator.KWRD_NIGHTVISION_NOISE);
                __instance._currentDestinationHDR = 1;
            }
            else if (__instance._thermalVisionIsOn && __instance._thermalVisionMaterial != null)
            {
                __instance._cmdBuf.Blit(
                    __instance._resampledColorTargetHDR[0],
                    __instance._resampledColorTargetHDR[1],
                    __instance._thermalVisionMaterial,
                    1
                );
                __instance._currentDestinationHDR = 1;
            }
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        public static void LoadFXAAShader()
        {
            if (_fxaaMat != null) return;

            try
            {
                string bundlePath = Path.Combine(BepInEx.Paths.PluginPath, "sptvr", "Assets", "fxaa");
                AssetBundle fxaaBundle = AssetBundle.LoadFromFile(bundlePath);
                if (fxaaBundle == null)
                {
                    Plugin.MyLog.LogError("Failed to load FXAA AssetBundle.");
                    return;
                }

                _fxaaMat = fxaaBundle.LoadAsset<Material>("fxaaMat");

                if (_fxaaMat == null)
                {
                    Plugin.MyLog.LogError("FXAA Material not found in bundle.");
                    return;
                }

                Plugin.MyLog.LogInfo("FXAA Material loaded successfully.");

                fxaaBundle.Unload(false); // Shader remains in memory
            }
            catch (Exception exception)
            {
                Plugin.MyLog.LogError($"Error loading FXAA shader: {exception.Message}");
            }
        }

        private static void ApplyFXAA(RenderTexture source, RenderTexture destination)
        {
            LoadFXAAShader();
            if (_fxaaMat == null)
            {
                Graphics.Blit(source, destination);
                return;
            }

            int width = destination != null ? destination.width : Screen.width;
            int height = destination != null ? destination.height : Screen.height;

            if (VRGlobals.VRCam != null)
            {
                width = VRGlobals.VRCam.pixelWidth;
                height = VRGlobals.VRCam.pixelHeight;
            }
            Graphics.Blit(source, destination, _fxaaMat);
        }       

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAAImpl), "RenderImage", new Type[] { typeof(RenderTexture), typeof(RenderTexture), typeof(bool), typeof(CommandBuffer) })]
        private static bool FixSSAAImplRenderImage(SSAAImpl __instance, RenderTexture source, RenderTexture destination, bool flipV, CommandBuffer externalCommandBuffer)
        {
            if (source == null || destination == null)
            {
                Graphics.Blit(source, destination);
                return false;
            }

            if (__instance.CurrentState == SSState.UPSCALE)
            {
                bool flag = __instance.EnableDLSS && !__instance._failedToInitializeDLSS && !__instance.NeedToApplySwitch();
                bool flag2 = __instance.EnableFSR && !__instance._failedToInitializeFSR && !flag && !__instance.NeedToApplySwitch();
                bool flag3 = __instance.EnableFSR2 && !__instance._failedToInitializeFSR2 && !flag && !__instance.NeedToApplySwitch();
                bool flag4 = __instance.EnableFSR3 && !__instance._failedToInitializeFSR3 && !flag && !__instance.NeedToApplySwitch();
                if ((flag && __instance.TryRenderDLSS(source, destination, externalCommandBuffer)) || (flag2 && __instance.TryRenderFSR(source, destination, externalCommandBuffer)) || (flag3 && __instance.TryRenderFSR2(source, destination, externalCommandBuffer)) || (flag4 && __instance.TryRenderFSR3(source, destination, externalCommandBuffer)))
                {
                    return false;
                }
            }

            EAntialiasingMode currentAA = Singleton<SettingsManager>.Instance.Graphics.Settings.AntiAliasing;

            if (currentAA == EAntialiasingMode.FXAA && __instance.CurrentState != SSState.UPSCALE)
                ApplyFXAA(source, destination);
            else
                Graphics.Blit(source, destination);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SSAA), "LateUpdate")]
        private static bool SampleCountSet(SSAA __instance)
        {
            TemporalAntialiasing.JitterSamplesGeneratorRepeatCount = __instance.UnityTAAJitterSamplesRepeatCount;
            if (__instance._impl != null && (__instance._impl.EnableDLSS || __instance._impl.EnableFSR2 || __instance._impl.EnableFSR3))
            {
                // This scale comes from SteamVR's resolution slider (OpenXRLiveResolution), not from supersampling
                if (Mathf.Approximately(XRSettings.eyeTextureResolutionScale, TarkovVR.Source.XR.OpenXRLiveResolution.AppliedScale))
                    TemporalAntialiasing.k_SampleCount = 16;
                else
                    TemporalAntialiasing.k_SampleCount = (int)((double)__instance.BasePhaseSamplesCount * (1.0 / (double)(__instance._currentSSRatio * __instance._currentSSRatio)) + 0.5);
            }
            else
            {
                TemporalAntialiasing.k_SampleCount = 8;
            }
            RuntimeUtilities.UseProj = __instance.UseProjectionMatrix;
            return false;

        }

        //---------------------------------------------------------------------------------------------------------------------------------------------------------------
        // PER-LAYER CULL DISTANCES (CPU win)
        // -----------------------------------------------------------------------------------------
        // Per-layer distance culling on the VR camera. In MultiPass everything is culled and submitted once per eye, so
        // dropping renderers saves CPU twice. 0 = no extra cull (the camera's far clip).
        // Structural layers (Default world geometry, Terrain, Water, Player, PlayerRenderers, Sky, LevelBorder) stay at 0 so
        // buildings, terrain and other players never pop in and out; the savings come from the numerous clutter layers.
        // cullDistanceMultiplier follows the VR menu's "Clutter Draw Distance" slider (Graphics); a change rebuilds the table
        // and re-applies it the next frame. Log tag: "[CullDist]".
        public static float cullDistanceMultiplier = 1f;   // scales the whole table; <1 = more aggressive (set from the slider)

        private static float[] _cullDistances;             // cached scaled array (rebuilt on multiplier change)
        private static float _builtMultiplier = float.NaN;
        private static bool _cullApplied = false;

        // Base per-layer cull radius in meters at multiplier 1.0. 0 = no extra cull (far clip).
        // Layer names match Tarkov's layer indices.
        private static float[] CullDistanceBase()
        {
            float[] d = new float[32];
            //  d[0]  Default            -> 0 (world geometry/buildings; keep, would pop)
            //  d[4]  Water              -> 0 (keep; culling reflective water looks bad)
            //  d[8]  Player             -> 0 (never cull players)
            //  d[11] Terrain            -> 0 (keep)
            //  d[17] PlayerRenderers    -> 0 (never cull player meshes)
            //  d[28] Sky / d[29] Border -> 0 (keep)
            d[15] = 120f;  // Loot
            d[20] = 30f;   // Shells (ejected casings)
            d[22] = 150f;  // Interactive
            d[23] = 100f;  // Deadbody / ragdolls
            d[24] = 30f;   // RainDrops
            d[26] = 120f;  // Foliage (bushes/plants that are real renderers)
            d[31] = 60f;   // Grass (mostly GPU-Instancer-driven; harmless if it's a no-op)
            return d;
        }

        // Applies the cull-distance table to a camera. Called every frame: the array is cached and only rebuilt when the
        // multiplier changes.
        public static void ApplyCullDistances(Camera cam)
        {
            if (cam == null)
                return;

            // Driven by the VR menu's "Clutter Draw Distance" slider (Graphics); a change rebuilds the table below.
            cullDistanceMultiplier = TarkovVR.Source.Settings.VRSettings.GetCullDistance();

            if (_cullDistances == null || _builtMultiplier != cullDistanceMultiplier)
            {
                float m = Mathf.Max(0.1f, cullDistanceMultiplier);
                float[] baseT = CullDistanceBase();
                _cullDistances = new float[32];
                for (int i = 0; i < 32; i++)
                    _cullDistances[i] = baseT[i] > 0f ? baseT[i] * m : 0f;
                _builtMultiplier = cullDistanceMultiplier;
                _cullApplied = false; // force a re-apply + log with the new table
                Plugin.MyLog.LogInfo($"[CullDist] Built layer cull table (x{m:0.00}).");
            }

            cam.layerCullSpherical = true;   // distances are a radius from the headset, not planar depth
            cam.layerCullDistances = _cullDistances;
            if (!_cullApplied)
            {
                _cullApplied = true;
                Plugin.MyLog.LogInfo($"[CullDist] Applied to '{cam.name}' (spherical, x{_builtMultiplier:0.00}).");
            }
        }
    }
}
