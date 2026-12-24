using EFT.InventoryLogic;
using TarkovVR.Source.Settings;
using TarkovVR.Source.Weapons;
using UnityEngine;
using TarkovVR.Source.Dev;

namespace TarkovVR.Source.Player.VRManager
{
    // Aim steadying: a One Euro filter on the gun hand's rotation, applied before the weapon weight, in the rig's frame (so a stick turn
    // doesn't count as hand motion). Its cutoff rises with how fast the hand turns: a nearly still hand (the shake and tracking noise a
    // scope magnifies) is smoothed hard, while a deliberate move passes through (at most 1 / (2 pi speedResponse) deg of lag as seen in
    // the sight). Only active while aiming down sights; the still cutoff drops with the sight's magnification.
    // Holding breath scales the hand down instead (breathScaling): a slow turn of the hand turns the gun only part as far, a fast one 1:1,
    // under a light smoothing. Heavy smoothing there only adds delay: the eye corrects late and the aim wanders more.
    // It fades out as the lungs run out; out of breath, the normal steadying is weaker.
    // breathScaling off = heavier smoothing while holding breath, which carries the hand's steady turn (its turn rate low-passed again,
    // limited to what the hand still does), so a pan after a moving target is steadied like a still hand.
    public static class AimSteady
    {
        [Tunable("Sling, stock & weight", TunableKind.Switch, "Aim Steadying (VR > Weapons): through sights, hand shake is smoothed while your hand is nearly still, not "
            + "while it moves; stronger with the zoom and holding breath. Holding breath it also steadies a steady pan "
            + "(following a moving target). Off: the old hold-breath smoothing (Hold Breath Sensitivity).")]
        public static bool enabled = true;              // false = a plain slerp while holding breath ("Hold Breath Sensitivity" setting)
        [Tunable("Sling, stock & weight", TunableKind.Tune, "How hard a still hand is smoothed through a 1x sight (divided by the zoom). Lower = steadier, but small aim "
            + "corrections settle slower.", Unit = "Hz")]
        public static float stillCutoff = 4f;           // Hz a still hand is filtered at through a 1x sight (/ the magnification); lower = steadier, slower to settle
        [Tunable("Sling, stock & weight", TunableKind.Tune, "The heaviest it ever smooths (a high zoom holding breath).", Unit = "Hz")]
        public static float minCutoff = 0.15f;          // Hz floor (a high zoom)
        [Tunable("Sling, stock & weight", TunableKind.Tune, "How quickly the smoothing gets out of the way as you move. Higher = less lag on a move, more shake left. The "
            + "most it lags in the sight is about 0.4° at 0.4.", Unit = "Hz per °/s")]
        public static float speedResponse = 0.4f;       // Hz added per deg/s the sight's view turns: higher = less lag moving, more shake left
        [Tunable("Sling, stock & weight", TunableKind.Tune, "How smoothed the hand's turn rate is before it opens the filter. Lower = shake opens it less, a real move a "
            + "little later.", Unit = "Hz")]
        public static float speedCutoff = 1f;           // Hz the turn rate is smoothed at before it opens the filter (lower = shake opens it less, a move later)
        [Tunable("Sling, stock & weight", TunableKind.Switch, "Holding breath, small slow hand movements turn the gun only part as far (Hold Breath Sensitivity in VR > "
            + "Weapons), fast ones 1:1. Off: heavier smoothing while holding breath instead.")]
        public static bool breathScaling = true;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Holding breath: how much less sensitive each doubling of the zoom makes it. 0 = the same at every zoom.")]
        public static float breathZoomScaling = 0.25f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Holding breath: the least of your hand's movement the gun ever follows (a high zoom).")]
        public static float minSensitivity = 0.2f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Holding breath: hand speed where the gun starts to follow your hand fully. Lower = quick moves "
            + "feel more direct, but it takes less to lose the steadiness.", Unit = "°/s")]
        public static float swingFrom = 6f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Holding breath: hand speed from which the gun follows your hand 1:1.", Unit = "°/s")]
        public static float swingTo = 15f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Holding breath: speed of a steady pan (following a runner) where the gun starts to keep up 1:1.", Unit = "°/s")]
        public static float panFrom = 4f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Holding breath: speed of a steady pan from which the gun keeps up 1:1.", Unit = "°/s")]
        public static float panTo = 12f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Holding breath: the furthest the gun may point away from where your hand points.", Unit = "°")]
        public static float maxOffHand = 8f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "How quickly the gun comes back onto your hand after you let your breath go.", Unit = "s")]
        public static float releaseTime = 0.15f;
        private const float catchUpDegrees = 10f;      // deg of fast turning that brings the gun ~2/3 of the way back onto the hand
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Holding breath: the light smoothing left on top. Lower = less tremor, but the aim answers later.", Unit = "Hz")]
        public static float breathCutoff = 4f;
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Without the breath scaling, holding breath: x the still smoothing cutoff. Lower = steadier while holding breath.")]
        public static float breathStillScale = 0.25f;   // x the still cutoff while holding breath
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Without the breath scaling, holding breath: x how quickly it gets out of the way. Lower = steadier, more lag if you move while holding "
            + "breath.")]
        public static float breathSpeedScale = 0.25f;   // x the speed response while holding breath (lags a move more)
        [Tunable("Sling, stock & weight", TunableKind.Switch, "Holding breath, the steadying follows your hand's steady turn: tracking a moving target is steadied like a "
            + "still aim, with no lag behind your hand. 0 = only a still hand is steadied (a pan trails and shakes), as "
            + "before; between = part of it.")]
        public static float breathFollowTurn = 1f;      // x the hand's steady turn carried while holding breath: 1 = a steady pan steadied like a still hand, 0 = only a still hand (a pan trails)
        [Tunable("Sling, stock & weight", TunableKind.Tune, "How smoothed the steady turn it follows is. Lower = less of your sway carried along, but a change of pace (the "
            + "target speeding up) is taken up later.", Unit = "Hz")]
        public static float steadyTurnCutoff = 0.5f;    // Hz the steady turn is low-passed at: lower = less sway carried, a change of pace picked up later
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Holding breath: how quickly the aim catches up when it ends up off your hand (in the sight), e.g. after the "
            + "target stops or turns. Higher = less overshoot, more shake left.", Unit = "Hz per °")]
        public static float breathErrorResponse = 1f;   // Hz added per deg the gun is off the hand in the sight, while holding breath: catches up after a stop / turn (less overshoot), more shake left
        [Tunable("Sling, stock & weight", TunableKind.Tune, "Lungs left (0-1) below which the hold-breath steadying fades out.")]
        public static float breathFadeBelow = 0.4f;     // lungs (0..1) below which the hold-breath steadying fades out
        [Tunable("Sling, stock & weight", TunableKind.Tune, "x the steadying while you are out of breath.")]
        public static float exhaustedStrength = 0.5f;   // x the steadying while out of breath
        public static float easeTime = 0.2f;            // s it fades in / out as you aim / hold breath
        public static float maxMagnification = 40f;
        [Tunable("Sling, stock & weight", TunableKind.Log, "An [AimSteady] line a second while aiming: the zoom, breath, the cutoffs, how fast your hand turns in the "
            + "sight and how far the steadied aim is off it.", Suggested = true)]
        public static bool debugLog = false;            // logs a line a second: magnification, breath, the cutoffs, the hand's turn rate

        private struct State
        {
            public Quaternion filtered;     // in the rig frame
            public Quaternion lastRaw;
            public Vector3 turnRate;        // rad/s, smoothed, in the frame's axes
            public Vector3 steadyTurn;      // rad/s, turnRate low-passed again
            public Vector3 offTarget;       // rad, the gun off what it is smoothed toward, smoothed like the turn rate
            public Vector3 heldBack;        // rad, the part of the hand's turn the scaling has kept from the gun
            public float aimWeight;
            public float breathWeight;
        }

        private static State state = new State { filtered = Quaternion.identity, lastRaw = Quaternion.identity };
        private static State frameStart = state;    // a second call in the same frame (a newer pose) redoes the frame from it
        private static int stateFrame = -1;
        private static float lastTime = -10f;
        private static float frameDeltaTime;
        private static bool frameStartsOver;
        private static float nextLog;

        public static bool Active => enabled && VRSettings.SmoothScopeAim() && VRSettings.GetAimSteadyStrength() > 0f;

        // The aim is measured another way from here (the off hand took or left the gun), without the hand having turned
        public static void StartFrom(Quaternion target, Transform frame)
        {
            Quaternion raw = Quaternion.Inverse(frame != null ? frame.rotation : Quaternion.identity) * target;
            state.filtered = raw;
            state.lastRaw = raw;
            state.offTarget = Vector3.zero;
            state.heldBack = Vector3.zero;
            if (stateFrame == Time.frameCount)
                frameStart = state;
        }

        // Returns the hand's world rotation, steadied for this frame. frame = the transform the hand moves with (the rig).
        public static Quaternion Filter(Quaternion target, Transform frame, float dt)
        {
            Quaternion frameRotation = frame != null ? frame.rotation : Quaternion.identity;
            Quaternion raw = Quaternion.Inverse(frameRotation) * target;
            if (Time.frameCount != stateFrame)
            {
                stateFrame = Time.frameCount;
                frameStart = state;
                frameDeltaTime = Mathf.Clamp(dt, 1e-4f, 0.05f);
                frameStartsOver = Time.time - lastTime > 0.25f;   // a gap (no gun, a menu): start over
                lastTime = Time.time;
            }
            state = frameStart;
            dt = frameDeltaTime;
            if (frameStartsOver || Quaternion.Angle(raw, state.lastRaw) >= 30f)
                state = new State { filtered = raw, lastRaw = raw };

            EFT.Player.FirearmController firearmController = VRGlobals.firearmController;
            bool aiming = Active && firearmController != null && firearmController.IsAiming;
            float ease = 1f - Mathf.Exp(-dt / Mathf.Max(easeTime, 1e-3f));
            state.aimWeight = Mathf.Lerp(state.aimWeight, aiming ? 1f : 0f, ease);
            Lungs(out bool holdingBreath, out float lungs, out bool exhausted);
            float breathTarget = aiming && holdingBreath ? Mathf.Clamp01(lungs / Mathf.Max(breathFadeBelow, 1e-3f)) : 0f;
            state.breathWeight = Mathf.Lerp(state.breathWeight, breathTarget, ease);

            Vector3 turn = WeaponWeightFeel.RotationVector(raw * Quaternion.Inverse(state.lastRaw));
            state.lastRaw = raw;
            state.turnRate = Vector3.Lerp(state.turnRate, turn / dt, Alpha(speedCutoff, dt));
            state.steadyTurn = Vector3.Lerp(state.steadyTurn, state.turnRate, Alpha(steadyTurnCutoff, dt));

            if (state.aimWeight < 1e-3f)
            {
                state.filtered = raw;
                state.heldBack = Vector3.zero;
                return target;
            }
            // The steady turn, limited to the part of it the hand is still doing, so a stop or reversal drops it as quickly as the hand does
            Vector3 carried = Vector3.zero;
            float steadySpeed = state.steadyTurn.magnitude;
            if (steadySpeed > 1e-6f)
            {
                Vector3 steadyAxis = state.steadyTurn / steadySpeed;
                carried = steadyAxis * Mathf.Clamp(Vector3.Dot(state.turnRate, steadyAxis), 0f, steadySpeed) * state.breathWeight * Mathf.Clamp01(breathFollowTurn);
            }
            float magnification = aiming ? Magnification() : 1f;
            Quaternion aim = raw;
            if (breathScaling)
            {
                aim = ScaleHandTurn(raw, turn, carried, magnification, dt);
                carried = Vector3.zero;
            }
            else
                state.heldBack = Vector3.zero;

            state.offTarget = Vector3.Lerp(state.offTarget, WeaponWeightFeel.RotationVector(aim * Quaternion.Inverse(state.filtered)), Alpha(speedCutoff, dt));
            float strength = VRSettings.GetAimSteadyStrength() * state.aimWeight * (exhausted && !holdingBreath ? exhaustedStrength : 1f);
            float heavierWithBreath = breathScaling ? 0f : state.breathWeight;
            float still = Mathf.Max(stillCutoff / magnification * Mathf.Lerp(1f, breathStillScale, heavierWithBreath), minCutoff);
            float response = speedResponse * Mathf.Lerp(1f, breathSpeedScale, heavierWithBreath);
            float apparentSpeed = (state.turnRate - carried).magnitude * Mathf.Rad2Deg * magnification;
            float apparentOff = state.offTarget.magnitude * Mathf.Rad2Deg * magnification;
            float cutoff = still + response * apparentSpeed;
            if (breathScaling)
                cutoff = Mathf.Lerp(cutoff, breathCutoff + breathErrorResponse * apparentOff, state.breathWeight);
            else
                cutoff += breathErrorResponse * state.breathWeight * Mathf.Clamp01(breathFollowTurn) * apparentOff;
            cutoff /= Mathf.Max(strength, 1e-3f);
            state.filtered = Rotated(state.filtered, carried * dt);
            state.filtered = Quaternion.Slerp(state.filtered, aim, Alpha(cutoff, dt));

            if (debugLog && Time.time >= nextLog)
            {
                nextLog = Time.time + 1f;
                Plugin.MyLog.LogInfo($"[AimSteady] {magnification:0.0}x, breath {state.breathWeight:0.00} (lungs {lungs:0.00}{(exhausted ? ", out of breath" : "")}), strength {strength:0.00},"
                    + (breathScaling ? $" hand x{Sensitivity(magnification):0.00}, hand turning {state.turnRate.magnitude * Mathf.Rad2Deg:0.0} deg/s,"
                        : $" still {still:0.00} Hz, following {carried.magnitude * Mathf.Rad2Deg * magnification:0.0} deg/s, turning {apparentSpeed:0.0} deg/s off it in the sight,")
                    + $" {cutoff:0.00} Hz, {Quaternion.Angle(state.filtered, raw):0.00} deg off the hand");
            }
            return frameRotation * state.filtered;
        }

        // While holding breath the gun turns only part of what the hand does (PRISM, Frees & Kessler 2005); the rest is kept in heldBack.
        // A fast turn and a sustained pan go 1:1, a fast turn also brings the gun back onto the hand, and so does letting the breath go.
        private static Quaternion ScaleHandTurn(Quaternion raw, Vector3 turn, Vector3 carried, float magnification, float dt)
        {
            float swinging = Ramp(swingFrom, swingTo, state.turnRate.magnitude * Mathf.Rad2Deg);
            float limit = Mathf.Max(maxOffHand, 0.1f) * Mathf.Deg2Rad;
            float held = state.heldBack.magnitude;
            float along = Vector3.Dot(turn, state.heldBack) / Mathf.Max(turn.magnitude * held, 1e-12f);
            float outward = Mathf.Clamp01(along) * Ramp(0.5f * limit, limit, held);
            float sensitivity = Mathf.Lerp(Mathf.Lerp(1f, Sensitivity(magnification), state.breathWeight), 1f, Mathf.Max(swinging, outward));
            float panning = Ramp(panFrom, panTo, state.steadyTurn.magnitude * Mathf.Rad2Deg);

            state.heldBack += (1f - sensitivity) * (turn - carried * panning * dt);
            float backOntoHand = turn.magnitude * Mathf.Rad2Deg * swinging / catchUpDegrees + (1f - state.breathWeight) * dt / Mathf.Max(releaseTime, 1e-3f);
            state.heldBack = Vector3.ClampMagnitude(state.heldBack * Mathf.Exp(-backOntoHand), limit);
            return Rotated(raw, -state.heldBack);
        }

        // How much of a slow hand turn reaches the gun while holding breath: the menu's share through a 1x sight, less the higher the zoom
        private static float Sensitivity(float magnification)
        {
            float doublings = Mathf.Log(Mathf.Max(magnification, 1f), 2f);
            return Mathf.Max(Mathf.Pow(VRSettings.GetHoldBreathShare(), 1f + breathZoomScaling * doublings), minSensitivity);
        }

        // 0 below from, 1 above to, smooth between
        private static float Ramp(float from, float to, float value)
        {
            float t = Mathf.InverseLerp(from, to, value);
            return t * t * (3f - 2f * t);
        }

        private static Quaternion Rotated(Quaternion rotation, Vector3 by)
        {
            float degrees = by.magnitude * Mathf.Rad2Deg;
            return degrees > 1e-6f ? Quaternion.AngleAxis(degrees, by / by.magnitude) * rotation : rotation;
        }

        private static float Alpha(float cutoff, float dt)
        {
            float timeConstant = 1f / (2f * Mathf.PI * Mathf.Max(cutoff, 1e-3f));
            return 1f / (1f + timeConstant / dt);
        }

        private static void Lungs(out bool holdingBreath, out float lungs, out bool exhausted)
        {
            holdingBreath = Controls.InputHandlers.BreathingHandler.isHoldingBreath;
            lungs = 1f;
            exhausted = false;
            try
            {
                var oxygen = VRGlobals.player?.Physical?.Oxygen;
                if (oxygen == null)
                    return;
                lungs = Mathf.Clamp01(oxygen.NormalValue);
                exhausted = oxygen.Exhausted;
            }
            catch { }
        }

        // The aimed sight's magnification: 1 for irons or a red dot; for a variable scope, from its camera's field of view against its widest
        internal static float Magnification()
        {
            var weaponAnimation = VRGlobals.player != null ? VRGlobals.player.ProceduralWeaponAnimation : null;
            if (weaponAnimation == null || weaponAnimation.CurrentScope == null || !weaponAnimation.CurrentScope.IsOptic)
                return 1f;
            SightComponent sight = weaponAnimation.CurrentAimingMod;
            if (sight == null)
                return 1f;
            float zoom = 1f;
            try
            {
                VROpticController optic = VRGlobals.vrOpticController;
                if (optic != null && optic.isSmoothZoom && optic.scopeCamera != null && optic.baseZoomHandler != null
                    && optic.baseZoomHandler._sightComponent == sight && optic.maxFov > 0f)
                {
                    float widest = Mathf.Tan(optic.maxFov * 0.5f * Mathf.Deg2Rad);
                    float now = Mathf.Tan(Mathf.Max(optic.scopeCamera.fieldOfView, 0.01f) * 0.5f * Mathf.Deg2Rad);
                    zoom = Mathf.Max(sight.GetMinOpticZoom(), 1f) * widest / now;
                }
                else
                    zoom = sight.GetCurrentOpticZoom();
            }
            catch { }
            return Mathf.Clamp(zoom, 1f, Mathf.Max(maxMagnification, 1f));
        }
    }
}
