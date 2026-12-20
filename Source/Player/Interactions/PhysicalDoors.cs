using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Diz.LanguageExtensions;
using EFT;
using EFT.Interactive;
using RootMotion.FinalIK;
using TarkovVR.ModSupport;
using TarkovVR.Source.Controls;
using TarkovVR.Source.Misc;
using TarkovVR.Source.Settings;
using UnityEngine;
using Valve.VR;
using TarkovVR.Source.Player.Body;
using TarkovVR.Source.Dev;

namespace TarkovVR.Source.Player.Interactions
{
    // Doors by hand. Gripping the handle takes it, and the hand's arc about the handle's axis turns it. Once it's turned far enough
    // (unlatchTurn) the door follows the hand within its one-way range (CloseAngle..OpenAngle). Gripping the door itself moves an open
    // door, or a door without a turnable handle. A locked door's handle stops short and the door only rattles in its frame.
    // Tarkov's own Open / Close run when the door leaves / reaches its frame, so FIKA, bots, quests and sound occlusion follow the state;
    // only the automatic swing is skipped (DoorSwingPatches). FIKA syncs only the state; the angle and handle turn go to other players
    // through SPT-VR-FikaSync. Breaching with the gun: PhysicalDoors.Breach. Keys: PhysicalDoors.Keys.
    internal static partial class PhysicalDoors
    {
        public static float handleReach = 0.09f;        // m from the palm to the handle's meshes to take the handle
        public static float leverReach = 0.14f;         // m off the handle's turning axis, and...
        public static float axisReach = 0.16f;          // ...m along it from the pivot, to take the lever on the far side of the door, or a knob
        public static float panelReach = 0.07f;         // m from the palm to the door to take the door itself
        public static float searchRadius = 0.3f;
        public static float unlatchTurn = 0.6f;         // handle turn (0 rest .. 1 fully down) that frees the latch
        public static float lockedHandleTurn = 0.25f;   // a locked door's handle stops here
        public static float handleReturnTime = 0.15f;   // s the let-go handle takes to spring back up
        public static float twistLeverRadius = 0.025f;  // m: a hold closer than this to the axis turns the handle by wrist twist
        public static float openStateAngle = 4f;        // deg off its frame at which the game is told the door is open
        public static float rattleDegrees = 0.8f;       // deg a latched door gives
        public static float rattleVolume = 0.15f;
        public static float maxSwingSpeed = 720f;       // deg/s the hand can swing it
        public static float minHingeRadius = 0.08f;     // m: a hold closer to the hinge than this doesn't swing it
        // m the controller's palm may get from the point where the hand holds the door before the hand is pulled off. Walking back
        // while pulling stays well within it: the door swings after the hand, and only the hand's distance from the hinge grows.
        public static float breakDistance = 0.45f;
        public static float flingMinSpeed = 15f;        // deg/s at the release that keeps it swinging
        // The release swing comes from the hand's own tracked velocity as the grip opens (like a grenade throw), not from the door's
        // smoothed speed, which lags and drops as the hand slows while letting go.
        // The let-go registers 20-70 ms after the hand starts opening (OpenXRInput's grip), when the hand is already slowing, so the
        // swing takes the hand's fastest speed over this window before it.
        public static float releasePeakWindow = 0.12f;  // s
        // On Index, a held door is let go when the hand opens (the wrap falls below this), not on OpenXRInput's fast-open. Fast-open reads
        // a squeeze relaxing onto the handle (the wrap drops from 1 to the fingers' resting curl within a frame or two) as letting go.
        public static float doorGripReleaseWrap = 0.3f;
        // The player's body blocks a door that a hand moves or that coasts: the door stops against the body. Without this, Tarkov's
        // character controller pushes the body out of a door's colliders at any speed, which drags the shoulder off the held handle.
        // true = the body walking into a door that's free to swing (not latched, not locked, no hand on it) pushes it out of the way,
        // as the gun and the free hands do. A latched or locked door still stops the body.
        [Tunable("Sling, stock & weight", TunableKind.Switch, "Walking into a door that's free to swing (not latched, not locked, no hand on it) pushes it open, like the gun "
            + "and your hands do. Off: the body only gets stopped by doors, as before.")]
        public static bool bodyPushesDoors = true;
        // m ahead of the body's step at which the door already gives. The character controller stops the body at a door's surface,
        // so it would never sink into one while walking with the stick.
        [Tunable("Sling, stock & weight", TunableKind.Tune, "How far ahead of your step a door already gives. More = doors move earlier, before you touch them.", Unit = "m")]
        public static float bodyContactMargin = 0.03f;
        public static float bodyPushMaxTurn = 30f;      // deg a door turns for the body in one frame at most
        // A released door coasts on its hinges, slowed by their friction (a steady deceleration) and air drag (growing with speed squared)
        public static float swingFriction = 45f;        // deg/s^2
        public static float swingDrag = 0.0005f;        // deg/s^2 per (deg/s)^2
        public static float swingStopSpeed = 8f;        // deg/s
        public static float slamSpeed = 180f;           // deg/s that shuts it at full volume
        public static float handReleaseTime = 0.12f;    // s the hand takes back to the controller
        public static float handleSnapTime = 0.08f;     // s the hand takes onto the handle at the grab
        public static float handleSnapSkin = 0.03f;     // m from the palm point (the knuckle line) to the handle's surface
        public static float pushLeadDegrees = 0.3f;     // deg a hand-pushed door turns past the contact, so it isn't touched again at once
        public static float syncInterval = 1f / 15f;    // s between the angle packets of a moving door
        public static bool logGrabs = false;             // logs a line per grab: the door, its handle, its angles
        internal static bool syncBroken;                // SPT-VR-FikaSync older than 2.2.0: it has no door packet to send

        public static bool Active => VRSettings.GetPhysicalDoorsOn();

        //------------------------------------------------------------------------------------------------------------------------------------------------------------

        private sealed class Hold
        {
            public bool dominant;
            public bool held;
            public bool releasing;
            public Door door;
            public bool onHandle;
            public Transform rig;
            public LimbIK armIk;
            public Transform savedTarget;
            public Transform latch;
            public Vector3 palmInRig;                   // the palm in the rig hand's frame at the grab
            public Vector3 controllerAtGrab;            // world: that palm point on the controller, without HandCollision's clamp
            public Vector3 heldPointAtGrab;             // world: where the palm took hold of the door
            public Vector3 heldPointInDoor;
            public float angleAtGrab;
            public float turnAtGrab;
            public Vector3 leverAtGrab;                 // in the handle's parent frame, perpendicular to its axis
            public bool turnByTwist;
            public Quaternion controllerInHandleParentAtGrab;
            public float releaseStartTime;
            public Vector3 releaseStartPosition;        // in the rig's parent frame
            public Quaternion releaseStartRotation;
            public float grabTime;
            public Vector3 latchBaseLocal;              // where the hand took hold, in the held object's frame
            public Vector3 latchSnapLocal;              // from there onto the handle's surface
            // The hand's swing speed (deg/s) at the held point over the last frames it moved the door
            public readonly float[] swingSpeeds = new float[16];
            public readonly float[] swingTimes = new float[16];
            public int swingSamples;
            public int nextSwingSample;
        }

        // A door that a hand moves, or that is still swinging or has its handle springing back
        private sealed class DoorRun
        {
            public Door door;
            public DoorHandle handle;
            public float handleFullTurn;                // deg from rest to fully down; 0 = no turnable handle
            public Vector3 handleAxisLocal;             // in the handle's parent frame
            public float turn;
            public bool handleOffRest;
            public bool latchClicked;
            public bool lockedStopFelt;
            public bool latched;
            public Hold driver;                         // the hand moving the door (the last to take it)
            public Hold turner;                         // the hand on the handle
            public bool swinging;
            public float angularVelocity;               // deg/s of CurrentAngle
            public bool rattleAtStop;
            public float lastRattleTime = -10f;
            public float nextStateTryTime;
            public float lastSyncTime = -10f;
            public float syncedAngle = float.NaN;
            public float syncedTurn;
            public bool sent;
            public int gunFrame = -10;                  // the last frame the gun's physics body moved it (WeaponPhysicsProxy)
            public bool gunMoved;
            public float hitSpeed;                      // deg/s at which the gun drove it into a stop (sets the shut sound's volume)
            public bool HasTurnableHandle => handle != null && handleFullTurn > 0f;
        }

        private static readonly Hold[] holds = { new Hold { dominant = false }, new Hold { dominant = true } };
        private static readonly Dictionary<Door, DoorRun> runs = new Dictionary<Door, DoorRun>();
        private static readonly List<Door> finishedRuns = new List<Door>();
        private static readonly Collider[] overlapBuffer = new Collider[48];
        private static readonly HashSet<Door> visitedDoors = new HashSet<Door>();
        private static readonly HashSet<string> loggedDoors = new HashSet<string>();
        private static Door interactionInProgress;
        private static int censusPlayerId;

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // For the rest of the mod

        // True when the hand holds a door, or a key for one. Its grip is in use, so the loot pointer, body grab and corpse tap skip it.
        internal static bool HoldsDoor(bool dominant) => holds[dominant ? 1 : 0].held || HoldsKey(dominant ? 1 : 0);

        // holds / keyHolds are by the controller's role (dominant = the gun hand's grip, trigger, haptics). The arm that role's hand is
        // drawn with is the right one for the gun hand, except with the gun (or a grenade) in the left hand: Tarkov's left arm holds it
        // there and the free right controller is drawn by the right arm on VRPlayerManager.RightControllerHand (RealLeftHandedPatches,
        // as VRReloadController's latch).
        private static bool OnRightArm(bool dominant) => dominant != Handedness.GunInLeftHand;

        private static int HoldIndexOnArm(bool rightArm) => rightArm != Handedness.GunInLeftHand ? 1 : 0;

        // The rig point the role's controller drives, in the arm's own hand pose
        private static Transform HoldRig(bool dominant)
        {
            if (Handedness.GunInLeftHand)
            {
                Transform controllerHand = dominant ? VRGlobals.vrPlayer.LeftControllerHand : VRGlobals.vrPlayer.RightControllerHand;
                if (controllerHand != null)
                    return controllerHand;
            }
            GameObject rigHand = dominant ? VRGlobals.vrPlayer.RightHand : VRGlobals.vrPlayer.LeftHand;
            return rigHand != null ? rigHand.transform : null;
        }

        private static LimbIK HoldArmIk(bool dominant) => OnRightArm(dominant) ? VRGlobals.ikManager.rightArmIk : VRGlobals.ikManager.leftArmIk;

        // The door hold or seated key on that arm, for RealLeftHandedPatches (the gun in the left hand): it leaves that arm's target alone
        internal static Transform ArmLatch(bool rightArm)
        {
            Hold hold = holds[HoldIndexOnArm(rightArm)];
            if ((hold.held || hold.releasing) && hold.latch != null && hold.armIk != null && hold.armIk.solver.target == hold.latch)
                return hold.latch;
            KeyHold keyHold = keyHolds[HoldIndexOnArm(rightArm)];
            if (keyHold.latch != null && keyHold.armIk != null && keyHold.armIk.solver.target == keyHold.latch)
                return keyHold.latch;
            return null;
        }

        // What the fingers close on (HandsInteractionController.Grasp, by the finger pass's arm: dominant = the right hand's fingers): the
        // handle, or the door when it was taken by its panel
        internal static bool GraspTarget(bool dominant, out Component target, out Transform latch)
        {
            Hold hold = holds[HoldIndexOnArm(dominant)];
            target = null;
            latch = null;
            if (!hold.held || hold.door == null || hold.latch == null)
                return false;
            target = hold.onHandle && runs.TryGetValue(hold.door, out DoorRun run) && run.handle != null ? run.handle : (Component)hold.door;
            latch = hold.latch;
            return true;
        }

        // HandCollision leaves this rig hand unclamped, so the controller can pull the door through where it is
        internal static bool HoldsRig(Transform rig)
        {
            if (rig == null)
                return false;
            for (int i = 0; i < holds.Length; i++)
                if ((holds[i].held || holds[i].releasing) && holds[i].rig == rig)
                    return true;
            return KeyHoldsRig(rig);
        }

        // The doors this mod moves by hand (other doors keep the vanilla grip open / close)
        internal static bool Supports(Door door)
        {
            if (door == null || !door.isActiveAndEnabled || !door.Operatable || door.NoInteractionsAllowed || door._keepRotation
                || door.transform.parent == null)
                return false;
            // (BTR doors and the like have their own logic)
            if (door.GetType() != typeof(Door) && !(door is KeycardDoor))
                return false;
            return Mathf.Abs(Mathf.DeltaAngle(door.CloseAngle, door.OpenAngle)) > 5f;
        }

        // "Disable Door Context Menu": no gaze menu for a door worked by hand. Keycard doors keep it (the card is used from the menu),
        // and so do locked doors with no lock or handle for a key.
        internal static bool HidesMenu(Door door)
        {
            if (!Active || !VRSettings.GetDisableDoorContextMenu() || door is KeycardDoor || !Supports(door))
                return false;
            return door.DoorState != EDoorState.Locked || door.LockHandle != null || door._handle != null;
        }

        internal static bool SkipsSwing(WorldInteractiveObject door) => door != null && door == interactionInProgress;

        // Puts the door at once into the state Tarkov's swing would leave it in (DoorSwingPatches)
        internal static void SettleState(WorldInteractiveObject door, EDoorState state)
        {
            EDoorState result = state == EDoorState.Breaching ? EDoorState.Open : state;
            WorldInteractiveObject.InteractionState interaction = door._interaction;
            interaction.ProgressTime = interaction.Duration;
            door.DoorState = result;
            door._previousInteraction.SetEndData(interaction);
            if (result == EDoorState.Open)
            {
                Vector2 volume = door.OpenSoundVolumeRange;
                door.PlaySound(EDoorState.Open, Random.Range(volume.x, volume.y));
            }
            if (result == EDoorState.Shut && door is KeycardDoor keycardDoor && keycardDoor._lockOnShut)
                keycardDoor.Lock();
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // Per frame (from HandsInteractionController.Update, before its early return)

        // free: the hand may take a door. takenBy: what the hand is now used for; null = it keeps a door or key it holds.
        // Only the hand taking something else lets go, not the hand passing through a reach zone (the slung gun's grip, the holsters,
        // the foregrip's reach by the chest).
        public static void Tick(HandsInteractionController hands, bool offHandFree, bool dominantHandFree, string offHandTakenBy, string dominantHandTakenBy)
        {
            if (!VRGlobals.inGame || VRGlobals.player == null || VRGlobals.vrPlayer == null || VRGlobals.ikManager == null)
            {
                ResetAll();
                return;
            }
            int playerId = VRGlobals.player.GetInstanceID();
            // A new player means a new raid: the once-per-door grab log lines start over
            if (playerId != censusPlayerId)
            {
                ResetAll();
                censusPlayerId = playerId;
                loggedDoors.Clear();
            }

            keyHands = hands;
            ReadTriggers();
            // A door walked into physically: the body follow moves the body into it without the character controller
            BodyPush(Vector3.zero, Time.deltaTime);
            string cantHold = !Active ? "physical doors off" : VRGlobals.menuOpen ? "a menu" : VRGlobals.player.IsSprintEnabled ? "sprinting" : null;
            UpdateHand(hands, holds[0], cantHold == null && offHandFree, cantHold ?? offHandTakenBy, Handedness.OffHandGrip);
            UpdateHand(hands, holds[1], cantHold == null && dominantHandFree, cantHold ?? dominantHandTakenBy, Handedness.GunHandGrip);

            float deltaTime = Time.deltaTime;
            finishedRuns.Clear();
            foreach (DoorRun run in runs.Values)
            {
                if (!UpdateRun(run, deltaTime))
                    finishedRuns.Add(run.door);
            }
            for (int i = 0; i < finishedRuns.Count; i++)
                runs.Remove(finishedRuns[i]);

            for (int i = 0; i < holds.Length; i++)
                UpdateLatch(holds[i]);
            for (int i = 0; i < keyHolds.Length; i++)
            {
                UpdateKeyLatch(keyHolds[i]);
            }
        }

        private static void UpdateHand(HandsInteractionController hands, Hold hold, bool free, string takenBy, VRBoolean grip)
        {
            // A key held out in this hand takes the hand
            KeyHold keyHold = keyHolds[hold.dominant ? 1 : 0];
            if (keyHold.state != KeyState.None)
            {
                UpdateKey(keyHold, hold, takenBy == null);
                return;
            }
            if (hold.held)
            {
                string letGo = takenBy != null ? $"the hand was taken ({takenBy})"
                    : !GripHolds(hold, grip) ? GripOpened(hold)
                    : !StillHeld(hold) ? "someone else's interaction has the door" : null;
                if (letGo != null)
                    Release(hold, letGo);
                else if (triggerPressed[hold.dominant ? 1 : 0])
                    TryTakeKey(hold);
                return;
            }
            if (free && grip != null && grip.stateDown && hands != null)
                TryGrab(hands, hold);
        }

        private static bool GripHolds(Hold hold, VRBoolean grip)
        {
            if (grip != null && grip.state)
                return true;
            if (!VRInput.UsingOpenXR)
                return false;
            SteamVR_Input_Sources source = hold.dominant ? Handedness.GunHandSource : Handedness.OffHandSource;
            int hand = source == SteamVR_Input_Sources.LeftHand ? OpenXRInput.LEFT_HAND : OpenXRInput.RIGHT_HAND;
            return OpenXRInput.IsIndex(hand) && OpenXRInput.GetGripValue(hand) >= doorGripReleaseWrap;
        }

        private static string GripOpened(Hold hold)
        {
            if (!VRInput.UsingOpenXR)
                return "the grip let go";
            SteamVR_Input_Sources source = hold.dominant ? Handedness.GunHandSource : Handedness.OffHandSource;
            int hand = source == SteamVR_Input_Sources.LeftHand ? OpenXRInput.LEFT_HAND : OpenXRInput.RIGHT_HAND;
            return $"the hand opened (grip {OpenXRInput.GetGripValue(hand):0.00})";
        }

        private static bool StillHeld(Hold hold)
        {
            Door door = hold.door;
            if (door == null || !door.isActiveAndEnabled || hold.rig == null || hold.armIk == null || hold.latch == null)
                return false;
            // Someone else's interaction (a bot, another player, the gaze menu) has the door now; not our key unlocking it
            return (door.DoorState != EDoorState.Interacting || UnlockingWithKey(door)) && door.DoorState != EDoorState.Breaching;
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // Taking hold

        private static void TryGrab(HandsInteractionController hands, Hold hold)
        {
            Transform rig = HoldRig(hold.dominant);
            LimbIK armIk = HoldArmIk(hold.dominant);
            if (rig == null || armIk == null || armIk.solver == null)
                return;
            Vector3 palm = hands.PalmOrigin(OnRightArm(hold.dominant));
            if (!FindDoorAt(palm, out Door door, out bool onHandle))
                return;
            if (door.DoorState == EDoorState.Interacting || door.DoorState == EDoorState.Breaching)
                return;

            DoorRun run = RunFor(door);
            onHandle &= run.handle != null;
            if (!onHandle && run.HasTurnableHandle && logGrabs && panelGrabLogs < 20)
            {
                panelGrabLogs++;
                Plugin.MyLog.LogInfo($"[Doors] {(hold.dominant ? "gun" : "off")} hand took '{door.name}' by its panel ({door.DoorState}): the palm "
                    + $"{HandleDistance(door, palm) * 100f:0} cm from the handle (takes it within {handleReach * 100f:0})");
            }
            if (hold.latch == null)
                hold.latch = new GameObject("VRDoorHandLatch").transform;
            hold.door = door;
            hold.onHandle = onHandle;
            hold.rig = rig;
            hold.armIk = armIk;
            // If a release is still easing the hand back, keep the arm target it saved (not its own latch)
            hold.savedTarget = hold.releasing ? hold.savedTarget : armIk.solver.target;
            hold.releasing = false;
            hold.held = true;

            // The hand stays where it took hold, riding the handle (which turns) or the door
            hold.latch.SetParent(onHandle ? run.handle.transform : door.transform, worldPositionStays: false);
            hold.latch.SetPositionAndRotation(rig.position, rig.rotation);
            HandTargets.Set(armIk, hold.latch, HandOwner.Door);
            // On a handle, the hand eases onto its surface: the mesh near the palm, not the lever on the far side of the door
            hold.grabTime = Time.time;
            hold.latchBaseLocal = hold.latch.localPosition;
            hold.latchSnapLocal = Vector3.zero;
            if (onHandle && HandleContact(run.handle, palm, out Vector3 contact) && (contact - palm).sqrMagnitude < handleReach * handleReach)
            {
                Vector3 outward = palm - contact;
                Vector3 palmTarget = outward.sqrMagnitude > 1e-8f ? contact + outward.normalized * handleSnapSkin : palm;
                hold.latchSnapLocal = hold.latch.parent.InverseTransformVector(palmTarget - palm);
            }

            hold.palmInRig = rig.InverseTransformPoint(palm);
            hold.controllerAtGrab = ControllerPoint(hold);
            hold.heldPointAtGrab = palm;
            hold.heldPointInDoor = door.transform.InverseTransformPoint(palm);
            hold.angleAtGrab = door.CurrentAngle;

            if (onHandle && run.HasTurnableHandle)
            {
                Transform handleParent = run.handle.transform.parent;
                Quaternion parentRotation = handleParent != null ? handleParent.rotation : Quaternion.identity;
                Vector3 pointLocal = handleParent != null ? handleParent.InverseTransformPoint(hold.controllerAtGrab) : hold.controllerAtGrab;
                hold.leverAtGrab = Vector3.ProjectOnPlane(pointLocal - run.handle.transform.localPosition, run.handleAxisLocal);
                float leverRadius = handleParent != null ? handleParent.TransformVector(hold.leverAtGrab).magnitude : hold.leverAtGrab.magnitude;
                hold.turnByTwist = leverRadius < twistLeverRadius;
                hold.controllerInHandleParentAtGrab = Quaternion.Inverse(parentRotation) * rig.rotation;
                hold.turnAtGrab = run.turn;
                run.turner = hold;
            }
            run.driver = hold;
            run.swinging = false;

            Pulse(hold, 0.2f, 0.03f, 90f);
            if (logGrabs)
                LogGrab(hold, run);
        }

        // Finds the door the palm is on. A handle wins first (its meshes, or anywhere around its turning axis, which covers the lever
        // on the far side and knobs); otherwise the door itself.
        private static bool FindDoorAt(Vector3 palm, out Door found, out bool onHandle)
        {
            found = null;
            onHandle = false;
            float bestScore = float.MaxValue;
            int mask = (1 << 22) | (1 << LayersMaskController.DoorLayer) | (int)LayersMaskController.PlayerStaticCollisionsMask;
            int count = Physics.OverlapSphereNonAlloc(palm, searchRadius, overlapBuffer, mask, QueryTriggerInteraction.Collide);
            visitedDoors.Clear();
            for (int i = 0; i < count; i++)
            {
                Collider collider = overlapBuffer[i];
                if (collider == null)
                    continue;
                Door door = collider.GetComponentInParent<Door>();
                if (door == null || !Supports(door))
                    continue;
                if (visitedDoors.Add(door))
                {
                    float handleDistance = HandleDistance(door, palm);
                    if (handleDistance <= handleReach && handleDistance < bestScore)
                    {
                        bestScore = handleDistance;
                        found = door;
                        onHandle = true;
                    }
                }
                // The door itself: only its solid colliders (its interaction trigger can reach past it)
                if (collider.isTrigger)
                    continue;
                float panelDistance = ColliderDistance(collider, palm);
                if (panelDistance <= panelReach && panelDistance + 1f < bestScore)
                {
                    bestScore = panelDistance + 1f;
                    found = door;
                    onHandle = false;
                }
            }
            return found != null;
        }

        // The nearest point on the handle's meshes (their local bounding boxes) to a point
        private static bool HandleContact(DoorHandle handle, Vector3 point, out Vector3 contact)
        {
            contact = point;
            if (handle == null)
                return false;
            float best = float.MaxValue;
            foreach (Renderer renderer in handle.GetComponentsInChildren<Renderer>())
            {
                if (renderer == null || !renderer.enabled)
                    continue;
                Transform rendererTransform = renderer.transform;
                Vector3 closest = rendererTransform.TransformPoint(renderer.localBounds.ClosestPoint(rendererTransform.InverseTransformPoint(point)));
                float distance = (closest - point).sqrMagnitude;
                if (distance < best)
                {
                    best = distance;
                    contact = closest;
                }
            }
            return best < float.MaxValue;
        }

        private static float HandleDistance(Door door, Vector3 palm)
        {
            DoorHandle handle = door._handle;
            if (handle == null)
                return float.MaxValue;
            float best = float.MaxValue;
            foreach (Renderer renderer in handle.GetComponentsInChildren<Renderer>())
            {
                if (renderer == null || !renderer.enabled)
                    continue;
                Transform rendererTransform = renderer.transform;
                Vector3 closest = rendererTransform.TransformPoint(renderer.localBounds.ClosestPoint(rendererTransform.InverseTransformPoint(palm)));
                best = Mathf.Min(best, (closest - palm).magnitude);
            }
            if (TurnOf(handle, out _, out Vector3 axisLocal))
            {
                Transform handleParent = handle.transform.parent;
                Vector3 axis = (handleParent != null ? handleParent.TransformDirection(axisLocal) : axisLocal).normalized;
                Vector3 offset = palm - handle.transform.position;
                float along = Vector3.Dot(offset, axis);
                float acrossAxis = (offset - along * axis).magnitude;
                if (Mathf.Abs(along) <= axisReach && acrossAxis <= leverReach)
                    best = Mathf.Min(best, handleReach * 0.9f);
            }
            return best;
        }

        private static float ColliderDistance(Collider collider, Vector3 point)
        {
            bool exact = collider is BoxCollider || collider is SphereCollider || collider is CapsuleCollider
                || (collider is MeshCollider meshCollider && meshCollider.convex);
            if (exact)
                return (collider.ClosestPoint(point) - point).magnitude;
            return Mathf.Sqrt(collider.bounds.SqrDistance(point));
        }

        // The handle's turn from rest to fully down, about an axis in its parent's frame (localRotation = turn * DefaultRotation)
        private static bool TurnOf(DoorHandle handle, out float degrees, out Vector3 axisLocal)
        {
            degrees = 0f;
            axisLocal = Vector3.forward;
            if (handle == null || !IsRotation(handle.DefaultRotation) || !IsRotation(handle.OpenRotation))
                return false;
            Quaternion turn = handle.OpenRotation * Quaternion.Inverse(handle.DefaultRotation);
            turn.ToAngleAxis(out degrees, out axisLocal);
            if (degrees > 180f)
            {
                degrees = 360f - degrees;
                axisLocal = -axisLocal;
            }
            if (float.IsNaN(degrees) || degrees < 2f || axisLocal.sqrMagnitude < 0.5f)
            {
                degrees = 0f;
                return false;
            }
            axisLocal.Normalize();
            return true;
        }

        private static bool IsRotation(Quaternion rotation)
        {
            float length = rotation.x * rotation.x + rotation.y * rotation.y + rotation.z * rotation.z + rotation.w * rotation.w;
            return length > 0.5f && !float.IsNaN(length);
        }

        private static DoorRun RunFor(Door door)
        {
            if (runs.TryGetValue(door, out DoorRun run))
                return run;
            run = new DoorRun { door = door, handle = door._handle };
            if (TurnOf(run.handle, out float degrees, out Vector3 axisLocal))
            {
                run.handleFullTurn = degrees;
                run.handleAxisLocal = axisLocal;
            }
            run.latched = StartsLatched(door, run.HasTurnableHandle);
            runs[door] = run;
            return run;
        }

        // Latched = in its frame and either locked, or shut with a handle to turn
        private static bool StartsLatched(Door door, bool turnableHandle)
        {
            bool inFrame = Mathf.Abs(Mathf.DeltaAngle(door.CloseAngle, door.CurrentAngle)) < 0.05f;
            return inFrame && (door.DoorState == EDoorState.Locked || (door.DoorState == EDoorState.Shut && turnableHandle));
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // The gun's physics body (WeaponPhysicsProxy) pushing doors

        // True when the door is free to move and nothing else is moving it: ajar or without a handle to turn, not locked, no hand on it
        internal static bool MayBePushed(Door door)
        {
            if (!Active || !Supports(door))
                return false;
            EDoorState state = door.DoorState;
            if (state == EDoorState.Locked || state == EDoorState.Interacting || state == EDoorState.Breaching)
                return false;
            if (runs.TryGetValue(door, out DoorRun run))
                return !run.latched && run.driver == null;
            return !StartsLatched(door, TurnOf(door._handle, out _, out _));
        }

        internal static float AngularVelocityOf(Door door) => door != null && runs.TryGetValue(door, out DoorRun run) ? run.angularVelocity : 0f;

        // Sets the door where the gun's push left it this frame. UpdateRun then updates the state, sounds and co-op sync from it.
        internal static void Pushed(Door door, float angle, float angularVelocity, float hitSpeed)
        {
            if (!MayBePushed(door))
                return;
            DoorRun run = RunFor(door);
            door.CurrentAngle = angle;
            run.angularVelocity = angularVelocity;
            run.hitSpeed = Mathf.Max(run.hitSpeed, hitSpeed);
            run.swinging = false;
            run.gunFrame = Time.frameCount;
        }

        // A free hand pushes a door at a point (HandCollision). The door turns so that point moves by the part of the hand's move along
        // its swing, plus pushLeadDegrees. false = it couldn't (a stop is in the way), and the hand is blocked as if by a wall.
        internal static bool PushedBy(Door door, Vector3 contactPoint, Vector3 displacement, float deltaTime)
        {
            if (!MayBePushed(door))
                return false;
            Vector3 axis = HingeAxis(door);
            Vector3 lever = Vector3.ProjectOnPlane(contactPoint - door.transform.position, axis);
            float radius = lever.magnitude;
            if (radius < minHingeRadius)
                return false;
            // A positive angle moves the point along axis x lever (cross product)
            float travel = Vector3.Dot(displacement, Vector3.Cross(axis, lever) / radius);
            if (Mathf.Abs(travel) < 1e-5f)
                return true;
            float degrees = travel / radius * Mathf.Rad2Deg;
            degrees += Mathf.Sign(degrees) * pushLeadDegrees;
            float current = door.CurrentAngle;
            float speed = degrees / Mathf.Max(deltaTime, 1e-4f);
            float pushedSpeed = speed;
            float angle = ClampToRange(door, current, current + degrees, ref pushedSpeed, out bool atStop);
            float smoothed = Mathf.Lerp(AngularVelocityOf(door), pushedSpeed, 1f - Mathf.Exp(-Mathf.Max(deltaTime, 1e-4f) * 20f));
            Pushed(door, angle, smoothed, atStop ? Mathf.Abs(speed) : 0f);
            return !(atStop && pushedSpeed != speed);
        }

        // Clamps an angle to the door's range, measured from a known in-range angle (a wide door's range comes near 180 degrees,
        // where an absolute DeltaAngle would wrap). A velocity heading out past a stop is zeroed.
        internal static float ClampToRange(Door door, float referenceAngle, float angle, ref float angularVelocity, out bool atStop)
        {
            float span = Span(door);
            float openness = Openness(door, referenceAngle) + Mathf.DeltaAngle(referenceAngle, angle) / span;
            float opening = angularVelocity * Mathf.Sign(span);
            atStop = false;
            if (openness >= 1f)
            {
                atStop = true;
                if (opening > 0f)
                    angularVelocity = 0f;
                return AngleAt(door, 1f);
            }
            if (openness <= 0f)
            {
                atStop = true;
                if (opening < 0f)
                    angularVelocity = 0f;
                return AngleAt(door, 0f);
            }
            return angle;
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // Letting go

        private static void Release(Hold hold, string reason)
        {
            if (!hold.held)
                return;
            if (logGrabs && releaseReasonLogs < 40 && hold.door != null)
            {
                releaseReasonLogs++;
                Plugin.MyLog.LogInfo($"[Doors] {(hold.dominant ? "gun" : "off")} hand let go of '{hold.door.name}': {reason}");
            }
            hold.held = false;
            if (hold.door != null && runs.TryGetValue(hold.door, out DoorRun run))
            {
                if (run.turner == hold)
                    run.turner = OtherHold(hold, onHandle: true);
                if (run.driver == hold)
                {
                    run.driver = OtherHold(hold, onHandle: false);
                    if (run.driver == null)
                    {
                        if (run.latched)
                            run.door.CurrentAngle = run.door.CloseAngle;    // undo a latched door's rattle
                        else
                        {
                            float releaseSpeed = 0f;
                            if (TryReleaseSpeed(hold, run.door, out releaseSpeed))
                                run.angularVelocity = FastestRecentSwing(hold, releaseSpeed);
                            if (Mathf.Abs(run.angularVelocity) >= flingMinSpeed)
                                run.swinging = true;
                            else
                                run.angularVelocity = 0f;
                            if (logGrabs && releaseLogs < 20)
                            {
                                releaseLogs++;
                                Plugin.MyLog.LogInfo($"[Doors] let go of '{run.door.name}': {run.angularVelocity:0} deg/s (the hand at the let-go "
                                    + $"{releaseSpeed:0}), coasts about {CoastDegrees(Mathf.Abs(run.angularVelocity)):0} deg");
                            }
                        }
                    }
                }
            }
            // The hand eases back onto the controller from where it held the door
            if (hold.latch != null && hold.rig != null)
            {
                hold.latch.SetParent(null, worldPositionStays: true);
                Transform frame = hold.rig.parent;
                hold.releaseStartPosition = frame != null ? frame.InverseTransformPoint(hold.latch.position) : hold.latch.position;
                hold.releaseStartRotation = frame != null ? Quaternion.Inverse(frame.rotation) * hold.latch.rotation : hold.latch.rotation;
                hold.releaseStartTime = Time.time;
                hold.releasing = true;
            }
            else
                EndRelease(hold);
            hold.door = null;
        }

        // The door's speed (deg/s) from the hand's velocity at the held point, along the door's swing there. The velocity is what the
        // tracking runtime reports this frame, the same as a grenade throw uses (OpenXR's palm, else SteamVR's controller).
        private static bool TryReleaseSpeed(Hold hold, Door door, out float degreesPerSecond)
        {
            degreesPerSecond = 0f;
            if (door == null || VRGlobals.vrOffsetter == null)
                return false;
            SteamVR_Input_Sources source = hold.dominant ? Handedness.GunHandSource : Handedness.OffHandSource;
            Vector3 trackingVelocity = VRInput.UsingOpenXR
                ? OpenXRInput.GetGripVelocity(source == SteamVR_Input_Sources.LeftHand ? OpenXRInput.LEFT_HAND : OpenXRInput.RIGHT_HAND)
                : ControllerVelocity.GetSteamVRVelocity(source);
            Vector3 velocity = VRGlobals.vrOffsetter.transform.TransformDirection(trackingVelocity);
            Vector3 axis = HingeAxis(door);
            Vector3 lever = Vector3.ProjectOnPlane(door.transform.TransformPoint(hold.heldPointInDoor) - door.transform.position, axis);
            float radius = lever.magnitude;
            if (radius < minHingeRadius || float.IsNaN(velocity.x))
                return false;
            degreesPerSecond = Vector3.Dot(velocity, Vector3.Cross(axis, lever) / radius) / radius * Mathf.Rad2Deg;
            degreesPerSecond = Mathf.Clamp(degreesPerSecond, -maxSwingSpeed, maxSwingSpeed);
            return true;
        }

        // The hand's fastest swing speed over releasePeakWindow, including the one at the let-go
        private static float FastestRecentSwing(Hold hold, float atLetGo)
        {
            float fastest = atLetGo;
            for (int i = 0; i < hold.swingSamples; i++)
            {
                if (Time.time - hold.swingTimes[i] <= releasePeakWindow && Mathf.Abs(hold.swingSpeeds[i]) > Mathf.Abs(fastest))
                    fastest = hold.swingSpeeds[i];
            }
            hold.swingSamples = 0;
            return fastest;
        }

        private static void RememberSwing(Hold hold, Door door)
        {
            if (!TryReleaseSpeed(hold, door, out float speed))
                return;
            hold.swingSpeeds[hold.nextSwingSample] = speed;
            hold.swingTimes[hold.nextSwingSample] = Time.time;
            hold.nextSwingSample = (hold.nextSwingSample + 1) % hold.swingSpeeds.Length;
            hold.swingSamples = Mathf.Min(hold.swingSamples + 1, hold.swingSpeeds.Length);
        }

        // How far a door released at this speed coasts (friction + drag, with no stop in the way)
        private static float CoastDegrees(float speed)
        {
            if (swingFriction <= 0f)
                return float.PositiveInfinity;
            if (swingDrag <= 0f)
                return speed * speed / (2f * swingFriction);
            return Mathf.Log(1f + swingDrag * speed * speed / swingFriction) / (2f * swingDrag);
        }

        private static int releaseLogs;
        private static int releaseReasonLogs;
        private static int panelGrabLogs;

        private static Hold OtherHold(Hold hold, bool onHandle)
        {
            Hold other = holds[hold.dominant ? 0 : 1];
            return other.held && other.door == hold.door && (!onHandle || other.onHandle) ? other : null;
        }

        private static void UpdateLatch(Hold hold)
        {
            if (hold.held)
            {
                // Two-handing changes and the equip paths also set the arm's target; while the door is held it must be the latch
                if (hold.armIk != null && hold.armIk.solver.target != hold.latch)
                    HandTargets.Set(hold.armIk, hold.latch, HandOwner.Door);
                if (hold.latch != null && hold.latchSnapLocal != Vector3.zero)
                {
                    float snap = Mathf.SmoothStep(0f, 1f, (Time.time - hold.grabTime) / Mathf.Max(handleSnapTime, 0.001f));
                    hold.latch.localPosition = hold.latchBaseLocal + hold.latchSnapLocal * snap;
                }
                return;
            }
            if (!hold.releasing)
                return;
            float progress = (Time.time - hold.releaseStartTime) / Mathf.Max(handReleaseTime, 0.001f);
            // If something else took the arm while it eased back, leave the arm to it
            if (progress >= 1f || hold.rig == null || hold.latch == null || hold.armIk == null || hold.armIk.solver.target != hold.latch)
            {
                EndRelease(hold);
                return;
            }
            Transform frame = hold.rig.parent;
            Vector3 from = frame != null ? frame.TransformPoint(hold.releaseStartPosition) : hold.releaseStartPosition;
            Quaternion fromRotation = frame != null ? frame.rotation * hold.releaseStartRotation : hold.releaseStartRotation;
            float ease = Mathf.SmoothStep(0f, 1f, progress);
            hold.latch.SetPositionAndRotation(Vector3.Lerp(from, hold.rig.position, ease), Quaternion.Slerp(fromRotation, hold.rig.rotation, ease));
        }

        private static void EndRelease(Hold hold)
        {
            if (hold.armIk != null && hold.latch != null && hold.armIk.solver.target == hold.latch)
                HandTargets.Set(hold.armIk, hold.savedTarget, HandOwner.Door);
            hold.releasing = false;
            hold.savedTarget = null;
            hold.rig = null;
            hold.armIk = null;
        }

        private static void ResetAll()
        {
            for (int i = 0; i < holds.Length; i++)
            {
                Hold hold = holds[i];
                if (hold.held || hold.releasing)
                {
                    if (hold.armIk != null && hold.latch != null && hold.armIk.solver.target == hold.latch)
                        HandTargets.Set(hold.armIk, hold.savedTarget, HandOwner.Door);
                    if (hold.latch != null)
                        hold.latch.SetParent(null, worldPositionStays: true);
                }
                hold.held = false;
                hold.releasing = false;
                hold.door = null;
                hold.savedTarget = null;
                hold.rig = null;
                hold.armIk = null;
            }
            runs.Clear();
            interactionInProgress = null;
            ResetKeys();
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // A door being moved

        // false = done with it
        private static bool UpdateRun(DoorRun run, float deltaTime)
        {
            Door door = run.door;
            if (door == null || !door.isActiveAndEnabled)
                return false;
            if (door.DoorState == EDoorState.Interacting || door.DoorState == EDoorState.Breaching)
            {
                // Someone else's interaction swings it now, and no final packet of ours may stop it for the other players
                run.swinging = false;
                run.angularVelocity = 0f;
                run.sent = false;
            }
            bool gunMoves = Time.frameCount - run.gunFrame <= 1;
            if (door.DoorState != EDoorState.Interacting && door.DoorState != EDoorState.Breaching)
            {
                UpdateHandle(run, deltaTime);
                if (run.driver != null)
                    DriveByHand(run, run.driver, deltaTime);
                else if (gunMoves)
                    run.gunMoved = true;            // the gun's physics body moves it this frame
                else
                {
                    // The gun is off it: it carries on at the speed the push left it with
                    if (run.gunMoved)
                    {
                        run.gunMoved = false;
                        run.swinging = Mathf.Abs(run.angularVelocity) >= swingStopSpeed;
                        if (!run.swinging)
                            run.angularVelocity = 0f;
                    }
                    if (run.swinging)
                        Swing(run, deltaTime);
                }
                UpdateLatched(run);
                UpdateGameState(run);
            }
            bool moving = run.driver != null || run.turner != null || run.swinging || run.handleOffRest || gunMoves;
            Sync(run, final: !moving);
            return moving;
        }

        private static void UpdateHandle(DoorRun run, float deltaTime)
        {
            if (!run.HasTurnableHandle)
                return;
            bool locked = run.door.DoorState == EDoorState.Locked;
            float turn = run.turner != null && run.turner.held
                ? HandTurn(run, run.turner)
                : Mathf.MoveTowards(run.turn, 0f, deltaTime / Mathf.Max(handleReturnTime, 0.01f));
            float limit = locked ? lockedHandleTurn : 1f;
            turn = Mathf.Clamp(turn, 0f, limit);
            if (turn != run.turn || run.handleOffRest)
            {
                Transform handleTransform = run.handle.transform;
                handleTransform.localRotation = Quaternion.Slerp(run.handle.DefaultRotation, run.handle.OpenRotation, turn);
                if (run.handle.pos)
                    handleTransform.localPosition = Vector3.Lerp(run.handle.DefaultPosition, run.handle.OpenPosition, turn);
            }

            // Sounds and haptics: the latch giving way, the handle back up, a locked handle hitting its stop
            if (!locked && !run.latchClicked && turn >= unlatchTurn)
            {
                run.latchClicked = true;
                PlayClip(run.door, run.handle.DownSound, run.handle.transform.position, 14, 0.8f);
                if (run.turner != null)
                    Pulse(run.turner, 0.45f, 0.03f, 150f);
            }
            else if (run.latchClicked && turn < unlatchTurn * 0.4f)
            {
                run.latchClicked = false;
                PlayClip(run.door, run.handle.UpSound, run.handle.transform.position, 14, 0.8f);
            }
            if (locked && run.turner != null && !run.lockedStopFelt && turn >= limit - 0.001f)
            {
                run.lockedStopFelt = true;
                PlayClip(run.door, run.handle.DownSound, run.handle.transform.position, 14, 0.4f);
                Pulse(run.turner, 0.6f, 0.05f, 60f);
            }
            else if (run.lockedStopFelt && turn < limit * 0.5f)
                run.lockedStopFelt = false;

            run.turn = turn;
            run.handleOffRest = turn > 0.0001f;
        }

        private static float HandTurn(DoorRun run, Hold hold)
        {
            Transform handleTransform = run.handle.transform;
            Transform handleParent = handleTransform.parent;
            float degrees;
            if (hold.turnByTwist)
            {
                Quaternion parentRotation = handleParent != null ? handleParent.rotation : Quaternion.identity;
                Quaternion now = Quaternion.Inverse(parentRotation) * hold.rig.rotation;
                degrees = TwistDegrees(now * Quaternion.Inverse(hold.controllerInHandleParentAtGrab), run.handleAxisLocal);
            }
            else
            {
                Vector3 controller = ControllerPoint(hold);
                Vector3 pointLocal = handleParent != null ? handleParent.InverseTransformPoint(controller) : controller;
                Vector3 lever = Vector3.ProjectOnPlane(pointLocal - handleTransform.localPosition, run.handleAxisLocal);
                degrees = Vector3.SignedAngle(hold.leverAtGrab, lever, run.handleAxisLocal);
            }
            return hold.turnAtGrab + degrees / run.handleFullTurn;
        }

        // The twist part of a rotation about an axis, in degrees, signed by the axis direction
        internal static float TwistDegrees(Quaternion rotation, Vector3 axis)
        {
            Vector3 along = Vector3.Project(new Vector3(rotation.x, rotation.y, rotation.z), axis);
            Quaternion twist = new Quaternion(along.x, along.y, along.z, rotation.w);
            float length = Mathf.Sqrt(twist.x * twist.x + twist.y * twist.y + twist.z * twist.z + twist.w * twist.w);
            if (length < 1e-6f)
                return 0f;
            twist = new Quaternion(twist.x / length, twist.y / length, twist.z / length, twist.w / length);
            twist.ToAngleAxis(out float angle, out Vector3 twistAxis);
            if (angle > 180f)
                angle -= 360f;
            return Vector3.Dot(twistAxis, axis) >= 0f ? angle : -angle;
        }

        // Moves the door's held point to follow the hand since the grab: picks the angle about the hinge that puts it closest
        private static void DriveByHand(DoorRun run, Hold hold, float deltaTime)
        {
            Door door = run.door;
            float span = Span(door);
            float current = door.CurrentAngle;
            float openness = Openness(door, current);
            Vector3 target = hold.heldPointAtGrab + (ControllerPoint(hold) - hold.controllerAtGrab);
            RememberSwing(hold, door);

            // The hand was pulled off (walked away, or kept pulling past the door's stop or the body)
            if (!StillOnTheHand(hold, door, target))
            {
                Release(hold, "pulled off");
                return;
            }

            Vector3 axis = HingeAxis(door);
            Vector3 hinge = door.transform.position;
            Vector3 from = Vector3.ProjectOnPlane(hold.heldPointAtGrab - hinge, axis);
            Vector3 to = Vector3.ProjectOnPlane(target - hinge, axis);
            float desiredOpenness = openness;
            if (from.sqrMagnitude > minHingeRadius * minHingeRadius && to.sqrMagnitude > minHingeRadius * minHingeRadius)
            {
                float desiredAngle = hold.angleAtGrab + Vector3.SignedAngle(from, to, axis);
                desiredOpenness = openness + Mathf.DeltaAngle(current, desiredAngle) / span;
            }

            float newOpenness;
            if (!run.latched)
            {
                newOpenness = Mathf.Clamp01(Mathf.MoveTowards(openness, desiredOpenness, maxSwingSpeed * deltaTime / Mathf.Abs(span)));
                if (newOpenness >= 1f && openness < 1f && Mathf.Abs(run.angularVelocity) > 60f)
                    Pulse(hold, 0.3f, 0.04f, 70f);      // the door at its stop
                newOpenness = Openness(door, BlockedByBody(door, current, AngleAt(door, newOpenness)));
            }
            else
            {
                // Latched in its frame: it gives a little and knocks against the latch
                float give = rattleDegrees / Mathf.Abs(span);
                newOpenness = Mathf.Clamp(desiredOpenness, 0f, give);
                bool atStop = desiredOpenness > give * 1.5f;
                if (atStop && !run.rattleAtStop && Time.time - run.lastRattleTime > 0.25f)
                {
                    run.lastRattleTime = Time.time;
                    float volume = door.DoorState == EDoorState.Locked ? rattleVolume * 1.4f : rattleVolume;
                    PlayClip(door, door.ShutSound, door.GetSoundPos(), door._shutSoundRolloff, volume);
                    Pulse(hold, 0.45f, 0.04f, 110f);
                }
                run.rattleAtStop = atStop;
            }
            SetAngle(run, AngleAt(door, newOpenness), deltaTime);
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // The player's body in the door's way

        // The furthest the door turns from `from` toward `to` without its colliders going into the player's body (the character
        // controller's capsule). A door already in it (the body stepped into the swing) may only move out.
        private static float BlockedByBody(Door door, float from, float to)
        {
            if (Mathf.Abs(Mathf.DeltaAngle(from, to)) < 1e-3f)
                return to;
            Collider body = PlayerBody();
            if (body == null)
                return to;
            float intoAtTarget = DepthInBody(door, to, body);
            if (intoAtTarget <= 0f)
                return to;
            float intoNow = DepthInBody(door, from, body);
            if (intoNow > 0f)
                return intoAtTarget <= intoNow ? to : from;
            float turn = Mathf.DeltaAngle(from, to);
            float clear = 0f, blocked = 1f;
            for (int i = 0; i < 7; i++)
            {
                float middle = (clear + blocked) * 0.5f;
                if (DepthInBody(door, from + turn * middle, body) > 0f)
                    blocked = middle;
                else
                    clear = middle;
            }
            return from + turn * clear;
        }

        // How deep the door at this angle is in the body. Uses the colliders that collide with players (Door.CollisionColliders),
        // turned to that angle about the hinge (the CurrentAngle setter only turns the door about its origin).
        private static float DepthInBody(Door door, float angle, Collider body) => DepthInBody(door, angle, body, body.transform.position);

        // The same, with the body at bodyPosition (where its next step takes it)
        private static float DepthInBody(Door door, float angle, Collider body, Vector3 bodyPosition)
        {
            Vector3 hinge = door.transform.position;
            Quaternion turn = Quaternion.AngleAxis(Mathf.DeltaAngle(door.CurrentAngle, angle), HingeAxis(door));
            Transform bodyTransform = body.transform;
            float deepest = 0f;
            List<Collider> colliders = door.CollisionColliders;
            for (int i = 0; i < colliders.Count; i++)
            {
                Collider collider = colliders[i];
                if (collider == null || !collider.enabled || collider.isTrigger || !collider.gameObject.activeInHierarchy)
                    continue;
                Transform colliderTransform = collider.transform;
                Vector3 position = hinge + turn * (colliderTransform.position - hinge);
                Quaternion rotation = turn * colliderTransform.rotation;
                if (Physics.ComputePenetration(collider, position, rotation, body, bodyPosition, bodyTransform.rotation, out _, out float depth))
                    deepest = Mathf.Max(deepest, depth);
            }
            return deepest;
        }

        // When the body is about to walk into a door that's free to swing, the door is turned just clear of it through the same push the
        // gun and hands use (so the coast, state, sounds and co-op sync follow). intendedMove = this frame's step before the character
        // controller's collision (MovementState.ApplyMotion); zero for physical room-scale walking.
        internal static void BodyPush(Vector3 intendedMove, float deltaTime)
        {
            if (!bodyPushesDoors || !Active || VRGlobals.player == null || VRGlobals.menuOpen)
                return;
            Collider body = PlayerBody();
            if (body == null)
                return;
            Vector3 step = new Vector3(intendedMove.x, 0f, intendedMove.z);
            Vector3 offset = step.sqrMagnitude > 1e-8f ? step + step.normalized * bodyContactMargin : Vector3.zero;
            Vector3 bodyPosition = body.transform.position + offset;
            Bounds bounds = body.bounds;
            int count = Physics.OverlapSphereNonAlloc(bounds.center + offset, bounds.extents.magnitude + bodyContactMargin, bodyOverlaps, ~0, QueryTriggerInteraction.Ignore);
            doorsAtBody.Clear();
            for (int i = 0; i < count; i++)
            {
                Door door = DoorOf(bodyOverlaps[i]);
                if (door != null && !doorsAtBody.Contains(door))
                    doorsAtBody.Add(door);
            }
            for (int i = 0; i < doorsAtBody.Count; i++)
                PushOutOfBody(doorsAtBody[i], body, bodyPosition, deltaTime);
            doorsAtBody.Clear();
        }

        private static void PushOutOfBody(Door door, Collider body, Vector3 bodyPosition, float deltaTime)
        {
            if (!MayBePushed(door))
                return;
            float current = door.CurrentAngle;
            if (DepthInBody(door, current, body, bodyPosition) <= 0f)
                return;
            // Find the direction that frees it
            const float probe = 2f;
            float opening = DepthInBody(door, current + probe, body, bodyPosition);
            float closing = DepthInBody(door, current - probe, body, bodyPosition);
            if (Mathf.Approximately(opening, closing))
                return;
            float direction = opening < closing ? 1f : -1f;
            float clearAt = -1f;
            for (float turn = probe; turn <= bodyPushMaxTurn; turn += probe)
            {
                if (DepthInBody(door, current + direction * turn, body, bodyPosition) <= 0f)
                {
                    clearAt = turn;
                    break;
                }
            }
            if (clearAt < 0f)
                return;
            float stillIn = clearAt - probe, clear = clearAt;
            for (int i = 0; i < 6; i++)
            {
                float middle = (stillIn + clear) * 0.5f;
                if (DepthInBody(door, current + direction * middle, body, bodyPosition) > 0f)
                    stillIn = middle;
                else
                    clear = middle;
            }
            float degrees = direction * (clear + pushLeadDegrees);
            float speed = degrees / Mathf.Max(deltaTime, 1e-4f);
            float pushedSpeed = speed;
            float angle = ClampToRange(door, current, current + degrees, ref pushedSpeed, out bool atStop);
            float smoothed = Mathf.Lerp(AngularVelocityOf(door), pushedSpeed, 1f - Mathf.Exp(-Mathf.Max(deltaTime, 1e-4f) * 20f));
            Pushed(door, angle, smoothed, atStop ? Mathf.Abs(speed) : 0f);
        }

        private static readonly Collider[] bodyOverlaps = new Collider[64];
        private static readonly List<Door> doorsAtBody = new List<Door>();
        private static readonly Dictionary<int, Door> doorOfCollider = new Dictionary<int, Door>();

        private static Door DoorOf(Collider collider)
        {
            if (collider == null)
                return null;
            int id = collider.GetInstanceID();
            if (!doorOfCollider.TryGetValue(id, out Door door))
            {
                door = collider.GetComponentInParent<Door>();
                if (doorOfCollider.Count > 4096)
                    doorOfCollider.Clear();
                doorOfCollider[id] = door;
            }
            return door;
        }

        private static Collider PlayerBody()
        {
            EFT.Player player = VRGlobals.player;
            return player != null && player.CharacterController != null ? player.CharacterController.GetCollider() : null;
        }

        // True while the controller's palm is within breakDistance of where the hand holds the door. Not measured as arm reach from the
        // shoulder: the shoulders are placed from the headset, and a real shoulder comes forward when reaching, so a comfortable stretch
        // to a handle would already read as the arm's full length.
        private static bool StillOnTheHand(Hold hold, Door door, Vector3 target)
        {
            Vector3 heldNow = door.transform.TransformPoint(hold.heldPointInDoor);
            float apart = Vector3.Distance(target, heldNow);
            if (apart <= breakDistance)
                return true;
            if (logGrabs && releaseLogs < 20)
            {
                releaseLogs++;
                Plugin.MyLog.LogInfo($"[Doors] hand pulled off '{door.name}': the controller {apart * 100f:0} cm from where it holds (lets go past "
                    + $"{breakDistance * 100f:0}), the door at {Openness(door, door.CurrentAngle) * 100f:0}% open");
            }
            return false;
        }

        // A door released while moving carries on, slowing down
        private static void Swing(DoorRun run, float deltaTime)
        {
            Door door = run.door;
            float span = Span(door);
            float next = Openness(door, door.CurrentAngle) + run.angularVelocity * deltaTime / span;
            if (next >= 1f)
            {
                next = 1f;
                run.swinging = false;
                run.angularVelocity = 0f;
            }
            else if (next <= 0f)
            {
                next = 0f;
                run.swinging = false;     // the speed is kept for the shut's volume (UpdateGameState)
            }
            float nextAngle = AngleAt(door, next);
            float allowed = BlockedByBody(door, door.CurrentAngle, nextAngle);
            if (allowed != nextAngle)
            {
                // It stops against the body
                nextAngle = allowed;
                run.swinging = false;
                run.angularVelocity = 0f;
            }
            door.CurrentAngle = nextAngle;
            if (run.swinging)
            {
                float speed = Mathf.Abs(run.angularVelocity);
                speed = Mathf.Max(0f, speed - (swingFriction + swingDrag * speed * speed) * deltaTime);
                run.angularVelocity = Mathf.Sign(run.angularVelocity) * speed;
                if (speed < swingStopSpeed)
                {
                    run.swinging = false;
                    run.angularVelocity = 0f;
                }
            }
        }

        // In its frame with the handle up (or locked), the latch holds the door. A turned handle (or no handle to turn) frees it.
        private static void UpdateLatched(DoorRun run)
        {
            Door door = run.door;
            bool locked = door.DoorState == EDoorState.Locked;
            bool inFrame = Mathf.Abs(Mathf.DeltaAngle(door.CloseAngle, door.CurrentAngle)) < 0.05f;
            if (run.latched)
            {
                if (!locked && (!run.HasTurnableHandle || run.turn >= unlatchTurn))
                    run.latched = false;
            }
            else if (inFrame && (locked || (run.HasTurnableHandle && run.turn < unlatchTurn)))
                run.latched = true;
        }

        // Runs Tarkov's own Open when the door leaves its frame, and Close when it's back in it
        private static void UpdateGameState(DoorRun run)
        {
            Door door = run.door;
            float hitSpeed = run.hitSpeed;
            run.hitSpeed = 0f;
            if (Time.time < run.nextStateTryTime)
                return;
            float degreesOpen = Mathf.Abs(Mathf.DeltaAngle(door.CloseAngle, door.CurrentAngle));
            if (door.DoorState == EDoorState.Shut && degreesOpen >= openStateAngle)
            {
                if (!TryInteraction(door, EInteractionType.Open))
                    run.nextStateTryTime = Time.time + 0.3f;
            }
            else if (door.DoorState == EDoorState.Open && degreesOpen < 0.05f)
            {
                if (TryInteraction(door, EInteractionType.Close))
                {
                    PlayShut(door, Mathf.Max(Mathf.Abs(run.angularVelocity), hitSpeed));
                    run.angularVelocity = 0f;
                    if (run.driver != null)
                        Pulse(run.driver, 0.5f, 0.05f, 80f);
                }
                else
                    run.nextStateTryTime = Time.time + 0.3f;
            }
        }

        // Tarkov's door interaction (the FIKA packet, the triggers, the state), without its swing or the hands' push / pull clip
        private static bool TryInteraction(Door door, EInteractionType type)
        {
            EFT.Player player = VRGlobals.player;
            // Not while prone: Tarkov's door interaction stands the player up
            if (player == null || player.MovementContext == null || player.MovementContext.IsInPronePose)
                return false;
            player.MovementContext.ResetCanUsePropState();
            Option<InteractionResult> option = Door.Interact(player, type);
            if (!option.Succeeded)
            {
                if (refusalsLogged < 10)
                {
                    refusalsLogged++;
                    Plugin.MyLog.LogWarning($"[Doors] can't {type} '{door.name}' now: {option.Error}");
                }
                return false;
            }
            bool withoutAnimation = door.interactWithoutAnimation;
            door.interactWithoutAnimation = true;
            interactionInProgress = door;
            try
            {
                player.ExecuteInteraction(door, option.Value);
            }
            finally
            {
                interactionInProgress = null;
                door.interactWithoutAnimation = withoutAnimation;
            }
            bool taken = door.DoorState == (type == EInteractionType.Open ? EDoorState.Open : EDoorState.Shut)
                || (type == EInteractionType.Close && door.DoorState == EDoorState.Locked);
            if (!taken && refusalsLogged < 10)
            {
                refusalsLogged++;
                Plugin.MyLog.LogWarning($"[Doors] Tarkov didn't take the {type} of '{door.name}': door {door.DoorState}, "
                    + $"player {player.MovementContext.CurrentState?.Name}");
            }
            return taken;
        }

        private static int refusalsLogged;

        private static void SetAngle(DoorRun run, float angle, float deltaTime)
        {
            float previous = run.door.CurrentAngle;
            float change = Mathf.DeltaAngle(previous, angle);
            if (Mathf.Abs(change) > 1e-4f)
                run.door.CurrentAngle = angle;
            if (deltaTime > 1e-5f)
                run.angularVelocity = Mathf.Lerp(run.angularVelocity, change / deltaTime, 1f - Mathf.Exp(-deltaTime * 25f));
        }

        // Signed degrees from shut to open; openness 0 = shut, 1 = fully open
        private static float Span(Door door) => Mathf.DeltaAngle(door.CloseAngle, door.OpenAngle);

        private static float Openness(Door door, float angle) => Mathf.DeltaAngle(door.CloseAngle, angle) / Span(door);

        private static float AngleAt(Door door, float openness) => door.CloseAngle + Mathf.Clamp01(openness) * Span(door);

        internal static Vector3 HingeAxis(Door door) => WorldInteractiveObject.GetRotationAxis(door.DoorAxis, door.transform.parent).normalized;

        // The palm where the controller has it: the rig hand without HandCollision's clamp (the door is in its way)
        private static Vector3 ControllerPoint(Hold hold)
        {
            Transform rig = hold.rig;
            return rig.TransformPoint(hold.palmInRig) - rig.position + HandCollision.RawPosition(rig);
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // Sound, haptics, co-op

        private static void PlayClip(Door door, AudioClip[] clips, Vector3 position, int rolloff, float volume)
        {
            if (clips == null || clips.Length == 0)
                return;
            AudioClip clip = clips[Random.Range(0, clips.Length)];
            if (clip != null)
                door.PlaySoundAtPoint(position, clip, BetterAudio.AudioSourceGroupType.InteractiveObjects, rolloff, volume);
        }

        // Louder the faster the door hits the frame
        private static void PlayShut(Door door, float speed)
        {
            Vector2 range = door.ShutSoundVolumeRange;
            float volume = Mathf.Lerp(Random.Range(range.x, range.y), 0.8f, Mathf.InverseLerp(30f, slamSpeed, speed));
            PlayClip(door, door.ShutSound, door.GetSoundPos(), door._shutSoundRolloff, volume);
        }

        private static void Pulse(Hold hold, float amplitude, float duration, float frequency)
        {
            HapticMixer.PlayPulse(hold.dominant ? Handedness.GunHandSource : Handedness.OffHandSource, amplitude, duration, frequency);
        }

        // FIKA only syncs a door's open / shut state. This sends the angle and handle turn while a hand moves the door,
        // then one final reliable packet.
        private static void Sync(DoorRun run, bool final)
        {
            Door door = run.door;
            // Not while Tarkov's own swing moves it (a kick, someone's Open): FIKA's event plays that swing for the others
            if (!InstalledMods.FIKAInstalled || syncBroken || door.ForceLocalInteraction || door.DoorState == EDoorState.Locked
                || door.DoorState == EDoorState.Interacting || door.DoorState == EDoorState.Breaching || string.IsNullOrEmpty(door.Id))
                return;
            float angle = door.CurrentAngle;
            if (final)
            {
                if (run.sent)
                    SendDoor(door.Id, angle, run.turn, true);
                return;
            }
            bool changed = float.IsNaN(run.syncedAngle) || Mathf.Abs(Mathf.DeltaAngle(run.syncedAngle, angle)) > 0.2f
                || Mathf.Abs(run.turn - run.syncedTurn) > 0.02f;
            if (!changed || Time.time - run.lastSyncTime < syncInterval)
                return;
            run.lastSyncTime = Time.time;
            run.syncedAngle = angle;
            run.syncedTurn = run.turn;
            run.sent = true;
            SendDoor(door.Id, angle, run.turn, false);
        }

        private static void SendDoor(string doorId, float angle, float handleTurn, bool final)
        {
            try
            {
                FikaSendDoor(doorId, angle, handleTurn, final);
            }
            catch (System.Exception exception)
            {
                syncBroken = true;
                Plugin.MyLog.LogError($"[Doors] no door sync with this SPT-VR-FikaSync.dll (2.2.0 or newer needed): {exception.Message}");
            }
        }

        // Kept in its own method so the SPT-VR-FikaSync reference is only JIT-compiled with FIKA installed
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void FikaSendDoor(string doorId, float angle, float handleTurn, bool final)
            => SptVrFikaSync.FikaVrSync.SendDoor(doorId, angle, handleTurn, final);

        // For door packets from another VR player (SPT-VR-FikaSync): ours wins while our hand moves it or it's still swinging
        internal static bool DrivesDoor(WorldInteractiveObject door)
        {
            return door is Door ownDoor && runs.TryGetValue(ownDoor, out DoorRun run) && (run.driver != null || run.swinging);
        }

        //------------------------------------------------------------------------------------------------------------------------------------------------------------
        // Logs

        private static void LogGrab(Hold hold, DoorRun run)
        {
            Door door = hold.door;
            if (door == null || !loggedDoors.Add(door.Id ?? door.name))
                return;
            string handle = run.handle == null ? "none"
                : run.HasTurnableHandle ? $"'{run.handle.name}' turns {run.handleFullTurn:0.#} deg{(run.handle.pos ? " and slides" : "")}"
                : $"'{run.handle.name}' doesn't turn";
            Plugin.MyLog.LogInfo($"[Doors] {(hold.dominant ? "gun" : "off")} hand on {(hold.onHandle ? "the handle of " : "")}'{door.name}' "
                + $"({door.GetType().Name} {door.Id}): {door.DoorState}, angle {door.CurrentAngle:0.#} (shut {door.CloseAngle:0.#}, open {door.OpenAngle:0.#}), "
                + $"handle {handle}{(hold.turnByTwist ? " (by twist)" : "")}, lock handle {(door.LockHandle != null ? door.LockHandle.name : "none")}, "
                + $"key {(string.IsNullOrEmpty(door.KeyId) ? "none" : "yes")}");
        }
    }
}
