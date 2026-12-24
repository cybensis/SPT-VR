using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace TarkovVR.Source.Graphics
{
    // Alternate eyes: the scope's lens drawn fresh for the eye left out of a frame (AlternateEyes draws it over the picture it makes
    // for that eye). Tarkov draws the lens into the HDR picture right after the upscaler (SSAAPropagator) and its screen effects
    // (night vision, the tonemapper, sharpening ...) turn that into the finished picture, so a lens drawn into the finished picture
    // would have other colours. Instead the skipped eye's lens is drawn into a texture of its own beside the drawn eye's, and each
    // copy of the picture an effect makes is made again with the lens texture: same material, pass and settings.
    // An effect is never run a second time (some keep state from frame to frame).
    // SSAAPropagator hands the picture from effect to effect through a pair of HDR and a pair of finished-colour textures; each
    // ReleaseSourceDestination is the end of one effect.
    internal static class ScopeLensReplay
    {
        // A texture holding the drawn eye's picture, and the one holding the skipped eye's lens after the same effects
        private struct Twin
        {
            public Texture picture;
            public RenderTexture lens;
            public int effect;
        }

        private static readonly int NonJitteredProjectionId = Shader.PropertyToID("NonJitteredProj");
        private static readonly int CameraPositionId = Shader.PropertyToID("_WorldSpaceCameraPos");

        private static readonly List<Twin> twins = new List<Twin>();
        private static SSAAPropagator propagator;
        private static Texture currentPicture;       // what the next effect reads
        private static RenderTexture coverage;       // the lens as drawn: its alpha is 1 on the lens, 0 elsewhere
        private static int effect, frame = -1;
        private static bool active, replaying, broken;
        private static StringBuilder firstRun;       // the effects replayed the first time, for the log
        private static bool loggedFirstRun, loggedUnseen;

        internal static int Frames { get; private set; }
        internal static int Replayed { get; private set; }

        internal static void ClearCounts()
        {
            Frames = Replayed = 0;
        }

        // A texture to draw the skipped eye's lens into, cleared first (not cleared here); null = not now
        internal static RenderTexture Begin(SSAAPropagator source)
        {
            End();
            if (broken || source._resampledColorTargetHDR[0] == null)
                return null;
            propagator = source;
            frame = Time.frameCount;
            effect = 0;
            currentPicture = source._resampledColorTargetHDR[0];
            coverage = TakeLens(source._resampledColorTargetHDR[0]);
            twins.Add(new Twin { picture = currentPicture, lens = coverage, effect = -1 });
            active = true;
            firstRun = loggedFirstRun ? null : new StringBuilder();
            return coverage;
        }

        // The lens shader takes the projection from NonJitteredProj in the variant SSAAPropagator draws it with, the parts drawn into the
        // depth around it from Unity's own
        internal static void SetView(CommandBuffer commands, Matrix4x4 view, Matrix4x4 projection)
        {
            commands.SetViewProjectionMatrices(view, projection);
            commands.SetGlobalMatrix(NonJitteredProjectionId, GL.GetGPUProjectionMatrix(projection, true));
            commands.SetGlobalVector(CameraPositionId, view.inverse.GetColumn(3));
        }

        // Night vision is drawn in SSAAPropagator's own command buffer, from the first HDR texture into the second
        internal static void NightVision(CommandBuffer commands, SSAAPropagator source)
        {
            if (!active || source != propagator)
                return;
            RenderTexture picture = source._resampledColorTargetHDR[1];
            RenderTexture lens = TakeLens(picture);
            commands.Blit(coverage, lens, source._nightVisionMaterial);
            Set(picture, lens);
            NextEffect(picture);
            Note(source._nightVisionMaterial, -1);
        }

        // Graphics.Blit with a material, just done by the game: the material still has the settings it was done with
        internal static void AfterBlit(Texture source, RenderTexture destination, Material material, int pass)
        {
            if (!active || replaying || source == null || destination == null || material == null)
                return;
            try
            {
                int index = Find(source);
                if (index < 0)
                {
                    Overwritten(destination);
                    return;
                }
                if (destination.width != coverage.width || destination.height != coverage.height)   // a smaller copy for a blur
                    return;
                RenderTexture lens = TakeLens(destination);
                RenderTexture target = RenderTexture.active;
                replaying = true;
                try
                {
                    UnityEngine.Graphics.Blit(twins[index].lens, lens, material, pass);
                }
                finally
                {
                    replaying = false;
                    RenderTexture.active = target;
                }
                Set(destination, lens);
                Note(material, pass);
            }
            catch (Exception exception)
            {
                Stop(exception);
            }
        }

        // The picture copied as it is
        internal static void AfterCopy(Texture source, Texture destination)
        {
            if (!active || replaying || source == null || destination == null)
                return;
            int index = Find(source);
            if (index < 0)
                Overwritten(destination);
            else if (destination.width == coverage.width && destination.height == coverage.height)
                Set(destination, twins[index].lens);
        }

        // The end of an effect: the propagator's other texture is the picture now. One whose copy wasn't seen (made in a command buffer)
        // leaves the lens as it was
        internal static void AfterEffect(SSAAPropagator source)
        {
            if (!active || source != propagator)
                return;
            Texture picture = source._HDRSourceDestination
                ? source._resampledColorTargetHDR[source._currentDestinationHDR] : source._resampledColorTargetLDR[source._currentDestinationLDR];
            int index = Find(picture);
            if (index < 0 || twins[index].effect != effect)
            {
                int before = Find(currentPicture);
                // HDR left as it was in a finished-colour picture is far too bright: no fresh lens then
                if (before < 0 || (IsHdr(currentPicture) && !IsHdr(picture)))
                {
                    if (!loggedUnseen)
                    {
                        loggedUnseen = true;
                        Plugin.MyLog.LogWarning("[AltEye] the tonemapper's copy of the picture wasn't seen: the scope's lens in the skipped eye stays its last picture's");
                    }
                    End();
                    return;
                }
                Set(picture, twins[before].lens);
            }
            NextEffect(picture);
        }

        private static void NextEffect(Texture picture)
        {
            currentPicture = picture;
            for (int other = twins.Count - 1; other >= 0; other--)
            {
                if (twins[other].picture != picture)
                    Remove(other);
            }
            effect++;
        }

        // The lens after every effect, at the end of the drawn eye's render. coverage's alpha says where it is. Row 0 = the bottom
        internal static bool Finished(out RenderTexture lens, out RenderTexture lensCoverage)
        {
            int index = active && frame == Time.frameCount ? Find(currentPicture) : -1;
            lens = index >= 0 ? twins[index].lens : null;
            lensCoverage = coverage;
            if (index < 0)
                return false;
            Frames++;
            if (firstRun != null && !loggedFirstRun)
            {
                loggedFirstRun = true;
                Plugin.MyLog.LogInfo($"[AltEye] the scope's lens is drawn fresh in the skipped eye ({lens.width}x{lens.height}), through {effect} screen effects; copies made again: "
                    + (firstRun.Length > 0 ? firstRun.ToString() : "none"));
            }
            return true;
        }

        internal static void End()
        {
            active = false;
            for (int index = twins.Count - 1; index >= 0; index--)
                Remove(index);
            if (coverage != null)
                RenderTexture.ReleaseTemporary(coverage);
            coverage = null;
            currentPicture = null;
            propagator = null;
        }

        internal static void Stop(Exception exception)
        {
            broken = true;
            Plugin.MyLog.LogError("[AltEye] no more fresh scope lens in the skipped eye (its last picture's instead): " + exception);
            End();
        }

        private static bool IsHdr(Texture picture)
        {
            return picture == propagator._resampledColorTargetHDR[0] || picture == propagator._resampledColorTargetHDR[1];
        }

        private static int Find(Texture picture)
        {
            for (int index = 0; index < twins.Count; index++)
            {
                if (twins[index].picture == picture)
                    return index;
            }
            return -1;
        }

        // Something that isn't the picture was drawn into a texture that held it: an effect's own texture holds something else now. In
        // the propagator's it is drawn over the picture, which stays
        private static void Overwritten(Texture destination)
        {
            int index = Find(destination);
            if (index >= 0 && !IsHdr(destination) && destination != propagator._resampledColorTargetLDR[0] && destination != propagator._resampledColorTargetLDR[1])
                Remove(index);
        }

        private static void Set(Texture picture, RenderTexture lens)
        {
            int index = Find(picture);
            twins.Add(new Twin { picture = picture, lens = lens, effect = effect });
            if (index >= 0)
                Remove(index);
        }

        // Its lens texture goes back to Unity's pool with the last twin that shows it
        private static void Remove(int index)
        {
            RenderTexture lens = twins[index].lens;
            twins.RemoveAt(index);
            if (lens == coverage)
                return;
            for (int other = 0; other < twins.Count; other++)
            {
                if (twins[other].lens == lens)
                    return;
            }
            RenderTexture.ReleaseTemporary(lens);
        }

        // As the picture's texture (an effect samples both alike)
        private static RenderTexture TakeLens(RenderTexture picture)
        {
            RenderTextureDescriptor descriptor = picture.descriptor;
            descriptor.depthBufferBits = 0;
            descriptor.enableRandomWrite = false;
            RenderTexture lens = RenderTexture.GetTemporary(descriptor);
            lens.filterMode = picture.filterMode;
            lens.wrapMode = picture.wrapMode;
            return lens;
        }

        private static void Note(Material material, int pass)
        {
            Replayed++;
            firstRun?.Append(firstRun.Length > 0 ? ", " : "").Append(material.shader.name).Append(pass >= 0 ? $" pass {pass}" : "");
        }
    }
}
