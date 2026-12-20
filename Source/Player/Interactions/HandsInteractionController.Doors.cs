using TarkovVR.Patches.Core.Player;
using TarkovVR.Source.Controls;
using TarkovVR.Source.Weapons;

namespace TarkovVR.Source.Player.Interactions
{
    internal partial class HandsInteractionController
    {
        // Doors by hand (PhysicalDoors): decides which hands may take a door this frame. Called before Update's early return,
        // because PhysicalDoors itself lets go of a held door in those cases (menus, sprint).
        private void UpdatePhysicalDoors()
        {
            // Out of a raid, Tick lets go of everything
            if (!VRGlobals.inGame || VRGlobals.vrPlayer == null || VRGlobals.player == null)
            {
                PhysicalDoors.Tick(this, false, false, "out of a raid", "out of a raid");
                return;
            }
            // The hands by role (Handedness): with the gun or a grenade in the left hand, the off hand is the right controller
            bool armsBusy = VRGlobals.usingItem || EatingInteractionController.ManualActive;
            // A grenade takes the hand holding it; the other is free unless it's on the ring or holding the pin out (GrenadeHold)
            bool grenade = WeaponPatches.grenadeEquipped;
            bool offHandOnRing = grenade && GrenadeHold.OffHandBusy;
            bool offHandFree = !armsBusy && !offHandOnRing && !VRGlobals.vrPlayer.isSupporting
                && !HoldsLoot(false) && !(isSummoningLoot && !heldInDominantHand) && HandClearOfGun(false)
                && !leftHandState.inScope && !leftHandState.inBackpack && !leftHandState.inHeadGear;
            bool dominantHandFree = !armsBusy && !grenade && !HoldsLoot(true) && !(isSummoningLoot && heldInDominantHand)
                && HandClearOfGun(true) && !VRReloadController.GunHandHolds;
            // A held door or key stays held while the hand passes through the reach zones. It is let go only when the hand takes
            // something else (null = nothing did).
            string offHandTakenBy = armsBusy ? "an item or food"
                : offHandOnRing ? "the grenade's ring"
                : VRGlobals.vrPlayer.isSupporting ? "the foregrip"
                : HoldsLoot(false) || (isSummoningLoot && !heldInDominantHand) ? "loot"
                : VRReloadController.OwnsOffHand ? "the reload"
                : bodyInteractionArmed && !bodyGrabDominant ? "a body" : null;
            string dominantHandTakenBy = armsBusy ? "an item or food"
                : grenade ? "a grenade"
                : HoldsLoot(true) || (isSummoningLoot && heldInDominantHand) ? "loot"
                : !(ChestHang.Detached || VRGlobals.player.HandsIsEmpty) || VRReloadController.GunHandHolds || VRReloadController.ChargingHandle.HandleInGunHand ? "the gun"
                : bodyInteractionArmed && bodyGrabDominant ? "a body"
                : null;
            PhysicalDoors.Tick(this, offHandFree, dominantHandFree, offHandTakenBy, dominantHandTakenBy);
        }
    }
}
