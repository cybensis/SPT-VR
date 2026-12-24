using System;
using System.Collections.Generic;
using System.IO;
using TarkovVR.Source.Dev;
using TarkovVR.Source.Player.VRManager;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.XR;

namespace TarkovVR.Source.Graphics
{
    // Alternate-eye rendering: the headset camera draws one eye a frame, left and right in turn (Camera.stereoTargetEye). The eye
    // left out gets its last picture moved to where that eye is now and written straight into its eye image (the XR display's
    // render texture for its pass; Unity hands both eyes' images to the runtime every frame), at the end of the drawn eye's render,
    // before uiCam draws the UI into both eyes.
    //  - Each pixel moves as a still point of the world: its depth, the eye's view then and now (rig movement and turning included).
    //  - The player's own body, hands and gun (drawn alone into a depth mask; a pixel whose scene depth matches is one of them)
    //    move as points fixed to the rig instead: stick walking and turning carry them.
    //  - The nearest surface wins; the gaps the move opens take the farthest surface next to them (the background stretched in).
    //  - Both eyes are drawn for a frame at the start, after a big turn / move since the skipped eye was drawn, and every
    //    eyeOffsetRefreshSeconds (the eye-to-eye offset is measured from a frame with both eyes).
    // The shift from the drawn eye's view to the skipped eye's: measured from Unity's own stereo view matrices (IPD and cant).
    // Things that move by themselves (other players, the gun swung) move on by their motion vectors (objectMotion).
    // Shaders: SPTVRAltEye.compute + Hidden/SPTVR/AltEyeDraw, bundle sptvr/Assets/alteye (built in the Unity project).
    // Cross-eye: the skipped eye from the drawn eye's picture of THIS frame moved across by its depth (no guess at time passing);
    // the warp above only where the drawn eye can't see (what a near thing hides from it, the outer edge of the view).
    // Hybrid: cross-eye only for the player's own parts and the gaps the warp opens, the warp's picture for the rest of the world.
    // exactPartShift: the parts moved across per pixel by the depth under it (else per depth texel). upscalerVectorsSpanLastDrawing:
    // the upscaler's vectors carry things' own movement over the eye's last drawing, like its history (BeforeUpscale).
    // Players get Off / On (= hybrid) in the VR menu; the other modes are A/B baselines (DevTools, or Ctrl+F11 with hotkey on: off ->
    // both eyes -> alternating -> alternating cross-eye -> alternating hybrid -> off). report: an "[AltEye]" line every reportSeconds.
    [DefaultExecutionOrder(32000)]   // LateUpdate last: the eyes are set right before the cameras render
    public class AlternateEyes : MonoBehaviour
    {
        public enum Mode { Off, BothEyes, Alternating, AlternatingCrossEye, AlternatingHybrid }   // saved by number (VRSettings): add at the end

        [Tunable("Alternate eyes", TunableKind.Switch, "Off; both eyes (the baseline: everything runs except the skipping); alternating eyes (one eye drawn a frame, the other's last picture moved to where it is now); "
            + "alternating cross-eye (one eye drawn a frame, the other made from it, its own last picture only where the drawn eye can't see); "
            + "alternating hybrid (alternating, but your body, hands and gun, and what moving uncovers next to them, from the eye drawn this frame)")]
        public static Mode mode = Mode.Off;
        [Tunable("Alternate eyes", TunableKind.Switch, "Ctrl+F11 steps off -> both eyes -> alternating -> alternating cross-eye -> alternating hybrid -> off")]
        public static bool hotkey = false;
        [Tunable("Alternate eyes", TunableKind.Switch, "In the skipped eye, your own body, hands and gun move with the rig (stick walking and turning carry them). Off = they move like the still world")]
        public static bool ownPartsMoveWithRig = true;
        [Tunable("Alternate eyes", TunableKind.Switch, "The upscaler draws the depth shifted by its sub-pixel jitter (a new shift each time an eye is drawn), its picture comes out unshifted. On = each depth pixel is moved from where it was really drawn. Off = from its pixel's centre: near outlines (the gun, your hands) crawl by a pixel from frame to frame")]
        public static bool depthJitterCorrection = true;
        [Tunable("Alternate eyes", TunableKind.Switch, "See-through glass drawn over the picture (TraceSix's windows) puts its pane in the depth. On = what shows through it moves at "
            + "the depth behind the pane (no smear on it when you move); marks and reflections on the pane move with what is behind. Off = at the pane's depth: the view through "
            + "smears every other frame as your head moves sideways or forward")]
        public static bool seeThroughUsesDepthBehind = true;
        [Tunable("Alternate eyes", TunableKind.Tune, "A head turn bigger than this since the skipped eye was drawn draws both eyes for a frame", Unit = "°")]
        public static float maxTurnDegrees = 20f;
        [Tunable("Alternate eyes", TunableKind.Tune, "A head move bigger than this since the skipped eye was drawn draws both eyes for a frame", Unit = "m")]
        public static float maxMoveMeters = 0.3f;
        [Tunable("Alternate eyes", TunableKind.Tune, "How far a gap the move opens is searched for background to fill it", Unit = "texels")]
        public static int gapSearch = 32;
        [Tunable("Alternate eyes", TunableKind.Switch, "A gap the move opens with nothing of its own shows the background pixel next to it, smeared across. Off = the background's move carried on into the gap, which shows what was in front there: a copy of the near thing's outline")]
        public static bool gapsStretchBackground = true;
        [Tunable("Alternate eyes", TunableKind.Tune, "How close the scene's depth must be to your own body / hands / gun drawn alone to count as them (share of the depth, plus 1 cm)")]
        public static float ownPartMatch = 0.02f;
        [Tunable("Alternate eyes", TunableKind.Tune, "Both eyes are drawn for one frame this often, to re-measure the eye-to-eye offset (the IPD knob)", Unit = "s")]
        public static float eyeOffsetRefreshSeconds = 60f;
        [Tunable("Alternate eyes", TunableKind.View, "In the skipped eye, tint magenta what the move uncovered (filled from the background next to it). Cross-eye: magenta = from the skipped eye's own last picture, cyan = a gap filled from the background next to it")]
        public static bool showGaps = false;
        [Tunable("Alternate eyes", TunableKind.Log, "An [AltEye] line every few seconds: frame time, frames by kind, the motion vector check")]
        public static bool report = false;
        [Tunable("Alternate eyes", TunableKind.Tune, "Seconds between [AltEye] lines", Unit = "s")]
        public static float reportSeconds = 3f;
        [Tunable("Alternate eyes", TunableKind.Switch, "Check what Unity's motion vectors span with an eye skipped, for the [AltEye] line (a 16x16 grid read back 4 times a second)")]
        public static bool checkMotionVectors = false;
        [Tunable("Alternate eyes", TunableKind.Switch, "In the skipped eye, things that move by themselves (your hands, other players, the gun swung) move on by their motion vectors. Off = they show a frame late")]
        public static bool objectMotion = true;
        [Tunable("Alternate eyes", TunableKind.Switch, "Take that move from the eye drawn this frame where it sees the same surface (fresher). Off = only from the skipped eye's own last drawing, carried on a frame")]
        public static bool objectMotionFromDrawnEye = true;
        [Tunable("Alternate eyes", TunableKind.Switch, "Read a thing's own movement in the motion vectors as one frame's worth (only the head's part spans the eye's last drawing, 2 frames). Off = as 2 frames: your gun and hands sit half a frame of walking behind in the skipped eye")]
        public static bool objectVectorsOneFrame = true;
        [Tunable("Alternate eyes", TunableKind.Tune, "Lookups in the drawn eye per point: each one from where the last found it moved (a fast object finds itself)")]
        public static int objectMotionLookups = 3;
        [Tunable("Alternate eyes", TunableKind.Switch, "In the skipped eye, the edge of a nearer thing moves with it (the pixels along its outline carry its colour). Off = they move with what is behind: a faint copy of every near outline stays behind while you move")]
        public static bool edgesMoveWithNearer = true;
        [Tunable("Alternate eyes", TunableKind.Tune, "How far out from a nearer thing's outline the picture moves with it. Too little: a thin flickering copy of the outline beside the gap the move opens next to it (worst cross-eye). More: a thin rim of what was behind it rides along with it", Unit = "texels", Suggested = true)]
        public static int edgeReach = 2;
        [Tunable("Alternate eyes", TunableKind.Tune, "The same surface: depth within this share of the depth (plus sameSurfaceMeters). For the drawn eye's lookups, and what counts as a nearer thing at an outline")]
        public static float sameSurfaceShare = 0.03f;
        [Tunable("Alternate eyes", TunableKind.Tune, "Plus this much", Unit = "m")]
        public static float sameSurfaceMeters = 0.01f;
        [Tunable("Alternate eyes", TunableKind.Tune, "A move smaller than this in a frame counts as still (motion vector noise)", Unit = "m")]
        public static float objectMotionMinMeters = 0.0005f;
        [Tunable("Alternate eyes", TunableKind.Tune, "A move bigger than this in a frame is thrown away (a teleport, a bad match)", Unit = "m")]
        public static float objectMotionMaxMeters = 0.5f;
        [Tunable("Alternate eyes", TunableKind.Tune, "Nothing farther than this gets a move of its own", Unit = "m")]
        public static float objectMotionMaxDepth = 300f;
        [Tunable("Alternate eyes", TunableKind.Switch, "A scope's lens counts as a surface on the gun in the depth the skipped eye is made from (Tarkov draws the lens over the finished picture: the depth there is whatever is behind it). Cross-eye also keeps each eye's own lens picture. Off = the lens moves like what is behind it")]
        public static bool scopeLensInDepth = true;
        [Tunable("Alternate eyes", TunableKind.Switch, "The scope's lens is drawn anew for the skipped eye every frame, where the gun is now. Off = it comes from that eye's last picture: "
            + "the view in the scope smears as you lean or turn")]
        public static bool scopeLensFresh = true;
        [Tunable("Alternate eyes", TunableKind.Switch, "Cross-eye: where the skipped eye's own last picture has something nearer that the drawn eye can't see (a scope's eyepiece in front of the other eye, the far side of a near thing), it comes from there. Off = the drawn eye's picture wins wherever it lands")]
        public static bool crossKeepHidden = true;
        [Tunable("Alternate eyes", TunableKind.Switch, "Cross-eye: something in the skipped eye's last picture that the drawn eye now sees straight past has moved since, so it isn't used (no thin copy of a moving edge); the background next to it fills in. Off = used anyway")]
        public static bool crossRefuseMoved = true;
        [Tunable("Alternate eyes", TunableKind.Tune, "Cross-eye: how far around where the drawn eye sees a point of the last picture it looks for that surface before calling it moved. The pixels along an outline carry the near thing's depth, so right beside it the drawn eye sees past them: 0 throws the last picture out along every outline (filled from the background instead: a white line beside things)", Unit = "texels", Suggested = true)]
        public static int crossRefuseSearch = 3;
        [Tunable("Alternate eyes", TunableKind.Tune, "Cross-eye: this close to a near thing's outline, the skipped eye's own last picture is used: it drew that edge from this eye, the other eye's picture has its own view of the edge and what is behind it (an outline around near things, even holding still). 0 = off. More hides a wider outline, but while things move more edges show the last picture's lag", Unit = "texels", Suggested = true)]
        public static int crossOutlineTexels = 3;
        [Tunable("Alternate eyes", TunableKind.Switch, "Hybrid: along an edge with something nearer in front (the gun over your sleeve, over the world), the other eye's pixels just behind that edge hold the nearer thing's edge colour: they aren't brought over, this eye's own last picture shows there. Off = they ride along with the nearer thing (a thin halo of the other eye's view around your gun and hands)")]
        public static bool hybridStripFromOwnPicture = true;
        [Tunable("Alternate eyes", TunableKind.Tune, "Hybrid: this close to your gun's / hands' outline the skipped eye's own last picture is used (crossOutlineTexels for the hybrid mode). 0 = off. More: while you move, their edges show the last picture's lag", Unit = "texels", Suggested = true)]
        public static int hybridOutlineTexels = 0;
        [Tunable("Alternate eyes", TunableKind.Switch, "Hybrid: a pixel brought over with your gun / hands whose spot in the other eye's picture is off them (the depth grid overhangs their edge) shows this eye's own last picture instead: no thin line of their edge where only this eye sees. Off = it shows the other eye's view just past the edge")]
        public static bool hybridTrimPartEdges = true;
        [Tunable("Alternate eyes", TunableKind.Switch, "Cross-eye / hybrid: each pixel of your gun, hands and body is moved across by the depth exactly under it. Off = by the depth of the texel it sits in (one shift per ~2x2 pixels: along a gun pointing away from you the picture steps at every texel border, fine detail like rail edges and handguard slots looks jagged and shimmers)")]
        public static bool exactPartShift = true;
        [Tunable("Alternate eyes", TunableKind.Switch, "With an eye skipped, the upscaler's history for that eye is 2 frames old, but the motion vectors carry a moving thing's own movement (your gun and hands, other players) for only one frame: the upscaler lines them up a frame short and they break up or smear. On = their own movement stretched to the eye's last drawing for the upscaler (steady movement assumed; your own parts take the rig's real move, only your hands' movement is stretched)")]
        public static bool upscalerVectorsSpanLastDrawing = true;
        [Tunable("Alternate eyes", TunableKind.Log, "Every few seconds while alternating, both eyes are drawn for one frame and the right eye's last picture, warped to now as a skipped frame would be, is compared with the right eye as drawn: how many pixels off the warp is goes in the [AltEye] line. Costs a dropped frame each time")]
        public static bool warpCheck = false;
        [Tunable("Alternate eyes", TunableKind.Tune, "Seconds between warp checks", Unit = "s")]
        public static float warpCheckSeconds = 2f;

        private const string DrawShaderName = "Hidden/SPTVR/AltEyeDraw";
        private const int PassOwnParts = 0, PassDraw = 1, PassCrossEye = 2, PassDepthCopy = 3, PassOwnPartsEarly = 4, PassScopeLens = 5;
        private const int GatherCells = 16;
        private static readonly int CameraDepthId = Shader.PropertyToID("_CameraDepthTexture");
        private static readonly int CameraMotionId = Shader.PropertyToID("_CameraMotionVectorsTexture");
        private static readonly int SizeId = Shader.PropertyToID("_SptvrAeSize");
        private static readonly int CamDepthId = Shader.PropertyToID("_SptvrAeCamDepth");
        private static readonly int MaskId = Shader.PropertyToID("_SptvrAeMask");
        private static readonly int DepthBeforeId = Shader.PropertyToID("_SptvrAeDepthBefore");
        private static readonly int BeforeId = Shader.PropertyToID("_SptvrAeBefore");
        private static readonly int DepthOutId = Shader.PropertyToID("_SptvrAeDepthOut");
        private static readonly int ZId = Shader.PropertyToID("_SptvrAeZ");
        private static readonly int SrcDepthId = Shader.PropertyToID("_SptvrAeSrcDepth");
        private static readonly int WorldMoveId = Shader.PropertyToID("_SptvrAeWorldMove");
        private static readonly int RigMoveId = Shader.PropertyToID("_SptvrAeRigMove");
        private static readonly int RotBackId = Shader.PropertyToID("_SptvrAeRotBack");
        private static readonly int SrcProjId = Shader.PropertyToID("_SptvrAeSrcProj");
        private static readonly int DstProjId = Shader.PropertyToID("_SptvrAeDstProj");
        private static readonly int KeyId = Shader.PropertyToID("_SptvrAeKey");
        private static readonly int ShiftId = Shader.PropertyToID("_SptvrAeShift");
        private static readonly int KeyInId = Shader.PropertyToID("_SptvrAeKeyIn");
        private static readonly int ShiftInId = Shader.PropertyToID("_SptvrAeShiftIn");
        private static readonly int ShiftOutId = Shader.PropertyToID("_SptvrAeShiftOut");
        private static readonly int FillId = Shader.PropertyToID("_SptvrAeFill");
        private static readonly int EdgeId = Shader.PropertyToID("_SptvrAeEdge");
        private static readonly int RefuseId = Shader.PropertyToID("_SptvrAeRefuse");
        private static readonly int HybridId = Shader.PropertyToID("_SptvrAeHybrid");
        private static readonly int JitterId = Shader.PropertyToID("_SptvrAeJitter");
        private static readonly int MotionId = Shader.PropertyToID("_SptvrAeMotion");
        private static readonly int GatherId = Shader.PropertyToID("_SptvrAeGather");
        private static readonly int GatherSizeId = Shader.PropertyToID("_SptvrAeGatherSize");
        private static readonly int ColorId = Shader.PropertyToID("_SptvrAeColor");
        private static readonly int OutId = Shader.PropertyToID("_SptvrAeOut");
        private static readonly int DebugId = Shader.PropertyToID("_SptvrAeDebug");
        private static readonly int MotionOutId = Shader.PropertyToID("_SptvrAeMotionOut");
        private static readonly int MotionSizeId = Shader.PropertyToID("_SptvrAeMotionSize");
        private static readonly int FreshDepthId = Shader.PropertyToID("_SptvrAeFreshDepth");
        private static readonly int FreshMotionId = Shader.PropertyToID("_SptvrAeFreshMotion");
        private static readonly int KeptMotionId = Shader.PropertyToID("_SptvrAeKeptMotion");
        private static readonly int ObjMoveId = Shader.PropertyToID("_SptvrAeObjMove");
        private static readonly int ObjMoveInId = Shader.PropertyToID("_SptvrAeObjMoveIn");
        private static readonly int ObjCountId = Shader.PropertyToID("_SptvrAeObjCount");
        private static readonly int FreshProjId = Shader.PropertyToID("_SptvrAeFreshProj");
        private static readonly int SrcToFreshId = Shader.PropertyToID("_SptvrAeSrcToFresh");
        private static readonly int SrcToFreshRigId = Shader.PropertyToID("_SptvrAeSrcToFreshRig");
        private static readonly int FreshToFreshPrevId = Shader.PropertyToID("_SptvrAeFreshToFreshPrev");
        private static readonly int FreshToFreshPrevRigId = Shader.PropertyToID("_SptvrAeFreshToFreshPrevRig");
        private static readonly int FreshToSrcId = Shader.PropertyToID("_SptvrAeFreshToSrc");
        private static readonly int FreshPrevToSrcId = Shader.PropertyToID("_SptvrAeFreshPrevToSrc");
        private static readonly int RigSpanFreshId = Shader.PropertyToID("_SptvrAeRigSpanFresh");
        private static readonly int SrcToSrcPrevId = Shader.PropertyToID("_SptvrAeSrcToSrcPrev");
        private static readonly int SrcToSrcPrevRigId = Shader.PropertyToID("_SptvrAeSrcToSrcPrevRig");
        private static readonly int SrcPrevToSrcId = Shader.PropertyToID("_SptvrAeSrcPrevToSrc");
        private static readonly int RigSpanKeptId = Shader.PropertyToID("_SptvrAeRigSpanKept");
        private static readonly int ObjId = Shader.PropertyToID("_SptvrAeObj");
        private static readonly int ObjSpanId = Shader.PropertyToID("_SptvrAeObjSpan");
        private static readonly int ObjLimitId = Shader.PropertyToID("_SptvrAeObjLimit");
        private static readonly int BmDrawnId = Shader.PropertyToID("_SptvrAeBmDrawn");
        private static readonly int BmWarpedId = Shader.PropertyToID("_SptvrAeBmWarped");
        private static readonly int BmOutId = Shader.PropertyToID("_SptvrAeBmOut");
        private static readonly int BmId = Shader.PropertyToID("_SptvrAeBm");
        private static readonly int BmLayoutId = Shader.PropertyToID("_SptvrAeBmLayout");
        private static readonly int CrossKeyInId = Shader.PropertyToID("_SptvrAeCrossKeyIn");
        private static readonly int CrossShiftInId = Shader.PropertyToID("_SptvrAeCrossShiftIn");
        private static readonly int CrossColorId = Shader.PropertyToID("_SptvrAeCrossColor");
        private static readonly int CrossId = Shader.PropertyToID("_SptvrAeCross");
        private static readonly int CrossOptionsId = Shader.PropertyToID("_SptvrAeCrossOptions");
        private static readonly int LensId = Shader.PropertyToID("_SptvrAeLens");
        private static readonly int LensInId = Shader.PropertyToID("_SptvrAeLensIn");
        private static readonly int LensPictureId = Shader.PropertyToID("_SptvrAeLensPicture");
        private static readonly int LensCoverageId = Shader.PropertyToID("_SptvrAeLensCoverage");
        private static readonly int DrawnDepthId = Shader.PropertyToID("_SptvrAeDrawnDepth");
        private static readonly int TrimId = Shader.PropertyToID("_SptvrAeTrim");
        private static readonly int TargetToDrawnId = Shader.PropertyToID("_SptvrAeTargetToDrawn");
        private static readonly int ChoiceId = Shader.PropertyToID("_SptvrAeChoice");
        private static readonly int ChoiceInId = Shader.PropertyToID("_SptvrAeChoiceIn");
        private static readonly int CrossCountId = Shader.PropertyToID("_SptvrAeCrossCount");
        private static readonly int DrawnToTargetId = Shader.PropertyToID("_SptvrAeDrawnToTarget");
        private static readonly int ExactId = Shader.PropertyToID("_SptvrAeExact");
        private static readonly int NowToBeforeId = Shader.PropertyToID("_SptvrAeNowToBefore");
        private static readonly int NowToRigId = Shader.PropertyToID("_SptvrAeNowToRig");
        private static readonly int RigFrameToBeforeId = Shader.PropertyToID("_SptvrAeRigFrameToBefore");
        private static readonly int BeforeToRigFrameId = Shader.PropertyToID("_SptvrAeBeforeToRigFrame");
        private static readonly int RigToBeforeId = Shader.PropertyToID("_SptvrAeRigToBefore");
        private static readonly int PartViewId = Shader.PropertyToID("_SptvrAePartView");
        private static readonly int PartClipId = Shader.PropertyToID("_SptvrAePartClip");
        private static readonly int SpanId = Shader.PropertyToID("_SptvrAeSpan");
        private static readonly int MotionFixedId = Shader.PropertyToID("_SptvrAeMotionFixed");
        private const int ExactPartSteps = 3;            // steps along a pixel's ray to the part's depth (converges unless the surface is seen almost edge-on)
        private const float OwnMoveMinTexels = 0.1f;     // a thing's own movement below this is vector noise (FixMotionSpan)
        private const float OwnMoveMaxTexels = 256f;     // above this a bad vector, left as is
        private const int CheckBlocks = 20;          // blocks across and down (BlockMatch)
        private const int CheckVariants = 4;         // no object motion, things' own motion as 1 frame, as 2 frames, cross-eye (+ 1 frame)
        private const int CrossVariant = 3;
        private const float CheckRange = 8f;         // BlockMatch's search, px

        internal static AlternateEyes instance;

        // One eye's last drawing: its finished picture, its depth and the view it was drawn from
        private sealed class EyeCapture
        {
            public RenderTexture color;          // copied as stored in the eye image
            public RenderTexture depth;          // linear depth; negative on the player's own parts; 0 = the lens mask
            public RenderTexture motion;         // Unity's motion vectors on the depth grid (to this eye's drawing before)
            public bool hasMotion;
            public Matrix4x4 view, projection, rig;
            public Matrix4x4 previousView, previousRig;
            public Matrix4x4 rigFrameBefore;     // the rig one frame before this drawing (things' own motion vectors span one frame)
            public bool hasRigFrameBefore;
            public int previousFrame = -1;
            public Vector3 headPosition;
            public Quaternion headRotation = Quaternion.identity;
            public bool topRowFirst;             // the picture's first row in memory is the top of the view
            public Vector2 jitter;               // the depth's raster jitter, texels (row 0 = the bottom): a texel holds the surface at its centre + this
            public int frame = -1;
            public Camera camera;
            public bool valid;
        }

        // A renderer of the player's own body / gear / hands / gun, and how many of its submeshes can be drawn
        private struct OwnPart
        {
            public Renderer renderer;
            public int subMeshes;
        }

        // What the motion vector check needs from the frame its grid was read
        private struct MotionCheck
        {
            public Matrix4x4 view, projection;
            public Matrix4x4 sameEyeView, otherEyeView, oneFrameBackView;
            public int sameEyeFramesBack, otherEyeFramesBack;
            public bool haveOneFrameBack, alternating;
            public float width, height;
        }

        private readonly EyeCapture[] eyes = { new EyeCapture(), new EyeCapture() };
        // The rig at this frame's and the last frame's render
        private Matrix4x4 rigThisFrame, rigLastFrame;
        private int rigThisFrameIndex = -1, rigLastFrameIndex = -1;
        private ComputeShader compute;
        private Material material;
        private MaterialPropertyBlock drawProperties, lensProperties;
        private bool loadTried, faulted;
        private int kernelCapture, kernelClear, kernelScatterDepth, kernelScatterShift, kernelFill, kernelGather, kernelObjectMotion, kernelBlockMatch = -1;
        private RenderTexture checkImage, checkDrawn;
        private ComputeBuffer checkResults;
        private readonly MaterialPropertyBlock[] checkProperties = new MaterialPropertyBlock[CheckVariants];
        private int warpCheckFrame = -1, checkReadsPending;
        private float nextWarpCheckAt;
        private CommandBuffer commands;
        private RenderTexture ownPartsDepth, key, shift, shiftFilled, gather, objectMove;
        private RenderTexture crossKey, crossShift;            // cross-eye: the drawn eye's picture moved across (key empty = it can't see there)
        private RenderTexture crossShiftFilled, crossChoice;   // its gaps filled from the background; per texel which picture (CrossChoose)
        private RenderTexture lensDepth;                       // the scope's lens drawn alone, this eye
        private bool crossPassAvailable;
        private int kernelCrossChoose = -1;
        private ComputeBuffer crossCount;                      // texels with anything, from the last picture, background stretched, last picture refused, of the last picture's at an outline
        private static readonly uint[] crossCountZeros = new uint[5];
        private float nextCrossReadAt;
        private int crossReadsPending;
        private SSAAPropagator propagator;
        private Camera propagatorCamera;
        private SSAAImpl upscaler;
        private Camera upscalerCamera;
        // The depth texture copied before see-through glass is drawn into it (TraceSix: AfterImageEffectsOpaque), each eye's render
        private CommandBuffer beforeGlassCommands;
        private Camera beforeGlassCamera;
        private RenderTexture depthBeforeGlass;
        private ComputeBuffer objectCount;                     // surfaces, moved by the drawn eye's vectors, by its own, moving, total move (0.1 mm)
        // The upscaler's motion vectors with things' own movement stretched to the eye's last drawing (FixMotionSpan), handed to it
        // for one upscale through the _CameraMotionVectorsTexture global (FSR4 Bridge and Tarkov's DLSS copy shader
        // EFT/CopyDLSSSources read it) and UpscalerMotion (SPT-VR's FSR2 / FSR3)
        private int kernelFixMotion = -1;
        private RenderTexture motionFixed;
        private CommandBuffer motionCommands;
        private Texture motionOriginal;                        // the camera's own vectors while the global points at motionFixed
        internal static RenderTexture UpscalerMotion { get; private set; }
        private int upscalesFixed, upscalesSeen, upscalesByRig;
        private static readonly uint[] objectCountZeros = new uint[5];
        private float nextObjectReadAt;
        private int objectReadsPending;
        private Camera controlled;
        private Mode appliedMode = Mode.Off;
        private Matrix4x4 leftToRight = Matrix4x4.identity;   // left eye space -> right eye space
        private bool haveEyeOffset;
        private float eyeOffsetAt;
        private bool loggedEyeOffset, loggedSetup;
        private int decidedFrame = -1, countedFrame = -1, eyeThisFrame;
        private bool bothThisFrame, loggedOneEye;
        private Vector3 decisionHeadPosition;                  // HeadWorldPose at this frame's decision, stored with its pictures
        private Quaternion decisionHeadRotation = Quaternion.identity;
        private int decisionPoseFrame = -1;
        private readonly List<OwnPart> ownParts = new List<OwnPart>();
        private readonly List<Renderer> rendererScratch = new List<Renderer>();
        private readonly HashSet<Renderer> rendererSeen = new HashSet<Renderer>();
        private readonly List<Material> materialScratch = new List<Material>();
        private float ownPartsAt = -1f;
        private int ownPartsDrawn;
        // The drawing ownPartsDepth holds, when it was made before the upscale (FixUpscalerMotion)
        private int ownPartsFrame = -1, ownPartsEye;
        private Camera ownPartsCamera;
        private Vector2 ownPartsJitter;
        private static readonly List<XRDisplaySubsystem> displays = new List<XRDisplaySubsystem>();
        private float nextGatherAt;
        private int gathersPending;

        // Report window
        private readonly List<float> frameIntervals = new List<float>();
        private readonly Dictionary<string, int> bothReasons = new Dictionary<string, int>();
        private int alternatingFrames, bothFrames, warps, warpsMissed;
        private readonly List<float> turnsSincePicture = new List<float>();   // deg, head turn since the skipped eye's picture
        private readonly List<float> movesSincePicture = new List<float>();   // mm
        private readonly ulong[] objectTotals = new ulong[5];                  // summed objectCount reads
        private int objectReads;
        private readonly ulong[] crossTotals = new ulong[5];                   // summed crossCount reads
        private int crossReads, eyeRenders, lensRenders;
        private string lastMissReason;
        private readonly List<Vector4> motionFits = new List<Vector4>();     // per readback: this eye's last / other eye's last / this eye a frame back / motion (px)
        private readonly List<int> motionFitSign = new List<int>();
        private int motionSameEyeFramesBack;
        private float reportAt;
        // Warp check: per variant, every compared block's offset (px), and the still world's summed signed offset
        private readonly List<float>[] checkStill = { new List<float>(), new List<float>(), new List<float>(), new List<float>() };
        private readonly List<float>[] checkOwn = { new List<float>(), new List<float>(), new List<float>(), new List<float>() };
        private readonly int[] checkStillBeyond = new int[CheckVariants], checkOwnBeyond = new int[CheckVariants];
        private Vector2 checkStillSum;
        private int checkStillCount, checkReads;
        private readonly List<float> checkOffsetMm = new List<float>(), checkOffsetDeg = new List<float>();
        private string checkMiss;

        private void Awake()
        {
            instance = this;
        }

        // The VR menu's Alternate Eye Rendering (Graphics)
        private void Start()
        {
            mode = (Mode)TarkovVR.Source.Settings.VRSettings.GetAlternateEyesMode();
        }

        private void OnEnable() { Application.onBeforeRender += BeforeRender; }
        private void OnDisable()
        {
            Application.onBeforeRender -= BeforeRender;
            Restore();
        }

        private void Update()
        {
            if (hotkey && Input.GetKeyDown(KeyCode.F11) && (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)))
                NextMode();
            if (mode != Mode.Off)
                frameIntervals.Add(Time.unscaledDeltaTime * 1000f);
            if (mode != appliedMode)
                ModeChanged();
            if (mode != Mode.Off && report && Time.unscaledTime >= reportAt)
                Report();
        }

        private void LateUpdate()
        {
            Decide(false);
        }

        // After the head pose is set for this frame (OpenXRHeadPose / SteamVR also run in onBeforeRender)
        private void BeforeRender()
        {
            Decide(true);
        }

        private void NextMode()
        {
            mode = mode == Mode.Off ? Mode.BothEyes : mode == Mode.BothEyes ? Mode.Alternating : mode == Mode.Alternating ? Mode.AlternatingCrossEye
                : mode == Mode.AlternatingCrossEye ? Mode.AlternatingHybrid : Mode.Off;
        }

        private void ModeChanged()
        {
            Mode was = appliedMode;
            appliedMode = mode;
            if (mode == Mode.Off)
            {
                Restore();
                Release();
                Plugin.MyLog.LogWarning("[AltEye] off: both eyes drawn as before");
                return;
            }
            if (was == Mode.Off)
                faulted = false;
            Plugin.MyLog.LogWarning(mode == Mode.BothEyes
                ? "[AltEye] both eyes (baseline): eyes captured and the motion vector check running, nothing skipped. Ctrl+F11 again for alternating eyes"
                : mode == Mode.Alternating
                ? "[AltEye] alternating eyes: one eye drawn a frame, the other's last picture moved to where it is now. Ctrl+F11 again for cross-eye"
                : EnsureLoaded() && !crossPassAvailable
                ? "[AltEye] " + (mode == Mode.AlternatingHybrid ? "alternating hybrid" : "alternating cross-eye") + ": the alteye bundle has no cross-eye pass - the same as alternating"
                : mode == Mode.AlternatingCrossEye
                ? "[AltEye] alternating cross-eye: one eye drawn a frame, the other made from it (its own last picture only where the drawn eye can't see). Ctrl+F11 again for hybrid"
                : "[AltEye] alternating hybrid: alternating, with your body, hands and gun (and what moving uncovers next to them) from the eye drawn this frame. Ctrl+F11 again to stop");
            ClearReport();
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // Which eyes this frame

        private static Camera HeadsetCamera() => VRGlobals.VRCam != null ? VRGlobals.VRCam : Camera.main;

        // One eye a frame: each eye is drawn every other frame (anything that swaps on frame parity sees one phase per eye)
        internal static bool Alternating => Skipping && instance != null && instance.controlled != null && !instance.faulted;

        // A mode that skips an eye
        private static bool Skipping => mode == Mode.Alternating || mode == Mode.AlternatingCrossEye || mode == Mode.AlternatingHybrid;

        // A mode that moves the drawn eye's picture across
        private static bool CrossMode => mode == Mode.AlternatingCrossEye || mode == Mode.AlternatingHybrid;
        private static int OutlineTexels(bool hybrid) => hybrid ? hybridOutlineTexels : crossOutlineTexels;

        private static bool AimedAtOneEye(Camera camera) => camera.stereoTargetEye == StereoTargetEyeMask.Left || camera.stereoTargetEye == StereoTargetEyeMask.Right;

        // Unity calls a camera aimed at one eye not stereo (stereoEnabled false): the one this class aimed still counts
        private bool IsStereo(Camera camera) => (camera == controlled && AimedAtOneEye(camera)) || camera.stereoEnabled;

        // The eye the headset camera draws this frame when it is aimed at one eye (stereoActiveEye may read Mono then)
        internal static bool OneEyeOf(Camera camera, out Camera.StereoscopicEye eye)
        {
            eye = Camera.StereoscopicEye.Left;
            AlternateEyes self = instance;
            if (self == null || camera == null || camera != self.controlled || !AimedAtOneEye(camera))
                return false;
            eye = camera.stereoTargetEye == StereoTargetEyeMask.Right ? Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left;
            return true;
        }

        private void Decide(bool final)
        {
            if (mode == Mode.Off)
                return;
            Camera camera = HeadsetCamera();
            if (faulted || camera == null || !IsStereo(camera) || !XRSettings.enabled || !EnsureLoaded())
            {
                Restore();
                return;
            }
            if (controlled != camera)
            {
                Restore();
                controlled = camera;
            }
            KeepDepthBeforeGlass(camera);
            int frame = Time.frameCount;
            int eye = frame & 1;
            HeadWorldPose(camera, out Vector3 headPosition, out Quaternion headRotation);
            if (final)
            {
                decisionHeadPosition = headPosition;
                decisionHeadRotation = headRotation;
                decisionPoseFrame = frame;
            }
            string why = mode == Mode.BothEyes ? "baseline" : WhyBothEyes(camera, eye, headPosition, headRotation, final && countedFrame != frame);
            bool both = why != null;
            camera.stereoTargetEye = both ? StereoTargetEyeMask.Both : eye == 0 ? StereoTargetEyeMask.Left : StereoTargetEyeMask.Right;
            if (final && countedFrame != frame)
            {
                countedFrame = frame;
                if (both)
                {
                    bothFrames++;
                    bothReasons.TryGetValue(why, out int count);
                    bothReasons[why] = count + 1;
                }
                else
                    alternatingFrames++;
            }
            decidedFrame = frame;
            bothThisFrame = both;
            eyeThisFrame = eye;
        }

        // The head in world space: the headset's tracking pose lifted through the camera's parent, taken at the same point of every
        // frame (onBeforeRender). Not the camera's transform: the hideout rewrites it during the frame, so a reading before the
        // render and one during it were 20+ deg apart on every frame.
        private static void HeadWorldPose(Camera camera, out Vector3 position, out Quaternion rotation)
        {
            Transform cameraTransform = camera.transform;
            if (!HeadTracking.RawHmdPose(out position, out rotation))
            {
                position = cameraTransform.position;
                rotation = cameraTransform.rotation;
                return;
            }
            Transform parent = cameraTransform.parent;
            if (parent != null)
            {
                position = parent.TransformPoint(position);
                rotation = parent.rotation * rotation;
            }
        }

        // null = this frame can skip an eye; else why both are drawn
        private string WhyBothEyes(Camera camera, int drawnEye, Vector3 headPosition, Quaternion headRotation, bool record)
        {
            if (!haveEyeOffset)
                return "eye offset not measured";
            if (Time.unscaledTime >= eyeOffsetAt + eyeOffsetRefreshSeconds)
                return "eye offset refresh";
            EyeCapture skipped = eyes[1 - drawnEye];
            if (!skipped.valid || skipped.camera != camera)
                return "no picture of that eye";
            if (Time.frameCount - skipped.frame > 3)
                return "that eye's picture too old";
            float turn = Quaternion.Angle(skipped.headRotation, headRotation);
            float move = Vector3.Distance(skipped.headPosition, headPosition);
            if (record)
            {
                turnsSincePicture.Add(turn);
                movesSincePicture.Add(move * 1000f);
            }
            if (turn > maxTurnDegrees)
                return "big turn";
            if (move > maxMoveMeters)
                return "big move";
            // The warp check: a frame the left eye is drawn and the right one would be warped from the frame before
            if (warpCheck && kernelBlockMatch >= 0 && drawnEye == 0 && skipped.frame == Time.frameCount - 1 && Time.unscaledTime >= nextWarpCheckAt
                && checkReadsPending < 2)
            {
                if (record)
                {
                    nextWarpCheckAt = Time.unscaledTime + Mathf.Max(0.5f, warpCheckSeconds);
                    warpCheckFrame = Time.frameCount;
                }
                return "warp check";
            }
            return null;
        }

        private void Restore()
        {
            if (controlled != null)
                controlled.stereoTargetEye = StereoTargetEyeMask.Both;
            controlled = null;
            foreach (EyeCapture eye in eyes)
                eye.valid = false;
            haveEyeOffset = false;
            DetachDepthBeforeGlass();
            RestoreCameraMotion();
            ScopeLensReplay.End();
        }

        // Each render of the camera copies its depth texture at BeforeImageEffectsOpaque: complete there, and see-through glass drawn
        // after it (TraceSix points _CameraDepthTexture at a copy with its panes in it) isn't
        private void KeepDepthBeforeGlass(Camera camera)
        {
            int width = camera.pixelWidth, height = camera.pixelHeight;
            if (!seeThroughUsesDepthBehind || width <= 0 || height <= 0)
            {
                DetachDepthBeforeGlass();
                return;
            }
            if (depthBeforeGlass == null || depthBeforeGlass.width != width || depthBeforeGlass.height != height)
            {
                DetachDepthBeforeGlass();
                Destroy(ref depthBeforeGlass);
                depthBeforeGlass = MakeTarget("SPTVR AltEye depth before glass", width, height, GraphicsFormat.R32_SFloat, false, 0);
            }
            if (beforeGlassCamera == camera)
                return;
            DetachDepthBeforeGlass();
            if (beforeGlassCommands == null)
                beforeGlassCommands = new CommandBuffer { name = "SPTVR AltEye depth before glass" };
            beforeGlassCommands.Clear();
            beforeGlassCommands.SetRenderTarget(depthBeforeGlass);
            beforeGlassCommands.SetViewport(new Rect(0, 0, width, height));
            beforeGlassCommands.DrawProcedural(Matrix4x4.identity, material, PassDepthCopy, MeshTopology.Triangles, 3);
            beforeGlassCommands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            camera.AddCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, beforeGlassCommands);
            beforeGlassCamera = camera;
            Plugin.MyLog.LogInfo($"[AltEye] '{camera.name}': depth copied before see-through glass ({width}x{height}): what shows through a pane moves at the depth behind it");
        }

        private void DetachDepthBeforeGlass()
        {
            if (beforeGlassCamera != null && beforeGlassCommands != null)
                beforeGlassCamera.RemoveCommandBuffer(CameraEvent.BeforeImageEffectsOpaque, beforeGlassCommands);
            beforeGlassCamera = null;
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // At the end of each eye's render

        // Called right after the game's final step drew the eye's picture (Rendering's SSAAImpl.OnRenderImage postfix). flippedV = how
        // that step stored it (true = upside down in the eye image, uiCam turns it back; or into a texture of its own).
        internal static void AfterFinalImage(Camera camera, RenderTexture destination, bool flippedV)
        {
            AlternateEyes self = instance;
            if (self == null)
                return;
            self.RestoreCameraMotion();   // the capture reads the camera's own vectors (ObjectMotion takes them as they are)
            if (mode == Mode.Off || self.faulted || camera == null || camera != self.controlled || !self.IsStereo(camera))
                return;
            try
            {
                self.EyeFinished(camera, destination, flippedV);
            }
            catch (Exception exception)
            {
                self.Fault(exception);
            }
            ScopeLensReplay.End();
        }

        // While the headset camera is rendered: the view and projection of the eye left out of this frame, and the drawn eye's, to draw
        // the scope's lens for it (ScopeLensReplay). false = nothing to draw it for
        internal static bool SkippedEyeLensView(Camera camera, out Matrix4x4 skippedView, out Matrix4x4 skippedProjection, out Matrix4x4 drawnView, out Matrix4x4 drawnProjection)
        {
            skippedView = skippedProjection = drawnView = drawnProjection = Matrix4x4.identity;
            AlternateEyes self = instance;
            if (!scopeLensFresh || !Skipping || self == null || self.faulted || self.bothThisFrame || self.decidedFrame != Time.frameCount || !self.haveEyeOffset
                || self.material == null || self.material.passCount <= PassScopeLens
                || !OneEyeOf(camera, out Camera.StereoscopicEye drawnEye) || self.eyeThisFrame != (int)drawnEye)
                return false;
            EyeCapture skipped = self.eyes[1 - (int)drawnEye];
            if (!skipped.valid)
                return false;
            drawnView = camera.GetStereoViewMatrix(drawnEye);
            drawnProjection = camera.GetStereoProjectionMatrix(drawnEye);
            skippedView = self.FromDrawnToSkipped((int)drawnEye) * drawnView;
            skippedProjection = skipped.projection;
            return true;
        }

        private Matrix4x4 FromDrawnToSkipped(int drawnEye) => drawnEye == 0 ? leftToRight : leftToRight.inverse;

        // Right before the game camera's upscale (SSAAImpl.RenderImage prefix): with an eye skipped, the upscaler gets this eye's
        // vectors with things' own movement stretched to the eye's last drawing (its history's age)
        internal static void BeforeUpscale(Camera camera)
        {
            AlternateEyes self = instance;
            if (self == null)
                return;
            self.RestoreCameraMotion();
            if (!upscalerVectorsSpanLastDrawing || !Skipping || self.faulted || camera == null || camera != self.controlled || !self.IsStereo(camera)
                || self.kernelFixMotion < 0)
                return;
            try
            {
                self.FixUpscalerMotion(camera);
            }
            catch (Exception exception)
            {
                self.Fault(exception);
            }
        }

        // Right after it (postfix): the global back to the camera's own vectors
        internal static void AfterUpscale()
        {
            instance?.RestoreCameraMotion();
        }

        private void FixUpscalerMotion(Camera camera)
        {
            if (upscaler == null || upscalerCamera != camera)
            {
                upscalerCamera = camera;
                upscaler = camera.GetComponent<SSAAImpl>();
            }
            if (upscaler == null || !(upscaler.EnableFSR3 || upscaler.EnableFSR2 || (upscaler.EnableDLSS && !upscaler._failedToInitializeDLSS)))
                return;
            int eye = OneEyeOf(camera, out Camera.StereoscopicEye oneEye) ? (int)oneEye
                : camera.stereoActiveEye == Camera.MonoOrStereoscopicEye.Right ? 1 : 0;
            upscalesSeen++;
            // Unity's previous matrices for an eye are its last drawing's (measured): that capture, not yet overwritten by this render
            EyeCapture last = eyes[eye];
            int span = Time.frameCount - last.frame;
            if (!last.valid || last.camera != camera || span <= 1 || span > 3)
                return;
            Texture motion = Shader.GetGlobalTexture(CameraMotionId), depth = Shader.GetGlobalTexture(CameraDepthId);
            if (motion == null || depth == null || motion.width != depth.width || motion.height != depth.height)
                return;
            int width = motion.width, height = motion.height;
            if (motionFixed == null || motionFixed.width != width || motionFixed.height != height)
            {
                Destroy(ref motionFixed);
                motionFixed = MakeTarget("SPT-VR alternate eyes: upscaler motion vectors", width, height, GraphicsFormat.R16G16_SFloat, true, 0);
            }
            if (motionCommands == null)
                motionCommands = new CommandBuffer { name = "SPT-VR alternate eyes: upscaler motion vectors" };

            Camera.StereoscopicEye stereoEye = eye == 0 ? Camera.StereoscopicEye.Left : Camera.StereoscopicEye.Right;
            Matrix4x4 view = camera.GetStereoViewMatrix(stereoEye);
            Matrix4x4 projection = camera.GetStereoProjectionMatrix(stereoEye);
            Vector2 jitter = RasterJitter(camera, width, height);
            motionCommands.Clear();
            // The player's own parts: the rig carried them, and its moves since the eye's last drawing are known
            int frame = Time.frameCount;
            Matrix4x4 rig = NoteRig(camera, frame);
            bool byRig = ownPartsMoveWithRig && rigLastFrameIndex == frame - 1 && material.passCount > PassOwnPartsEarly;
            if (byRig)
            {
                EnsureShared(width, height);
                DrawOwnParts(motionCommands, camera, view, Jittered(projection, jitter, width, height), true);
                ownPartsFrame = frame;
                ownPartsEye = eye;
                ownPartsCamera = camera;
                ownPartsJitter = jitter;
                upscalesByRig++;
            }
            Matrix4x4 rigFrameToBefore = last.view * rigLastFrame;
            motionCommands.SetComputeMatrixParam(compute, NowToRigId, rig.inverse * view.inverse);
            motionCommands.SetComputeMatrixParam(compute, RigFrameToBeforeId, rigFrameToBefore);
            motionCommands.SetComputeMatrixParam(compute, BeforeToRigFrameId, rigFrameToBefore.inverse);
            motionCommands.SetComputeMatrixParam(compute, RigToBeforeId, last.view * last.rig);
            motionCommands.SetComputeTextureParam(compute, kernelFixMotion, MaskId, byRig ? (Texture)ownPartsDepth : Texture2D.blackTexture);
            motionCommands.SetComputeVectorParam(compute, SizeId, new Vector4(width, height, 1f / width, 1f / height));
            motionCommands.SetComputeVectorParam(compute, ZId, DepthTerms(camera));
            motionCommands.SetComputeVectorParam(compute, SrcProjId, ProjectionTerms(projection));
            motionCommands.SetComputeVectorParam(compute, DstProjId, ProjectionTerms(last.projection));
            motionCommands.SetComputeVectorParam(compute, JitterId, new Vector4(jitter.x, jitter.y, 0f, 0f));
            motionCommands.SetComputeMatrixParam(compute, NowToBeforeId, last.view * view.inverse);
            motionCommands.SetComputeVectorParam(compute, SpanId, new Vector4(span - 1, OwnMoveMinTexels, OwnMoveMaxTexels, byRig ? Mathf.Max(0.01f, objectMotionMaxMeters) : 0f));
            motionCommands.SetComputeTextureParam(compute, kernelFixMotion, MotionId, motion);
            motionCommands.SetComputeTextureParam(compute, kernelFixMotion, CamDepthId, depth);
            motionCommands.SetComputeTextureParam(compute, kernelFixMotion, MotionFixedId, motionFixed);
            motionCommands.DispatchCompute(compute, kernelFixMotion, Groups(width), Groups(height), 1);
            RenderTexture active = RenderTexture.active;
            UnityEngine.Graphics.ExecuteCommandBuffer(motionCommands);
            RenderTexture.active = active;

            motionOriginal = motion;
            Shader.SetGlobalTexture(CameraMotionId, motionFixed);
            UpscalerMotion = motionFixed;
            upscalesFixed++;
        }

        // The rig at this frame's render; the first call of a frame keeps the last frame's
        private Matrix4x4 NoteRig(Camera camera, int frame)
        {
            Transform rigTransform = camera.transform.parent;
            Matrix4x4 rig = rigTransform != null ? rigTransform.localToWorldMatrix : Matrix4x4.identity;
            if (frame != rigThisFrameIndex)
            {
                rigLastFrame = rigThisFrame;
                rigLastFrameIndex = rigThisFrameIndex;
                rigThisFrame = rig;
                rigThisFrameIndex = frame;
            }
            return rig;
        }

        private void RestoreCameraMotion()
        {
            if (motionOriginal != null)
                Shader.SetGlobalTexture(CameraMotionId, motionOriginal);
            motionOriginal = null;
            UpscalerMotion = null;
        }

        private void EyeFinished(Camera camera, RenderTexture destination, bool flippedV)
        {
            int frame = Time.frameCount;
            int eye = OneEyeOf(camera, out Camera.StereoscopicEye oneEye) ? (int)oneEye
                : camera.stereoActiveEye == Camera.MonoOrStereoscopicEye.Right ? 1 : 0;
            if (!loggedOneEye && AimedAtOneEye(camera))
            {
                loggedOneEye = true;
                Plugin.MyLog.LogInfo($"[AltEye] first one-eye frame: aimed at {camera.stereoTargetEye}, Unity says stereo {camera.stereoEnabled}, active eye {camera.stereoActiveEye}");
            }
            EyeCapture capture = eyes[eye];
            RenderTexture picture = destination != null ? destination : EyeImage(eye);
            Texture cameraDepth = Shader.GetGlobalTexture(CameraDepthId);
            if (picture == null || cameraDepth == null)
            {
                capture.valid = false;
                lastMissReason = picture == null ? "no eye image" : "no depth texture";
                return;
            }
            if (picture.antiAliasing > 1)
                throw new NotSupportedException($"the eye image has MSAA x{picture.antiAliasing}");

            Camera.StereoscopicEye stereoEye = eye == 0 ? Camera.StereoscopicEye.Left : Camera.StereoscopicEye.Right;
            Matrix4x4 view = camera.GetStereoViewMatrix(stereoEye);
            Matrix4x4 projection = camera.GetStereoProjectionMatrix(stereoEye);
            Matrix4x4 rig = NoteRig(camera, frame);
            int width = cameraDepth.width, height = cameraDepth.height;
            EnsureShared(width, height);
            EnsureCapture(capture, picture, width, height);
            if (!loggedSetup)
                LogSetup(camera, eye, picture, destination, cameraDepth, flippedV);

            commands.Clear();
            Vector4 size = new Vector4(width, height, 1f / width, 1f / height);
            commands.SetComputeVectorParam(compute, SizeId, size);

            // This eye: its picture, its own parts, its depth
            bool checking = eye == 1 && frame == warpCheckFrame && bothThisFrame && CheckWarp(camera, picture, view, rig, size, !flippedV);
            commands.CopyTexture(picture, capture.color);
            // The masks are drawn with the scene's jitter, so their texels line up with its depth
            Vector2 jitter = RasterJitter(camera, width, height);
            Matrix4x4 rasterProjection = Jittered(projection, jitter, width, height);
            bool ownPartsReady = ownPartsFrame == frame && ownPartsEye == eye && ownPartsCamera == camera && ownPartsJitter == jitter;
            if (!ownPartsReady)
                DrawOwnParts(commands, camera, view, rasterProjection, false);
            eyeRenders++;
            if (DrawScopeLens(camera, view, rasterProjection))
                lensRenders++;
            Texture cameraMotion = Shader.GetGlobalTexture(CameraMotionId);
            bool motionNow = cameraMotion != null;
            commands.SetComputeVectorParam(compute, ZId, DepthTerms(camera));
            commands.SetComputeVectorParam(compute, MotionSizeId, motionNow ? new Vector4(cameraMotion.width, cameraMotion.height, 1f, 0f) : Vector4.zero);
            commands.SetComputeTextureParam(compute, kernelCapture, CamDepthId, cameraDepth);
            commands.SetComputeTextureParam(compute, kernelCapture, MaskId, ownPartsDepth);
            // The copy from this render, when it was taken (attached to this camera, its size)
            bool depthBefore = beforeGlassCamera == camera && depthBeforeGlass != null && depthBeforeGlass.width == width && depthBeforeGlass.height == height;
            commands.SetComputeTextureParam(compute, kernelCapture, DepthBeforeId, depthBefore ? (Texture)depthBeforeGlass : cameraDepth);
            // A pane counts in front by 5 mm + 0.2% of the depth
            commands.SetComputeVectorParam(compute, BeforeId, new Vector4(depthBefore ? 1f : 0f, 0.002f, 0.005f, 0f));
            commands.SetComputeTextureParam(compute, kernelCapture, LensId, lensDepth);
            commands.SetComputeTextureParam(compute, kernelCapture, DepthOutId, capture.depth);
            commands.SetComputeTextureParam(compute, kernelCapture, MotionId, motionNow ? cameraMotion : Texture2D.blackTexture);
            commands.SetComputeTextureParam(compute, kernelCapture, MotionOutId, capture.motion);
            commands.DispatchCompute(compute, kernelCapture, Groups(width), Groups(height), 1);

            // The motion vector check reads this capture against the views before it
            bool gathering = false;
            MotionCheck check = default;
            Texture motion = checkMotionVectors && Time.unscaledTime >= nextGatherAt && gathersPending < 2 ? cameraMotion : null;
            if (motion != null && capture.valid && eyes[1 - eye].valid && haveEyeOffset)
            {
                check = MakeMotionCheck(eye, view, projection, width, height);
                commands.SetComputeVectorParam(compute, GatherSizeId, new Vector4(GatherCells, GatherCells, motion.width, motion.height));
                commands.SetComputeTextureParam(compute, kernelGather, SrcDepthId, capture.depth);
                commands.SetComputeTextureParam(compute, kernelGather, MotionId, motion);
                commands.SetComputeTextureParam(compute, kernelGather, GatherId, gather);
                commands.DispatchCompute(compute, kernelGather, Groups(GatherCells), Groups(GatherCells), 1);
                gathering = true;
            }

            // The eye skipped this frame
            bool countingObjects = false, countingCross = false;
            if (!bothThisFrame && decidedFrame == frame && eyeThisFrame == eye)
            {
                string miss = WarpSkippedEye(camera, eye, view, projection, jitter, rig, motionNow, size, !flippedV, out countingObjects, out countingCross);
                if (miss == null)
                    warps++;
                else
                {
                    warpsMissed++;
                    lastMissReason = miss;
                }
            }

            commands.SetViewProjectionMatrices(camera.worldToCameraMatrix, camera.projectionMatrix);
            RenderTexture active = RenderTexture.active;
            UnityEngine.Graphics.ExecuteCommandBuffer(commands);
            RenderTexture.active = active;

            if (gathering)
            {
                gathersPending++;
                nextGatherAt = Time.unscaledTime + 0.25f;
                AsyncGPUReadback.Request(gather, 0, request => MotionRead(request, check));
            }
            if (checking)
            {
                checkReadsPending++;
                AsyncGPUReadback.Request(checkResults, CheckRead);
            }
            if (countingObjects)
            {
                objectReadsPending++;
                nextObjectReadAt = Time.unscaledTime + 0.25f;
                AsyncGPUReadback.Request(objectCount, ObjectCountRead);
            }
            if (countingCross)
            {
                crossReadsPending++;
                nextCrossReadAt = Time.unscaledTime + 0.25f;
                AsyncGPUReadback.Request(crossCount, CrossCountRead);
            }

            capture.previousView = capture.view;
            capture.previousRig = capture.rig;
            capture.rigFrameBefore = rigLastFrame;
            capture.hasRigFrameBefore = rigLastFrameIndex == frame - 1;
            capture.previousFrame = capture.valid ? capture.frame : -1;
            capture.hasMotion = motionNow;
            capture.view = view;
            capture.projection = projection;
            capture.rig = rig;
            if (decisionPoseFrame == frame)
            {
                capture.headPosition = decisionHeadPosition;
                capture.headRotation = decisionHeadRotation;
            }
            else
                HeadWorldPose(camera, out capture.headPosition, out capture.headRotation);
            capture.topRowFirst = !flippedV;
            capture.jitter = jitter;
            capture.frame = frame;
            capture.camera = camera;
            capture.valid = true;

            // The eye-to-eye offset, from a frame both eyes were drawn in
            if (eye == 1 && eyes[0].valid && eyes[0].frame == frame)
            {
                leftToRight = view * eyes[0].view.inverse;
                haveEyeOffset = true;
                eyeOffsetAt = Time.unscaledTime;
                if (!loggedEyeOffset)
                {
                    loggedEyeOffset = true;
                    Vector3 apart = leftToRight.GetColumn(3);
                    float cant = Vector3.Angle(Vector3.forward, leftToRight.MultiplyVector(Vector3.forward));
                    Plugin.MyLog.LogInfo($"[AltEye] eye offset measured: {apart.magnitude * 1000f:0.0} mm apart, turned {cant:0.00} deg to each other");
                }
            }
        }

        // Moves the skipped eye's last picture to where that eye is now and draws it into its eye image. null = done, else why not.
        // countingObjects / countingCross: object motion / cross-eye ran and their counts are read back this frame.
        // drawnTopRowFirst: the layout of the drawn eye's picture of this frame (its capture's color by now; cross-eye reads it).
        // The warp check passes its own target and layout, which object motion and cross-eye (variant, -1 = the switches and the
        // mode) and freshCaptured: the drawn eye's capture already holds this frame (its drawing before is in its previous* fields).
        // Cross-eye reads lensDepth as the drawn eye's: drawn this frame for it, before the next eye's DrawScopeLens.
        private string WarpSkippedEye(Camera camera, int drawnEye, Matrix4x4 drawnView, Matrix4x4 drawnProjection, Vector2 drawnJitter, Matrix4x4 rigNow, bool motionNow, Vector4 size,
            bool drawnTopRowFirst, out bool countingObjects, out bool countingCross, RenderTexture target = null, bool targetTopRowFirst = true,
            bool freshCaptured = false, int variant = -1, MaterialPropertyBlock properties = null)
        {
            countingObjects = false;
            countingCross = false;
            int skippedEye = 1 - drawnEye;
            EyeCapture old = eyes[skippedEye];
            if (!old.valid || !haveEyeOffset)
                return "no picture of the skipped eye";
            if (old.depth.width != (int)size.x || old.depth.height != (int)size.y)
                return "size changed";
            RenderTexture eyeImage = target != null ? target : EyeImage(skippedEye);
            if (eyeImage == null)
                return "no eye image for the skipped eye";
            if (target == null && eyeImage == EyeImage(drawnEye))
                return "both eyes share one eye image";

            Matrix4x4 drawnToSkipped = FromDrawnToSkipped(drawnEye);
            Matrix4x4 targetView = drawnToSkipped * drawnView;
            Matrix4x4 sourceToWorld = old.view.inverse;
            Matrix4x4 worldMove = targetView * sourceToWorld;
            Matrix4x4 rigMove = ownPartsMoveWithRig ? targetView * rigNow * old.rig.inverse * sourceToWorld : worldMove;
            Matrix4x4 rotationBack = old.view * targetView.inverse;
            Vector4 projectionTerms = ProjectionTerms(old.projection);
            int width = (int)size.x, height = (int)size.y;

            commands.SetComputeMatrixParam(compute, WorldMoveId, worldMove);
            commands.SetComputeMatrixParam(compute, RigMoveId, rigMove);
            commands.SetComputeMatrixParam(compute, RotBackId, rotationBack);
            commands.SetComputeVectorParam(compute, SrcProjId, projectionTerms);
            commands.SetComputeVectorParam(compute, DstProjId, projectionTerms);
            commands.SetComputeVectorParam(compute, FillId, new Vector4(Mathf.Clamp(gapSearch, 1, 64), gapsStretchBackground ? 1f : 0f, 0, 0));
            commands.SetComputeVectorParam(compute, EdgeId, new Vector4(edgesMoveWithNearer ? 1f : 0f, sameSurfaceShare, sameSurfaceMeters, Mathf.Clamp(edgeReach, 1, 3)));
            bool addMoves = MoveObjects(camera, drawnEye, drawnView, drawnProjection, rigNow, motionNow, old, size, freshCaptured, variant, out countingObjects);
            commands.SetComputeVectorParam(compute, ObjId, new Vector4(0f, 0f, 0f, addMoves ? 1f : 0f));   // the warp reads w only
            commands.SetComputeVectorParam(compute, CrossOptionsId, Vector4.zero);
            commands.SetComputeVectorParam(compute, JitterId, new Vector4(old.jitter.x, old.jitter.y, 0f, 0f));

            commands.SetComputeTextureParam(compute, kernelClear, KeyId, key);
            commands.DispatchCompute(compute, kernelClear, Groups(width), Groups(height), 1);
            commands.SetComputeTextureParam(compute, kernelScatterDepth, SrcDepthId, old.depth);
            commands.SetComputeTextureParam(compute, kernelScatterDepth, KeyId, key);
            commands.SetComputeTextureParam(compute, kernelScatterDepth, ObjMoveInId, objectMove);
            commands.SetComputeTextureParam(compute, kernelScatterDepth, LensInId, lensDepth);
            commands.DispatchCompute(compute, kernelScatterDepth, Groups(width), Groups(height), 1);
            commands.SetComputeTextureParam(compute, kernelScatterShift, SrcDepthId, old.depth);
            commands.SetComputeTextureParam(compute, kernelScatterShift, KeyId, key);
            commands.SetComputeTextureParam(compute, kernelScatterShift, ShiftId, shift);
            commands.SetComputeTextureParam(compute, kernelScatterShift, ObjMoveInId, objectMove);
            commands.SetComputeTextureParam(compute, kernelScatterShift, LensInId, lensDepth);
            commands.DispatchCompute(compute, kernelScatterShift, Groups(width), Groups(height), 1);
            commands.SetComputeTextureParam(compute, kernelFill, KeyInId, key);
            commands.SetComputeTextureParam(compute, kernelFill, ShiftInId, shift);
            commands.SetComputeTextureParam(compute, kernelFill, ShiftOutId, shiftFilled);
            commands.DispatchCompute(compute, kernelFill, Groups(width), Groups(height), 1);

            // Cross-eye: the drawn eye's picture of this frame moved across to the skipped eye by its depth. The same instant, so own
            // parts and the world move alike and nothing moves by itself; the key stays empty where the drawn eye can't see.
            EyeCapture fresh = eyes[drawnEye];
            bool cross = crossPassAvailable && (variant < 0 ? CrossMode : variant == CrossVariant)
                && fresh.depth != null && fresh.depth.width == width && fresh.depth.height == height && fresh.color != null;
            bool hybrid = cross && variant < 0 && mode == Mode.AlternatingHybrid;
            if (cross)
            {
                commands.SetComputeMatrixParam(compute, WorldMoveId, drawnToSkipped);
                commands.SetComputeMatrixParam(compute, RigMoveId, drawnToSkipped);
                commands.SetComputeMatrixParam(compute, RotBackId, drawnToSkipped.inverse);
                commands.SetComputeMatrixParam(compute, TargetToDrawnId, drawnToSkipped.inverse);
                commands.SetComputeVectorParam(compute, SrcProjId, ProjectionTerms(drawnProjection));
                commands.SetComputeVectorParam(compute, DstProjId, projectionTerms);
                commands.SetComputeVectorParam(compute, ObjId, Vector4.zero);
                commands.SetComputeVectorParam(compute, CrossOptionsId, new Vector4(scopeLensInDepth ? 1f : 0f, crossKeepHidden ? 1f : 0f, crossRefuseMoved ? 1f : 0f, Mathf.Clamp(OutlineTexels(hybrid), 0, 8)));
                // Hybrid uses this picture only for the player's parts: edge texels riding with them would bring the drawn eye's view of
                // what is behind them along (a halo); moved as what is behind, their colour (the nearer edge) lands a parallax away, a thin
                // copy of the outline where a part is behind (the sleeve behind the rail). Dropped: the last picture shows there
                if (hybrid && hybridStripFromOwnPicture)
                    commands.SetComputeVectorParam(compute, EdgeId, new Vector4(2f, sameSurfaceShare, sameSurfaceMeters, Mathf.Clamp(edgeReach, 1, 3)));
                commands.SetComputeVectorParam(compute, RefuseId, new Vector4(Mathf.Clamp(crossRefuseSearch, 0, 4), 0f, 0f, 0f));
                commands.SetComputeVectorParam(compute, HybridId, new Vector4(hybrid ? 1f : 0f, 0f, 0f, 0f));
                commands.SetComputeVectorParam(compute, JitterId, new Vector4(drawnJitter.x, drawnJitter.y, drawnJitter.x, drawnJitter.y));
                commands.SetComputeTextureParam(compute, kernelClear, KeyId, crossKey);
                commands.DispatchCompute(compute, kernelClear, Groups(width), Groups(height), 1);
                commands.SetComputeTextureParam(compute, kernelScatterDepth, SrcDepthId, fresh.depth);
                commands.SetComputeTextureParam(compute, kernelScatterDepth, KeyId, crossKey);
                commands.SetComputeTextureParam(compute, kernelScatterDepth, ObjMoveInId, objectMove);
                commands.SetComputeTextureParam(compute, kernelScatterDepth, LensInId, lensDepth);
                commands.DispatchCompute(compute, kernelScatterDepth, Groups(width), Groups(height), 1);
                commands.SetComputeTextureParam(compute, kernelScatterShift, SrcDepthId, fresh.depth);
                commands.SetComputeTextureParam(compute, kernelScatterShift, KeyId, crossKey);
                commands.SetComputeTextureParam(compute, kernelScatterShift, ShiftId, crossShift);
                commands.SetComputeTextureParam(compute, kernelScatterShift, ObjMoveInId, objectMove);
                commands.SetComputeTextureParam(compute, kernelScatterShift, LensInId, lensDepth);
                commands.DispatchCompute(compute, kernelScatterShift, Groups(width), Groups(height), 1);
                // Its gaps: the background next to them
                commands.SetComputeTextureParam(compute, kernelFill, KeyInId, crossKey);
                commands.SetComputeTextureParam(compute, kernelFill, ShiftInId, crossShift);
                commands.SetComputeTextureParam(compute, kernelFill, ShiftOutId, crossShiftFilled);
                commands.DispatchCompute(compute, kernelFill, Groups(width), Groups(height), 1);
                // Per texel: moved across, the skipped eye's last picture, or that background
                countingCross = variant < 0 && report && Time.unscaledTime >= nextCrossReadAt && crossReadsPending < 2;
                if (countingCross)
                    commands.SetBufferData(crossCount, crossCountZeros);
                commands.SetComputeTextureParam(compute, kernelCrossChoose, KeyInId, key);
                commands.SetComputeTextureParam(compute, kernelCrossChoose, CrossKeyInId, crossKey);
                commands.SetComputeTextureParam(compute, kernelCrossChoose, DrawnDepthId, fresh.depth);
                commands.SetComputeTextureParam(compute, kernelCrossChoose, ChoiceId, crossChoice);
                commands.SetComputeBufferParam(compute, kernelCrossChoose, CrossCountId, crossCount);
                commands.DispatchCompute(compute, kernelCrossChoose, Groups(width), Groups(height), 1);
                commands.SetComputeVectorParam(compute, CrossOptionsId, Vector4.zero);
            }

            // The eye image is stored upside down when a later camera (uiCam) draws over it: it turns it back
            bool eyeImageTopRowFirst = target != null ? targetTopRowFirst : !TarkovVR.Patches.Visuals.Rendering.EyeImageDrawnOver(camera);
            if (properties == null)
                properties = drawProperties;
            properties.Clear();
            properties.SetTexture(ShiftInId, shiftFilled);
            properties.SetTexture(KeyInId, key);
            properties.SetTexture(ColorId, old.color);
            properties.SetVector(SizeId, size);
            properties.SetVector(OutId, new Vector4(eyeImage.width, eyeImage.height, eyeImageTopRowFirst ? 1f : 0f, old.topRowFirst ? 1f : 0f));
            properties.SetVector(DebugId, new Vector4(showGaps && target == null ? 1f : 0f, hybrid ? 1f : 0f, 0, 0));
            if (cross)
            {
                properties.SetTexture(ChoiceInId, crossChoice);
                properties.SetTexture(CrossShiftInId, crossShiftFilled);
                properties.SetTexture(CrossColorId, fresh.color);
                properties.SetVector(CrossId, new Vector4(drawnTopRowFirst ? 1f : 0f, 0f, 0f, 0f));
                properties.SetTexture(CrossKeyInId, crossKey);
                properties.SetTexture(DrawnDepthId, fresh.depth);
                properties.SetVector(TrimId, new Vector4(hybrid && hybridTrimPartEdges ? 1f : 0f, drawnJitter.x, drawnJitter.y, 0f));
                properties.SetMatrix(TargetToDrawnId, drawnToSkipped.inverse);
                properties.SetMatrix(DrawnToTargetId, drawnToSkipped);
                properties.SetVector(DstProjId, projectionTerms);
                properties.SetVector(SrcProjId, ProjectionTerms(drawnProjection));
                properties.SetVector(ExactId, new Vector4(exactPartShift ? 1f : 0f, ExactPartSteps, 0f, 0f));
                properties.SetVector(EdgeId, new Vector4(0f, sameSurfaceShare, sameSurfaceMeters, 0f));
            }
            commands.SetRenderTarget(eyeImage);
            // Still inside the camera's render: its viewport (rect = the upscaler's render share, 2/3 of the eye image) would clip the draw
            commands.SetViewport(new Rect(0, 0, eyeImage.width, eyeImage.height));
            commands.DrawProcedural(Matrix4x4.identity, material, cross ? PassCrossEye : PassDraw, MeshTopology.Triangles, 3, 1, properties);
            // The scope's lens as this eye sees it now, over its last picture's
            if (target == null && ScopeLensReplay.Finished(out RenderTexture lensPicture, out RenderTexture lensCoverage))
            {
                if (lensProperties == null)
                    lensProperties = new MaterialPropertyBlock();
                lensProperties.Clear();
                lensProperties.SetTexture(LensPictureId, lensPicture);
                lensProperties.SetTexture(LensCoverageId, lensCoverage);
                lensProperties.SetVector(OutId, new Vector4(eyeImage.width, eyeImage.height, eyeImageTopRowFirst ? 1f : 0f, 0f));
                lensProperties.SetVector(DebugId, new Vector4(showGaps ? 1f : 0f, 0f, 0f, 0f));
                commands.DrawProcedural(Matrix4x4.identity, material, PassScopeLens, MeshTopology.Triangles, 3, 1, lensProperties);
            }
            return null;
        }

        // How each surface in the skipped eye's picture moved by itself since (into objectMove, source eye space). The drawn eye's
        // capture still holds its PREVIOUS drawing's view / rig / frame here (its depth and vectors are this frame's). false = none.
        private bool MoveObjects(Camera camera, int drawnEye, Matrix4x4 drawnView, Matrix4x4 drawnProjection, Matrix4x4 rigNow, bool motionNow,
            EyeCapture old, Vector4 size, bool freshCaptured, int variant, out bool countingObjects)
        {
            countingObjects = false;
            if (!(variant < 0 ? objectMotion : variant != 0) || kernelObjectMotion < 0)
                return false;
            int frame = Time.frameCount;
            EyeCapture fresh = eyes[drawnEye];
            Matrix4x4 freshView = freshCaptured ? fresh.previousView : fresh.view;
            Matrix4x4 freshRig = freshCaptured ? fresh.previousRig : fresh.rig;
            int freshFrame = freshCaptured ? fresh.previousFrame : fresh.frame;
            // Unity's vectors: the head's part spans the eye's own last drawing (2 frames with an eye skipped), a thing's own movement
            // one frame (object matrices and skinned poses are kept once a frame). The rig's carry is taken off over the latter.
            bool oneFrame = variant < 0 ? objectVectorsOneFrame : variant != 2;
            bool freshUsable = objectMotionFromDrawnEye && motionNow && fresh.valid && fresh.camera == camera && freshFrame >= 0 && freshFrame < frame
                && (!oneFrame || rigLastFrameIndex == frame - 1);
            bool keptUsable = old.hasMotion && old.previousFrame >= 0 && old.frame > old.previousFrame && (!oneFrame || old.hasRigFrameBefore);
            if (!freshUsable && !keptUsable)
                return false;
            Matrix4x4 freshRigBefore = oneFrame ? rigLastFrame : freshRig;
            Matrix4x4 keptRigBefore = oneFrame ? old.rigFrameBefore : old.previousRig;
            int freshSpan = oneFrame ? 1 : frame - freshFrame;
            int keptSpan = oneFrame ? 1 : old.frame - old.previousFrame;

            Matrix4x4 sourceToWorld = old.view.inverse;
            Matrix4x4 drawnToWorld = drawnView.inverse;
            commands.SetComputeMatrixParam(compute, SrcToFreshId, drawnView * sourceToWorld);
            commands.SetComputeMatrixParam(compute, SrcToFreshRigId, drawnView * rigNow * old.rig.inverse * sourceToWorld);
            commands.SetComputeMatrixParam(compute, FreshToFreshPrevId, freshView * drawnToWorld);
            // The player's parts back then: carried back by the rig (walking, they were a frame of it nearer the old view than a still point)
            commands.SetComputeMatrixParam(compute, FreshToFreshPrevRigId, freshView * freshRigBefore * rigNow.inverse * drawnToWorld);
            commands.SetComputeMatrixParam(compute, FreshToSrcId, old.view * drawnToWorld);
            commands.SetComputeMatrixParam(compute, FreshPrevToSrcId, old.view * freshView.inverse);
            commands.SetComputeMatrixParam(compute, RigSpanFreshId, old.view * rigNow * freshRigBefore.inverse * sourceToWorld);
            commands.SetComputeMatrixParam(compute, SrcToSrcPrevId, old.previousView * sourceToWorld);
            commands.SetComputeMatrixParam(compute, SrcToSrcPrevRigId, old.previousView * keptRigBefore * old.rig.inverse * sourceToWorld);
            commands.SetComputeMatrixParam(compute, SrcPrevToSrcId, old.view * old.previousView.inverse);
            commands.SetComputeMatrixParam(compute, RigSpanKeptId, old.view * old.rig * keptRigBefore.inverse * sourceToWorld);
            commands.SetComputeVectorParam(compute, FreshProjId, ProjectionTerms(drawnProjection));
            // Both moves scaled to the time from the skipped eye's picture to now
            float sincePicture = frame - old.frame;
            commands.SetComputeVectorParam(compute, ObjSpanId, new Vector4(
                freshUsable ? sincePicture / freshSpan : 0f,
                keptUsable ? sincePicture / keptSpan : 0f,
                Mathf.Max(0f, sameSurfaceShare), Mathf.Max(0f, sameSurfaceMeters)));
            commands.SetComputeVectorParam(compute, ObjLimitId, new Vector4(Mathf.Max(0f, objectMotionMinMeters) * sincePicture,
                Mathf.Max(0f, objectMotionMaxMeters) * sincePicture, Mathf.Max(0f, objectMotionMaxDepth), 0f));
            commands.SetComputeVectorParam(compute, ObjId, new Vector4(freshUsable ? 1f : 0f, keptUsable ? 1f : 0f, Mathf.Clamp(objectMotionLookups, 1, 8), 1f));

            commands.SetComputeTextureParam(compute, kernelObjectMotion, SrcDepthId, old.depth);
            commands.SetComputeTextureParam(compute, kernelObjectMotion, FreshDepthId, fresh.depth);
            commands.SetComputeTextureParam(compute, kernelObjectMotion, FreshMotionId, fresh.motion);
            commands.SetComputeTextureParam(compute, kernelObjectMotion, KeptMotionId, old.motion);
            commands.SetComputeTextureParam(compute, kernelObjectMotion, ObjMoveId, objectMove);
            commands.SetComputeBufferParam(compute, kernelObjectMotion, ObjCountId, objectCount);
            commands.SetBufferData(objectCount, objectCountZeros);
            int width = (int)size.x, height = (int)size.y;
            commands.DispatchCompute(compute, kernelObjectMotion, Groups(width), Groups(height), 1);
            countingObjects = variant < 0 && report && Time.unscaledTime >= nextObjectReadAt && objectReadsPending < 2;
            return true;
        }

        private void ObjectCountRead(AsyncGPUReadbackRequest request)
        {
            objectReadsPending = Mathf.Max(0, objectReadsPending - 1);
            if (request.hasError || !Skipping)
                return;
            NativeArray<uint> counts = request.GetData<uint>();
            for (int index = 0; index < objectTotals.Length && index < counts.Length; index++)
                objectTotals[index] += counts[index];
            objectReads++;
        }

        private void CrossCountRead(AsyncGPUReadbackRequest request)
        {
            crossReadsPending = Mathf.Max(0, crossReadsPending - 1);
            if (request.hasError || !CrossMode)
                return;
            NativeArray<uint> counts = request.GetData<uint>();
            for (int index = 0; index < crossTotals.Length && index < counts.Length; index++)
                crossTotals[index] += counts[index];
            crossReads++;
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // The warp check

        // On a check frame (both eyes drawn, the right one second): the right eye's picture from the frame before, warped to now with
        // the left eye as the drawn one, once per variant, each compared block by block with the right eye as drawn. Before this
        // eye's capture is overwritten. false = not run.
        private bool CheckWarp(Camera camera, RenderTexture picture, Matrix4x4 rightView, Matrix4x4 rigNow, Vector4 size, bool topRowFirst)
        {
            int frame = Time.frameCount;
            EyeCapture left = eyes[0], right = eyes[1];
            if (!haveEyeOffset || !left.valid || left.frame != frame || !right.valid || right.frame != frame - 1 || right.camera != camera)
            {
                checkMiss = "no pictures to compare";
                return false;
            }
            EnsureCheckTargets(picture);
            // How far the right eye's view from the measured eye offset is from the one it was drawn with
            Matrix4x4 offBy = rightView * (leftToRight * left.view).inverse;
            checkOffsetMm.Add(((Vector3)offBy.GetColumn(3)).magnitude * 1000f);
            checkOffsetDeg.Add(Vector3.Angle(Vector3.forward, offBy.MultiplyVector(Vector3.forward)));

            commands.CopyTexture(picture, checkDrawn);
            for (int variant = 0; variant < CheckVariants; variant++)
            {
                if (variant == CrossVariant && !crossPassAvailable)
                    continue;
                if (checkProperties[variant] == null)
                    checkProperties[variant] = new MaterialPropertyBlock();
                string miss = WarpSkippedEye(camera, 0, left.view, left.projection, left.jitter, rigNow, left.hasMotion, size, left.topRowFirst, out _, out _, checkImage, topRowFirst,
                    true, variant, checkProperties[variant]);
                if (miss != null)
                {
                    checkMiss = miss;
                    return false;
                }
                commands.SetComputeVectorParam(compute, BmId, new Vector4(picture.width, picture.height, CheckBlocks, variant * CheckBlocks * CheckBlocks));
                commands.SetComputeVectorParam(compute, BmLayoutId, new Vector4(topRowFirst ? 1f : 0f, 0f, 0f, 0f));
                commands.SetComputeTextureParam(compute, kernelBlockMatch, BmDrawnId, checkDrawn);
                commands.SetComputeTextureParam(compute, kernelBlockMatch, BmWarpedId, checkImage);
                commands.SetComputeTextureParam(compute, kernelBlockMatch, SrcDepthId, right.depth);
                commands.SetComputeBufferParam(compute, kernelBlockMatch, BmOutId, checkResults);
                commands.DispatchCompute(compute, kernelBlockMatch, CheckBlocks, CheckBlocks, 1);
            }
            return true;
        }

        private void CheckRead(AsyncGPUReadbackRequest request)
        {
            checkReadsPending = Mathf.Max(0, checkReadsPending - 1);
            if (request.hasError || !Skipping)
                return;
            NativeArray<Vector4> blocks = request.GetData<Vector4>();
            int perVariant = CheckBlocks * CheckBlocks;
            for (int variant = 0; variant < CheckVariants; variant++)
            {
                if (variant == CrossVariant && !crossPassAvailable)
                    continue;
                for (int index = 0; index < perVariant; index++)
                {
                    Vector4 block = blocks[variant * perVariant + index];
                    int kind = (int)block.z;
                    if ((kind & 3) == 0)
                        continue;
                    bool beyond = kind >= 4;
                    float offBy = beyond ? CheckRange + 1f : new Vector2(block.x, block.y).magnitude;
                    if ((kind & 3) == 1)
                    {
                        checkStill[variant].Add(offBy);
                        if (beyond)
                            checkStillBeyond[variant]++;
                        else if (variant == 1)
                        {
                            checkStillSum += new Vector2(block.x, block.y);
                            checkStillCount++;
                        }
                    }
                    else
                    {
                        checkOwn[variant].Add(offBy);
                        if (beyond)
                            checkOwnBeyond[variant]++;
                    }
                }
            }
            checkReads++;
        }

        private string CheckReport()
        {
            if (checkReads == 0)
                return checkMiss != null ? $" | warp check: not run ({checkMiss})" : "";
            string Variants(List<float>[] offsets, int[] beyond)
            {
                var text = new System.Text.StringBuilder();
                for (int variant = 0; variant < CheckVariants; variant++)
                {
                    int count = offsets[variant].Count;
                    text.Append(variant == 0 ? "" : " / ").Append(count == 0 ? "-" : $"{Median(offsets[variant]):0.00}");
                    if (count > 0 && beyond[variant] > 0)
                        text.Append($" ({100f * beyond[variant] / count:0}% past {CheckRange:0})");
                }
                return text.ToString();
            }
            Vector2 mean = checkStillCount > 0 ? checkStillSum / checkStillCount : Vector2.zero;
            return $" | warp check ({checkReads} frames, px off in the eye image, median; object motion off / 1 frame / 2 frames / cross-eye): "
                + $"still world {Variants(checkStill, checkStillBeyond)} ({checkStill[1].Count} blocks, mean x {mean.x:0.00} y {mean.y:0.00}), "
                + $"own parts {Variants(checkOwn, checkOwnBeyond)} ({checkOwn[1].Count} blocks); eye offset off by {Median(checkOffsetMm):0.0} mm {Median(checkOffsetDeg):0.00} deg";
        }

        private void ClearCheckReport()
        {
            for (int variant = 0; variant < CheckVariants; variant++)
            {
                checkStill[variant].Clear();
                checkOwn[variant].Clear();
                checkStillBeyond[variant] = checkOwnBeyond[variant] = 0;
            }
            checkStillSum = Vector2.zero;
            checkStillCount = checkReads = 0;
            checkOffsetMm.Clear();
            checkOffsetDeg.Clear();
            checkMiss = null;
        }

        private void EnsureCheckTargets(RenderTexture picture)
        {
            if (checkImage == null || checkImage.width != picture.width || checkImage.height != picture.height || checkImage.graphicsFormat != picture.graphicsFormat)
            {
                Destroy(ref checkImage);
                Destroy(ref checkDrawn);
                checkImage = PictureCopy(picture, "SPT-VR alternate eyes: warp check, warped");
                checkDrawn = PictureCopy(picture, "SPT-VR alternate eyes: warp check, drawn");
            }
            if (checkResults == null)
                checkResults = new ComputeBuffer(CheckVariants * CheckBlocks * CheckBlocks, 16);
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // The player's own body, gear, hands and gun

        // Draws them alone into ownPartsDepth (linear depth) from this eye's view. midRender = the camera's own view / projection stay
        // set (Tarkov still draws with them after)
        private void DrawOwnParts(CommandBuffer target, Camera camera, Matrix4x4 view, Matrix4x4 projection, bool midRender)
        {
            target.SetRenderTarget(ownPartsDepth);
            target.SetViewport(new Rect(0, 0, ownPartsDepth.width, ownPartsDepth.height));
            target.ClearRenderTarget(true, true, Color.clear);
            ownPartsDrawn = 0;
            ownPartsFrame = -1;
            if (!ownPartsMoveWithRig)
                return;
            if (Time.unscaledTime >= ownPartsAt)
                FindOwnParts(camera);
            if (midRender)
            {
                target.SetGlobalMatrix(PartViewId, view);
                target.SetGlobalMatrix(PartClipId, GL.GetGPUProjectionMatrix(projection, true) * view);
            }
            else
                target.SetViewProjectionMatrices(view, projection);
            int pass = midRender ? PassOwnPartsEarly : PassOwnParts;
            int cullingMask = camera.cullingMask;
            foreach (OwnPart part in ownParts)
            {
                Renderer renderer = part.renderer;
                if (renderer == null || !renderer.enabled || !renderer.isVisible || renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly
                    || (cullingMask & (1 << renderer.gameObject.layer)) == 0)
                    continue;
                renderer.GetSharedMaterials(materialScratch);
                int subMeshes = Mathf.Min(part.subMeshes, materialScratch.Count);
                for (int subMesh = 0; subMesh < subMeshes; subMesh++)
                {
                    Material partMaterial = materialScratch[subMesh];
                    if (partMaterial == null || partMaterial.renderQueue >= 2500)   // transparent: not in the depth
                        continue;
                    target.DrawRenderer(renderer, material, subMesh, pass);
                    ownPartsDrawn++;
                }
            }
        }

        // A scope's lens alone into lensDepth (linear depth) from this eye's view. Tarkov draws it over the finished picture (SSAAPropagator,
        // after the upscaler), so the scene's depth there is whatever is behind it. true = drawn.
        private bool DrawScopeLens(Camera camera, Matrix4x4 view, Matrix4x4 projection)
        {
            commands.SetRenderTarget(lensDepth);
            commands.SetViewport(new Rect(0, 0, lensDepth.width, lensDepth.height));
            commands.ClearRenderTarget(true, true, Color.clear);
            Renderer lens = scopeLensInDepth ? ScopeLens(camera) : null;
            if (lens == null)
                return false;
            commands.SetViewProjectionMatrices(view, projection);
            commands.DrawRenderer(lens, material, 0, PassOwnParts);
            return true;
        }

        // The scene's raster jitter this frame, in depth texels (row 0 = the bottom). VRJitterComponent shifts the raster only under FSR3 /
        // DLSS, through _JitterOffsets in BSG's shaders (measured: +y = a texel sees a point higher in the view); its CurrentJitter is
        // stale when off.
        private Vector2 RasterJitter(Camera camera, int width, int height)
        {
            if (!depthJitterCorrection || camera.pixelWidth <= 0 || camera.pixelHeight <= 0)
                return Vector2.zero;
            if (upscaler == null || upscalerCamera != camera)
            {
                upscalerCamera = camera;
                upscaler = camera.GetComponent<SSAAImpl>();
            }
            if (upscaler == null || !(upscaler.EnableFSR3 || upscaler.EnableDLSS))
                return Vector2.zero;
            Vector2 pixels = TarkovVR.Patches.Upscalers.VRJitterComponent.CurrentJitter;
            return new Vector2(pixels.x * width / camera.pixelWidth, pixels.y * height / camera.pixelHeight);
        }

        // The projection that rasterises like the jittered scene: _JitterOffsets is Tarkov's m02 / m12 addition
        private static Matrix4x4 Jittered(Matrix4x4 projection, Vector2 jitter, int width, int height)
        {
            projection.m02 += 2f * jitter.x / width;
            projection.m12 += 2f * jitter.y / height;
            return projection;
        }

        // The lens SSAAPropagator draws this frame (its own condition), else null
        private Renderer ScopeLens(Camera camera)
        {
            if (propagator == null || propagatorCamera != camera)
            {
                propagatorCamera = camera;
                propagator = camera.GetComponent<SSAAPropagator>();
            }
            return propagator != null && !propagator._thermalVisionIsOn ? propagator._opticLensRenderer : null;
        }

        // Every mesh under the player, the rig and the hands controller (the held gun / knife / grenade: VRPlayerManager places that
        // object in world space, it is under neither), twice a second
        private void FindOwnParts(Camera camera)
        {
            ownPartsAt = Time.unscaledTime + 0.5f;
            ownParts.Clear();
            rendererSeen.Clear();
            var player = VRGlobals.player;
            AddOwnParts(player != null && player.Transform != null ? player.Transform.Original : null);
            AddOwnParts(camera.transform.parent);
            AddOwnParts(player != null && player.HandsController != null && player.HandsController.ControllerGameObject != null
                ? player.HandsController.ControllerGameObject.transform : null);
        }

        private void AddOwnParts(Transform root)
        {
            if (root == null)
                return;
            root.GetComponentsInChildren(false, rendererScratch);
            foreach (Renderer renderer in rendererScratch)
            {
                if (renderer == null || !rendererSeen.Add(renderer))
                    continue;
                Mesh mesh = null;
                if (renderer is SkinnedMeshRenderer skinned)
                    mesh = skinned.sharedMesh;
                else if (renderer is MeshRenderer)
                {
                    MeshFilter filter = renderer.GetComponent<MeshFilter>();
                    mesh = filter != null ? filter.sharedMesh : null;
                }
                if (mesh != null)
                    ownParts.Add(new OwnPart { renderer = renderer, subMeshes = mesh.subMeshCount });
            }
            rendererScratch.Clear();
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // The motion vector check: which earlier view Unity's motion vectors were made from, with an eye skipped

        private MotionCheck MakeMotionCheck(int eye, Matrix4x4 view, Matrix4x4 projection, int width, int height)
        {
            EyeCapture same = eyes[eye], other = eyes[1 - eye];
            int frame = Time.frameCount;
            Matrix4x4 otherToThis = eye == 0 ? leftToRight.inverse : leftToRight;
            return new MotionCheck
            {
                view = view,
                projection = projection,
                sameEyeView = same.view,
                sameEyeFramesBack = frame - same.frame,
                otherEyeView = other.view,
                otherEyeFramesBack = frame - other.frame,
                haveOneFrameBack = other.frame == frame - 1,
                oneFrameBackView = otherToThis * other.view,
                alternating = !bothThisFrame,
                width = width,
                height = height,
            };
        }

        private void MotionRead(AsyncGPUReadbackRequest request, MotionCheck check)
        {
            gathersPending = Mathf.Max(0, gathersPending - 1);
            if (request.hasError || mode == Mode.Off)
                return;
            NativeArray<Vector4> cells = request.GetData<Vector4>();
            Matrix4x4 viewToWorld = check.view.inverse;
            // Per sample: error of each guess with the motion vector's y as read and flipped, and the motion itself
            var errors = new List<float>[7];
            for (int index = 0; index < errors.Length; index++)
                errors[index] = new List<float>(cells.Length);
            Vector2 pixels = new Vector2(check.width, check.height);
            for (int cell = 0; cell < cells.Length; cell++)
            {
                Vector4 sample = cells[cell];
                float depth = sample.z;
                if (!(depth > 0f) || depth > 2000f)   // own parts / lens mask / sky
                    continue;
                Vector2 uv = new Vector2((cell % GatherCells + 0.5f) / GatherCells, (cell / GatherCells + 0.5f) / GatherCells);
                Vector3 world = viewToWorld.MultiplyPoint(ViewPoint(uv, depth, check.projection));
                Vector2 measured = new Vector2(sample.x, sample.y);
                Vector2 flipped = new Vector2(sample.x, -sample.y);
                Vector2 sameEye = uv - Project(check.projection, check.sameEyeView.MultiplyPoint(world));
                Vector2 otherEye = uv - Project(check.projection, check.otherEyeView.MultiplyPoint(world));
                Vector2 oneBack = check.haveOneFrameBack ? uv - Project(check.projection, check.oneFrameBackView.MultiplyPoint(world)) : sameEye;
                errors[0].Add(Vector2.Scale(sameEye - measured, pixels).magnitude);
                errors[1].Add(Vector2.Scale(otherEye - measured, pixels).magnitude);
                errors[2].Add(Vector2.Scale(oneBack - measured, pixels).magnitude);
                errors[3].Add(Vector2.Scale(sameEye - flipped, pixels).magnitude);
                errors[4].Add(Vector2.Scale(otherEye - flipped, pixels).magnitude);
                errors[5].Add(Vector2.Scale(oneBack - flipped, pixels).magnitude);
                errors[6].Add(Vector2.Scale(measured, pixels).magnitude);
            }
            if (errors[0].Count < 16 || check.alternating != Skipping)
                return;
            float motion = Median(errors[6]);
            if (motion < 1f)   // too little movement to tell the guesses apart
                return;
            float asRead = Mathf.Min(Median(errors[0]), Median(errors[1]), Median(errors[2]));
            float asFlipped = Mathf.Min(Median(errors[3]), Median(errors[4]), Median(errors[5]));
            int offset = asRead <= asFlipped ? 0 : 3;
            motionFits.Add(new Vector4(Median(errors[offset]), Median(errors[offset + 1]), Median(errors[offset + 2]), motion));
            motionFitSign.Add(offset == 0 ? 1 : -1);
            motionSameEyeFramesBack = check.sameEyeFramesBack;
        }

        private static Vector3 ViewPoint(Vector2 uv, float depth, Matrix4x4 projection)
        {
            Vector2 ndc = uv * 2f - Vector2.one;
            return new Vector3(depth * (ndc.x + projection.m02) / projection.m00, depth * (ndc.y + projection.m12) / projection.m11, -depth);
        }

        private static Vector2 Project(Matrix4x4 projection, Vector3 point)
        {
            float w = -point.z;
            if (w < 1e-4f)
                return new Vector2(float.NaN, float.NaN);
            Vector2 ndc = new Vector2((projection.m00 * point.x + projection.m02 * point.z) / w, (projection.m11 * point.y + projection.m12 * point.z) / w);
            return ndc * 0.5f + new Vector2(0.5f, 0.5f);
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // Report

        private void ClearReport()
        {
            frameIntervals.Clear();
            bothReasons.Clear();
            turnsSincePicture.Clear();
            movesSincePicture.Clear();
            alternatingFrames = bothFrames = warps = warpsMissed = 0;
            lastMissReason = null;
            motionFits.Clear();
            motionFitSign.Clear();
            Array.Clear(objectTotals, 0, objectTotals.Length);
            objectReads = 0;
            Array.Clear(crossTotals, 0, crossTotals.Length);
            crossReads = eyeRenders = lensRenders = 0;
            ScopeLensReplay.ClearCounts();
            upscalesFixed = upscalesSeen = upscalesByRig = 0;
            ClearCheckReport();
            reportAt = Time.unscaledTime + reportSeconds;
        }

        private void Report()
        {
            var line = new System.Text.StringBuilder();
            line.Append($"[AltEye] {(CrossMode ? (crossPassAvailable ? (mode == Mode.AlternatingHybrid ? "ALTERNATING HYBRID" : "ALTERNATING CROSS-EYE") : "ALTERNATING (cross-eye pass missing)") : mode == Mode.Alternating ? "ALTERNATING" : "both eyes")} (edges with the nearer thing {(edgesMoveWithNearer ? $"on, {Mathf.Clamp(edgeReach, 1, 3)} texels" : "off")}; depth jitter {(depthJitterCorrection ? $"corrected, last {eyes[0].jitter.x:0.00}, {eyes[0].jitter.y:0.00} texels" : "not corrected")}): frame {Median(frameIntervals):0.00} ms median ({frameIntervals.Count} frames); "
                + $"one-eye frames {alternatingFrames}, both-eye frames {bothFrames}");
            if (bothReasons.Count > 0)
            {
                line.Append(" (");
                bool first = true;
                foreach (KeyValuePair<string, int> reason in bothReasons)
                {
                    line.Append(first ? "" : ", ").Append(reason.Key).Append(' ').Append(reason.Value);
                    first = false;
                }
                line.Append(')');
            }
            if (turnsSincePicture.Count > 0)
                line.Append($"; since the skipped eye's picture: turn {Median(turnsSincePicture):0.00} deg median, move {Median(movesSincePicture):0.0} mm median");
            line.Append($"; skipped eye drawn {warps}");
            if (warpsMissed > 0)
                line.Append($", missed {warpsMissed} (last: {lastMissReason})");
            line.Append($"; own parts drawn {ownPartsDrawn} ({ownParts.Count} meshes)");
            if (objectReads > 0 && objectTotals[0] > 0)
            {
                double surfaces = objectTotals[0];
                double moving = objectTotals[3];
                line.Append($"; object motion ({objectReads} reads): surfaces moved by the drawn eye's vectors {100.0 * objectTotals[1] / surfaces:0.0}%, by their own {100.0 * objectTotals[2] / surfaces:0.0}%, "
                    + $"moving {100.0 * moving / surfaces:0.00}%" + (moving > 0 ? $" (mean {objectTotals[4] / moving / 10.0:0.0} mm)" : ""));
            }
            else if (objectMotion && Skipping)
                line.Append(kernelObjectMotion < 0 ? "; object motion: the bundle has no kernel" : "; object motion: no reads");
            if (crossReads > 0 && crossTotals[0] > 0)
            {
                double texels = crossTotals[0];
                line.Append($"; {(mode == Mode.AlternatingHybrid ? "hybrid" : "cross-eye")} ({crossReads} reads, outlines {Mathf.Clamp(OutlineTexels(mode == Mode.AlternatingHybrid), 0, 8)} texels{(mode == Mode.AlternatingHybrid ? (hybridStripFromOwnPicture ? ", strip beside your parts from this eye" : ", strip beside your parts from the drawn eye") + (hybridTrimPartEdges ? ", their edges trimmed per pixel" : "") : "")}): from the skipped eye's last picture {100.0 * crossTotals[1] / texels:0.0}% ({100.0 * crossTotals[4] / texels:0.0}% at outlines), gaps filled from the background {100.0 * crossTotals[2] / texels:0.0}%, "
                    + $"last picture refused (moved since) {100.0 * crossTotals[3] / texels:0.00}%");
            }
            if (lensRenders > 0)
                line.Append($"; scope lens in the depth in {lensRenders} of {eyeRenders} eye renders");
            if (ScopeLensReplay.Frames > 0)
                line.Append($"; drawn fresh in the skipped eye in {ScopeLensReplay.Frames} frames, {(float)ScopeLensReplay.Replayed / ScopeLensReplay.Frames:0.0} effect copies each");
            if (upscalerVectorsSpanLastDrawing)
                line.Append(kernelFixMotion < 0 ? "; upscaler vectors: the bundle has no kernel" : $"; upscaler vectors stretched to the eye's last drawing in {upscalesFixed} of {upscalesSeen} upscales (your own parts by the rig's move in {upscalesByRig})");
            if (exactPartShift && CrossMode)
                line.Append("; your parts moved across by the depth under each pixel");
            if (motionFits.Count > 0)
            {
                var same = new List<float>(); var other = new List<float>(); var oneBack = new List<float>(); var moved = new List<float>();
                int flippedCount = 0;
                for (int index = 0; index < motionFits.Count; index++)
                {
                    same.Add(motionFits[index].x); other.Add(motionFits[index].y); oneBack.Add(motionFits[index].z); moved.Add(motionFits[index].w);
                    if (motionFitSign[index] < 0)
                        flippedCount++;
                }
                line.Append($" | motion vectors ({motionFits.Count} reads, median motion {Median(moved):0.0} px, y {(flippedCount * 2 > motionFits.Count ? "flipped" : "as read")}): "
                    + $"off from this eye's last drawing ({motionSameEyeFramesBack} frames back) {Median(same):0.0} px, from the other eye's last drawing {Median(other):0.0} px, "
                    + $"from this eye one frame back {Median(oneBack):0.0} px");
            }
            else if (checkMotionVectors)
                line.Append(" | motion vectors: no reads with enough head movement");
            if (Skipping && warpCheck)
                line.Append(CheckReport());
            Plugin.MyLog.LogInfo(line.ToString());
            ClearReport();
        }

        private static float Median(List<float> values)
        {
            if (values.Count == 0)
                return float.NaN;
            values.Sort();
            return values.Count % 2 == 1 ? values[values.Count / 2] : 0.5f * (values[values.Count / 2 - 1] + values[values.Count / 2]);
        }

        private void LogSetup(Camera camera, int eye, RenderTexture picture, RenderTexture destination, Texture cameraDepth, bool flippedV)
        {
            loggedSetup = true;
            XRDisplaySubsystem display = Display();
            int passes = display != null ? display.GetRenderPassCount() : -1;
            string mapping = "unknown";
            if (destination != null && display != null && passes == 2)
                mapping = display.GetRenderTextureForRenderPass(eye) == destination ? "pass = eye" : display.GetRenderTextureForRenderPass(1 - eye) == destination ? "pass = OTHER eye" : "picture not an eye image";
            Plugin.MyLog.LogInfo($"[AltEye] '{camera.name}': eye picture {picture.width}x{picture.height} {picture.graphicsFormat} (drawn {(flippedV ? "upside down" : "upright")}, "
                + $"{(destination == null ? "camera target" : destination.name)}), depth texture {cameraDepth.width}x{cameraDepth.height}, camera {camera.pixelWidth}x{camera.pixelHeight} (rect {camera.rect.x:0.###}, {camera.rect.y:0.###}, {camera.rect.width:0.###}, {camera.rect.height:0.###}), "
                + $"render passes {passes} ({mapping}), near {camera.nearClipPlane} far {camera.farClipPlane}, reversed depth {SystemInfo.usesReversedZBuffer}, "
                + $"later eye camera: {(TarkovVR.Patches.Visuals.Rendering.EyeImageDrawnOver(camera) ? "yes" : "no")}");
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // Resources

        private static int Groups(int count) => (count + 7) / 8;

        private static Vector4 ProjectionTerms(Matrix4x4 projection) => new Vector4(projection.m00, projection.m11, projection.m02, projection.m12);

        // Linear depth = 1 / (x * raw + y) (Unity's LinearEyeDepth), below z = the lens mask, w = the own-part match
        private static Vector4 DepthTerms(Camera camera)
        {
            float near = camera.nearClipPlane, far = camera.farClipPlane;
            bool reversed = SystemInfo.usesReversedZBuffer;
            float x = reversed ? (far / near - 1f) / far : (1f - far / near) / far;
            float y = reversed ? 1f / far : 1f / near;
            return new Vector4(x, y, near * 2f, Mathf.Max(0f, ownPartMatch));
        }

        private static XRDisplaySubsystem Display()
        {
#pragma warning disable CS0618 // GetInstances is obsolete in Unity 2022 but still works
            SubsystemManager.GetInstances(displays);
#pragma warning restore CS0618
            foreach (XRDisplaySubsystem display in displays)
            {
                if (display.running)
                    return display;
            }
            return null;
        }

        // This frame's image for an eye (multi-pass: one render pass per eye, left first)
        private static RenderTexture EyeImage(int eye)
        {
            XRDisplaySubsystem display = Display();
            if (display == null || display.GetRenderPassCount() != 2)
                return null;
            return display.GetRenderTextureForRenderPass(eye);
        }

        private void EnsureShared(int width, int height)
        {
            if (commands == null)
                commands = new CommandBuffer { name = "SPT-VR alternate eyes" };
            if (drawProperties == null)
                drawProperties = new MaterialPropertyBlock();
            if (key != null && key.width == width && key.height == height)
                return;
            ReleaseShared();
            ownPartsDepth = MakeTarget("SPT-VR alternate eyes: own parts", width, height, GraphicsFormat.R32_SFloat, false, 24);
            key = MakeTarget("SPT-VR alternate eyes: nearest depth", width, height, GraphicsFormat.R32_UInt, true, 0);
            shift = MakeTarget("SPT-VR alternate eyes: shift", width, height, GraphicsFormat.R32G32_SFloat, true, 0);
            shiftFilled = MakeTarget("SPT-VR alternate eyes: shift filled", width, height, GraphicsFormat.R32G32_SFloat, true, 0);
            objectMove = MakeTarget("SPT-VR alternate eyes: object move", width, height, GraphicsFormat.R32G32B32A32_SFloat, true, 0);
            crossKey = MakeTarget("SPT-VR alternate eyes: cross-eye nearest depth", width, height, GraphicsFormat.R32_UInt, true, 0);
            crossShift = MakeTarget("SPT-VR alternate eyes: cross-eye shift", width, height, GraphicsFormat.R32G32_SFloat, true, 0);
            crossShiftFilled = MakeTarget("SPT-VR alternate eyes: cross-eye shift filled", width, height, GraphicsFormat.R32G32_SFloat, true, 0);
            crossChoice = MakeTarget("SPT-VR alternate eyes: cross-eye choice", width, height, GraphicsFormat.R32_SFloat, true, 0);
            lensDepth = MakeTarget("SPT-VR alternate eyes: scope lens", width, height, GraphicsFormat.R32_SFloat, false, 24);
            if (crossCount == null)
                crossCount = new ComputeBuffer(5, sizeof(uint));
            if (objectCount == null)
                objectCount = new ComputeBuffer(5, sizeof(uint));
            if (gather == null)
                gather = MakeTarget("SPT-VR alternate eyes: motion check", GatherCells, GatherCells, GraphicsFormat.R32G32B32A32_SFloat, true, 0);
        }

        private static void EnsureCapture(EyeCapture capture, RenderTexture picture, int width, int height)
        {
            if (capture.color == null || capture.color.width != picture.width || capture.color.height != picture.height || capture.color.graphicsFormat != picture.graphicsFormat)
            {
                Destroy(ref capture.color);
                capture.color = PictureCopy(picture, "SPT-VR alternate eyes: picture");
                capture.valid = false;
            }
            if (capture.depth == null || capture.depth.width != width || capture.depth.height != height)
            {
                Destroy(ref capture.depth);
                capture.depth = MakeTarget("SPT-VR alternate eyes: depth", width, height, GraphicsFormat.R32_SFloat, true, 0);
                capture.valid = false;
            }
            if (capture.motion == null || capture.motion.width != width || capture.motion.height != height)
            {
                Destroy(ref capture.motion);
                capture.motion = MakeTarget("SPT-VR alternate eyes: motion vectors", width, height, GraphicsFormat.R16G16_SFloat, true, 0);
                capture.valid = false;
                capture.hasMotion = false;
            }
        }

        // A plain 2D texture shaped like an eye picture
        private static RenderTexture PictureCopy(RenderTexture picture, string name)
        {
            RenderTextureDescriptor descriptor = picture.descriptor;
            descriptor.depthBufferBits = 0;
            descriptor.msaaSamples = 1;
            descriptor.useMipMap = false;
            descriptor.autoGenerateMips = false;
            descriptor.enableRandomWrite = false;
            descriptor.dimension = TextureDimension.Tex2D;
            descriptor.volumeDepth = 1;
            descriptor.vrUsage = VRTextureUsage.None;
            descriptor.memoryless = RenderTextureMemoryless.None;
            descriptor.bindMS = false;
            RenderTexture texture = new RenderTexture(descriptor) { name = name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            texture.Create();
            return texture;
        }

        private static RenderTexture MakeTarget(string name, int width, int height, GraphicsFormat format, bool randomWrite, int depthBits)
        {
            RenderTexture texture = new RenderTexture(width, height, depthBits, format)
            { name = name, enableRandomWrite = randomWrite, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            texture.Create();
            return texture;
        }

        private static void Destroy(ref RenderTexture texture)
        {
            if (texture == null)
                return;
            texture.Release();
            UnityEngine.Object.Destroy(texture);
            texture = null;
        }

        private void ReleaseShared()
        {
            Destroy(ref ownPartsDepth);
            ownPartsFrame = -1;
            Destroy(ref key);
            Destroy(ref shift);
            Destroy(ref shiftFilled);
            Destroy(ref objectMove);
            Destroy(ref crossKey);
            Destroy(ref crossShift);
            Destroy(ref crossShiftFilled);
            Destroy(ref crossChoice);
            Destroy(ref lensDepth);
            DetachDepthBeforeGlass();
            Destroy(ref depthBeforeGlass);
        }

        private void Release()
        {
            ReleaseShared();
            Destroy(ref gather);
            Destroy(ref checkImage);
            Destroy(ref checkDrawn);
            checkResults?.Release();
            checkResults = null;
            checkReadsPending = 0;
            objectCount?.Release();
            objectCount = null;
            objectReadsPending = 0;
            crossCount?.Release();
            crossCount = null;
            crossReadsPending = 0;
            RestoreCameraMotion();
            Destroy(ref motionFixed);
            foreach (EyeCapture eye in eyes)
            {
                Destroy(ref eye.color);
                Destroy(ref eye.depth);
                Destroy(ref eye.motion);
                eye.hasMotion = false;
                eye.valid = false;
            }
            ownParts.Clear();
        }

        private bool EnsureLoaded()
        {
            if (compute != null && material != null)
                return true;
            if (loadTried)
                return false;
            loadTried = true;
            try
            {
                string path = Path.Combine(BepInEx.Paths.PluginPath, "sptvr", "Assets", "alteye");
                if (!File.Exists(path))
                {
                    Plugin.MyLog.LogWarning("[AltEye] sptvr/Assets/alteye missing - alternate eyes off");
                    return false;
                }
                AssetBundle bundle = AssetBundle.LoadFromFile(path);
                ComputeShader loadedCompute = bundle != null ? bundle.LoadAsset<ComputeShader>("SPTVRAltEye") : null;
                Shader shader = bundle != null ? bundle.LoadAsset<Shader>("SPTVRAltEyeDraw") : null;
                if (loadedCompute == null || shader == null || !shader.isSupported || shader.name != DrawShaderName)
                {
                    Plugin.MyLog.LogWarning($"[AltEye] the alteye bundle has no usable shaders (compute {(loadedCompute != null ? "found" : "missing")}, "
                        + $"{(shader != null ? shader.name : "draw shader missing")}) - alternate eyes off");
                    bundle?.Unload(true);
                    return false;
                }
                kernelCapture = loadedCompute.FindKernel("CaptureDepth");
                kernelClear = loadedCompute.FindKernel("ClearKey");
                kernelScatterDepth = loadedCompute.FindKernel("ScatterDepth");
                kernelScatterShift = loadedCompute.FindKernel("ScatterShift");
                kernelFill = loadedCompute.FindKernel("FillHoles");
                kernelGather = loadedCompute.FindKernel("GatherMotion");
                kernelObjectMotion = loadedCompute.HasKernel("ObjectMotion") ? loadedCompute.FindKernel("ObjectMotion") : -1;
                kernelBlockMatch = loadedCompute.HasKernel("BlockMatch") ? loadedCompute.FindKernel("BlockMatch") : -1;
                if (kernelObjectMotion < 0)
                    Plugin.MyLog.LogWarning("[AltEye] the alteye bundle is older than object motion - moving objects stay a frame late in the skipped eye");
                compute = loadedCompute;
                material = new Material(shader) { hideFlags = HideFlags.DontSave };
                kernelCrossChoose = loadedCompute.HasKernel("CrossChoose") ? loadedCompute.FindKernel("CrossChoose") : -1;
                kernelFixMotion = loadedCompute.HasKernel("FixMotionSpan") ? loadedCompute.FindKernel("FixMotionSpan") : -1;
                if (kernelFixMotion < 0)
                    Plugin.MyLog.LogWarning("[AltEye] the alteye bundle is older than the upscaler vector fix - upscalerVectorsSpanLastDrawing does nothing");
                crossPassAvailable = material.passCount > PassCrossEye && kernelCrossChoose >= 0;
                if (material.passCount <= PassScopeLens)
                    Plugin.MyLog.LogWarning("[AltEye] the alteye bundle is older than the fresh scope lens - the lens in the skipped eye is its last picture's");
                if (!crossPassAvailable)
                    Plugin.MyLog.LogWarning("[AltEye] the alteye bundle is older than cross-eye - that mode draws as alternating");
                bundle.Unload(false);
                return true;
            }
            catch (Exception exception)
            {
                Plugin.MyLog.LogWarning("[AltEye] the alteye bundle failed to load: " + exception.Message);
                return false;
            }
        }

        private void Fault(Exception exception)
        {
            faulted = true;
            Plugin.MyLog.LogError("[AltEye] stopped after an error, both eyes drawn again: " + exception);
            Restore();
        }
    }
}
