using TarkovVR.Source.Dev;
using UnityEngine;

namespace TarkovVR.Source.Player.VRManager
{
    // The gun between two hands and one. Two-handed it aims along the line between the hands, one-handed with the gun hand's own turn, and
    // the two are rarely the same. Taking the foregrip turns the gun until the foregrip sits in the off hand (AlignTo); letting go gives it back
    // to the gun hand's aim. Both ways the difference is kept as an offset in the gun hand and eased away, so the gun swings over instead of jumping.
    internal static class GunHandover
    {
        [Tunable("Sling, stock & weight", TunableKind.Switch, "Taking and letting go of the foregrip swings the gun over smoothly. Off: it jumps to your "
            + "gun hand's aim both times.")]
        public static bool enabled = true;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "How fast the gun swings over to your gun hand's aim after you let go of the foregrip.", Unit = "°/s")]
        public static float letGoSpeed = 50f;           // deg/s on average, within the times below
        [Tunable("Sling, stock & weight", TunableKind.Tune, "The least time that swing takes, however small it is.", Unit = "s")]
        public static float shortestLetGo = 0.25f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "The most time that swing takes, however big it is.", Unit = "s")]
        public static float longestLetGo = 0.6f;

        [Tunable("Sling, stock & weight", TunableKind.Tune, "How fast the foregrip moves into your hand when you take it.", Unit = "°/s")]
        public static float takeSpeed = 60f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "The least time that takes, however small it is.", Unit = "s")]
        public static float shortestTake = 0.2f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "The most time that takes, however big it is.", Unit = "s")]
        public static float longestTake = 0.35f;
        private const float maxTake = 40f;              // deg: further off than that the hand isn't where the foregrip is

        private static EFT.Player.FirearmController heldGun;    // the gun last held two-handed
        private static float lastTwoHanded = -10f;
        private static Quaternion offHand = Quaternion.identity;    // in the gun's own frame, at the moment of letting go
        private static float startTime = -10f;
        private static float duration;

        // Every two-handed frame
        public static void HoldingTwoHanded()
        {
            heldGun = VRGlobals.firearmController;
            lastTwoHanded = Time.time;
        }

        // The off hand just came off the gun it was holding (not a gun change, the sling or a menu)
        public static bool JustLetGo => enabled && heldGun != null && heldGun == VRGlobals.firearmController && Time.time - lastTwoHanded < 0.25f
            && !Interactions.ChestHang.Detached;

        // shown = where the gun was drawn, gun = where the hands have it from here
        public static void Begin(Quaternion shown, Quaternion gun, bool taking)
        {
            offHand = Quaternion.Inverse(gun) * shown;
            Drawn = offHand;
            startTime = Time.time;
            float degrees = WeaponWeightFeel.RotationVector(offHand).magnitude * Mathf.Rad2Deg;
            duration = taking ? Mathf.Clamp(degrees / Mathf.Max(takeSpeed, 1f), shortestTake, longestTake)
                : Mathf.Clamp(degrees / Mathf.Max(letGoSpeed, 1f), shortestLetGo, longestLetGo);
        }

        // The gun turned about the gun hand, no roll, until its foregrip (in the gun hand's frame) is on the line to the off hand
        public static Quaternion AlignTo(Quaternion gun, Vector3 gunHand, Vector3 offHandAt, Vector3 foregripInGunHand)
        {
            Vector3 from = gun * foregripInGunHand;
            Vector3 to = offHandAt - gunHand;
            if (from.magnitude < 0.08f || to.magnitude < 0.08f || Vector3.Angle(from, to) > maxTake)
                return gun;
            return Quaternion.FromToRotation(from, to) * gun;
        }

        public static void Clear()
        {
            duration = 0f;
            Drawn = Quaternion.identity;
        }

        // The offset the gun was last drawn with: gun * Drawn = where it is drawn. Take this one off the drawn gun to get the gun back, not a
        // newly eased one, or the weight reads the difference as the gun having been moved and drops its momentum.
        public static Quaternion Drawn { get; private set; } = Quaternion.identity;

        // What is left of the offset now, to draw the gun with
        public static Quaternion Advance()
        {
            float progress = duration > 0f ? (Time.time - startTime) / duration : 1f;
            if (progress >= 1f || heldGun != VRGlobals.firearmController || Interactions.ChestHang.Detached)
            {
                Clear();
                return Drawn;
            }
            float eased = progress * progress * progress * (10f + progress * (6f * progress - 15f));   // starts and ends at rest
            Drawn = Quaternion.Slerp(offHand, Quaternion.identity, eased);
            return Drawn;
        }
    }
}
