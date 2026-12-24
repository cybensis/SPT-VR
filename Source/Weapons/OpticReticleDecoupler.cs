using EFT.CameraControl;
using UnityEngine;
using UnityEngine.Rendering;

namespace TarkovVR.Source.Weapons
{
    // Gives the lens a texture of its own (_CamTex, 1024) instead of the optic camera's picture, so the reticle is drawn at full size over
    // a smaller picture (Scope Render Resolution), and a frame the optic camera skips (ScopeRenderRate) can still show a picture. The
    // optic camera keeps rendering into its own RenderTexture_0, only shrunk: pointing it at another texture breaks GPU-Instancer grass
    // (frozen or blue: its motion-vector MRT is tied to the camera's own target).
    // A rendered frame: at AfterEverything (scene, grass and post FX composited) the picture is copied into the lens texture and the
    // reticle drawn on top (the vanilla low-res draw is suppressed in WeaponPatches). A skipped frame (LateUpdate, after
    // OpticComponentUpdater has placed the camera): the last picture warped to the camera's current pose by its depth (ScopeWarpShader:
    // the gun the scope sits on keeps its spot; things that move by themselves move on, ScopeMotion), then the reticle.
    [DefaultExecutionOrder(32000)]
    internal class OpticReticleDecoupler : MonoBehaviour
    {
        public const int LENS_RESOLUTION = 1024;   // the game's scope size: the reticle is drawn at least at this

        private const CameraEvent CAPTURE_EVENT = CameraEvent.AfterEverything;   // OnPostRender misses the scope's fog; OnRenderImage breaks the grass
        // After the lights: the depth texture exists then (deferred lighting reads it), the image effects haven't run.
        private const CameraEvent DEPTH_EVENT = CameraEvent.AfterLighting;
        // The gun the scope sits on (barrel, sights, suppressor) moves with the scope and reaches to its muzzle: nearer than the
        // muzzle's depth plus this margin (m) in the scope's picture counts as gun, beyond it as world. No firearm = the fallback.
        private const float GUN_MARGIN = 0.1f;
        private const float FALLBACK_GUN_DISTANCE = 2f;
        private static readonly int CamTexId = Shader.PropertyToID("_CamTex");
        private static readonly int ScaleId = Shader.PropertyToID("_Scale");
        private static readonly int NonJitteredProjectionId = Shader.PropertyToID("_NonJitteredProj");
        private static readonly int WarpPictureId = Shader.PropertyToID("_ScopeSixPicture");
        private static readonly int WarpDepthId = Shader.PropertyToID("_ScopeSixDepth");
        private static readonly int WarpCurrentToRenderedId = Shader.PropertyToID("_ScopeSixCurrentToRendered");
        private static readonly int WarpRenderedToCurrentId = Shader.PropertyToID("_ScopeSixRenderedToCurrent");
        private static readonly int WarpMoveId = Shader.PropertyToID("_ScopeSixMove");
        private static readonly int WarpTanId = Shader.PropertyToID("_ScopeSixTan");
        private static readonly int WarpTexelId = Shader.PropertyToID("_ScopeSixTexel");
        private static readonly int WarpPictureTexelId = Shader.PropertyToID("_ScopeSixPictureTexel");
        private static readonly int WarpGunId = Shader.PropertyToID("_ScopeSixGun");

        private Camera opticCamera;
        private OpticCameraManager opticManager;
        private ScopeRenderRate renderRate;
        private CommandBuffer captureBuffer;
        private CommandBuffer warpBuffer;
        private CommandBuffer depthBuffer;
        private CommandBuffer motionBuffer;
        private readonly ScopeMotion motion = new ScopeMotion();
        private RenderTexture lensTexture;
        private RenderTexture depthTexture;   // the last render's linear depth + texels to the gun, at the picture's size

        // The camera's pose and scope at its last render: what the picture in its texture shows.
        private bool hasRenderedPicture;
        private Quaternion renderedRotation;
        private Vector3 renderedPosition;
        private bool hasRenderedDepth;
        private float renderedFieldOfView;
        private float renderedAspect;
        private OpticSight renderedSight;

        // After every OpticCameraManager.SetResolution: (re)make the lens texture and point the lens at it.
        public void Attach(OpticCameraManager manager)
        {
            opticManager = manager;
            opticCamera = manager.Camera;

            RenderTexture scopePicture = manager._renderTexture;
            scopePicture.wrapMode = TextureWrapMode.Clamp;

            int lensSize = Mathf.Max(LENS_RESOLUTION, scopePicture.width);
            RenderTextureFormat format = opticCamera.allowHDR ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.ARGB32;
            if (lensTexture == null || lensTexture.format != format || lensTexture.width != lensSize)
            {
                ReleaseLensTexture();
                lensTexture = new RenderTexture(lensSize, lensSize, 24, format) { name = "OpticLensFullRes" };
                lensTexture.Create();
            }

            if (depthTexture == null || depthTexture.width != scopePicture.width || depthTexture.height != scopePicture.height)
            {
                ReleaseDepthTexture();
                depthTexture = new RenderTexture(scopePicture.width, scopePicture.height, 0, RenderTextureFormat.RGFloat)
                {
                    name = "OpticLensDepth",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                };
                depthTexture.Create();
            }

            motion.Prepare(scopePicture.width, scopePicture.height);

            Shader.SetGlobalTexture(CamTexId, lensTexture);
            ForgetRenderedPicture();
            AddBuffers();
        }

        // A skipped frame needs a picture and depth of this scope to warp.
        public bool CanReproject(OpticSight currentSight)
        {
            return hasRenderedPicture && hasRenderedDepth && currentSight != null && currentSight == renderedSight
                && lensTexture != null && opticManager != null && opticManager._renderTexture != null && ScopeWarpShader.Material != null;
        }

        public void ForgetRenderedPicture()
        {
            hasRenderedPicture = false;
            hasRenderedDepth = false;
            renderedSight = null;
            motion.Forget();
        }

        private void OnEnable()
        {
            ForgetRenderedPicture();
            AddBuffers();
        }

        private void OnDisable()
        {
            RemoveBuffers();
        }

        private void RemoveBuffers()
        {
            if (opticCamera == null)
                return;
            if (captureBuffer != null)
                opticCamera.RemoveCommandBuffer(CAPTURE_EVENT, captureBuffer);
            if (depthBuffer != null)
                opticCamera.RemoveCommandBuffer(DEPTH_EVENT, depthBuffer);
            if (motionBuffer != null)
                opticCamera.RemoveCommandBuffer(ScopeMotion.MOTION_EVENT, motionBuffer);
        }

        private void AddBuffers()
        {
            if (opticCamera == null)
                opticCamera = GetComponent<Camera>();
            if (opticCamera == null)
                return;
            if (captureBuffer == null)
                captureBuffer = new CommandBuffer { name = "OpticReticleDecouple" };
            opticCamera.RemoveCommandBuffer(CAPTURE_EVENT, captureBuffer);
            opticCamera.AddCommandBuffer(CAPTURE_EVENT, captureBuffer);
            if (depthBuffer == null)
                depthBuffer = new CommandBuffer { name = "OpticLensDepth" };
            opticCamera.RemoveCommandBuffer(DEPTH_EVENT, depthBuffer);
            opticCamera.AddCommandBuffer(DEPTH_EVENT, depthBuffer);
            if (motionBuffer == null)
                motionBuffer = new CommandBuffer { name = "OpticLensMotion" };
            AddFirst(opticCamera, ScopeMotion.MOTION_EVENT, motionBuffer);
        }

        // Ahead of the buffers already at the event: PPv2's (its TAA) reads the vectors this one rewrites. The game's PPv2 keeps its
        // buffers on the camera between aims, while this one is taken off and put back with each.
        private static void AddFirst(Camera camera, CameraEvent cameraEvent, CommandBuffer buffer)
        {
            camera.RemoveCommandBuffer(cameraEvent, buffer);
            CommandBuffer[] others = camera.GetCommandBuffers(cameraEvent);
            camera.RemoveCommandBuffers(cameraEvent);
            camera.AddCommandBuffer(cameraEvent, buffer);
            foreach (CommandBuffer other in others)
                camera.AddCommandBuffer(cameraEvent, other);
        }

        private void OnPreCull()
        {
            if (opticCamera != null)
                motion.BeforeRender(opticCamera);
        }

        // Rebuilt every rendered frame: the matrices and the reticle follow the current scope.
        private void OnPreRender()
        {
            if (captureBuffer == null || lensTexture == null || opticCamera == null)
                return;

            // The render before, for the motion vectors (ScopeMotion).
            OpticSight currentSight = opticManager != null ? opticManager.CurrentOpticSight : null;
            bool hasPrevious = hasRenderedPicture && currentSight != null && currentSight == renderedSight;
            var previous = new ScopePose(renderedRotation, renderedPosition, renderedFieldOfView, renderedAspect);

            renderedRotation = opticCamera.transform.rotation;
            renderedPosition = opticCamera.transform.position;
            renderedFieldOfView = opticCamera.fieldOfView;
            renderedAspect = opticCamera.aspect;
            renderedSight = currentSight;
            hasRenderedPicture = renderedSight != null;

            // The depth only matters to frames the scope skips.
            Material warp = ScopeRenderRate.SkipsFrames ? ScopeWarpShader.Material : null;
            if (depthBuffer != null)
            {
                depthBuffer.Clear();
                hasRenderedDepth = warp != null && depthTexture != null && hasRenderedPicture;
                if (hasRenderedDepth)
                {
                    SetPictureConstants(warp);
                    depthBuffer.Blit(BuiltinRenderTextureType.CameraTarget, depthTexture, warp, ScopeWarpShader.PASS_DEPTH);
                    // The camera goes on drawing into its own target after this event.
                    depthBuffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                }
            }

            if (motionBuffer != null)
            {
                motionBuffer.Clear();
                if (hasRenderedDepth)
                {
                    var rendered = new ScopePose(renderedRotation, renderedPosition, renderedFieldOfView, renderedAspect);
                    motion.Record(motionBuffer, warp, opticCamera, rendered, previous, hasPrevious);
                }
                else
                    motion.Forget();
            }

            // The camera's target (its own texture) holds the finished picture here.
            captureBuffer.Clear();
            captureBuffer.Blit(BuiltinRenderTextureType.CameraTarget, lensTexture);
            captureBuffer.SetRenderTarget(lensTexture);
            AppendReticle(captureBuffer);
        }

        private void OnPostRender()
        {
            motion.AfterRender();
        }

        private void LateUpdate()
        {
            if (opticCamera != null)
                motion.NoteFrameView(opticCamera);
            if (renderRate == null)
                renderRate = GetComponent<ScopeRenderRate>();
            if (renderRate != null && renderRate.SkippingThisFrame)
                DrawWarpedPicture();
        }

        // The last picture moved point by point by its depth to the camera's current pose.
        private void DrawWarpedPicture()
        {
            RenderTexture picture = opticManager != null ? opticManager._renderTexture : null;
            Material warp = ScopeWarpShader.Material;
            if (!hasRenderedPicture || !hasRenderedDepth || picture == null || lensTexture == null || opticCamera == null || warp == null)
                return;

            Transform cameraTransform = opticCamera.transform;
            Quaternion currentRotation = cameraTransform.rotation;
            Quaternion renderedInverse = Quaternion.Inverse(renderedRotation);
            float renderedTanHalf = Mathf.Tan(renderedFieldOfView * 0.5f * Mathf.Deg2Rad);
            float currentTanHalf = Mathf.Tan(opticCamera.fieldOfView * 0.5f * Mathf.Deg2Rad);

            warp.SetTexture(WarpPictureId, picture);
            warp.SetVector(WarpPictureTexelId, new Vector4(1f / picture.width, 1f / picture.height, picture.width, picture.height));
            warp.SetMatrix(WarpCurrentToRenderedId, Matrix4x4.Rotate(renderedInverse * currentRotation));
            warp.SetMatrix(WarpRenderedToCurrentId, Matrix4x4.Rotate(Quaternion.Inverse(currentRotation) * renderedRotation));
            warp.SetVector(WarpMoveId, renderedInverse * (cameraTransform.position - renderedPosition));
            warp.SetVector(WarpTanId, new Vector4(renderedTanHalf * renderedAspect, renderedTanHalf, currentTanHalf * opticCamera.aspect, currentTanHalf));
            SetPictureConstants(warp);
            motion.SetWarp(warp);

            if (warpBuffer == null)
                warpBuffer = new CommandBuffer { name = "OpticLensWarped" };
            warpBuffer.Clear();
            warpBuffer.Blit(picture, lensTexture, warp, ScopeWarpShader.PASS_WARP);
            warpBuffer.SetRenderTarget(lensTexture);
            AppendReticle(warpBuffer);

            RenderTexture previousActive = RenderTexture.active;
            UnityEngine.Graphics.ExecuteCommandBuffer(warpBuffer);
            RenderTexture.active = previousActive;
        }

        // The picture's depth (its texel and size) and the gun's distance: every pass reads them.
        private void SetPictureConstants(Material warp)
        {
            warp.SetTexture(WarpDepthId, depthTexture);
            warp.SetVector(WarpTexelId, new Vector4(1f / depthTexture.width, 1f / depthTexture.height, depthTexture.width, depthTexture.height));
            warp.SetVector(WarpGunId, new Vector4(GunDistance(), 0f, 0f, 0f));
        }

        // The muzzle's depth in front of the scope camera plus GUN_MARGIN.
        private float GunDistance()
        {
            Transform muzzle = VRGlobals.firearmController != null ? VRGlobals.firearmController.CurrentFireport?.Original : null;
            if (muzzle == null || opticCamera == null)
                return FALLBACK_GUN_DISTANCE;
            Transform cameraTransform = opticCamera.transform;
            return Mathf.Max(0f, Vector3.Dot(muzzle.position - cameraTransform.position, cameraTransform.forward)) + GUN_MARGIN;
        }

        // The same draw OpticRetrice.OnPreCull makes, into the lens texture (the buffer's current target). The material and scale are
        // read from the current sight each frame, so scope swaps stay correct.
        private void AppendReticle(CommandBuffer buffer)
        {
            OpticRetrice retrice = opticManager != null ? opticManager.OpticRetrice : null;
            Renderer reticleRenderer = retrice != null ? retrice.Renderer : null;
            if (reticleRenderer == null || !reticleRenderer.gameObject.activeInHierarchy)
                return;

            OpticSight sight = opticManager.CurrentOpticSight;
            if (sight == null || sight.ScopeData == null || sight.ScopeData.Reticle == null)
                return;
            Material reticleMaterial = sight.ScopeData.Reticle.Material;
            if (reticleMaterial == null)
                return;
            float reticleScale = sight.ScopeData.Reticle.Scale * 0.1f;   // as OpticRetrice.UpdateTransform

            buffer.SetViewProjectionMatrices(opticCamera.worldToCameraMatrix, opticCamera.projectionMatrix);
            buffer.SetGlobalFloat(ScaleId, reticleScale);
            buffer.SetGlobalMatrix(NonJitteredProjectionId, GL.GetGPUProjectionMatrix(opticCamera.nonJitteredProjectionMatrix, true));
            buffer.DrawRenderer(reticleRenderer, reticleMaterial, 0, 0);
        }

        private void OnDestroy()
        {
            RemoveBuffers();
            captureBuffer?.Release();
            captureBuffer = null;
            depthBuffer?.Release();
            depthBuffer = null;
            motionBuffer?.Release();
            motionBuffer = null;
            motion.Release();
            warpBuffer?.Release();
            warpBuffer = null;
            ReleaseLensTexture();
            ReleaseDepthTexture();
        }

        private void ReleaseDepthTexture()
        {
            if (depthTexture == null)
                return;
            depthTexture.Release();
            Destroy(depthTexture);
            depthTexture = null;
        }

        private void ReleaseLensTexture()
        {
            if (lensTexture == null)
                return;
            lensTexture.Release();
            Destroy(lensTexture);
            lensTexture = null;
        }
    }
}
