using TarkovVR.Patches.Core.Player;
using TarkovVR.Source.Controls;
using TarkovVR.Source.Dev;
using TarkovVR.Source.Weapons;
using UnityEngine;

namespace TarkovVR.Source.Player.VRManager
{
    // Where the support hand's fist is drawn on the gun, for turning the gun so the foregrip sits in the real fist (VRPlayerManager's grab).
    // Fists are matched, not wrists: the wrist on the gun is turned the way Tarkov's grip has it, rarely the way yours is.
    internal static class ForegripInHand
    {
        [Tunable("Sling, stock & weight", TunableKind.Switch, "Taking the foregrip turns the gun so the foregrip sits in your real hand. Off: the gun stays where "
            + "it was, and the hand on it stays as far off yours as it was at the grab.")]
        public static bool enabled = true;
        [Tunable("Sling, stock & weight", TunableKind.Log, "[Foregrip]: how far your real hand is off the hand on the gun, at each grab and let-go.")]
        public static bool debugLog = false;

        // The middle of the fist drawn on the gun, in the frame the gun is held in (rawRightHand's), without sway, recoil, a reload jolt or
        // the push of a wall. False when there is no gun in the hand to read.
        public static bool TryOnGun(out Vector3 inGunHand)
        {
            inGunHand = Vector3.zero;
            Transform root = RealLeftHandedPatches.HeldWeaponRoot();
            Transform holder = VRGlobals.weaponHolder != null ? VRGlobals.weaponHolder.transform : null;
            if (root == null || holder == null || root.parent != holder || VRGlobals.handsInteractionController == null
                || !VRGlobals.handsInteractionController.TryGetFistCentre(out Vector3 inWrist) || !TryWristOnGun(out Vector3 wrist, out Quaternion wristRotation))
                return false;
            Vector3 fist = wrist + wristRotation * inWrist;
            if (Handedness.GunInLeftHand)
            {
                // The right hand holds the foregrip as the left's mirror image
                if (!RealLeftHandedPatches.GunPlane(out Vector3 planePoint, out Vector3 planeNormal))
                    return false;
                fist = RealLeftHandedPatches.ReflectPoint(fist, planePoint, planeNormal);
            }
            // Both are laid on again this frame. In this order: the collision went on last.
            Interactions.WeaponCollision.PreAnchor();
            GunJolt.PreAnchor();
            // Tarkov's sway and recoil move Weapon_root_anim, which sits on Weapon_root at rest
            Transform swayed = root.Find("Weapon_root_anim") ?? root;
            Vector3 inRoot = swayed.InverseTransformPoint(fist);
            inGunHand = holder.localPosition + holder.localRotation * (root.localPosition + root.localRotation * inRoot);
            return true;
        }

        // The wrist as Player.IkProcess puts it on the gun: on the foregrip's own grip pose, or toward the gun's marker as far as that is off it
        private static bool TryWristOnGun(out Vector3 position, out Quaternion rotation)
        {
            if (VRReloadController.Belt.SupportSpotPose(out position, out rotation))
                return true;
            Transform marker = WeaponPatches.previousLeftHandMarker;
            EFT.Player player = VRGlobals.player;
            if (marker == null || player == null)
                return false;
            position = marker.position;
            rotation = marker.rotation;
            Transform grip = player._ikTargets != null && player._ikTargets.Length > 0 ? player._ikTargets[0] : null;
            Transform gripReference = player._gripReferences != null && player._gripReferences.Length > 0 ? player._gripReferences[0] : null;
            if (grip != null && gripReference != null)
            {
                float onGrip = Mathf.InverseLerp(0.1f, 0f, Vector3.Distance(position, gripReference.position));
                position = Vector3.Lerp(position, grip.position, onGrip);
                rotation = Quaternion.Lerp(rotation, grip.rotation, onGrip);
            }
            return true;
        }

        // How far the real fist is off the one on the gun: beside the line from the gun hand to it (turning the gun fixes that) and along it
        // (it can't). + along = further toward the muzzle.
        public static void LogGap(string when, Quaternion gun, Vector3 gunHand, Vector3 realFist, Vector3 inGunHand, string more = "")
        {
            if (!debugLog)
                return;
            Vector3 onGun = gun * inGunHand;
            Vector3 real = realFist - gunHand;
            Vector3 line = onGun.normalized;
            float along = Vector3.Dot(real, line);
            Plugin.MyLog.LogInfo($"[Foregrip] {when}: your hand {(real - line * along).magnitude * 100f:0.0} cm beside the one on the gun, "
                + $"{(along - onGun.magnitude) * 100f:+0.0;-0.0} cm along it{more}");
        }
    }
}
