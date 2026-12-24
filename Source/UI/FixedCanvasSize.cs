using System.Collections.Generic;
using UnityEngine;

namespace TarkovVR.Source.UI
{
    // Holds a menu canvas we turned into a world-space panel at a fixed size. In screen space Tarkov sizes its root canvases from
    // the game window (UICanvasScalerController: scale = min(width / 1920, height / 1080)), and a canvas switched to world space
    // keeps whatever size it had then: anything but 1920x1080 draws the menu stretched and puts parts of it out of the pointer's
    // reach. Checked again every frame in case something resizes it later.
    internal class FixedCanvasSize : MonoBehaviour
    {
        // What Tarkov's UI is laid out for (UICanvasScalerController.REFERENCE_RESOLUTION_X / _Y)
        public static readonly Vector2 TarkovMenuSize = new Vector2(1920f, 1080f);

        private static readonly HashSet<string> loggedLabels = new HashSet<string>();

        private Canvas canvas;
        private RectTransform rectTransform;
        private Vector2 size;
        private string label;
        private bool loggedResize;

        // One of Tarkov's own menu canvases
        internal static void Keep(Canvas canvas, string label)
        {
            Keep(canvas, label, TarkovMenuSize);
        }

        // Another mod's canvas, which has its own scaler: whatever is beyond 16:9 trimmed off (no change on a 16:9 window)
        internal static void KeepSixteenByNine(Canvas canvas, string label)
        {
            if (canvas == null)
                return;
            Vector2 current = ((RectTransform)canvas.transform).sizeDelta;
            if (current.x <= 0f || current.y <= 0f)
                return;
            Keep(canvas, label, SixteenByNine(current));
        }

        internal static Vector2 SixteenByNine(Vector2 size)
        {
            if (size.x <= 0f || size.y <= 0f)
                return size;
            return size.x * 9f > size.y * 16f
                ? new Vector2(size.y * 16f / 9f, size.y)
                : new Vector2(size.x, size.x * 9f / 16f);
        }

        private static void Keep(Canvas canvas, string label, Vector2 size)
        {
            // A nested canvas is laid out inside its parent's rect. Checked on the hierarchy, not Canvas.isRootCanvas: the canvas may be inactive here.
            if (canvas == null || (canvas.transform.parent != null && canvas.transform.parent.GetComponentInParent<Canvas>(true) != null))
                return;
            if (!canvas.TryGetComponent(out FixedCanvasSize keeper))
                keeper = canvas.gameObject.AddComponent<FixedCanvasSize>();
            keeper.canvas = canvas;
            keeper.rectTransform = (RectTransform)canvas.transform;
            keeper.label = label;
            keeper.size = size;

            Vector2 cameIn = keeper.rectTransform.sizeDelta;
            bool firstTime = loggedLabels.Add(label);
            if (firstTime || cameIn != size)
                Plugin.MyLog.LogInfo($"[MenuSize] {label} came in at {cameIn.x:0}x{cameIn.y:0} (window {Screen.width}x{Screen.height}), held at {size.x:0}x{size.y:0}");
            keeper.rectTransform.sizeDelta = size;
        }

        // Before the canvases lay out and draw (Canvas.willRenderCanvases)
        private void LateUpdate()
        {
            if (canvas == null || canvas.renderMode != RenderMode.WorldSpace || rectTransform.sizeDelta == size)
                return;
            if (!loggedResize)
            {
                loggedResize = true;
                Plugin.MyLog.LogWarning($"[MenuSize] {label} was resized to {rectTransform.sizeDelta.x:0}x{rectTransform.sizeDelta.y:0} after it was placed "
                    + $"(window {Screen.width}x{Screen.height}); held at {size.x:0}x{size.y:0}");
            }
            rectTransform.sizeDelta = size;
        }
    }
}
