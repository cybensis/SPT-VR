using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace TarkovVR.Source.Player.Interactions
{
    // The eating data read from the game's own clips (Tools/gen_food/gen_foods.py -> Assets/FoodData.json), by template id:
    // each animator state's hash, length and sounds, the rigid holds of every part in each palm (palm frame, with the
    // clip's finger pose) and the paths of the palm that works the held part (the open, the reach into a bag). A FoodDef
    // takes its grips, paths and open sounds from it; a value a Defs line sets itself (a grip tuned in the headset) wins.
    internal static partial class EatingInteractionController
    {
        internal sealed class ClipFood
        {
            public string name;
            public Dictionary<string, int> states;
            public Dictionary<string, float> lengths;
            public Dictionary<string, List<ClipSound>> sounds;
            public List<ClipHold> holds;
            public Dictionary<string, Dictionary<string, float[]>> paths;
        }

        internal sealed class ClipSound
        {
            public float t;
            public string s;
        }

        internal sealed class ClipHold
        {
            public string state, palm, part;
            public float start, end;
            public float[] position, rotation;
            public float[] fingers; // 16 unity eulers: the palm, then Digit1..3 of each finger (VRReloadController's pose format)
        }

        private static readonly string FOOD_DATA_FILE = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BepInEx\\plugins\\sptvr\\Assets\\FoodData.json");
        private static Dictionary<string, ClipFood> clipFoods;
        private static bool clipFoodsLoaded;

        private static ClipFood ClipDataFor(FoodDef foodDef)
        {
            if (foodDef == null) return null;
            return ClipDataById(foodDef.templateId) ?? (foodDef.dataFrom != null ? ClipDataById(foodDef.dataFrom) : null);
        }

        private static ClipFood ClipDataById(string templateId)
        {
            if (!clipFoodsLoaded)
            {
                clipFoodsLoaded = true;
                try
                {
                    clipFoods = JsonConvert.DeserializeObject<Dictionary<string, ClipFood>>(File.ReadAllText(FOOD_DATA_FILE));
                    Plugin.MyLog.LogInfo($"[ManualEat] Food data: {clipFoods?.Count ?? 0} foods from {FOOD_DATA_FILE}");
                }
                catch (Exception exception)
                {
                    Plugin.MyLog.LogError($"[ManualEat] No food data ({FOOD_DATA_FILE}): {exception.Message}. Foods keep their Defs values, without paths.");
                }
            }
            return clipFoods != null && templateId != null && clipFoods.TryGetValue(templateId, out ClipFood food) ? food : null;
        }

        private static string Palm(Hand hand) => hand == Hand.Dominant ? "R" : "L";

        private static string StateName(ClipFood food, int hash)
        {
            if (food?.states == null) return null;
            foreach (KeyValuePair<string, int> state in food.states)
                if (state.Value == hash) return state.Key;
            return null;
        }

        // The longest hold of a part (exact name, or the first of a numbered set: "bone_suharik_hold" -> "_000") in a palm
        private static ClipHold LongestHold(ClipFood food, string part, string palm)
        {
            if (food?.holds == null || string.IsNullOrEmpty(part)) return null;
            ClipHold best = null;
            float bestLength = 0f;
            foreach (ClipHold hold in food.holds)
            {
                if (hold.palm != palm || (hold.part != part && hold.part != part + "_000")) continue;
                float length = (hold.end - hold.start) * (food.lengths != null && food.lengths.TryGetValue(hold.state, out float seconds) ? seconds : 1f);
                if (length > bestLength) { best = hold; bestLength = length; }
            }
            return best;
        }

        // A piece the hand takes (sprats' fish, a cracker out of a bag): its first hold in the take state, where the clip lifts
        // it out. The later ones are the carry to the mouth, where the clip already shapes the bite (the fish curls back into
        // the palm, the cracker slides) - and the frozen animator stays at the take moment, so a piece's own bones bend as there.
        // A piece that is never held in that state: its longest hold.
        private static ClipHold TakenPieceHold(ClipFood food, string part, string palm)
        {
            string takeState = StateName(food, STATE_USE_HASH);
            ClipHold first = null;
            if (food?.holds != null && takeState != null && !string.IsNullOrEmpty(part))
                foreach (ClipHold hold in food.holds)
                    if (hold.state == takeState && hold.palm == palm && (hold.part == part || hold.part == part + "_000")
                        && (first == null || hold.start < first.start))
                        first = hold;
            return first ?? LongestHold(food, part, palm);
        }

        // The piece a CanHand or ReachBag hand takes is held as at its take (TakenPieceHold); the rest by their longest hold
        private static bool PieceIsTaken(FoodDef foodDef)
            => foodDef.kind == FoodKind.ReachBag || (foodDef.kind == FoodKind.CannedFood && !foodDef.HasSpoon);

        private static bool TakeGrip(ClipHold hold, ref Vector3 position, ref Vector3 rotation)
        {
            if (hold?.position == null || hold.rotation == null || hold.position.Length < 3 || hold.rotation.Length < 3) return false;
            position = new Vector3(hold.position[0], hold.position[1], hold.position[2]);
            rotation = new Vector3(hold.rotation[0], hold.rotation[1], hold.rotation[2]);
            return true;
        }

        // Fills a def from its clip data once: the grips it doesn't set itself, the open path (cut at pathEnd), the reach path
        // and the open sounds with their times
        private static void ApplyClipData(FoodDef foodDef)
        {
            if (foodDef.clipDataApplied) return;
            foodDef.clipDataApplied = true;
            ClipFood food = ClipDataFor(foodDef);
            if (food == null)
            {
                LogStep($"[ManualEat] {foodDef.templateId}: no clip data, the Defs values only.");
                return;
            }
            EatStyle style = BuildStyle(foodDef);
            string openerPalm = Palm(style.openHand);
            string holderPalm = Palm(Other(style.openHand));
            int grips = 0;

            if (!foodDef.baseTuned && TakeGrip(LongestHold(food, foodDef.rootName, holderPalm), ref foodDef.basePos, ref foodDef.baseRot)) grips++;
            if (foodDef.HasSpoon && !foodDef.spoonTuned && TakeGrip(LongestHold(food, foodDef.spoonName, openerPalm), ref foodDef.spoonPos, ref foodDef.spoonRot)) grips++;
            if (foodDef.HasCap && !foodDef.capHinged && !foodDef.capTuned && TakeGrip(LongestHold(food, foodDef.capName, openerPalm), ref foodDef.capPos, ref foodDef.capRot)) grips++;
            // foodPos is the taken piece in its hand (spoonless cans, reach bags), the peeled cover (wrappers) or the cracker
            // clump (bags). A spoon's piece sits on the spoon, not the palm.
            if (!foodDef.foodTuned)
            {
                string piece = foodDef.kind == FoodKind.Handheld ? foodDef.coverName
                             : PieceIsTaken(foodDef) || foodDef.kind == FoodKind.Bag ? foodDef.foodPieceName
                             : null;
                string piecePalm = foodDef.kind == FoodKind.CannedFood ? openerPalm : "L";
                ClipHold pieceHold = PieceIsTaken(foodDef) ? TakenPieceHold(food, piece, piecePalm) : LongestHold(food, piece, piecePalm);
                if (piece != null && TakeGrip(pieceHold, ref foodDef.foodPos, ref foodDef.foodRot)) grips++;
            }

            string openState = StateName(food, style.openStateHash);
            float[] openPath = null;
            if (openState != null && food.paths != null && food.paths.TryGetValue(openState, out Dictionary<string, float[]> palms))
                palms.TryGetValue(openerPalm, out openPath);
            if (openPath != null)
                foodDef.openHandPath = CutPath(openPath, foodDef.pathEnd);
            if (foodDef.kind == FoodKind.ReachBag && food.paths != null && food.paths.TryGetValue("Hands.USE", out Dictionary<string, float[]> reachPalms)
                && reachPalms.TryGetValue(openerPalm, out float[] reachPath))
                foodDef.reachHandPath = reachPath;

            // Open sounds: the open state's sound events from the pull's start on. The ones before it are the draw's, which
            // the frozen animator never reaches. FirePullMilestoneSounds plays them as the pull passes their times and leaves
            // the ones past pullEndTime to the clip's own events in the settle. A bar's open state is its whole eat too: its
            // bite and take sounds are the gestures' own.
            if (openState != null && food.sounds != null && food.sounds.TryGetValue(openState, out List<ClipSound> sounds))
            {
                float from = foodDef.pullStartTime >= 0f ? foodDef.pullStartTime - 0.05f : 0f;
                var names = new List<string>();
                var times = new List<float>();
                foreach (ClipSound sound in sounds)
                {
                    if (sound.t < from || string.IsNullOrEmpty(sound.s) || sound.s == foodDef.eatSound || sound.s == foodDef.scoopSound
                        || sound.s.StartsWith("Eat", StringComparison.Ordinal) || sound.s.StartsWith("Holster", StringComparison.Ordinal))
                        continue;
                    // the draw's rustle just before the pull start is the draw's
                    if (sound.s.StartsWith("Draw", StringComparison.Ordinal) && foodDef.pullStartTime >= 0f && sound.t < foodDef.pullStartTime)
                        continue;
                    names.Add(sound.s);
                    times.Add(sound.t);
                }
                if (names.Count > 0)
                {
                    foodDef.openSounds = names.ToArray();
                    foodDef.openSoundTimes = times.ToArray();
                }
            }

            LogStep($"[ManualEat] {foodDef.templateId} ({food.name}): clip data - {grips} grips, open path "
                + $"{(foodDef.openHandPath != null ? foodDef.openHandPath.Length / 8 + " keys" : "none")} ({openState ?? "no state"}, {openerPalm}), "
                + $"reach path {(foodDef.reachHandPath != null ? foodDef.reachHandPath.Length / 8 + " keys" : "none")}, "
                + $"open sounds {(foodDef.openSounds != null ? string.Join(" ", foodDef.openSounds) : "none")}.");
        }

        // The path up to `end` (a last key interpolated there), so past it the hand holds where the clip's hand still works the
        // part (a bottle's hand carries the cap off after it; the runtime leaves the cap on until the open is done)
        private static float[] CutPath(float[] path, float end)
        {
            if (path == null || end <= 0f || end >= 1f) return path;
            int keys = path.Length / 8;
            int kept = 0;
            while (kept < keys && path[kept * 8] <= end) kept++;
            if (kept == 0 || kept == keys) return path;
            var cut = new float[(kept + 1) * 8];
            Array.Copy(path, cut, kept * 8);
            SampleHandPath(path, end, out Vector3 position, out Quaternion rotation);
            int o = kept * 8;
            cut[o] = end;
            cut[o + 1] = position.x; cut[o + 2] = position.y; cut[o + 3] = position.z;
            cut[o + 4] = rotation.x; cut[o + 5] = rotation.y; cut[o + 6] = rotation.z; cut[o + 7] = rotation.w;
            return cut;
        }
    }
}
