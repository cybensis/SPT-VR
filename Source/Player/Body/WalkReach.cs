using RootMotion.FinalIK;
using TarkovVR.Source.Controls;
using TarkovVR.Source.Dev;
using UnityEngine;

namespace TarkovVR.Source.Player.Body
{
    // Measures at the arm IK (the body has walked this frame, the rig is pinned, the shoulders placed) where the body's eyes, the
    // shoulders and the hand targets sit off your head along your look, and how far each hand is past its arm's reach. Averaged per
    // second and per walk direction, so standing and walking can be compared.
    internal static class WalkReach
    {
        [Tunable("Body", TunableKind.Log, "A [WalkReach] line a second: standing or walking which way, how far the body's eyes, your shoulders and hands "
            + "sit off your head along your look, and how far each hand is beyond the arm's reach.", Suggested = true)]
        public static bool debugLog = false;

        // BodyFollow's measure this frame (in Update): your head ahead of the body's eyes along your look
        internal static float bodyFollowAlong;
        // OverrideShoulders this frame: the animated right shoulder ahead of its head-placed target along your look
        internal static float animatedShoulderAhead;

        private static string currentState;
        private static int samples;
        private static float nextLog;
        private static float headAheadOfEyes, eyesAcross, followAhead, shoulderBehindHead, leftShoulderBehindHead, animatedAhead, rightHandAhead, leftHandAhead;
        private static float rightShort, leftShort;
        private static float mostRightShort = float.MinValue, mostLeftShort = float.MinValue;

        // Player.IkProcess postfix, after ArmLength.Apply
        internal static void Sample(EFT.Player player)
        {
            if (!debugLog || VRGlobals.VRCam == null || VRGlobals.ikManager == null || player.PlayerBones == null || player.PlayerBones.Head == null)
                return;
            LimbIK rightArm = VRGlobals.ikManager.rightArmIk, leftArm = VRGlobals.ikManager.leftArmIk;
            if (rightArm == null || leftArm == null || rightArm.solver.bone1.transform == null || leftArm.solver.bone1.transform == null)
                return;

            Transform head = VRGlobals.VRCam.transform;
            Vector3 look = new Vector3(head.forward.x, 0f, head.forward.z);
            if (look.sqrMagnitude < 0.01f)
                return;
            look.Normalize();
            Vector3 across = Vector3.Cross(Vector3.up, look);

            Vector2 stick = VRInput.LeftJoystick.axis;
            string state = stick.sqrMagnitude < BodyFollow.stickDeadZone * BodyFollow.stickDeadZone ? "standing"
                : Mathf.Abs(stick.y) >= Mathf.Abs(stick.x) ? (stick.y > 0f ? "walking forward" : "walking back")
                : (stick.x > 0f ? "walking right" : "walking left");
            if (VRGlobals.firearmController?.IsAiming ?? false)
                state += ", aiming";
            if ((state != currentState || Time.time >= nextLog) && samples > 0)
                Flush();
            if (state != currentState)
            {
                currentState = state;
                nextLog = Time.time + 1f;
            }

            Vector3 eyes = UpperBodySolver.EyesOf(player.PlayerBones.Head.Original);
            Vector3 headToEyes = eyes - head.position;
            headAheadOfEyes += -Vector3.Dot(headToEyes, look);
            eyesAcross += Vector3.Dot(headToEyes, across);
            followAhead += bodyFollowAlong;
            shoulderBehindHead += -Vector3.Dot(rightArm.solver.bone1.transform.position - head.position, look);
            leftShoulderBehindHead += -Vector3.Dot(leftArm.solver.bone1.transform.position - head.position, look);
            animatedAhead += animatedShoulderAhead;
            rightHandAhead += Vector3.Dot(HandTarget(rightArm) - head.position, look);
            leftHandAhead += Vector3.Dot(HandTarget(leftArm) - head.position, look);
            float right = PastReach(rightArm), left = PastReach(leftArm);
            rightShort += right;
            leftShort += left;
            mostRightShort = Mathf.Max(mostRightShort, right);
            mostLeftShort = Mathf.Max(mostLeftShort, left);
            samples++;
        }

        private static Vector3 HandTarget(LimbIK arm) => arm.solver.target != null ? arm.solver.target.position : arm.solver.IKPosition;

        // How far the hand target is beyond the straight arm (negative = within reach)
        private static float PastReach(LimbIK arm)
        {
            Vector3 shoulder = arm.solver.bone1.transform.position, elbow = arm.solver.bone2.transform.position, wrist = arm.solver.bone3.transform.position;
            return Vector3.Distance(HandTarget(arm), shoulder) - (Vector3.Distance(shoulder, elbow) + Vector3.Distance(elbow, wrist));
        }

        private static void Flush()
        {
            float n = samples / 100f; // averages in cm
            Plugin.MyLog.LogInfo($"[WalkReach] {currentState} ({samples} frames): your head {headAheadOfEyes / n:+0.0;-0.0} cm ahead of the body's eyes "
                + $"({eyesAcross / n:+0.0;-0.0} across; BodyFollow measured {followAhead / n:+0.0;-0.0} in Update) | shoulders behind your head R {shoulderBehindHead / n:0.0} L {leftShoulderBehindHead / n:0.0} cm "
                + $"(the animated right shoulder {animatedAhead / n:+0.0;-0.0} off its head spot) | hands ahead of your head R {rightHandAhead / n:0.0} L {leftHandAhead / n:0.0} cm "
                + $"| past reach R {rightShort / n:+0.0;-0.0} (most {mostRightShort * 100f:+0.0;-0.0}) L {leftShort / n:+0.0;-0.0} (most {mostLeftShort * 100f:+0.0;-0.0}) cm");
            samples = 0;
            headAheadOfEyes = eyesAcross = followAhead = shoulderBehindHead = leftShoulderBehindHead = animatedAhead = rightHandAhead = leftHandAhead = 0f;
            rightShort = leftShort = 0f;
            mostRightShort = mostLeftShort = float.MinValue;
            nextLog = Time.time + 1f;
        }
    }
}
