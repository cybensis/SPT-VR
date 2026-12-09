using System.Collections.Generic;
using Diz.LanguageExtensions;
using EFT;
using EFT.Interactive;
using EFT.InventoryLogic;
using TarkovVR.Source.Player.Interactions;
using UnityEngine;
using FirearmController = EFT.Player.FirearmController;

namespace TarkovVR.Source.Weapons
{
    // Two magazines in one hand (palming). With a new magazine held, the off-hand trigger at the gun's magazine takes that one too (the
    // grip is already busy). B releases the catch and the old magazine comes out, then the new one goes in while the old one stays in the
    // hand until it lets go. Tarkov has the animation (*_reload_admin, *_mag_admin on AK-type guns, with its mod_magazine_new bone), but
    // ReloadExternalMagOperation.SwitchToReloadWithNewMag only logs "Not Implemented". The hand poses are read from that clip.
    // The gun holds one magazine, so the old one moves to the rig the moment it comes free of the well, while its model stays
    // in the hand. Letting go at the chest leaves it in the rig; anywhere else throws it from the rig to the ground.
    // No room in the rig (the new one still holds its spot: Tarkov has nowhere for an item in a hand, and a swap with the gun's
    // magazine runs no hands operation, so the gun's model and chamber wouldn't follow): the old one is thrown out of the gun
    // as a hidden ground item that stays in the hand, like a magazine picked up off the ground. Let go at the chest it goes
    // into the rig, by then into the new one's spot; anywhere else it's put back on the ground from the hand.
    public static partial class VRReloadController
    {
        private sealed class PalmHold
        {
            public MagazineHold newMagazine;
            public MagazineHold oldMagazine;
            public Vector3[] fingers;
            public Vector3[] thumb;     // on the catch, with the new magazine in the hand; a rock-in gun's thumb works it (null = the gun's own pose)
        }

        // By animation set (m4a1 = m4a1_reload_admin at 1.6 s); the other clips' holds come from ReloadHolds.json. Few guns have the clip,
        // so the rest borrow the closest kind (FindPalmHold).
        private static readonly Dictionary<string, PalmHold> palmHolds = new Dictionary<string, PalmHold>
        {
            {
                "m4a1", new PalmHold
                {
                    // The magazine model, which sits 90 deg off the clip's mod_magazine bones
                    newMagazine = new MagazineHold { position = new Vector3(-0.158f, -0.206f, 0.069f), rotation = new Vector3(345f, 300.1f, 180f), magazineLength = 0.19f },
                    oldMagazine = new MagazineHold { position = new Vector3(-0.271f, -0.036f, 0.109f), rotation = new Vector3(277.6f, 120.5f, 359.8f), magazineLength = 0.19f },
                    fingers = new[]
                    {
                        Vector3.zero,
                        new Vector3(74.8f, 113.1f, 87.0f), new Vector3(357.7f, 359.5f, 5.7f), new Vector3(358.7f, 0.5f, 10.9f),      // thumb
                        new Vector3(347.0f, 335.5f, 29.3f), new Vector3(360.0f, 360.0f, 18.6f), new Vector3(360.0f, 359.9f, 52.5f),   // index
                        new Vector3(344.2f, 329.5f, 57.4f), new Vector3(354.0f, 357.9f, 33.9f), new Vector3(349.1f, 359.8f, 0.9f),    // middle
                        new Vector3(342.4f, 313.0f, 78.2f), new Vector3(354.2f, 357.4f, 24.0f), new Vector3(350.6f, 359.9f, 0.8f),    // ring
                        new Vector3(343.3f, 340.0f, 88.2f), new Vector3(348.6f, 3.9f, 15.4f), new Vector3(350.4f, 359.9f, 16.6f),     // pinky
                    },
                }
            },
        };

        private static GameObject palmedProp;
        private static Magazine palmedMagazine;
        private static PalmHold activePalmHold;

        private static bool HoldingPalmedMagazine => palmedProp != null;

        public static class Palming
        {
            public static bool palming = true;                  // false = no second magazine in the hand
            public static float palmGrabRadius = 0.10f;         // m, palm to the gun magazine's capsule; wider than an empty hand's since the new magazine is in the way
            public static float palmMaxThickness = 0.035f;      // m; a drum or a MAG5 doesn't fit in one hand with another magazine
            public static float palmMaxLength = 0.26f;          // m
            private static FirearmController palmedFor;
            private static HeldMagazineSource palmedSource;
            internal static bool palmedIsOld;                    // false = the new one, waiting while the hand pulls the gun's out
            private static bool palmedOnRightArm;               // the arm holding it (OnRightArm): it's let go if that changes
            private static bool palmedLetGo;                    // the grip opened before the old one's move to the rig had landed
            private static bool palmedOnGround;                 // the old one was thrown out of the gun (no room in the rig): a hidden ground item
            private static Magazine palmedThrown;               // thrown, its ground item not seen yet (PlaceDroppedMagazine)
            private static LootItem palmedGroundItem;
            private static float palmedGroundSince;             // FIKA's loot sync has to have it before a move takes it off the ground
            private static float palmedThrowDeadline;
            private static Vector3 palmedPosition;              // where it sits in the hand
            private static Quaternion palmedRotation;

            private static bool palmZoneEntered;

            private static bool InPalmZone(FirearmController firearmController, Weapon weapon, Slot magazineSlot)
            {
                if (MagazinePartlyOut)
                    return OffHandUnderMagazine(firearmController, magazineSlot, onItToo: true);
                return weapon.GetCurrentMagazine() != null && TryGetGunMagazineCapsule(firearmController, magazineSlot, out Vector3 magazineCenter, out Vector3 magazineBottom, out Vector3 upTheWell)
                    && DistanceToMagazineZone(OffHandPalm(), magazineCenter, magazineBottom, upTheWell) <= palmGrabRadius;
            }

            // A light buzz on coming into reach, so you know the trigger will take it
            internal static void UpdatePalmZoneBlip()
            {
                bool inZone = palming && heldSource == HeldMagazineSource.FromPouch && !onRail && !HoldingPalmedMagazine
                    && TryGetMagazineGun(out FirearmController firearmController, out Weapon weapon, out Slot magazineSlot)
                    && (!MagazineSlidesOntoHand || MagazinePartlyOut) && FindPalmHold(firearmController) != null && InPalmZone(firearmController, weapon, magazineSlot);
                if (inZone && !palmZoneEntered)
                    Pulse(SoundHand.OffHandAlone, 0.2f, 0.03f);
                palmZoneEntered = inZone;
            }

            private static bool RefusePalming(string reason)
            {
                LogAction($"[VRReload] no palming: {reason}");
                return false;
            }

            private static bool MagazineFitsPalm(GameObject magazineObject, Vector3 wellPointInObject)
            {
                return TryGetMagazineShape(magazineObject, wellPointInObject, out _, out float length, out float thinnestSide)
                    && length <= palmMaxLength && thinnestSide <= palmMaxThickness;
            }

            private const string RIFLE_PALM_POSE = "m4a1";
            private const string PISTOL_PALM_POSE = "p226r";
            private const string ROCK_IN_PALM_POSE = "ak74n";

            private static PalmHold FindPalmHold(FirearmController firearmController)
            {
                LoadRecordedGrips();
                if (palmHolds.TryGetValue(AnimationFamily(firearmController), out PalmHold own))
                    return own;
                string closestKind = VRGlobals.vrPlayer != null && VRGlobals.vrPlayer.isWeapPistol ? PISTOL_PALM_POSE
                    : RockInOf(firearmController) != null ? ROCK_IN_PALM_POSE : RIFLE_PALM_POSE;
                palmHolds.TryGetValue(closestKind, out PalmHold borrowed);
                return borrowed;
            }

            private static void PoseForThisMagazine(MagazineHold hold, GameObject prop, Vector3 wellPointInProp, out Vector3 position, out Quaternion rotation)
            {
                hold = InModelFrame(hold, prop);
                if (TryGetMagazineShape(prop, wellPointInProp, out Vector3 lengthAxis, out float length, out _))
                    hold = MoveAlongMagazine(hold, lengthAxis, length);
                position = hold.position;
                rotation = Quaternion.Euler(hold.rotation);
            }

            //-----------------------------------------------------------------------------------------------------------------------------

            // The trigger with a new magazine in the hand. Logs why it refused, since it's a gesture you can't see fail.
            internal static bool TryStartPalming()
            {
                if (!palming || heldSource != HeldMagazineSource.FromPouch || onRail || HoldingPalmedMagazine)
                    return false;
                if (!CanStartGrab(out FirearmController firearmController, out Weapon weapon, out Slot magazineSlot))
                    return RefusePalming("the gun isn't ready");
                if (MagazineSlidesOntoHand && !MagazinePartlyOut)
                    return RefusePalming("a pistol's magazine has to come partly out first: hold the release");
                PalmHold palmHold = FindPalmHold(firearmController);
                if (palmHold == null)
                    return RefusePalming($"no palming pose for '{AnimationFamily(firearmController)}'");
                if (weapon.MalfState.State == Weapon.EMalfunctionState.Feed)
                    return RefusePalming("feed malfunction");
                if (!InPalmZone(firearmController, weapon, magazineSlot))
                    return RefusePalming("hand not at the gun's magazine");

                ContainerCollectionView.SlotView magazineView = firearmController.Firearms.ContainerCollectionView.GetViewForSlot(magazineSlot);
                if (magazineView == null || magazineView.ItemView == null || magazineView.Bone == null)
                    return RefusePalming("no magazine model on the gun");
                if (!MagazineFitsPalm(heldProp, propWellPointLocal))
                    return RefusePalming($"{heldMagazine.LocalizedShortName()} is too big to palm");
                if (!MagazineFitsPalm(magazineView.ItemView.gameObject, magazineView.ItemView.InverseTransformPoint(magazineView.Bone.position)))
                    return RefusePalming("the gun's magazine is too big to palm");
                // It leaves the gun before the new one goes in: into the rig, or onto the ground (not in the hideout)
                Magazine gunMagazine = weapon.GetCurrentMagazine();
                if (gunMagazine != null && !CanDropToGround(gunMagazine) && !TryBuildMoveToRig(gunMagazine, out _))
                {
                    Pulse(SoundHand.OffHandAlone, 0.2f, 0.03f);
                    Pulse(SoundHand.OffHandAlone, 0.2f, 0.03f, 0.08f);
                    return RefusePalming("no room in the rig for the gun's magazine");
                }

                PoseForThisMagazine(palmHold.newMagazine, heldProp, propWellPointLocal, out palmedPosition, out palmedRotation);
                ToOffHandPalm(heldProp, magazineView.Bone, ref palmedPosition, ref palmedRotation);
                palmedOnRightArm = OffHandOnRightArm;
                palmedProp = heldProp;
                palmedMagazine = heldMagazine;
                palmedSource = heldSource;
                palmedFor = firearmController;
                palmedIsOld = false;
                palmedLetGo = false;
                activePalmHold = palmHold;
                heldProp = null;
                ClearHold();

                GrabFromGun(firearmController, weapon, magazineSlot, takenWithRelease: false);
                if (!HoldingGunMagazine)
                {
                    ReturnPalmedNewToHold();
                    return false;
                }

                // Put the hand on the old magazine as the clip has it, with the new one carried in the palm
                PoseForThisMagazine(palmHold.oldMagazine, heldProp, propWellPointLocal, out Vector3 oldPosition, out Quaternion oldRotation);
                heldReloadGrip = new ReloadGrip { pull = new MagazineHold { position = oldPosition, rotation = oldRotation.eulerAngles } };
                magazineHandFingers = palmHold.fingers;
                SnapHandToGrip(oldPosition, oldRotation.eulerAngles);
                LogAction($"[VRReload] palming {palmedMagazine.LocalizedShortName()}, pulling {heldMagazine.LocalizedShortName()}");
                return true;
            }

            // The old magazine came free of the well. It moves to the rig and its model stays in the hand; the new one is now the one going in.
            internal static void FinishPalmPull()
            {
                Magazine oldMagazine = heldMagazine;
                GameObject oldProp = heldProp;
                FirearmController firearmController = heldForFirearm;

                bool roomInRig = TryBuildMoveToRig(oldMagazine, out OperationResult<MoveResult> moveResult);
                bool throwOut = !roomInRig && CanDropToGround(oldMagazine);
                if (!roomInRig && !throwOut)
                {
                    // Nowhere for it (the rig filled up since the trigger, in the hideout): it stays in the gun
                    onRail = false;
                    magazineLeftWell = true;
                    ReleaseHandLatch();
                    CancelHold();
                    ReturnPalmedNewToHold();
                    return;
                }

                oldProp.transform.SetParent(HandBone(), worldPositionStays: true);
                PoseForThisMagazine(activePalmHold.oldMagazine, oldProp, propWellPointLocal, out Vector3 oldPosition, out Quaternion oldRotation);
                ToOffHandPalm(oldProp, magazineWell, ref oldPosition, ref oldRotation);

                // The gun's model of it stays hidden until Tarkov removes it (as CommitHold, but this prop stays in the hand)
                pendingHiddenView = hiddenGunMagazineView;
                hiddenGunMagazineView = null;
                heldProp = null;
                ReleaseHandLatch();
                ExpectOperation(ExpectedOperation.PullOut, firearmController);
                palmedOnGround = throwOut;
                palmedGroundItem = null;
                if (roomInRig)
                {
                    VRGlobals.player.InventoryController.TryRunNetworkTransaction(moveResult);
                }
                else
                {
                    // Set first: the ground item can come back inside ThrowItem (PlaceDroppedMagazine -> TakeThrownMagazine)
                    palmedThrown = oldMagazine;
                    palmedThrowDeadline = Time.time + 3f;
                    float sentAt = Time.realtimeSinceStartup;
                    VRGlobals.player.InventoryController.ThrowItem(oldMagazine, false,
                        result => OnMoveAnswered("palmed magazine out of the gun (no room in the rig)", sentAt, result.Succeed, result.Error));
                }
                TryForceExpectedOperation();

                GameObject newProp = palmedProp;
                Magazine newMagazine = palmedMagazine;
                Vector3 newPosition = palmedPosition;
                Quaternion newRotation = palmedRotation;
                palmedProp = oldProp;
                palmedMagazine = oldMagazine;
                palmedIsOld = true;
                palmedPosition = oldPosition;
                palmedRotation = oldRotation;

                // In the clip the new magazine doesn't move in the hand on its way in: the wrist turns it to the well
                ArmNewMagazine(firearmController, newMagazine, newProp, palmedSource);
                freeHoldPosition = newPosition;
                freeHoldRotation = newRotation;
                magazineHandFingers = activePalmHold.fingers;

                PlayFirstGunSound(firearmController, SoundHand.OffHand.Seating, MAG_OUT_SOUNDS);
                Pulse(SoundHand.OffHand.Seating, 0.5f, 0.04f);
                LogAction($"[VRReload] {oldMagazine.LocalizedShortName()} out and in the hand{(throwOut ? " (no room in the rig: a hidden ground item until it's let go)" : "")}, "
                    + $"{newMagazine.LocalizedShortName()} next");
            }

            // The palmed old magazine's ground item, from the GameWorld.ThrowItem postfix (PlaceDroppedMagazine): hidden while the hand has it
            internal static bool TakeThrownMagazine(Item item, LootItem lootItem)
            {
                if (palmedThrown == null || item != palmedThrown || lootItem == null)
                    return false;
                palmedThrown = null;
                palmedGroundItem = lootItem;
                palmedGroundSince = Time.time;
                KeepPalmedGroundItemHidden();
                return true;
            }

            // With KeepGroundMagazineHidden: Tarkov shows a thrown item again a moment after it lands
            internal static void KeepPalmedGroundItemHidden()
            {
                if (palmedOnGround && palmedGroundItem != null && palmedMagazine != null && palmedGroundItem.Item == palmedMagazine)
                    HideGroundMagazine(palmedGroundItem);
            }

            // Makes a new magazine the held one, off the track, and works out its way into this gun (the second half of HoldNewMagazine)
            private static void ArmNewMagazine(FirearmController firearmController, Magazine magazine, GameObject prop, HeldMagazineSource source)
            {
                ContainerCollectionView.SlotView magazineView = firearmController.Firearms.ContainerCollectionView.GetViewForSlot(firearmController.Item.GetMagazineSlot());
                ModPlacer modPlacer = prop.GetComponent<ModPlacer>();
                seatedLocalPosition = modPlacer != null ? modPlacer.ModPosition : Vector3.zero;
                seatedLocalRotation = modPlacer != null ? Quaternion.Euler(modPlacer.ModRotation) : Quaternion.Euler(90f, 0f, 0f);
                propWellPointLocal = SeatedWellPointLocal(prop);
                railAxisInWell = RailAxisInWell(firearmController, prop, SeatedScale(prop));
                heldRockIn = RockInOf(firearmController);
                heldReloadGrip = FindReloadGrip(firearmController, magazine, prop, propWellPointLocal);

                heldSource = source;
                heldMagazine = magazine;
                heldForFirearm = firearmController;
                heldProp = prop;
                heldOnRightArm = OffHandOnRightArm;
                magazineWell = magazineView != null ? magazineView.Bone : null;
                magazineLeftWell = true;
                onRail = false;
                // It's right at the well already: it has to leave before the track can catch it
                railCatchArmed = false;
                railCatchClearance = 0f;
            }

            // The pull it was waiting on ended without the old magazine coming free: back to an ordinary new magazine in the hand
            private static void ReturnPalmedNewToHold()
            {
                GameObject prop = palmedProp;
                Magazine magazine = palmedMagazine;
                HeldMagazineSource source = palmedSource;
                FirearmController firearmController = palmedFor;
                palmedProp = null;
                palmedMagazine = null;
                palmedFor = null;
                if (prop == null || magazine == null || firearmController == null)
                {
                    ReturnPropToPool(prop);
                    return;
                }

                ArmNewMagazine(firearmController, magazine, prop, source);
                if (heldReloadGrip?.insert != null)
                {
                    freeHoldPosition = heldReloadGrip.insert.position;
                    freeHoldRotation = Quaternion.Euler(heldReloadGrip.insert.rotation);
                    ToOffHandPalm(prop, magazineWell, ref freeHoldPosition, ref freeHoldRotation, heldReloadGrip.insert.rightHand);
                    magazineHandFingers = MagazineFingersFrom(heldReloadGrip.insert, MAGAZINE_INSERT_FINGERS);
                }
                else
                {
                    GetPoseIn(HandBone(), prop.transform, out freeHoldPosition, out freeHoldRotation);
                    magazineHandFingers = MAGAZINE_INSERT_FINGERS;
                }
            }

            // Every frame, after the held magazine's update
            internal static void UpdatePalmedMagazine(bool gripReleased)
            {
                if (palmedMagazine == null)
                    return;
                if (palmedProp == null)
                {
                    ForgetPalmedMagazine();
                    return;
                }

                if (!palmedIsOld && !HoldingGunMagazine)
                {
                    ReturnPalmedNewToHold();
                    if (gripReleased)
                        ReleaseHeldMagazine();
                    return;
                }

                if (!enabled || !VRGlobals.inGame || VRGlobals.menuOpen || VRGlobals.vrPlayer == null || VRGlobals.firearmController == null
                    || VRGlobals.firearmController != palmedFor || palmedOnRightArm != OffHandOnRightArm)
                {
                    DropPalmedModel();
                    return;
                }

                Transform handBone = HandBone();
                Transform propTransform = palmedProp.transform;
                if (propTransform.parent != handBone)
                    propTransform.SetParent(handBone, worldPositionStays: true);
                float ease = 1f - Mathf.Exp(-gripEaseRate * Time.deltaTime);
                GetPoseIn(handBone, propTransform, out Vector3 handLocalPosition, out Quaternion handLocalRotation);
                SetPoseIn(handBone, propTransform, Vector3.Lerp(handLocalPosition, palmedPosition, ease), Quaternion.Slerp(handLocalRotation, palmedRotation, ease));

                if (!palmedIsOld)
                    return;

                bool stillInGun = palmedFor.Item != null && palmedFor.Item.GetCurrentMagazine() == palmedMagazine;
                // The move to the rig never happened: the magazine is still in the gun and shown again
                if (stillInGun && expectedOperation == ExpectedOperation.None && palmedFor.CurrentOperation is FirearmController.Idling)
                {
                    Plugin.MyLog.LogWarning($"[VRReload] {palmedMagazine.LocalizedShortName()} never left the gun, letting go of its model");
                    DropPalmedModel();
                    return;
                }
                if (gripReleased)
                    palmedLetGo = true;
                // A thrown-out one is let go once its ground item is here
                if (palmedLetGo && !stillInGun && (!palmedOnGround || palmedGroundItem != null || Time.time > palmedThrowDeadline))
                    LetGoOfPalmedMagazine();
            }

            // Already in the rig: at the chest it stays there, anywhere else it goes to the ground from where the hand has it
            private static void LetGoOfPalmedMagazine()
            {
                if (palmedOnGround)
                {
                    LetGoOfPalmedGroundMagazine();
                    return;
                }
                Magazine magazine = palmedMagazine;
                if (!InChestPouchZone(OffHandPalm()) && CanDropToGround(magazine))
                {
                    pendingDropMagazine = magazine;
                    pendingDropPosition = palmedProp.transform.position;
                    pendingDropRotation = palmedProp.transform.rotation;
                    pendingDropVelocity = HandWorldVelocity(gunHand: false);
                    pendingDropDeadline = Time.time + 3f;
                    VRGlobals.player.InventoryController.ThrowItem(magazine, false, null);
                }
                else
                {
                    PlayFirstGunSound(palmedFor, SoundHand.OffHandAlone, MAG_INTO_POUCH_SOUNDS);
                    Pulse(SoundHand.OffHandAlone, 0.4f, 0.05f);
                }
                DropPalmedModel();
            }

            // Thrown out of the gun (no room then): at the chest into the rig, by now the new one's spot; anywhere else (or still no
            // room, or FIKA's loot sync hasn't had it long enough) back on the ground from where the hand has it
            private static void LetGoOfPalmedGroundMagazine()
            {
                Magazine magazine = palmedMagazine;
                LootItem lootItem = palmedGroundItem != null && palmedGroundItem.Item == magazine ? palmedGroundItem : null;
                if (lootItem != null && InChestPouchZone(OffHandPalm()) && Time.time >= palmedGroundSince + HandsInteractionController.stowReleaseDelay
                    && TryBuildMoveToRig(magazine, out OperationResult<MoveResult> groundToRig))
                {
                    // Stays hidden until Tarkov removes the ground item; CheckGroundMagazineMove shows it if the move never lands
                    unconfirmedGroundMagazine = lootItem;
                    unconfirmedGroundItem = magazine;
                    unconfirmedGroundDeadline = Time.time + 1.5f;
                    palmedGroundItem = null;
                    VRGlobals.player.InventoryController.TryRunNetworkTransaction(groundToRig);
                    PlayFirstGunSound(palmedFor, SoundHand.OffHandAlone, MAG_INTO_POUCH_SOUNDS);
                    Pulse(SoundHand.OffHandAlone, 0.4f, 0.05f);
                    LogAction($"[VRReload] {magazine.LocalizedShortName()} put in the rig (it had no room when it came out)");
                }
                else if (lootItem != null)
                {
                    bool thrown = VRGlobals.handsInteractionController != null
                        && VRGlobals.handsInteractionController.ThrowFromOffHand(lootItem, palmedProp.transform.position, palmedProp.transform.rotation);
                    // After the throw, which also hides the item for a moment; it is already where the hand let go
                    ShowGroundMagazine(lootItem);
                    palmedGroundItem = null;
                    LogAction($"[VRReload] {magazine.LocalizedShortName()} back to the ground{(thrown ? "" : " (where it lay)")}");
                }
                DropPalmedModel();
            }

            private static void DropPalmedModel()
            {
                ReturnPropToPool(palmedProp);
                ForgetPalmedMagazine();
            }

            private static void ForgetPalmedMagazine()
            {
                // A thrown-out one still hidden shows again where it lies
                if (palmedOnGround && palmedGroundItem != null)
                    ShowGroundMagazine(palmedGroundItem);
                palmedProp = null;
                palmedMagazine = null;
                palmedFor = null;
                palmedIsOld = false;
                palmedLetGo = false;
                palmedOnGround = false;
                palmedThrown = null;
                palmedGroundItem = null;
                activePalmHold = null;
            }
        }
    }
}
