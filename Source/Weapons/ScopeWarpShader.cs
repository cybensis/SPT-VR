using System;
using System.IO;
using UnityEngine;

namespace TarkovVR.Source.Weapons
{
    // The scope warp shader (Hidden/ScopeSix/Warp, the Unity project's Assets/ScopeSix/ScopeSixWarp.shader), bundle sptvr/Assets/scopewarp
    // (built by BuildSptvrScopeWarpBundle). Missing = Scope Updates stays at every frame.
    internal static class ScopeWarpShader
    {
        public const int PASS_DEPTH = 0;
        public const int PASS_WARP = 1;
        public const int PASS_MOTION = 2;
        public const int PASS_CHECK = 3;
        public const int PASS_TAA_VECTORS = 4;
        private const int PASS_COUNT = 5;

        private static Material material;
        private static bool tried;

        public static Material Material
        {
            get
            {
                if (!tried)
                {
                    tried = true;
                    material = Load();
                }
                return material;
            }
        }

        private static Material Load()
        {
            try
            {
                string path = Path.Combine(BepInEx.Paths.PluginPath, "sptvr", "Assets", "scopewarp");
                if (!File.Exists(path))
                {
                    Plugin.MyLog.LogWarning("[Scope] sptvr/Assets/scopewarp is missing - Scope Updates stays at every frame");
                    return null;
                }
                AssetBundle bundle = AssetBundle.LoadFromFile(path);
                Shader shader = bundle != null ? bundle.LoadAsset<Shader>("ScopeSixWarp") : null;
                bundle?.Unload(false);
                if (shader == null || !shader.isSupported)
                {
                    Plugin.MyLog.LogWarning("[Scope] the scopewarp bundle has no usable shader - Scope Updates stays at every frame");
                    return null;
                }
                var loaded = new Material(shader) { name = "Scope Warp", hideFlags = HideFlags.DontSave };
                if (loaded.passCount < PASS_COUNT)
                {
                    Plugin.MyLog.LogWarning($"[Scope] the scopewarp shader has {loaded.passCount} passes, not {PASS_COUNT} - Scope Updates stays at every frame");
                    UnityEngine.Object.Destroy(loaded);
                    return null;
                }
                return loaded;
            }
            catch (Exception exception)
            {
                Plugin.MyLog.LogWarning("[Scope] the scopewarp bundle failed to load: " + exception.Message);
                return null;
            }
        }
    }
}
