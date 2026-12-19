using EFT;
using HarmonyLib;
using System;
using UnityEngine;
using TarkovVR.Source.Settings;
using EFT.Animations;
using RootMotion.FinalIK;
using AnimationSystem;
using TarkovVR.Source.Controls;
using TarkovVR.Source.Dev;

namespace TarkovVR.Patches.Core.Player
{
    [HarmonyPatch]
    internal class IKPatches
    {
        // s. Smooths the body's stance height (the body model only, not the view). The stance jumps ~15 cm between idle and walk and
        // when a joystick crouch starts or stops, which bounces the torso and arms under the fixed headset view. It is low-passed by
        // offsetting PlayerBones.AnimatedTransform; the offset decays to ~0 once the stance is steady. 0 = off (no smoothing).
        // Weapon walk bob is EFT's WalkEffector, not this.
        public static float bodyStanceSmoothTime = 0.12f;
        // m/s. Headset vertical speed above which the smooth time drops to near zero, so a physical crouch stays 1:1.
        // Joystick crouch and locomotion don't move VRCam.localPosition.y, so only real head motion triggers this.
        public static float physMoveBypassSpeed = 0.12f;
        private const float BODY_STANCE_CLAMP = 0.2f;      // matches EFT's own clamp
        private static float bodyStanceVel = 0f;
        private static float smoothedStanceY = float.NaN;
        private static float prevCamLocalY = float.NaN;

        // Player.HeightInterpolation prefix stage (FramePipeline)
        internal static bool DisableYAxisSmoothing(EFT.Player __instance, float timeDeltatime)
        {
            if (!__instance.IsYourPlayer)
                return true; // bots / other players keep vanilla smoothing
            else if (VRGlobals.player.MovementContext._poseLevel == 0f)
            {
                // Prone: vanilla height interpolation and our easing are both skipped, so a mid-glide offset left on
                // AnimatedTransform would stay on the body (and gun) for the whole prone. Clear it and reset the easing state.
                smoothedStanceY = float.NaN;
                var atProne = __instance.PlayerBones?.AnimatedTransform;
                if (atProne != null && atProne.Original != null)
                {
                    Vector3 lpProne = atProne.localPosition;
                    if (lpProne.y != 0f)
                        atProne.localPosition = new Vector3(lpProne.x, 0f, lpProne.z);
                }
                return false;
            }

            var bones = __instance.PlayerBones;
            var at = bones?.AnimatedTransform; // BifacialTransform (same one EFT's HeightInterpolation writes)

            // Smoothing off or bones not ready: clear the body offset (no smoothing)
            if (bodyStanceSmoothTime <= 0f || at == null || at.Original == null || bones.Ribcage?.Original == null || Mathf.Approximately(timeDeltatime, 0f))
            {
                smoothedStanceY = float.NaN;
                if (at != null)
                {
                    Vector3 lp0 = at.localPosition;
                    if (lp0.y != 0f)
                        at.localPosition = new Vector3(lp0.x, 0f, lp0.z);
                }
                return false;
            }

            // Stance height = ribcage world Y minus the body root's world Y. Both include our offset and the world movement,
            // so the difference is only the animator's stance and gait bob, with no feedback from our offset.
            float stanceY = bones.Ribcage.Original.position.y - at.Original.position.y;
            if (float.IsNaN(smoothedStanceY))
                smoothedStanceY = stanceY;

            // Teleport guard (respawn, vault): snap rather than glide the clamp over the smooth time.
            if (Mathf.Abs(stanceY - smoothedStanceY) > BODY_STANCE_CLAMP * 4f)
                smoothedStanceY = stanceY;

            // A physical crouch stays 1:1: a fast-moving headset gets a tiny smooth time
            float camLocalY = VRGlobals.VRCam != null ? VRGlobals.VRCam.transform.localPosition.y : 0f;
            float camSpeed = float.IsNaN(prevCamLocalY) ? 0f : Mathf.Abs(camLocalY - prevCamLocalY) / timeDeltatime;
            prevCamLocalY = camLocalY;
            float smoothTime = camSpeed > physMoveBypassSpeed ? 0.04f : bodyStanceSmoothTime;

            // The rendered body Y is stanceY + offset and should follow the low-passed value, so offset = smoothedStanceY - stanceY
            smoothedStanceY = Mathf.SmoothDamp(smoothedStanceY, stanceY, ref bodyStanceVel, smoothTime, Mathf.Infinity, timeDeltatime);

            float offset = Mathf.Clamp(smoothedStanceY - stanceY, -BODY_STANCE_CLAMP, BODY_STANCE_CLAMP);
            Vector3 lp = at.localPosition;
            at.localPosition = new Vector3(lp.x, offset, lp.z);

            return false;
        }

        // Makes the body's crouch follow the head 1:1. EFT eases SmoothedPoseLevel toward PoseLevel_1 (MovementContext.SmoothPoseLevel,
        // a Lerp at POSE_CHANGING_SPEED), and SmoothedPoseLevel drives the crouch animation, so the body and arms trail the view and
        // jitter while catching up. For our player it is snapped to the target.
        // This also skips the original's stance-change stamina drain (ConsumePoseLevelChange).

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MovementContext), nameof(MovementContext.SmoothPoseLevel))]
        private static bool InstantBodyPoseLevel(MovementContext __instance)
        {
            if (__instance._player == null || !__instance._player.IsYourPlayer)
                return true; // bots / other players keep vanilla smoothing

            __instance.SmoothedPoseLevel = __instance._poseLevel;
            return false; // skip the per-frame Lerp -> body is 1:1 with the head
        }

        // Stops the gun moving closer to the camera when aiming down sights on some guns (those without a stock)
        [HarmonyPrefix]
        [HarmonyPatch(typeof(ProceduralWeaponAnimation), "CheckShouldMoveWeaponCloser")]
        private static bool DisableGunShift(ProceduralWeaponAnimation __instance)
        {
            return false;

        }
        [HarmonyPrefix]
        [HarmonyPatch(typeof(WalkEffector), "Process")]
        private static bool DisableWalkEffector(WalkEffector __instance, float deltaTime)
        {
            // VR setting "EFT Walk Bobbing": on = the original runs (weapon walk bob), off = skipped (default)
            return VRSettings.GetWalkEffectorOn();
        }

        // Physical weapon collision replaces EFT's turn-away pose. For the local player the effector's pose outputs are zeroed
        // after Process, so nothing uses them. OverlapValue keeps its vanilla behavior (aim stop/resume and blindfire gating
        // read it). WeaponCollision supplies the actual response. Bots and other players keep vanilla.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(TurnAwayEffector), "Process")]
        private static void DisableTurnAwayPose(TurnAwayEffector __instance)
        {
            if (!TarkovVR.Source.Player.Interactions.WeaponCollision.enabled || VRGlobals.player == null ||
                !ReferenceEquals(VRGlobals.player.ProceduralWeaponAnimation?.TurnAway, __instance))
                return;
            __instance._position = Vector3.zero;
            __instance._rotation = Vector3.zero;
            __instance._cameraShift = Vector3.zero;
            __instance._lElbowShift = Vector3.zero;
            __instance._rElbowShift = Vector3.zero;
            __instance._cameraZShift = 0f;
        }

        // Where that pose gets applied: AvoidObstacles (in Player.VisualPass, LateUpdate, after the mod's Update writes) applies
        // TurnAway.Position/Rotation to WeaponRootAnim. Its local pose goes through PlayerBones.Offset/DeltaRotation into
        // ShiftWeaponRoot, which moves the weapon-root bone chain that _markers[1] (the marker the VR gun is anchored to) hangs off.
        // The apply only runs when TurnAway.IsDirty, so for the local player the flag is cleared around the call and restored after.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(ProceduralWeaponAnimation), "AvoidObstacles")]
        private static void SuppressTurnAwayApply(ProceduralWeaponAnimation __instance, ref bool __state)
        {
            __state = false;
            if (!TarkovVR.Source.Player.Interactions.WeaponCollision.enabled || VRGlobals.player == null ||
                !ReferenceEquals(VRGlobals.player.ProceduralWeaponAnimation, __instance))
                return;
            __state = __instance.TurnAway.IsDirty;
            __instance.TurnAway.IsDirty = false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ProceduralWeaponAnimation), "AvoidObstacles")]
        private static void RestoreTurnAwayDirty(ProceduralWeaponAnimation __instance, bool __state)
        {
            if (__state)
                __instance.TurnAway.IsDirty = true;
        }

        // PlayerBones.SetShoulders prefix stage (FramePipeline)
        internal static bool OverrideShoulders(PlayerBones __instance)
        {
            if (__instance.Player == null || !__instance.Player.IsYourPlayer ||
                VRGlobals.vrPlayer == null || VRGlobals.ikManager == null ||
                Handedness.MirrorLeftHanded)
                return true;

            // Base shoulder dimensions
            const float ShoulderWidth = 0.13f;
            const float ShoulderHeight = -0.18f;
            const float NeckLength = 0.15f;

            // State-based offsets
            bool isSprinting = __instance.Player.IsSprintEnabled;
            bool sprintAnimEnabled = isSprinting && !VRSettings.GetDisableRunAnim();
            if (sprintAnimEnabled) return true;

            // isSprinting here always means the run anim is disabled (anim-enabled sprints returned above)
            float sprintOffset = isSprinting ? sprintShoulderForward : 0f;

            // Calculate neck base position. The rig is pinned to the walked body only after this (LateGunPlacement), so the camera is
            // where the head will be drawn once that pin is added; without it the shoulders trail a frame of walking behind the hands.
            Vector3 headPos = VRGlobals.VRCam.transform.position;
            if (shouldersAtPinnedRig)
                headPos += Source.Player.VRManager.LateGunPlacement.PendingRigPin(__instance.Player);
            Vector3 headForward = VRGlobals.VRCam.transform.forward;
            Vector3 headForwardFlat = new Vector3(headForward.x, 0f, headForward.z).normalized;

            float headPitch = VRGlobals.VRCam.transform.eulerAngles.x * Mathf.Deg2Rad;
            Vector3 neckBase = headPos - (headForwardFlat * NeckLength * Mathf.Sin(headPitch));
            neckBase.y = headPos.y;

            // The shoulders normally turn with the body (Player.Transform yaw). With JoyStickOnly turning the body faces the stick
            // direction, so aiming with the head turned reaches across from a wrongly turned shoulder and twists the arm IK
            // (GetBodyRotation in MovementPatches only snaps the body to the head past 50-80 deg). So the shoulders are turned toward
            // the head's yaw, eased so aiming doesn't pop them. With head-based turning the head and body agree and this changes nothing.
            float bodyYaw = __instance.Player.Transform.eulerAngles.y;
            float shoulderYaw = bodyYaw;
            if (VRGlobals.VRCam != null)
            {
                float targetFollow = Mathf.Clamp01(shoulderHeadYawFollowAmount);
                shoulderFollowLerp = Mathf.MoveTowards(shoulderFollowLerp, targetFollow,
                    Time.deltaTime / Mathf.Max(0.0001f, shoulderFollowEaseTime));
                if (shoulderFollowLerp > 0f)
                {
                    // Head yaw with GetBodyRotation's upside-down guard: no 180 flip when the camera's up crosses world-down
                    float upDot = Vector3.Dot(VRGlobals.VRCam.transform.up, Vector3.up);
                    float headYaw = (upDot < 0f) ? (VRGlobals.VRCam.transform.eulerAngles.y - 180f)
                                                 : VRGlobals.VRCam.transform.eulerAngles.y;
                    shoulderYaw = bodyYaw + Mathf.DeltaAngle(bodyYaw, headYaw) * shoulderFollowLerp;
                }
            }
            // Stored for DriveElbowBendNormals, so the elbow reference frame turns with the shoulders.
            lastShoulderYaw = shoulderYaw;
            shoulderYawFrame = Time.frameCount;

            // Rotate the collarbone rotation by the same yaw delta so the arm's parent frame (and the
            // shoulder mesh) stay consistent with the shifted shoulder positions.
            Quaternion shoulderYawDelta = Quaternion.Euler(0f, shoulderYaw - bodyYaw, 0f);
            Quaternion yawRotation = Quaternion.Euler(0f, shoulderYaw, 0f);
            Vector3 right = yawRotation * Vector3.right;
            Vector3 forward = yawRotation * Vector3.forward;

            // Calculate shoulder offsets
            float leftLateral = -ShoulderWidth - sprintOffset;
            float leftDepth = sprintOffset - shoulderBehindEyes;

            float rightLateral = ShoulderWidth + sprintOffset;
            float rightDepth = sprintOffset - shoulderBehindEyes;

            Vector3 leftOffset = right * leftLateral + Vector3.up * ShoulderHeight + forward * leftDepth;
            Vector3 rightOffset = right * rightLateral + Vector3.up * ShoulderHeight + forward * rightDepth;

            // Apply positions
            Vector3 leftTarget = neckBase + leftOffset;
            Vector3 rightTarget = neckBase + rightOffset;

            // The shoulder rotation comes from the animated Shoulders_Anim. While sprinting with the run animation disabled, it pumps
            // with the base-layer sprint gait (still running) and flares the elbows, so it is low-passed during that sprint only
            // (otherwise the smooth time is 0 = exact 1:1). The smoothed value always tracks, so entering the sprint doesn't pop.
            Source.Player.Body.WalkReach.animatedShoulderAhead = Vector3.Dot(__instance.Shoulders[1].position - rightTarget, headForwardFlat);
            Quaternion leftAnimRot = __instance.Shoulders_Anim[0].rotation;
            Quaternion rightAnimRot = __instance.Shoulders_Anim[1].rotation;
            float rotSmoothTime = (isSprinting) ? sprintShoulderRotSmoothTime : 0f;
            if (!shoulderRotInit || rotSmoothTime <= 0f)
            {
                smoothedShoulderRotL = leftAnimRot;
                smoothedShoulderRotR = rightAnimRot;
                shoulderRotInit = true;
            }
            else
            {
                float rt = Mathf.Clamp01(Time.deltaTime / rotSmoothTime);
                smoothedShoulderRotL = Quaternion.Slerp(smoothedShoulderRotL, leftAnimRot, rt);
                smoothedShoulderRotR = Quaternion.Slerp(smoothedShoulderRotR, rightAnimRot, rt);
            }

            Vector3 leftOnBody = __instance.Shoulders[0].position, rightOnBody = __instance.Shoulders[1].position;
            TransformTools.LerpPositionAndRotation(
                __instance.Shoulders[0],
                leftTarget,
                shoulderYawDelta * smoothedShoulderRotL,
                0.65f);

            TransformTools.LerpPositionAndRotation(
                __instance.Shoulders[1],
                rightTarget,
                shoulderYawDelta * smoothedShoulderRotR,
                0.65f);

            // The lerp is for the rotation only. The place comes from the head: the body sits ~13 cm nearer or further off the head
            // after a height reset, a walk or a stop, and any share of it left in the shoulders pulls the hands off the gun.
            __instance.Shoulders[0].position = WithBodyShare(leftTarget, leftOnBody);
            __instance.Shoulders[1].position = WithBodyShare(rightTarget, rightOnBody);

            return false;
        }

        // Height always from the head: the crouch animation drops the shoulders 3-5 cm further than the head and hands
        private static Vector3 WithBodyShare(Vector3 target, Vector3 onBody)
        {
            onBody.y = target.y;
            return Vector3.Lerp(target, onBody, shoulderBodyShare);
        }

        [Tunable("Body", TunableKind.Tune, "How far behind your eyes your shoulders sit. Lower = your arms reach further forward.", Unit = "m", Suggested = true)]
        public static float shoulderBehindEyes = 0.07f;
        [Tunable("Body", TunableKind.Tune, "How much your shoulders are pulled along by Tarkov's body (0 = only your head places them). Above 0 they shift "
            + "whenever the body moves under you: walking, stopping, a height reset, aiming.")]
        public static float shoulderBodyShare = 0f;

        // --- Shoulder yaw follows the head (JoyStickOnly-turning aim fix) ---------------------------
        // With JoyStickOnly turning the body faces the stick direction, not the head, so aiming with the head turned leaves the
        // shoulders turned wrong and the arm IK twists. The shoulders are turned toward the head so the arm root lines up with the
        // sight line. Amount 0..1 (1 = fully at the head's yaw). Has no effect with head-based turning.
        [Tunable("Body", TunableKind.Switch, "Shoulders placed where your head is drawn this frame. Off = they trail a frame of walking: "
            + "behind walking forward, ahead walking back, and outstretched hands come off the gun.")]
        public static bool shouldersAtPinnedRig = true;
        public static float shoulderHeadYawFollowAmount = 1f;
        public static float shoulderFollowEaseTime = 0.15f;  // s, ease in/out so aiming doesn't pop the shoulders
        private static float shoulderFollowLerp = 0f;
        internal static float lastShoulderYaw = 0f;          // shoulder yaw OverrideShoulders used this frame
        internal static int shoulderYawFrame = -1;

        // --- Custom elbow bend (we own the pole; replaces the Goal/Arm bend modifiers) ---------------
        // BendModifier.Goal flips the elbow when shoulder->goal is nearly parallel to shoulder->hand (moving the goal only moves the
        // bad zone). BendModifier.Arm doesn't work on this rig (its hints resolve in the collarbone's local frame, which is mirrored on
        // the right). So solver.bendNormal is set every frame: a rest direction relative to the shoulder yaw, projected onto the plane
        // perpendicular to shoulder->hand, kept at the previous direction where the projection degenerates, then low-passed.
        // Left-handed mode keeps vanilla Goal.
        public static Vector3 elbowRestDirRight = new Vector3(1.35f, -0.81f, -0.40f); // out/down/slightly back
        public static Vector3 elbowRestDirLeft = new Vector3(-1.8f, -0.96f, -0.20f);
        public static float elbowDirSmoothTime = 0.06f;  // seconds; 0 = raw projection
        // How much wrist roll moves the elbow: DynamicElbowPositioner's X delta is scaled by this and added to the unit rest direction.
        // Its input is the measured full hand roll. (wristTwistW1/W2 only spread the roll over the forearm skin.)
        public static float elbowTwistGain = -0.04f;
        private static Vector3 lastElbowDirL, lastElbowDirR;
        private static bool elbowDirInitL, elbowDirInitR;
        private static IKSolverLimb.BendModifier origBendModL, origBendModR;
        private static bool bendModCapturedL, bendModCapturedR;

        // method_20 just wrote the solvers' IK positions and method_19 (the solve) runs right after, so the bendNormal
        // written here is what this frame solves with.
        // Player.IkProcess postfix stage (FramePipeline)
        internal static void DriveElbowBendNormals(EFT.Player __instance)
        {
            if (!__instance.IsYourPlayer || VRGlobals.ikManager == null)
                return;

            TarkovVR.Source.Player.VR.ArmLength.Apply();

            bool on = !Handedness.MirrorLeftHanded;
            // Elbow reference frame: the yaw OverrideShoulders used for the shoulders this frame,
            // or the body yaw when it didn't run (e.g. a mounted gun or the vanilla path).
            float yaw = shoulderYawFrame == Time.frameCount ? lastShoulderYaw : __instance.Transform.eulerAngles.y;

            DriveElbow(VRGlobals.ikManager.leftArmIk, elbowRestDirLeft,
                       Source.Player.Body.DynamicElbowPositioner.leftTwistDeltaX, yaw, on,
                       ref lastElbowDirL, ref elbowDirInitL, ref origBendModL, ref bendModCapturedL);
            DriveElbow(VRGlobals.ikManager.rightArmIk, elbowRestDirRight,
                       Source.Player.Body.DynamicElbowPositioner.rightTwistDeltaX, yaw, on,
                       ref lastElbowDirR, ref elbowDirInitR, ref origBendModR, ref bendModCapturedR);
            Source.Player.Body.WalkReach.Sample(__instance);
        }

        private static void DriveElbow(LimbIK arm, Vector3 restDir, float twistDeltaX, float yaw, bool on,
                                       ref Vector3 lastDir, ref bool dirInit,
                                       ref IKSolverLimb.BendModifier origMod, ref bool captured)
        {
            if (arm == null || arm.solver == null || arm.solver.bone1?.transform == null)
                return;
            if (!captured) { origMod = arm.solver.bendModifier; captured = true; }
            if (!on)
            {
                if (arm.solver.bendModifier == IKSolverLimb.BendModifier.Custom)
                    arm.solver.bendModifier = origMod; // back to vanilla Goal
                dirInit = false;
                return;
            }
            arm.solver.bendModifier = IKSolverLimb.BendModifier.Custom;

            Vector3 shoulder = arm.solver.bone1.transform.position;
            // This frame's hand target: solver.target takes priority inside solver.Update (empty hands / foregrip);
            // otherwise method_20 has just written IKPosition from the weapon markers.
            Vector3 hand = arm.solver.target != null ? arm.solver.target.position : arm.solver.IKPosition;
            Vector3 shoulderToHand = hand - shoulder;
            float dMag = shoulderToHand.magnitude;
            if (dMag < 0.05f)
                return; // degenerate reach; last frame's normal stays in the solver
            shoulderToHand /= dMag;

            // Rest direction plus the wrist-roll deflection (DynamicElbowPositioner already clamps it outward and freezes it while sprinting).
            Vector3 rest = restDir.normalized;
            rest.x += twistDeltaX * elbowTwistGain;
            Vector3 e = Quaternion.Euler(0f, yaw, 0f) * rest.normalized;
            e -= shoulderToHand * Vector3.Dot(e, shoulderToHand);      // project onto the elbow circle's plane
            if (e.sqrMagnitude < 1e-4f)      // hand along the rest direction: the projection degenerates
            {
                if (!dirInit) return;
                e = lastDir - shoulderToHand * Vector3.Dot(lastDir, shoulderToHand); // hold the previous elbow direction through it
                if (e.sqrMagnitude < 1e-6f) return;
            }
            e.Normalize();

            if (dirInit && elbowDirSmoothTime > 0f)
            {
                e = Vector3.Slerp(lastDir, e, Time.deltaTime / elbowDirSmoothTime);
                e = (e - shoulderToHand * Vector3.Dot(e, shoulderToHand)).normalized; // re-seat on the circle after smoothing
            }
            lastDir = e;
            dirInit = true;

            // The solve bends bone2 along Cross(handDir, bendNormal), so this puts the elbow exactly at +e.
            arm.solver.bendNormal = Vector3.Cross(e, shoulderToHand);
        }

        // --- Deterministic forearm/wrist twist (owns the twist chain like DriveElbow owns the pole) ---
        // The wrist bone (solver.bone3) is driven by the IK, but the twist chain between elbow and wrist (Forearm1 = solver bone2,
        // plus Forearm2) takes its roll from the animated pose every frame, and TwistRelax keeps state, so a bad roll drifts.
        // After the solve, the forearm frame is rebuilt from the forearm axis and our bend normal, and the wrist's measured roll is
        // spread over the twist bones with fixed weights. Bind offsets come from the rest pose at rig spawn (bone axes are arbitrary
        // on this rig). The effect scales with the solver's IK weight, so reload and interaction animations (weight < 1) keep their hand pose.
        public static float wristTwistW1 = 0.35f;       // share of the wrist roll on Forearm1 (elbow side)
        public static float wristTwistW2 = 0.70f;       // share on Forearm2 (nearer the wrist = more roll)
        public static float wristTwistClampDeg = 200f;  // wrap-around safety on the measured roll
        // deg, a constant roll added to the measured twist. Corrects a bind captured with the hand slightly rolled
        // (the forearm twisted a few degrees at neutral); w1/w2 only scale the roll response.
        public static float wristTwistTrimL = 0f;
        public static float wristTwistTrimR = 0f;
        // Measured physical hand roll (deg, after the trim), read by DynamicElbowPositioner. Independent of w1/w2
        // (the bone's local euler only carries the 1-w2 remainder).
        internal static float wristTauL, wristTauR;
        private static bool wristBindInitL, wristBindInitR;
        private static Quaternion wristOff1L, wristOff2L, wristOff3L;
        private static Quaternion wristOff1R, wristOff2R, wristOff3R;

        // Captures the twist-chain bind (the zero-roll reference for the arbitrary bone axes) from the current pose of whichever
        // arms are set up. Called from SetupIK at rig spawn, before any weapon is drawn, so hideout and raid get the same rest pose.
        // A capture on a gameplay pose (e.g. the gun draw) would keep a wrong zero all session.
        // Can also be called from UnityExplorer to re-zero against the pose you're holding.
        public static void RecaptureWristBind()
        {
            if (VRGlobals.ikManager == null)
                return;
            wristBindInitL = CaptureWristBind(VRGlobals.ikManager.leftArmIk, ref wristOff1L, ref wristOff2L, ref wristOff3L);
            wristBindInitR = CaptureWristBind(VRGlobals.ikManager.rightArmIk, ref wristOff1R, ref wristOff2R, ref wristOff3R);
        }

        // SetupIK runs again on every LimbIK disable (equipping a weapon disables rightArmIk), so capturing there every time would
        // re-zero on gameplay poses. SetupIK's new-rig branch clears the bind, and each collarbone branch captures its own arm only
        // if it is unset: one capture per arm per rig, at the spawn rest pose.
        internal static void ClearWristBind() { wristBindInitL = wristBindInitR = false; }
        internal static void CaptureWristBindLeftIfNeeded()
        {
            if (!wristBindInitL && VRGlobals.ikManager != null)
                wristBindInitL = CaptureWristBind(VRGlobals.ikManager.leftArmIk, ref wristOff1L, ref wristOff2L, ref wristOff3L);
        }
        internal static void CaptureWristBindRightIfNeeded()
        {
            if (!wristBindInitR && VRGlobals.ikManager != null)
                wristBindInitR = CaptureWristBind(VRGlobals.ikManager.rightArmIk, ref wristOff1R, ref wristOff2R, ref wristOff3R);
        }

        // The forearm frame the twist is measured in: the forearm axis plus an elbow-plane normal. With the elbow driver on
        // (BendModifier.Custom) that is its bendNormal, which stays well-defined even with the arm fully extended. Otherwise (e.g. the
        // spawn capture) it is the geometric normal Cross(upperarm, forearm), parallel to the driver's for any bent arm;
        // a near-straight arm gets a fixed fallback.
        private static bool ForearmFrame(LimbIK arm, out Transform f1, out Transform f2, out Transform wrist,
                                         out Vector3 axis, out Quaternion F)
        {
            f1 = f2 = wrist = null; axis = Vector3.zero; F = Quaternion.identity;
            if (arm == null || arm.solver == null || arm.solver.bone1?.transform == null ||
                arm.solver.bone2?.transform == null || arm.solver.bone3?.transform == null)
                return false;
            Transform shoulder = arm.solver.bone1.transform; // Upperarm
            f1 = arm.solver.bone2.transform;                 // Forearm1 (the elbow-side bone)
            wrist = arm.solver.bone3.transform;              // Forearm3 (the IK wrist)
            f2 = wrist.parent == f1 ? null : wrist.parent;   // Forearm2 twist bone, or none if direct

            axis = wrist.position - f1.position;
            if (axis.sqrMagnitude < 1e-8f)
                return false;
            axis.Normalize();

            Vector3 n = arm.solver.bendModifier == IKSolverLimb.BendModifier.Custom
                ? arm.solver.bendNormal
                : Vector3.Cross(f1.position - shoulder.position, wrist.position - f1.position);
            n -= axis * Vector3.Dot(n, axis);
            if (n.sqrMagnitude < 1e-8f)
                n = Vector3.ProjectOnPlane(Vector3.up, axis);      // straight arm: deterministic fallback
            if (n.sqrMagnitude < 1e-8f)
                n = Vector3.ProjectOnPlane(Vector3.forward, axis); // vertical straight arm
            if (n.sqrMagnitude < 1e-8f)
                return false;
            F = Quaternion.LookRotation(axis, n.normalized);
            return true;
        }

        private static bool CaptureWristBind(LimbIK arm, ref Quaternion off1, ref Quaternion off2, ref Quaternion off3)
        {
            if (!ForearmFrame(arm, out Transform f1, out Transform f2, out Transform wrist, out _, out Quaternion F))
                return false;
            Quaternion inverseFrame = Quaternion.Inverse(F);
            off1 = inverseFrame * f1.rotation;
            off2 = f2 != null ? inverseFrame * f2.rotation : Quaternion.identity;
            off3 = inverseFrame * wrist.rotation;
            return true;
        }

        // method_19 has run the limb solves and TwistRelax by now; the twist bones are overwritten after all of it.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(EFT.Player), "IkApply")]
        private static void DriveWristTwist(EFT.Player __instance)
        {
            if (!__instance.IsYourPlayer || VRGlobals.ikManager == null)
                return;
            if (Handedness.MirrorLeftHanded)
                return;

            ApplyWristTwist(VRGlobals.ikManager.leftArmIk, wristTwistTrimL, ref wristTauL, wristBindInitL, wristOff1L, wristOff2L, wristOff3L);
            ApplyWristTwist(VRGlobals.ikManager.rightArmIk, wristTwistTrimR, ref wristTauR, wristBindInitR, wristOff1R, wristOff2R, wristOff3R);
        }

        private static void ApplyWristTwist(LimbIK arm, float trimDeg, ref float tauOut, bool bindInit,
                                            Quaternion off1, Quaternion off2, Quaternion off3)
        {
            // No bind captured: leave the vanilla twist alone rather than guess a zero from a gameplay pose.
            // RecaptureWristBind() captures one.
            if (!bindInit || arm == null || arm.solver == null)
                return;
            float w = arm.solver.IKPositionWeight;
            if (w <= 0.001f)
                return;
            if (!ForearmFrame(arm, out Transform f1, out Transform f2, out Transform wrist, out Vector3 axis, out Quaternion F))
                return;

            // The wrist's roll beyond its bind pose, measured around the forearm axis (swing-twist).
            float twist = TwistAngle(wrist.rotation * Quaternion.Inverse(F * off3), axis);
            twist = Mathf.Clamp(twist + trimDeg, -wristTwistClampDeg, wristTwistClampDeg);
            tauOut = twist;

            // Re-pose the twist bones: the hinge-locked base frame plus their share of the wrist roll. Writing
            // f1 moves its children, so the IK-solved wrist rotation is saved and restored.
            Quaternion wristRot = wrist.rotation;
            Quaternion target1 = Quaternion.AngleAxis(twist * wristTwistW1, axis) * F * off1;
            f1.rotation = w >= 1f ? target1 : Quaternion.Slerp(f1.rotation, target1, w);
            if (f2 != null)
            {
                Quaternion target2 = Quaternion.AngleAxis(twist * wristTwistW2, axis) * F * off2;
                f2.rotation = w >= 1f ? target2 : Quaternion.Slerp(f2.rotation, target2, w);
            }
            wrist.rotation = wristRot;
        }

        // Signed twist (deg) of q around axis, in (-180, 180] (swing-twist decomposition).
        private static float TwistAngle(Quaternion q, Vector3 axis)
        {
            float alongAxis = q.x * axis.x + q.y * axis.y + q.z * axis.z;
            float magnitude = Mathf.Sqrt(alongAxis * alongAxis + q.w * q.w);
            if (magnitude < 1e-6f)
                return 0f;
            float w = q.w / magnitude, s = alongAxis / magnitude;
            if (w < 0f) { w = -w; s = -s; }   // canonical hemisphere
            return 2f * Mathf.Atan2(s, w) * Mathf.Rad2Deg;
        }

        // --- Sprint (run-anim-disabled) shoulder/arm steadying ---------------------------------------
        // RemoveSprintAnimFromHands pins the hands while running, but the sprint gait still drives the arm root above them:
        // the shoulder rotation pumps and flares the elbows. These hold the shoulders in their standing VR pose during a
        // sprint with the run animation disabled.
        public static float sprintShoulderForward = 0f;        // m, forward/out shoulder push while sprinting
        public static float sprintShoulderRotSmoothTime = 0.15f; // s, higher = steadier but laggier into a sprint
        private static Quaternion smoothedShoulderRotL = Quaternion.identity;
        private static Quaternion smoothedShoulderRotR = Quaternion.identity;
        private static bool shoulderRotInit = false;
       

        [HarmonyPostfix]
        [HarmonyPatch(typeof(EFT.Player), "UpdateBonesOnWeaponChange")]
        private static void FixLeftArmBendGoal(EFT.Player __instance)
        {
            if (!__instance.IsYourPlayer)
                return;
            // Point the left elbow at the body's bend goal instead of the weapon's left-arm goal. Otherwise the left elbow
            // bends as if the arm were still on the gun after it lets go.

            __instance._elbowBends[0] = __instance.PlayerBones.BendGoals[0];
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(EFT.Player), "SetCompensationScale")]
        private static void SetBodyIKScale(EFT.Player __instance)
        {
            if (!__instance.IsYourPlayer)
                return;
            // If this isn't set to 1, then the hands start to stretch or squish when rotating them around
            __instance.RibcageScaleCurrentTarget = 1f;
            __instance.RibcageScaleCurrent = 1f;
        }

        // The hands' IK marker stays zeroed (no sprint / jump animation) for ZERO_OUT_DURATION s after the sprint or jump ends
        private static float zeroOutEndTime = 0f;
        private const float ZERO_OUT_DURATION = 1f;
        private static bool wasSprinting = false;


        // s continuously off the ground before the hands go to VR control. Higher = fewer false triggers on ledges, more lag
        // into a jump. 0 = no air handling (sprint only).
        [Tunable("Moving", TunableKind.Tune, "Off the ground this long without a jump (a ledge, a stair edge) before the hands are taken off the animation. "
            + "0 = no air path at all.", Unit = "s")]
        public static float airborneFreefallTime = 0.20f;
        // A jump counts as airborne from its first frame. EFT's JumpPlayerState starts in PushingFromTheGround: the player is still
        // on the ground for its lift delay (JUMP_DELAY_BY_SPEED, longer the faster you go) while the jump animation already plays,
        // and FreefallTime only counts once off the ground. A fall without a jump still waits airborneFreefallTime.

        // Both arms are frozen at their pre-sprint grip pose during a sprint with the run animation disabled. While a gun is held the
        // right-arm IK (_limbs[1] == rightArmIk) is off, so the right arm is pure body animation and the sprint clip twists the wrist
        // off the grip. The arm bones' local rotations are saved every non-sprint frame and the last save is re-applied during the run.

        // Right Arm State
        private static Transform[] rightArmBones;        // [collarbone, upperarm, forearm1, forearm2, forearm3/wrist, palm]
        private static Quaternion[] rightFrozenArmRot;   // the snapshot we hold during the run
        private static Quaternion[] rightLastNonSprintArmRot; // rolling pre-sprint capture

        // Left Arm State
        private static Transform[] leftArmBones;         // [collarbone, upperarm, forearm1, forearm2, forearm3/wrist, palm]
        private static Quaternion[] leftFrozenArmRot;    // the snapshot we hold during the run
        private static Quaternion[] leftLastNonSprintArmRot; // rolling pre-sprint capture

        private static bool armPoseFrozen = false;

        // The upperarm and forearm bones each carry a FinalIK TwistRelax (set up in InitVRPatches, weights 3/1.8/1/1) that re-rolls
        // the forearm twist every LateUpdate, after our freeze. On the left arm it sometimes rolls the frozen forearm while the IK
        // keeps the hand pinned to the gun. While the freeze holds, these weights are zeroed, then restored.
        // Only the twist bones are touched, never the IK hand pin.
        // Indices into the arm-bone chain that own a TwistRelax (upperarm, forearm1, forearm2, forearm3/wrist).
        private static readonly int[] twistRelaxBoneIdx = { 1, 2, 3, 4 };
        private static TwistRelax[] rightTwistRelax;
        private static float[] rightTwistRelaxWeights; // original weights, restored when not frozen
        private static TwistRelax[] leftTwistRelax;
        private static float[] leftTwistRelaxWeights;
        private static bool armTwistRelaxed = false;   // true while we've zeroed the weights for a freeze

        // Resolve the TwistRelax components (+ their configured weights) on an already-resolved arm chain.
        private static void ResolveTwistRelax(Transform[] armBones, ref TwistRelax[] trs, ref float[] weights)
        {
            if (armBones == null || trs != null) return; // resolve once per arm
            trs = new TwistRelax[twistRelaxBoneIdx.Length];
            weights = new float[twistRelaxBoneIdx.Length];
            for (int k = 0; k < twistRelaxBoneIdx.Length; k++)
            {
                Transform t = armBones[twistRelaxBoneIdx[k]];
                TwistRelax tr = t != null ? t.GetComponent<TwistRelax>() : null;
                trs[k] = tr;
                weights[k] = tr != null ? tr.weight : 0f;
            }
        }

        // frozen=true -> zero the weights (hold the frozen twist); false -> restore the configured weights.
        private static void SetTwistRelaxFrozen(TwistRelax[] trs, float[] weights, bool frozen)
        {
            if (trs == null) return;
            for (int i = 0; i < trs.Length; i++)
                if (trs[i] != null) trs[i].weight = frozen ? 0f : weights[i];
        }

        // Resolve both arm bone chains from the wrists. Returns true if at least one arm resolves.
        private static bool ResolveArmBones()
        {
            // Resolve Right Arm
            if (rightArmBones == null)
            {
                Transform rWrist = TarkovVR.Patches.Core.VR.InitVRPatches.rightWrist; // Base HumanRForearm3
                if (rWrist != null)
                {
                    Transform rForearm2 = rWrist.parent;
                    Transform rForearm1 = rForearm2 != null ? rForearm2.parent : null;
                    Transform rUpperarm = rForearm1 != null ? rForearm1.parent : null;
                    Transform rCollar = rUpperarm != null ? rUpperarm.parent : null; // Base HumanRCollarbone - the arm root is frozen too, or the elbow still swings

                    if (rForearm2 != null && rForearm1 != null && rUpperarm != null)
                    {
                        Transform rPalm = null;
                        for (int i = 0; i < rWrist.childCount; i++)
                            if (rWrist.GetChild(i).name.IndexOf("Palm", StringComparison.OrdinalIgnoreCase) >= 0)
                            { rPalm = rWrist.GetChild(i); break; }

                        rightArmBones = new Transform[] { rCollar, rUpperarm, rForearm1, rForearm2, rWrist, rPalm };
                        rightFrozenArmRot = new Quaternion[rightArmBones.Length];
                        rightLastNonSprintArmRot = new Quaternion[rightArmBones.Length];

                        for (int i = 0; i < rightArmBones.Length; i++)
                            if (rightArmBones[i] != null) rightLastNonSprintArmRot[i] = rightArmBones[i].localRotation;
                    }
                }
            }

            // Resolve Left Arm
            if (leftArmBones == null)
            {
                Transform lWrist = TarkovVR.Patches.Core.VR.InitVRPatches.leftWrist; // Base HumanLForearm3
                if (lWrist != null)
                {
                    Transform lForearm2 = lWrist.parent;
                    Transform lForearm1 = lForearm2 != null ? lForearm2.parent : null;
                    Transform lUpperarm = lForearm1 != null ? lForearm1.parent : null;
                    Transform lCollar = lUpperarm != null ? lUpperarm.parent : null; // Base HumanLCollarbone - the arm root is frozen too, or the elbow still swings

                    if (lForearm2 != null && lForearm1 != null && lUpperarm != null)
                    {
                        Transform lPalm = null;
                        for (int i = 0; i < lWrist.childCount; i++)
                            if (lWrist.GetChild(i).name.IndexOf("Palm", StringComparison.OrdinalIgnoreCase) >= 0)
                            { lPalm = lWrist.GetChild(i); break; }

                        leftArmBones = new Transform[] { lCollar, lUpperarm, lForearm1, lForearm2, lWrist, lPalm };
                        leftFrozenArmRot = new Quaternion[leftArmBones.Length];
                        leftLastNonSprintArmRot = new Quaternion[leftArmBones.Length];

                        for (int i = 0; i < leftArmBones.Length; i++)
                            if (leftArmBones[i] != null) leftLastNonSprintArmRot[i] = leftArmBones[i].localRotation;
                    }
                }
            }

            // Cache the TwistRelax components (once per arm) now that the chains are resolved.
            ResolveTwistRelax(rightArmBones, ref rightTwistRelax, ref rightTwistRelaxWeights);
            ResolveTwistRelax(leftArmBones, ref leftTwistRelax, ref leftTwistRelaxWeights);

            // Proceed as long as we've found at least one arm
            return rightArmBones != null || leftArmBones != null;
        }

        // Player.IkProcess prefix stage (FramePipeline)
        internal static bool RemoveSprintAnimFromHands(EFT.Player __instance)
        {
            if (!__instance.IsYourPlayer)
                return true;
            // On a mounted gun, MountedGun drives the hands (on its handles or on their controllers) and the sprint / air hold below doesn't apply
            bool onMountedGun = Source.Player.Interactions.MountedGun.DriveArms(__instance);
            if (__instance.HandsIsEmpty)
                return false;
            if (onMountedGun)
                return true;

            bool trulyInAir = airborneFreefallTime > 0f &&
                              (__instance.MovementContext.FreefallTime > airborneFreefallTime ||
                               (__instance.MovementContext.CurrentState is JumpPlayerState));

            bool disableAnim = (__instance.IsSprintEnabled && VRGlobals.player.MovementContext._poseLevel != 0 && VRSettings.GetDisableRunAnim()) || trulyInAir;

            float currentTime = Time.time;

            if (wasSprinting && !disableAnim)
                zeroOutEndTime = currentTime + ZERO_OUT_DURATION;

            wasSprinting = disableAnim;

            bool shouldStayZeroed = disableAnim || (currentTime < zeroOutEndTime);

            // Use the gun's own marker even while it is slung: then _markers[1] is the freed hand's IK target, whose grandparent is the VR rig
            Transform gunRightMarker = TarkovVR.Source.Player.Interactions.ChestHang.GunRightMarker(__instance);
            if (shouldStayZeroed && gunRightMarker?.parent?.parent != null)
            {
                var ik = gunRightMarker.parent.parent;
                ik.localPosition = Vector3.zero;
                ik.localEulerAngles = Vector3.zero;
                // Remove the jump / run animation but keep the gun's recoil, which Tarkov put on this same bone earlier in the pass
                TarkovVR.Source.Weapons.RecoilPose.PutBackOnZeroed(ik);
            }

            // Hold both arms at their pre-sprint grip pose so the run animation's wrist twist / arm swing
            // is removed while the hands keep gripping the gun.
            bool runAnimDisabledSprint = __instance.IsSprintEnabled && VRSettings.GetDisableRunAnim();

            // Not gated on left-handed mode: both arms freeze in either
            if (VRGlobals.firearmController != null && ResolveArmBones())
            {
                // Zero the TwistRelax weights during the freeze so it can't re-twist the frozen arm; restore them otherwise
                SetTwistRelaxFrozen(rightTwistRelax, rightTwistRelaxWeights, runAnimDisabledSprint);
                SetTwistRelaxFrozen(leftTwistRelax, leftTwistRelaxWeights, runAnimDisabledSprint);
                armTwistRelaxed = runAnimDisabledSprint;

                if (runAnimDisabledSprint)
                {
                    if (!armPoseFrozen)
                    {
                        if (rightArmBones != null) Array.Copy(rightLastNonSprintArmRot, rightFrozenArmRot, rightArmBones.Length);
                        if (leftArmBones != null) Array.Copy(leftLastNonSprintArmRot, leftFrozenArmRot, leftArmBones.Length);
                        armPoseFrozen = true;
                    }

                    if (rightArmBones != null)
                    {
                        for (int i = 0; i < rightArmBones.Length; i++)
                            if (rightArmBones[i] != null) rightArmBones[i].localRotation = rightFrozenArmRot[i];
                    }

                    if (leftArmBones != null)
                    {
                        for (int i = 0; i < leftArmBones.Length; i++)
                            if (leftArmBones[i] != null) leftArmBones[i].localRotation = leftFrozenArmRot[i];
                    }
                }
                else
                {
                    armPoseFrozen = false;

                    if (rightArmBones != null)
                    {
                        for (int i = 0; i < rightArmBones.Length; i++)
                            if (rightArmBones[i] != null) rightLastNonSprintArmRot[i] = rightArmBones[i].localRotation;
                    }

                    if (leftArmBones != null)
                    {
                        for (int i = 0; i < leftArmBones.Length; i++)
                            if (leftArmBones[i] != null) leftLastNonSprintArmRot[i] = leftArmBones[i].localRotation;
                    }
                }
            }

            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerAnimator), "EnableSprint")]
        private static void DisableLayer1DuringSprint(PlayerAnimator __instance)
        {
            if (VRSettings.GetDisableRunAnim())
            {
                __instance.Animator.SetLayerWeight(1, 0f);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UnityAnimatorWrapper), "SetAnimator")]
        private static void ReemoveSprintAnimFromHands(UnityAnimatorWrapper __instance)
        {
            __instance.Animator.SetLayerWeight(4, 0);
        }
    }
}
