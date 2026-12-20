using RootMotion.FinalIK;
using TarkovVR.Source.Controls;
using TarkovVR.Source.Weapons;
using UnityEngine;
using TarkovVR.Source.Player.Body;
using TarkovVR.Source.Dev;

namespace TarkovVR.Source.Player.Interactions
{
    // A held loot item taken in both hands. When the free hand grips within reach of the item's surface, it takes hold where it touched
    // (snapped onto the surface, Grasp.TryGraspItemShift). The first hand stays the anchor: the item keeps its grip there and turns about it
    // so the line to the second grip follows the second controller, plus a share of the second hand's roll about that line. The second hand
    // is drawn locked to its grip: its arm's IK target and EFT's hand marker are both secondHandLatch, a child of the item.
    // If the second hand lets go, the first keeps the item; if the first lets go, the item passes to the second (HandOffToSecondHand).
    internal partial class HandsInteractionController
    {
        [Tunable("Loot & hands", TunableKind.Switch, "Hold loot with both hands.")]
        public static bool twoHandedLoot = true;
        [Tunable("Loot & hands", TunableKind.Tune, "How close the free palm must be to a held item's surface to take it too.", Unit = "m")]
        public static float secondHandReach = 0.06f;        // m: a free palm this close to the held item's surface takes it on a grip press
        [Tunable("Loot & hands", TunableKind.Tune, "How much of the second hand's roll the item follows.")]
        public static float secondHandRollShare = 0.5f;     // how much of the second hand's roll about the grip-to-grip line the item takes

        private bool secondHandHolding;
        private Transform secondHandLatch;                  // the second arm's IK target: its grip on the item (a child of the item)
        private Vector3 secondHandInItemPosition;           // that grip in the item's frame (unscaled); anchorInItemPosition is the anchor's
        private Quaternion secondHandInItemRotation;
        private Vector3 anchorInItemPosition;
        private Vector3 secondGripInRig;                    // the grip, snapped onto the surface, in that controller's rig frame

        // This hand holds the held item (the anchor or the second hand)
        private bool HoldsLoot(bool dominant)
        {
            return heldItem != null && (heldInDominantHand == dominant || (secondHandHolding && secondHandLatch != null));
        }

        // What this hand's arm reaches for while it holds the item: its rig hand (the anchor), or its grip on the item (the second hand)
        private Transform GraspRig(bool dominant)
        {
            if (heldItem == null)
                return null;
            if (dominant == heldInDominantHand)
                return cachedHand;
            return secondHandHolding ? secondHandLatch : null;
        }

        private static Transform HandRigTransform(bool dominant)
        {
            if (VRGlobals.vrPlayer == null)
                return null;
            GameObject hand = dominant ? VRGlobals.vrPlayer.RightHand : VRGlobals.vrPlayer.LeftHand;
            return hand != null ? hand.transform : null;
        }

        private static LimbIK HandArmIk(bool dominant)
        {
            if (VRGlobals.ikManager == null)
                return null;
            return dominant ? VRGlobals.ikManager.rightArmIk : VRGlobals.ikManager.leftArmIk;
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------

        // Called from Update, after the loot pointer and before the held item's drop check: the free hand taking hold, the second hand letting go
        private void UpdateSecondHand()
        {
            // Using an item or eating drives the arms itself and puts the held item away
            if (!twoHandedLoot || heldItem == null || !HeldItemAlive() || VRGlobals.usingItem || EatingInteractionController.ManualActive)
            {
                EndSecondHand();
                return;
            }
            bool secondDominant = !heldInDominantHand;
            VRBoolean grip = secondDominant ? primaryHandGrip : secondaryHandGrip;
            if (secondHandHolding)
            {
                if (!grip.state)
                    EndSecondHand();
                else
                    AssertSecondHandLatch();
                return;
            }
            if (isSummoningLoot || !grip.stateDown || !SecondHandFree(secondDominant))
                return;
            GraspHand anchorGrasp = graspHands[heldInDominantHand ? 1 : 0];
            if (anchorGrasp.item != heldItem || anchorGrasp.shape == null || anchorGrasp.pinch)
                return;
            Transform item = heldItem.transform;
            if (!TryGetGraspContact(secondDominant, false, out Vector3 contact, out _, out _)
                || !anchorGrasp.shape.NearestSurface(contact, item.position, item.rotation, out Vector3 surface, out _, out bool inside)
                || (!inside && (surface - contact).sqrMagnitude > secondHandReach * secondHandReach))
                return;
            BeginSecondHand(secondDominant, anchorGrasp.shape);
        }

        // The hand is on nothing else that takes its grip (the same gates the loot pointer uses for that hand)
        private bool SecondHandFree(bool dominant) => HandClearOfGun(dominant) && (dominant || !Handedness.GunInLeftHand);

        // Not on a body, and out of the gun's own grabs (the foregrip, a magazine, the gun's grip, a gun on the body). The doors use
        // this alone: they draw the off hand on the right arm while the gun is in the left hand (PhysicalDoors.OnRightArm).
        private bool HandClearOfGun(bool dominant)
        {
            if (bodyInteractionArmed && bodyGrabDominant == dominant)
                return false;
            if (dominant)
                return DominantHandFree();
            return !NearForegrip() && !VRReloadController.OwnsOffHand && !ChestHang.OffHandAtGunGrip && !BodyWeapons.OffHandAtBodyGun;
        }

        private void BeginSecondHand(bool secondDominant, GraspShape shape)
        {
            Transform rig = HandRigTransform(secondDominant);
            if (rig == null || cachedHand == null)
                return;
            Transform item = heldItem.transform;
            // Snap the grip onto the surface where the hand touched: the hand moves opposite to the shift the item would need to sit in it
            Vector3 handPosition = rig.position;
            if (TryGraspItemShift(secondDominant, shape, false, item.position, item.rotation, out Vector3 itemShift))
                handPosition -= itemShift;
            if (secondHandLatch == null)
                secondHandLatch = new GameObject("SPTVR second hand on loot").transform;
            secondHandLatch.SetParent(item, worldPositionStays: false);
            secondHandLatch.SetPositionAndRotation(handPosition, rig.rotation);
            Quaternion itemInverse = Quaternion.Inverse(item.rotation);
            secondHandInItemPosition = itemInverse * (handPosition - item.position);
            secondHandInItemRotation = itemInverse * rig.rotation;
            anchorInItemPosition = itemInverse * (cachedHand.position - item.position);
            secondGripInRig = Quaternion.Inverse(rig.rotation) * (handPosition - rig.position);
            secondHandHolding = true;
            AssertSecondHandLatch();
            VRInput.Haptic.Execute(0, 0.06f, 1, 0.45f, secondDominant ? primaryInputSource : secondaryInputSource);
        }

        // Every frame while the second hand holds, point its arm at its grip on the item. EFT also solves the arms onto its hand markers, so
        // the marker is moved too (as ChestHang.KeepGunHandFree does for a freed right arm).
        private void AssertSecondHandLatch()
        {
            if (!secondHandHolding || secondHandLatch == null)
                return;
            bool secondDominant = !heldInDominantHand;
            LimbIK arm = HandArmIk(secondDominant);
            if (arm != null && arm.solver != null && arm.solver.target != secondHandLatch)
                HandTargets.Set(arm, secondHandLatch, HandOwner.TwoHandedLoot);
            int marker = secondDominant ? 1 : 0;
            if (VRGlobals.player != null && VRGlobals.player._markers != null && VRGlobals.player._markers.Length > marker
                && VRGlobals.player._markers[marker] != secondHandLatch)
                VRGlobals.player._markers[marker] = secondHandLatch;
        }

        // The second hand lets go (or the hold ended some other way): its arm goes back to its controller, and the item stays with the anchor
        private void EndSecondHand()
        {
            if (!secondHandHolding)
                return;
            secondHandHolding = false;
            GiveSecondArmBack(!heldInDominantHand);
            if (heldItem != null && cachedHand != null && HeldItemAlive())
            {
                cachedGrabOffset = cachedHand.InverseTransformPoint(heldItem.transform.position);
                cachedGrabRotation = Quaternion.Inverse(cachedHand.rotation) * heldItem.transform.rotation;
            }
            if (secondHandLatch != null)
                secondHandLatch.SetParent(null, worldPositionStays: false);
        }

        // The latch can be destroyed with the item (taking it into the inventory destroys it and its children), so a destroyed target counts as ours
        private void GiveSecondArmBack(bool secondDominant)
        {
            Transform rig = HandRigTransform(secondDominant);
            LimbIK arm = HandArmIk(secondDominant);
            if (arm != null && arm.solver != null && (arm.solver.target == null || arm.solver.target == secondHandLatch))
                HandTargets.Set(arm, rig, HandOwner.TwoHandedLoot);
            int marker = secondDominant ? 1 : 0;
            if (VRGlobals.player != null && VRGlobals.player._markers != null && VRGlobals.player._markers.Length > marker
                && (VRGlobals.player._markers[marker] == null || VRGlobals.player._markers[marker] == secondHandLatch))
                VRGlobals.player._markers[marker] = rig;
        }

        // Called from LateUpdate: Update returns early during a sprint or a menu, and the hold can end meanwhile (the item stowed, taken or dropped)
        private void KeepSecondHand()
        {
            if (!secondHandHolding)
                return;
            if (heldItem == null || !HeldItemAlive() || secondHandLatch == null || VRGlobals.usingItem || EatingInteractionController.ManualActive)
                EndSecondHand();
            else
                AssertSecondHandLatch();
        }

        // The anchor lets go while the second hand holds: the item passes to the second hand, placed where that hand's grip puts it (hand and
        // item move together, so the hand doesn't come off it). A later release of that hand drops it as usual.
        private void HandOffToSecondHand()
        {
            bool newDominant = !heldInDominantHand;
            Transform newRig = HandRigTransform(newDominant);
            if (newRig == null || heldItem == null)
            {
                EndSecondHand();
                return;
            }
            Quaternion itemRotation = newRig.rotation * Quaternion.Inverse(secondHandInItemRotation);
            Vector3 itemPosition = newRig.position - itemRotation * secondHandInItemPosition;
            secondHandHolding = false;
            GiveSecondArmBack(newDominant);
            if (secondHandLatch != null)
                secondHandLatch.SetParent(null, worldPositionStays: false);

            Transform item = heldItem.transform;
            item.SetParent(newRig, worldPositionStays: true);
            item.SetPositionAndRotation(itemPosition, itemRotation);
            heldInDominantHand = newDominant;
            cachedHand = newRig;
            cachedGrabOffset = newRig.InverseTransformPoint(itemPosition);
            cachedGrabRotation = Quaternion.Inverse(newRig.rotation) * itemRotation;
            cachedItemPosition = itemPosition;
            // The grasp shape moves to the hand still holding the item, so the old anchor's grip opens without disposing it
            GraspHand oldAnchor = graspHands[newDominant ? 0 : 1];
            GraspHand newAnchor = graspHands[newDominant ? 1 : 0];
            if (newAnchor.item == heldItem && newAnchor.shape == oldAnchor.shape)
            {
                newAnchor.ownsShape = oldAnchor.ownsShape;
                oldAnchor.ownsShape = false;
            }
            NotifyWeightChanged();
            VRInput.Haptic.Execute(0, 0.06f, 1, 0.45f, newDominant ? primaryInputSource : secondaryInputSource);
        }

        // The item's pose with both hands on it (for UpdateHeldItemPosition). It keeps the anchor's grip and turns about it so the
        // grip-to-grip line points at the second controller, plus secondHandRollShare of that hand's roll about the line.
        private bool TryTwoHandedPose(out Vector3 position, out Quaternion rotation)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;
            bool secondDominant = !heldInDominantHand;
            Transform secondRig = HandRigTransform(secondDominant);
            if (!secondHandHolding || secondRig == null || cachedHand == null)
                return false;
            Quaternion oneHanded = cachedHand.rotation * cachedGrabRotation;
            Vector3 anchorWorld = cachedHand.TransformPoint(cachedGrabOffset) + oneHanded * anchorInItemPosition;
            Vector3 heldLine = oneHanded * (secondHandInItemPosition - anchorInItemPosition);
            // Where the second controller puts its grip (the grip was snapped onto the surface, away from the controller)
            Vector3 wantedLine = secondRig.position + secondRig.rotation * secondGripInRig - anchorWorld;
            rotation = oneHanded;
            if (heldLine.sqrMagnitude > 1e-6f && wantedLine.sqrMagnitude > 1e-6f)
            {
                rotation = Quaternion.FromToRotation(heldLine, wantedLine) * oneHanded;
                Quaternion secondHandSays = secondRig.rotation * Quaternion.Inverse(secondHandInItemRotation);
                Quaternion roll = TwistAround(secondHandSays * Quaternion.Inverse(rotation), wantedLine.normalized);
                rotation = Quaternion.Slerp(Quaternion.identity, roll, secondHandRollShare) * rotation;
            }
            position = anchorWorld - rotation * anchorInItemPosition;
            return true;
        }
    }
}
