using System.Collections.Generic;
using UnityEngine;
using TarkovVR.Source.Dev;
using TarkovVR.Source.Player.Body;

namespace TarkovVR.Source.Player.Interactions
{
    // The hands' fingers on what they hold: the clip's finger pose for the part each hand carries (FoodData's hold of that
    // part in that palm, mirrored from the other palm when the runtime holds it in the other hand), over the frozen arms
    // animator. The animator stops wherever the eat froze it, so its fingers were whatever that moment of the clip had (a
    // hand mid-reach, or the other hand's job for the foods held in the other hand from the clip). A hand latched onto the
    // item, and the opening hand while the open plays on, keep the clip's own animated fingers.
    internal static partial class EatingInteractionController
    {
        [Tunable("Eating", TunableKind.Switch, "Each hand's fingers close on what it holds the way the game's own animation holds it. Off: the paused animation's fingers.")]
        public static bool clipFingers = true;
        public static float clipFingerBlendRate = 10f;   // 1/s ease of the hold pose in and out
        public static float clipFingerSwitchRate = 12f;  // 1/s ease from one held part's pose to the next (the cap, then nothing, ...)

        private sealed class HandFingers
        {
            public Transform palm;
            public Transform[] joints;                          // pose order: the palm, then Digit11..Digit53
            public readonly Quaternion[] shown = new Quaternion[16];
            public bool shownValid;
            public float weight;
            public Quaternion[] pose;                            // the pose eased toward (kept while easing out)
        }

        private static readonly HandFingers dominantFingers = new HandFingers(), offFingers = new HandFingers();
        private static readonly Dictionary<string, Quaternion[]> clipFingerPoses = new Dictionary<string, Quaternion[]>();

        // Player.LateUpdate postfix (LateZeroProps), after the animator wrote the fingers this frame
        private static void ApplyClipFingers()
        {
            if (!clipFingers || !active || !reparented || manualDone || def == null || style == null)
                return;
            ApplyHandFingers(Hand.Dominant, dominantFingers);
            ApplyHandFingers(Hand.Off, offFingers);
        }

        private static void ApplyHandFingers(Hand hand, HandFingers fingers)
        {
            if (fingers.joints == null)
            {
                fingers.palm = (hand == Hand.Dominant ? VRGlobals.ikManager?.rightArmIk : VRGlobals.ikManager?.leftArmIk)?.solver?.bone3?.transform;
                if (fingers.palm == null)
                    return;
                fingers.joints = FingerJoints(fingers.palm, hand == Hand.Dominant ? "Base HumanR" : "Base HumanL");
            }

            Quaternion[] pose = HandWorksTheItem(hand) ? null : HeldPose(hand);
            if (pose != null)
                fingers.pose = pose; // a new part's pose eases in from the one shown (clipFingerSwitchRate)
            fingers.weight = Mathf.MoveTowards(fingers.weight, pose != null ? 1f : 0f, clipFingerBlendRate * Time.deltaTime);
            if (fingers.weight <= 0f || fingers.pose == null)
            {
                // Fully out: the next pose eases in from the animator's fingers (through the weight), not from this one
                fingers.shownValid = false;
                return;
            }

            float ease = 1f - Mathf.Exp(-clipFingerSwitchRate * Time.deltaTime);
            float weight = Mathf.SmoothStep(0f, 1f, fingers.weight);
            for (int index = 1; index < 16; index++)
            {
                Transform joint = fingers.joints[index];
                if (joint == null)
                    continue;
                fingers.shown[index] = fingers.shownValid ? Quaternion.Slerp(fingers.shown[index], fingers.pose[index], ease) : fingers.pose[index];
                joint.localRotation = Quaternion.Slerp(joint.localRotation, fingers.shown[index], weight);
            }
            fingers.shownValid = true;
        }

        // The hand on the item's moving part (the open's latch, the reach into a bag until it has the cracker) and the opening
        // hand while the open plays on: the clip animates those fingers
        private static bool HandWorksTheItem(Hand hand)
        {
            if (handLatched && latchedHandIsDominant == (hand == Hand.Dominant) && !(reachingIn && reachGrabbed))
                return true;
            return (playingOpen || playingOpenAnim) && hand == style.openHand;
        }

        // The finger pose for what this hand carries now, or null (nothing in it, or no clip hold for it)
        private static Quaternion[] HeldPose(Hand hand)
        {
            string part = HeldPart(hand);
            if (part == null)
                return null;
            string palm = Palm(hand);
            string key = palm + "/" + part;
            if (clipFingerPoses.TryGetValue(key, out Quaternion[] cached))
                return cached;

            Quaternion[] pose = null;
            ClipFood food = ClipDataFor(def);
            string clipPart = part;
            bool piece = part == def.foodPieceName;
            if (piece && def.pieceClipPart != null)
                clipPart = def.pieceClipPart;
            // a taken piece: the fingers of the hold its grip is (ApplyClipData)
            bool taken = piece && PieceIsTaken(def);
            ClipHold hold = taken ? TakenPieceHold(food, clipPart, palm) : LongestHold(food, clipPart, palm);
            if (hold?.fingers != null && hold.fingers.Length >= 48)
                pose = PoseFrom(hold.fingers);
            else
            {
                // Held in the other hand in the clip: its mirror image
                string otherPalm = palm == "R" ? "L" : "R";
                ClipHold other = taken ? TakenPieceHold(food, clipPart, otherPalm) : LongestHold(food, clipPart, otherPalm);
                if (other?.fingers != null && other.fingers.Length >= 48)
                {
                    var mirrored = new Quaternion[16];
                    if (HandMirror.TryMirrorPose(PoseFrom(other.fingers), rightToLeft: otherPalm == "R", mirrored))
                        pose = mirrored;
                }
            }
            clipFingerPoses[key] = pose;
            LogStep($"[ManualEat] Fingers for {part} in the {(palm == "R" ? "right" : "left")} hand: {(pose == null ? "none in the clip data" : hold != null ? "the clip's hold" : "the other hand's, mirrored")}.");
            return pose;
        }

        // The part a hand carries at runtime: the held item in the holding hand, the taken piece / spoon / cap / cover in the other
        private static string HeldPart(Hand hand)
        {
            if (hand != style.openHand)
                return def.rootName;
            switch (def.kind)
            {
                case FoodKind.CannedFood:
                    if (spoonR != null && spoonR.enabled) return def.spoonName;
                    return foodR != null && foodR.enabled ? def.foodPieceName : null;
                case FoodKind.Handheld:
                    return coverDetached ? def.coverName : null;
                case FoodKind.Bag:
                    return crackersShown ? def.foodPieceName : null;
                case FoodKind.Pack:
                case FoodKind.ReachBag:
                    return foodR != null && foodR.enabled && foodHolder != null && foodT != null && foodT.parent == foodHolder.transform ? def.foodPieceName : null;
                case FoodKind.Drink:
                    return capDetached && !def.capHinged ? def.capName : null;
                default:
                    return null;
            }
        }

        private static Quaternion[] PoseFrom(float[] eulers)
        {
            var pose = new Quaternion[16];
            for (int index = 0; index < 16; index++)
                pose[index] = Quaternion.Euler(eulers[index * 3], eulers[index * 3 + 1], eulers[index * 3 + 2]);
            return pose;
        }

        // The palm and its finger joints in the pose order, by name (the palm also carries our prop holders and Tarkov's markers)
        private static Transform[] FingerJoints(Transform palm, string prefix)
        {
            var joints = new Transform[16];
            joints[0] = palm;
            foreach (Transform bone in palm.GetComponentsInChildren<Transform>(true))
            {
                string name = bone.name;
                if (name.Length != prefix.Length + 7 || !name.StartsWith(prefix, System.StringComparison.Ordinal)
                    || string.CompareOrdinal(name, prefix.Length, "Digit", 0, 5) != 0)
                    continue;
                int finger = name[prefix.Length + 5] - '0', joint = name[prefix.Length + 6] - '0';
                if (finger >= 1 && finger <= 5 && joint >= 1 && joint <= 3)
                    joints[(finger - 1) * 3 + joint] = bone;
            }
            return joints;
        }

        private static void ResetClipFingers()
        {
            foreach (HandFingers fingers in new[] { dominantFingers, offFingers })
            {
                fingers.palm = null;
                fingers.joints = null;
                fingers.shownValid = false;
                fingers.weight = 0f;
                fingers.pose = null;
            }
            clipFingerPoses.Clear();
        }
    }
}
