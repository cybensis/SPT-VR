using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;
using TarkovVR.Source.Settings;

namespace TarkovVR.Source.Weapons
{
    // The scope camera's pose at a render.
    internal struct ScopePose
    {
        public Quaternion Rotation;
        public Vector3 Position;
        public float TanHalf;   // tan(half the vertical field of view)
        public float Aspect;

        public ScopePose(Quaternion rotation, Vector3 position, float fieldOfView, float aspect)
        {
            Rotation = rotation;
            Position = position;
            TanHalf = Mathf.Tan(fieldOfView * 0.5f * Mathf.Deg2Rad);
            Aspect = aspect;
        }
    }

    // "Predict Moving Things" (VR menu, Graphics): on a frame the scope skips, things that move by themselves (people, vehicles) move on by
    // their own motion instead of holding still until the next drawn frame. The scope camera draws motion vectors for
    // it; on each drawn frame the warp shader's pass 2 takes the scope's own part out of them (with the view-projections
    // Unity made them with, read just before the render) = how far each point moved by itself (depth texels), and the
    // warp moves points on by the share of that motion the frames since the render make up.
    // GPUI's grass motion is left out of the scope's vectors while this runs (_BlendGrassMv): GPUI makes the scope's
    // from matrices it reads in Update, before the scope camera is placed for the frame, so on grass they carry a frame
    // of the scope's turn on top of Unity's.
    // Pass 3 checks the vectors from the picture (mipped, read back 4 times a second, decided over two reads, logged):
    // - that the still world stands still with the scope's part taken out; until it does, moving things hold still;
    // - what a thing's own part spans: the frames since the scope's last render (a part only the scope draws - its
    //   close-up LOD - is moved / skinned only then) or one frame (drawn by the main view as well, every frame).
    // The scope's TAA (the game's PPv2 TAA, when the optic layer runs it) takes each pixel's history at the pixel less its motion vector,
    // and its history is the last drawn frame. Unity's vectors reach one frame back, so on a render after skipped frames
    // pass 4 rewrites them to reach the last drawn frame (the scope's move since then + each point's own motion over
    // those frames) before TAA reads them: this buffer runs first at its event (OpticReticleDecoupler), PPv2's after it.
    internal class ScopeMotion
    {
        public const CameraEvent MOTION_EVENT = CameraEvent.BeforeImageEffects;   // the vectors exist here; PPv2's TAA runs here too

        private const int MAX_FRAMES_BETWEEN_RENDERS = 4;   // longer = the scope stopped drawing: no motion from that render
        private const float CHECK_INTERVAL = 0.25f;         // s between self-check reads
        private const int CHECK_SIZE = 16;                  // the read mip is at most this many texels a side
        private const float CHECK_MIN_TURN = 2f;            // texels the scope turned between two renders to judge the vectors
        private const float MOVING_FEW = 0.5f;              // the vectors fit: the scope's part taken out leaves at most this share moving
        private const float MOVING_SOME = 0.2f;             // ... of the share moving with it left in, which is at least this
        private const int JUDGE_STREAK = 2;                 // reads in a row before the verdict changes
        private const float VOTES_KEPT = 0.8f;              // each read keeps this share of the votes before it
        private const float VOTES_NEEDED = 100f;            // edge pixels voted before the span is decided
        private const float VOTES_LEAD = 2f;                // one span needs this many times the other's votes

        private static readonly int MotionId = Shader.PropertyToID("_ScopeSixMotion");
        private static readonly int PreviousMotionId = Shader.PropertyToID("_ScopeSixPreviousMotion");
        private static readonly int RenderedToPreviousId = Shader.PropertyToID("_ScopeSixRenderedToPrevious");
        private static readonly int PreviousMoveId = Shader.PropertyToID("_ScopeSixPreviousMove");
        private static readonly int PreviousTanId = Shader.PropertyToID("_ScopeSixPreviousTan");
        private static readonly int TanId = Shader.PropertyToID("_ScopeSixTan");
        private static readonly int RenderedToWorldId = Shader.PropertyToID("_ScopeSixRenderedToWorld");
        private static readonly int VectorsViewId = Shader.PropertyToID("_ScopeSixVectorsView");
        private static readonly int VectorsPreviousViewId = Shader.PropertyToID("_ScopeSixVectorsPreviousView");
        private static readonly int VectorsLastViewId = Shader.PropertyToID("_ScopeSixVectorsLastView");
        private static readonly int MotionParamsId = Shader.PropertyToID("_ScopeSixMotionParams");
        private static readonly int BlendGrassId = Shader.PropertyToID("_BlendGrassMv");

        // What the self-check found: Unity's behaviour, the same for every scope in a game.
        private static bool vectorsFit;
        private static bool fitStreakFor;
        private static int fitStreak;
        private static bool fitLogged;
        private static bool spanIsTheFrames = true;   // until checked: under-moving is safer than overshooting
        private static bool spanLogged;
        private static float votesTheFrames;
        private static float votesOneFrame;
        private static bool taaVectorsLogged;

        private struct CheckContext
        {
            public int Pixels;
            public int FramesBetweenRenders;
            public float TurnTexels;
            public float PreviousViewOffLastRender;   // texels between Unity's previous view and the scope's last render
            public float PreviousViewOffFrameBefore;  // ... and the scope's view a frame before this render (-1 = unknown)
        }

        private readonly RenderTexture[] motionTextures = new RenderTexture[2];
        private RenderTexture checkTexture;
        private int current;                // motionTextures[current] = the last render's own motion
        private bool hasMotion;             // ... written by the last render
        private int renderFrame = -1;
        private int framesBetweenRenders;   // between the last render and the one before
        private int rendersWithVectors;     // renders in a row with the camera's motion vectors on
        private bool vectorFlagOurs;
        private Camera layerCamera;
        private PostProcessLayer layer;
        private bool taaOnScope;            // the scope's post effects run TAA this render
        private bool grassHeld;
        private float grassBlendBefore;
        private Matrix4x4 lastRenderView;   // the view-projection of the last render (Unity's convention)
        private Matrix4x4 frameView;        // the scope's view at the latest LateUpdate, and the one before
        private int frameViewFrame = -1;
        private Matrix4x4 frameViewBefore;
        private int frameViewBeforeFrame = -1;
        private bool checkRecorded;
        private bool checkPending;
        private float nextCheckTime;
        private CheckContext checkContext;
        private bool released;

        private static bool VectorsUsable => ScopeRenderRate.SkipsFrames && ScopeWarpShader.Material != null && SystemInfo.supportsMotionVectors;

        public static bool PredictWanted => VRSettings.GetScopePredictMotion() && VectorsUsable;

        // For Predict Moving Things, or for the scope's TAA.
        private bool VectorsWanted => VectorsUsable && (VRSettings.GetScopePredictMotion() || taaOnScope);

        // At the scope picture's size (the depth's).
        public void Prepare(int width, int height)
        {
            if (motionTextures[0] == null || motionTextures[0].width != width || motionTextures[0].height != height)
            {
                ReleaseTextures();
                for (int index = 0; index < 2; index++)
                {
                    motionTextures[index] = new RenderTexture(width, height, 0, RenderTextureFormat.RGHalf)
                    {
                        name = "OpticLensMotion" + index,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp,
                    };
                    motionTextures[index].Create();
                }
                checkTexture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGBHalf)
                {
                    name = "OpticLensMotionCheck",
                    useMipMap = true,
                    autoGenerateMips = false,
                    wrapMode = TextureWrapMode.Clamp,
                };
                checkTexture.Create();
            }
            Forget();
        }

        public void Forget()
        {
            hasMotion = false;
            renderFrame = -1;
            checkRecorded = false;
        }

        // The view-projection Unity makes a camera's motion vectors with this frame (the scope's render target is a
        // texture).
        private static Matrix4x4 VectorsView(Camera camera)
        {
            return GL.GetGPUProjectionMatrix(camera.nonJitteredProjectionMatrix, true) * camera.worldToCameraMatrix;
        }

        // Every LateUpdate, after the scope camera is placed: its view this frame, for the log of what Unity's previous
        // view is.
        public void NoteFrameView(Camera camera)
        {
            int frame = Time.frameCount;
            if (frame == frameViewFrame)
                return;
            frameViewBefore = frameView;
            frameViewBeforeFrame = frameViewFrame;
            frameView = VectorsView(camera);
            frameViewFrame = frame;
        }

        // Before culling. Unity draws motion vectors only for a camera with the flag; the first render with it has
        // none (no history yet). Cleared again only if it was ours and the scope's post effects don't use them
        // (PPv2 asks for them for its TAA and keeps them in cameraDepthFlags). The grass blend is put back in
        // AfterRender.
        public void BeforeRender(Camera camera)
        {
            if (layerCamera != camera)
            {
                layerCamera = camera;
                layer = camera.GetComponent<PostProcessLayer>();
            }
            taaOnScope = layer != null && layer.enabled && layer.antialiasingMode == PostProcessLayer.Antialiasing.TemporalAntialiasing;
            bool on = (camera.depthTextureMode & DepthTextureMode.MotionVectors) != 0;
            if (VectorsWanted)
            {
                if (!on)
                {
                    camera.depthTextureMode |= DepthTextureMode.MotionVectors;
                    vectorFlagOurs = true;
                }
                if (!grassHeld)
                {
                    grassBlendBefore = Shader.GetGlobalFloat(BlendGrassId);
                    grassHeld = true;
                }
                Shader.SetGlobalFloat(BlendGrassId, 0f);
                return;
            }
            if (!on || !vectorFlagOurs)
                return;
            vectorFlagOurs = false;
            if (layer == null || (layer.cameraDepthFlags & DepthTextureMode.MotionVectors) == 0)
                camera.depthTextureMode &= ~DepthTextureMode.MotionVectors;
        }

        // A render (OnPreRender), after the depth pass is recorded: its own motion into a texture, and now and then
        // the self-check. `previous` = the pose of the render before, when there is one of the same scope.
        public void Record(CommandBuffer buffer, Material warp, Camera camera, ScopePose rendered, ScopePose previous, bool hasPrevious)
        {
            int frame = Time.frameCount;
            int framesSince = renderFrame >= 0 ? frame - renderFrame : 0;
            renderFrame = frame;
            checkRecorded = false;
            bool vectorsOn = (camera.depthTextureMode & DepthTextureMode.MotionVectors) != 0;
            rendersWithVectors = vectorsOn ? rendersWithVectors + 1 : 0;
            Matrix4x4 vectorsView = VectorsView(camera);
            Matrix4x4 lastView = lastRenderView;
            lastRenderView = vectorsView;

            bool hadMotionBefore = hasMotion;
            hasMotion = false;
            if (!VectorsWanted || !hasPrevious || rendersWithVectors < 2 || framesSince < 1 || framesSince > MAX_FRAMES_BETWEEN_RENDERS
                || motionTextures[0] == null)
                return;

            current = 1 - current;
            framesBetweenRenders = framesSince;

            Matrix4x4 vectorsPreviousView = camera.previousViewProjectionMatrix;
            Matrix4x4 renderedToWorld = Matrix4x4.TRS(rendered.Position, rendered.Rotation, Vector3.one);
            Quaternion previousInverse = Quaternion.Inverse(previous.Rotation);
            float renderedTanX = rendered.TanHalf * rendered.Aspect;
            warp.SetVector(TanId, new Vector4(renderedTanX, rendered.TanHalf, renderedTanX, rendered.TanHalf));
            warp.SetMatrix(RenderedToWorldId, renderedToWorld);
            warp.SetMatrix(VectorsViewId, vectorsView);
            warp.SetMatrix(VectorsPreviousViewId, vectorsPreviousView);
            warp.SetMatrix(RenderedToPreviousId, Matrix4x4.Rotate(previousInverse * rendered.Rotation));
            warp.SetVector(PreviousMoveId, previousInverse * (rendered.Position - previous.Position));
            warp.SetVector(PreviousTanId, new Vector4(previous.TanHalf * previous.Aspect, previous.TanHalf, 0f, 0f));
            float ownToLastRender = spanIsTheFrames ? 1f : framesSince;
            warp.SetVector(MotionParamsId, new Vector4(0f, ownToLastRender, framesSince, 0f));
            warp.SetTexture(MotionId, motionTextures[current]);
            warp.SetTexture(PreviousMotionId, motionTextures[1 - current]);

            buffer.Blit(BuiltinRenderTextureType.CameraTarget, motionTextures[current], warp, ScopeWarpShader.PASS_MOTION);
            if (hadMotionBefore && !checkPending && Time.unscaledTime >= nextCheckTime && SystemInfo.supportsAsyncGPUReadback)
            {
                buffer.Blit(BuiltinRenderTextureType.CameraTarget, checkTexture, warp, ScopeWarpShader.PASS_CHECK);
                buffer.GenerateMips(checkTexture);
                checkRecorded = true;
                float turnRadians = Quaternion.Angle(previous.Rotation, rendered.Rotation) * Mathf.Deg2Rad;
                float halfHeight = checkTexture.height * 0.5f;
                bool frameBeforeKnown = frameViewFrame == frame && frameViewBeforeFrame == frame - 1;
                checkContext = new CheckContext
                {
                    Pixels = checkTexture.width * checkTexture.height,
                    FramesBetweenRenders = framesSince,
                    TurnTexels = Mathf.Tan(turnRadians) * halfHeight / rendered.TanHalf,
                    PreviousViewOffLastRender = TexelsApart(vectorsPreviousView, lastView, renderedToWorld, rendered, halfHeight),
                    PreviousViewOffFrameBefore = frameBeforeKnown
                        ? TexelsApart(vectorsPreviousView, frameViewBefore, renderedToWorld, rendered, halfHeight) : -1f,
                };
            }
            // After the passes that read Unity's own vectors; only once the self-check has found the maths matches them.
            if (taaOnScope && vectorsFit && framesSince >= 2)
            {
                warp.SetMatrix(VectorsLastViewId, lastView);
                buffer.Blit(BuiltinRenderTextureType.CameraTarget, BuiltinRenderTextureType.MotionVectors, warp, ScopeWarpShader.PASS_TAA_VECTORS);
                if (!taaVectorsLogged)
                {
                    taaVectorsLogged = true;
                    Plugin.MyLog.LogInfo($"[Scope] the scope's TAA - on the frames it draws after skipped ones, its motion vectors now " +
                        $"reach back to its last drawn frame ({framesSince} frames), where TAA's history is.");
                }
            }
            // The camera goes on drawing into its own target after this event.
            buffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            hasMotion = true;
        }

        // How far apart two view-projections put the same far points of this render's view (its corners' halfway
        // points, 100 m out), in texels of a picture halfHeight texels to its middle.
        private static float TexelsApart(Matrix4x4 viewA, Matrix4x4 viewB, Matrix4x4 renderedToWorld, ScopePose rendered, float halfHeight)
        {
            float most = 0f;
            for (int corner = 0; corner < 4; corner++)
            {
                var direction = new Vector3((corner & 1) == 0 ? -0.5f : 0.5f, (corner & 2) == 0 ? -0.5f : 0.5f, 1f);
                direction.x *= rendered.TanHalf * rendered.Aspect;
                direction.y *= rendered.TanHalf;
                Vector4 world = renderedToWorld.MultiplyPoint3x4(direction * 100f);
                world.w = 1f;
                Vector4 clipA = viewA * world;
                Vector4 clipB = viewB * world;
                if (clipA.w <= 0f || clipB.w <= 0f)
                    return float.PositiveInfinity;
                var apart = new Vector2(clipA.x / clipA.w - clipB.x / clipB.w, clipA.y / clipA.w - clipB.y / clipB.w);
                most = Mathf.Max(most, apart.magnitude * halfHeight);
            }
            return most;
        }

        // OnPostRender: the grass blend back, and the self-check recorded this render read back (after it in the
        // GPU's queue).
        public void AfterRender()
        {
            if (grassHeld)
            {
                Shader.SetGlobalFloat(BlendGrassId, grassBlendBefore);
                grassHeld = false;
            }
            if (!checkRecorded || checkTexture == null)
                return;
            checkRecorded = false;
            int level = 0;
            while ((checkTexture.width >> level) > CHECK_SIZE && level < checkTexture.mipmapCount - 1)
                level++;
            CheckContext context = checkContext;
            checkPending = true;
            nextCheckTime = Time.unscaledTime + CHECK_INTERVAL;
            AsyncGPUReadback.Request(checkTexture, level, request => OnCheckRead(request, context));
        }

        // A skipped frame, before the warp: how far moving things have moved on by now.
        public void SetWarp(Material warp)
        {
            float share = 0f;
            if (hasMotion && vectorsFit && PredictWanted)
            {
                int framesSince = Time.frameCount - renderFrame;
                float span = spanIsTheFrames ? Mathf.Max(1, framesBetweenRenders) : 1f;
                share = Mathf.Clamp(framesSince, 0, MAX_FRAMES_BETWEEN_RENDERS) / span;
                warp.SetTexture(MotionId, motionTextures[current]);
            }
            warp.SetVector(MotionParamsId, new Vector4(share, 0f, framesBetweenRenders, 0f));
        }

        private void OnCheckRead(AsyncGPUReadbackRequest request, CheckContext context)
        {
            checkPending = false;
            if (released || request.hasError)
                return;
            NativeArray<ushort> data = request.GetData<ushort>();
            int texels = data.Length / 4;
            if (texels == 0)
                return;
            Vector4 sum = Vector4.zero;
            for (int texel = 0; texel < texels; texel++)
            {
                int at = texel * 4;
                sum += new Vector4(Mathf.HalfToFloat(data[at]), Mathf.HalfToFloat(data[at + 1]),
                    Mathf.HalfToFloat(data[at + 2]), Mathf.HalfToFloat(data[at + 3]));
            }
            // Shares of the scope's pixels: x / y edges voting for a span, z / w moving with the scope's part taken
            // out / left in.
            Vector4 share = sum / texels;
            if (context.TurnTexels >= CHECK_MIN_TURN)
                JudgeFit(share.z, share.w, context);
            if (vectorsFit && context.FramesBetweenRenders >= 2)
                JudgeSpan(share.x * context.Pixels, share.y * context.Pixels);
        }

        // With the scope's part taken out, the still world stops moving.
        private static void JudgeFit(float movingTakenOut, float movingLeftIn, CheckContext context)
        {
            if (movingLeftIn < MOVING_SOME)
                return;
            bool fits = movingTakenOut <= MOVING_FEW * movingLeftIn;
            fitStreak = fits == fitStreakFor ? fitStreak + 1 : 1;
            fitStreakFor = fits;
            if (fitStreak < JUDGE_STREAK || (fits == vectorsFit && fitLogged))
                return;
            vectorsFit = fits;
            fitLogged = true;
            string moving = $"the still world moving: {movingTakenOut:P0} of the picture with the scope's own part taken out, {movingLeftIn:P0} left in";
            string frameBefore = context.PreviousViewOffFrameBefore >= 0f ? $"{context.PreviousViewOffFrameBefore:F1}" : "unknown";
            string previousView = $"Unity's previous view of the scope is {context.PreviousViewOffLastRender:F1} texels off its last drawn frame " +
                $"({context.FramesBetweenRenders} frames back), {frameBefore} off its view a frame back";
            if (fits)
                Plugin.MyLog.LogInfo($"[Scope] the scope's motion vectors fit ({moving}): Predict Moving Things and the scope's TAA " +
                    $"use them. {previousView}.");
            else
                Plugin.MyLog.LogWarning($"[Scope] the scope's motion vectors don't fit its own move ({moving}): until they do, " +
                    $"moving things hold still between drawn frames and the scope's TAA keeps Unity's vectors. {previousView}.");
        }

        // The edges of moving things tell how long a span their vectors cover (pass 3).
        private static void JudgeSpan(float votedTheFrames, float votedOneFrame)
        {
            votesTheFrames = votesTheFrames * VOTES_KEPT + votedTheFrames;
            votesOneFrame = votesOneFrame * VOTES_KEPT + votedOneFrame;
            if (votesTheFrames + votesOneFrame < VOTES_NEEDED)
                return;
            bool found;
            if (votesTheFrames >= VOTES_LEAD * votesOneFrame)
                found = true;
            else if (votesOneFrame >= VOTES_LEAD * votesTheFrames)
                found = false;
            else
                return;
            if (found == spanIsTheFrames && spanLogged)
                return;
            spanIsTheFrames = found;
            spanLogged = true;
            Plugin.MyLog.LogInfo("[Scope] Predict Moving Things - things moving in the scope: their motion vectors span " +
                (found ? "the frames between its drawn frames" : "one frame") +
                $" (edge votes {votesTheFrames:F0} for the frames between, {votesOneFrame:F0} for one frame).");
        }

        public void Release()
        {
            released = true;
            if (grassHeld)
            {
                Shader.SetGlobalFloat(BlendGrassId, grassBlendBefore);
                grassHeld = false;
            }
            ReleaseTextures();
        }

        private void ReleaseTextures()
        {
            for (int index = 0; index < 2; index++)
            {
                if (motionTextures[index] == null)
                    continue;
                motionTextures[index].Release();
                Object.Destroy(motionTextures[index]);
                motionTextures[index] = null;
            }
            if (checkTexture != null)
            {
                checkTexture.Release();
                Object.Destroy(checkTexture);
                checkTexture = null;
            }
            hasMotion = false;
        }
    }
}
