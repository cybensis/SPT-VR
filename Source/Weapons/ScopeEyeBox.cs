using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using EFT.CameraControl;
using EFT.InventoryLogic;
using UnityEngine;
using TarkovVR.Source.Dev;
using TarkovVR.Source.Player.VRManager;

namespace TarkovVR.Source.Weapons
{
    // The scope shadow, made to behave like a real scope's exit pupil. Tarkov's lens shader (CW FX/OpticSight) draws it as geometry
    // in the lens's own frame (+y = toward the eye): pass 3 lifts the lens mesh's inner disc (the white vertices, 0.647 of the rim
    // radius) by _Shifts.y toward the eye and scales it by _Scales.y (x0.99), and darkens the funnel from that disc's edge to the
    // lens rim. Seen from each eye, that clear disc is an exit pupil of radius 0.99 * _Scales.y * inner radius at eye relief _Shifts.y.
    // Tarkov sets both per scope by hand: the disc floats 2-3 cm in front of the scope's own eye point (OpticSight.DistanceToCamera,
    // where the flatscreen camera sits), so the eye point lands where the room runs out, and the size never follows the zoom.
    // A real scope's eye point is its exit-pupil plane, where the sideways room is the pupil's radius. The disc stays at Tarkov's
    // spot (the shadow's soft edge is the mask's fade on the funnel just outside the disc, and it only reads as soft from a few cm
    // behind it: a disc at the eye's own plane draws a hard black edge) and is enlarged so the clear cone (lens rim -> disc edge)
    // passes the eye point with that room. Sized objective / magnification. Only _Scales.y of the lens's instance material is
    // written; the image (.x) and the disc's position are Tarkov's.
    internal static class ScopeEyeBox
    {
        [Tunable("Visuals", TunableKind.Switch, "Scopes: at the scope's natural eye distance you get the exit pupil's room before the scope shadow comes in, "
            + "like a real scope at its eye relief. Off: Tarkov's, where the shadow starts at the slightest move there.")]
        public static bool pupilAtEyePoint = true;
        [Tunable("Visuals", TunableKind.Switch, "Scopes: the exit pupil's size follows the zoom like a real scope's (objective / magnification): forgiving at "
            + "low zoom, tight at high zoom. Off: Tarkov's fixed size for every zoom.")]
        public static bool pupilFollowsZoom = true;
        [Tunable("Visuals", TunableKind.Tune, "The largest exit pupil a variable-zoom scope gets at its lowest zoom (real low-power scopes are limited inside, "
            + "not by the front lens).", Unit = "mm")]
        public static float maxExitPupil = 11f;
        [Tunable("Visuals", TunableKind.Log, "A line whenever the held scope or its zoom changes: the exit pupil and the room around the eye point, Tarkov's vs ours.")]
        public static bool debugLog = false;

        // The inner disc's radius as a share of the lens rim's on Tarkov's lens meshes (0.625 on four of them: 3% too big there).
        // The meshes aren't CPU-readable, but their bounds give the rim.
        private const float INNER_DISC_SHARE = 0.647f;
        private const float SHADER_DISC_SCALE = 0.99f;
        private static readonly int SHIFTS = Shader.PropertyToID("_Shifts");
        private static readonly int SCALES = Shader.PropertyToID("_Scales");

        // Front lens diameter (mm) for scopes whose prefab name doesn't end in it ("..._3-24x42")
        private static readonly Dictionary<string, float> objectiveByPrefab = new Dictionary<string, float>
        {
            { "scope_all_valday_ps320", 24f },
            { "scope_all_elcan_specter_dr_1-4", 32f },
            { "scope_all_elcan_specter_dr_1-4_fde", 32f },
            { "scope_all_elcan_specter_os4x", 32f },
            { "scope_all_leupold_mark4_hamr", 24f },
            { "scope_all_ncstar_advance_dual_optic_3_9x_42", 42f },
            { "scope_base_primary_arms_compact_prism_scope_2,5x", 32f },
        };
        private static readonly Regex objectiveInName = new Regex(@"x(\d{2})(?!\d)");

        private sealed class Lens
        {
            public Material material;
            public Vector4 tarkovShifts;
            public Vector4 tarkovScales;
            public float rimRadius;       // lens-local units
            public string lastLogged;
        }
        private static readonly Dictionary<OpticSight, Lens> lenses = new Dictionary<OpticSight, Lens>();
        private static readonly Dictionary<string, float> objectiveCache = new Dictionary<string, float>();

        // Every frame the scope's camera runs (OpticComponentUpdater.LateUpdate), for the sight it shows
        internal static void Apply(OpticSight sight)
        {
            if (sight == null || sight.LensRenderer == null)
                return;
            Lens lens = LensOf(sight);
            if (lens == null)
                return;

            float tarkovEyeRelief = lens.tarkovShifts.y;
            float innerRadius = INNER_DISC_SHARE * lens.rimRadius;
            float tarkovPupilRadius = SHADER_DISC_SCALE * lens.tarkovScales.y * innerRadius;

            // The shader works in the lens's local units, its y axis rescaled to the x axis's length (abs: the left-handed mirror)
            float metresPerUnit = Mathf.Max(Mathf.Abs(sight.LensRenderer.transform.lossyScale.x), 0.0001f);
            float pupilRadius = tarkovPupilRadius;
            float zoom = 0f, objective = 0f;
            if (pupilFollowsZoom && TryZoomedPupil(sight, out zoom, out objective, out float exitPupilMillimetres))
                pupilRadius = exitPupilMillimetres * 0.0005f / metresPerUnit;

            // The disc at Tarkov's spot whose cone gives pupilRadius of room at the eye point: rim - (rim - pupil) * relief / eyePoint
            float discRadius = pupilRadius;
            float eyePoint = sight.DistanceToCamera;
            if (pupilAtEyePoint && eyePoint > tarkovEyeRelief + 0.005f && eyePoint < 0.3f)
                discRadius = lens.rimRadius - (lens.rimRadius - pupilRadius) * tarkovEyeRelief / eyePoint;
            discRadius = Mathf.Clamp(discRadius, 0.0005f / metresPerUnit, 2f * lens.rimRadius);

            Vector4 scales = lens.tarkovScales;
            scales.y = innerRadius > 0f ? discRadius / (SHADER_DISC_SCALE * innerRadius) : lens.tarkovScales.y;
            lens.material.SetVector(SCALES, scales);

            if (debugLog)
                LogChange(sight, lens, zoom, objective, tarkovEyeRelief, tarkovPupilRadius, pupilRadius, discRadius, metresPerUnit);
        }

        private static Lens LensOf(OpticSight sight)
        {
            if (lenses.TryGetValue(sight, out Lens lens) && lens.material != null)
                return lens;
            // The instance material SSAAPropagator draws (SetLensRenderer takes renderer.material), never the shared asset
            Material material = sight.LensRenderer.material;
            if (material == null || !material.HasProperty(SHIFTS) || !material.HasProperty(SCALES))
                return null;
            MeshFilter meshFilter = sight.LensRenderer.GetComponent<MeshFilter>();
            if (meshFilter == null || meshFilter.sharedMesh == null)
                return null;
            Vector3 extents = meshFilter.sharedMesh.bounds.extents;
            if (lenses.Count > 64)
                PruneDead();
            lens = new Lens
            {
                material = material,
                tarkovShifts = material.GetVector(SHIFTS),
                tarkovScales = material.GetVector(SCALES),
                rimRadius = Mathf.Max(extents.x, extents.z),
            };
            lenses[sight] = lens;
            return lens;
        }

        // Objective / magnification, for an optical scope whose front lens is known. Variable scopes are capped at maxExitPupil.
        private static bool TryZoomedPupil(OpticSight sight, out float zoom, out float objective, out float exitPupilMillimetres)
        {
            zoom = 0f;
            objective = 0f;
            exitPupilMillimetres = 0f;
            SightComponent aimed = VRGlobals.player != null && VRGlobals.player.ProceduralWeaponAnimation != null
                ? VRGlobals.player.ProceduralWeaponAnimation.CurrentAimingMod : null;
            Item item = aimed?.Item;
            if (item == null)
                return false;
            // A thermal or night vision scope shows a screen: its zoom is digital
            if (item.GetItemComponent<ThermalVisionComponent>() != null || item.GetItemComponent<NightVisionComponent>() != null)
                return false;
            objective = ObjectiveOf(item.Template?.Prefab?.path);
            if (objective <= 0f)
                return false;
            zoom = AimSteady.Magnification();
            exitPupilMillimetres = objective / Mathf.Max(zoom, 1f);
            if (aimed.GetMaxOpticZoom() > aimed.GetMinOpticZoom() + 0.01f)
                exitPupilMillimetres = Mathf.Min(exitPupilMillimetres, maxExitPupil);
            exitPupilMillimetres = Mathf.Clamp(exitPupilMillimetres, 0.5f, 40f);
            return true;
        }

        private static float ObjectiveOf(string prefabPath)
        {
            if (string.IsNullOrEmpty(prefabPath))
                return 0f;
            if (objectiveCache.TryGetValue(prefabPath, out float objective))
                return objective;
            string name = Path.GetFileNameWithoutExtension(prefabPath).ToLowerInvariant();
            if (!objectiveByPrefab.TryGetValue(name, out objective))
            {
                MatchCollection matches = objectiveInName.Matches(name);
                objective = matches.Count > 0 ? float.Parse(matches[matches.Count - 1].Groups[1].Value) : 0f;
            }
            objectiveCache[prefabPath] = objective;
            return objective;
        }

        private static void PruneDead()
        {
            var dead = new List<OpticSight>();
            foreach (KeyValuePair<OpticSight, Lens> entry in lenses)
                if (entry.Key == null || entry.Value.material == null)
                    dead.Add(entry.Key);
            foreach (OpticSight sight in dead)
                lenses.Remove(sight);
        }

        // Sideways room at the eye point with the whole lens clear: rim - (rim - disc) * eyePoint / relief
        private static void LogChange(OpticSight sight, Lens lens, float zoom, float objective, float tarkovEyeRelief, float tarkovDiscRadius,
            float pupilRadius, float discRadius, float metresPerUnit)
        {
            string key = $"{sight.GetInstanceID()}:{zoom:0.0}:{pupilAtEyePoint}:{pupilFollowsZoom}";
            if (key == lens.lastLogged)
                return;
            lens.lastLogged = key;
            float eyePoint = sight.DistanceToCamera;
            float relief = Mathf.Max(tarkovEyeRelief, 0.001f);
            float tarkovRoom = lens.rimRadius - (lens.rimRadius - tarkovDiscRadius) * eyePoint / relief;
            float room = lens.rimRadius - (lens.rimRadius - discRadius) * eyePoint / relief;
            float millimetres = 1000f * metresPerUnit;
            Plugin.MyLog.LogInfo($"[ScopeEyeBox] {sight.transform.root.name} / {sight.name}: zoom {zoom:0.0}, objective {(objective > 0f ? objective.ToString("0") + " mm" : "unknown")}, "
                + $"exit pupil {pupilRadius * 2f * millimetres:0.0} mm, disc {tarkovDiscRadius * 2f * millimetres:0.0} -> {discRadius * 2f * millimetres:0.0} mm at {tarkovEyeRelief * millimetres / 10f:0.0} cm "
                + $"(eye point {eyePoint * millimetres / 10f:0.0} cm), room at the eye point {tarkovRoom * millimetres:0.0} -> {room * millimetres:0.0} mm, lens rim {lens.rimRadius * millimetres:0.0} mm");
        }
    }
}
