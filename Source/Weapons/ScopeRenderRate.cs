using EFT.CameraControl;
using TarkovVR.Source.Settings;
using UnityEngine;

namespace TarkovVR.Source.Weapons
{
    // "Scope Updates" (VR menu, Graphics): switches the optic camera off on the frames it skips; OpticReticleDecoupler warps the last
    // picture into the lens on those. Decided at the very start of the frame: GPU-Instancer's optic manager issues the scope's grass and
    // trees in its Update only while the camera is enabled, so a rendered frame must have it on by then (and a skipped one saves that
    // culling too). Toggles the Camera component, not the GameObject: the game shows / hides the scope by the GameObject, and its baked
    // culling follows the GameObject as well.
    [DefaultExecutionOrder(-32000)]
    internal class ScopeRenderRate : MonoBehaviour
    {
        // 1 = every frame (the game), 2 = every second frame, 3 = every third
        public static int Rate => Mathf.Clamp(VRSettings.GetScopeUpdates(), 1, 3);
        public static bool SkipsFrames => Rate > 1;

        public bool SkippingThisFrame { get; private set; }

        private Camera opticCamera;
        private OpticReticleDecoupler decoupler;
        private int skippedSinceRender;
        private bool cameraOffByUs;

        private void OnEnable()
        {
            opticCamera = GetComponent<Camera>();
            // Aiming starts: the first frame renders.
            skippedSinceRender = int.MaxValue;
            SkippingThisFrame = false;
        }

        private void OnDisable()
        {
            SkippingThisFrame = false;
            SetCameraOn(true);
        }

        private void Update()
        {
            int rate = Rate;
            bool skip = rate > 1 && skippedSinceRender < rate - 1 && CanSkip();

            skippedSinceRender = skip ? skippedSinceRender + 1 : 0;
            SkippingThisFrame = skip;
            SetCameraOn(!skip);
        }

        private bool CanSkip()
        {
            if (decoupler == null)
                decoupler = GetComponent<OpticReticleDecoupler>();
            if (decoupler == null || !decoupler.enabled || !CameraManager.Exist)
                return false;

            OpticSight sight = CameraManager.Instance.OpticCameraManager?.CurrentOpticSight;
            if (sight == null || sight.ScopeData == null)
                return false;
            // Their effects animate per rendered frame (noise, the thermal's own frame drops).
            ScopeData data = sight.ScopeData;
            if (data.ThermalVisionData != null && data.ThermalVisionData.ThermalVision)
                return false;
            if (data.NightVisionData != null && data.NightVisionData.NightVision)
                return false;

            return decoupler.CanReproject(sight);
        }

        private void SetCameraOn(bool on)
        {
            if (opticCamera == null)
                return;
            if (!on)
            {
                opticCamera.enabled = false;
                cameraOffByUs = true;
            }
            else if (cameraOffByUs)
            {
                opticCamera.enabled = true;
                cameraOffByUs = false;
            }
        }
    }
}
