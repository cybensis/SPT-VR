using HarmonyLib;
using TarkovVR.Source.Graphics;
using UnityEngine;

namespace TarkovVR.Patches.Visuals
{
    // Shows ScopeLensReplay each copy of the picture Tarkov's screen effects make, and where each effect ends. They return at once
    // unless a lens is being carried along: only between SSAAPropagator's and the headset camera's last step, alternating, with a scope up
    [HarmonyPatch]
    internal class ScopeLensReplayPatches
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Graphics), nameof(Graphics.Blit), typeof(Texture), typeof(RenderTexture), typeof(Material), typeof(int))]
        private static void AfterMaterialBlit(Texture source, RenderTexture dest, Material mat, int pass)
        {
            ScopeLensReplay.AfterBlit(source, dest, mat, pass);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Graphics), nameof(Graphics.Blit), typeof(Texture), typeof(RenderTexture))]
        private static void AfterPlainBlit(Texture source, RenderTexture dest)
        {
            ScopeLensReplay.AfterCopy(source, dest);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Graphics), nameof(Graphics.CopyTexture), typeof(Texture), typeof(Texture))]
        private static void AfterCopyTexture(Texture src, Texture dst)
        {
            ScopeLensReplay.AfterCopy(src, dst);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(SSAAPropagator), nameof(SSAAPropagator.ReleaseSourceDestination))]
        private static void AfterEffect(SSAAPropagator __instance)
        {
            ScopeLensReplay.AfterEffect(__instance);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(SSAAPropagator), nameof(SSAAPropagator.ReleaseSourceDestinationHDRToLDR))]
        private static void AfterTonemapper(SSAAPropagator __instance)
        {
            ScopeLensReplay.AfterEffect(__instance);
        }
    }
}
