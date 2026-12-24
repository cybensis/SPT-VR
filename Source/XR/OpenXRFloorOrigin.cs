using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;

namespace TarkovVR.Source.XR
{
    // On SteamVR the floor origin requested at startup reports success but the seated space stays in use (head height
    // came out around -0.5 m). Asking again once the session has focus and the headset is tracked fixes it. Asked while the
    // session was only READY (no head pose yet) it also reports success and the seated space stays.
    public class OpenXRFloorOrigin : MonoBehaviour
    {
        // Seconds the session may sit VISIBLE with a tracked head without ever getting focus before the floor is asked for anyway
        public static float unfocusedFallbackSeconds = 30f;

        private bool floorRequested = false;
        private float nextCheckTime = 0f;
        private float logHeadHeightTime = -1f;
        private float visibleSince = -1f;

        private void Update()
        {
            // Destroys the spaces Unity released, once no queued frame can still refer to them
            OpenXRLateSpaceDestroy.DestroyDue();

            if (logHeadHeightTime > 0f && Time.unscaledTime >= logHeadHeightTime)
            {
                logHeadHeightTime = -1f;
                Plugin.MyLog.LogInfo($"[OpenXR] Head height after the floor request: {GetHeadHeight():0.00} m");
            }

            if (floorRequested || Time.unscaledTime < nextCheckTime)
                return;
            nextCheckTime = Time.unscaledTime + 1f;

            if (!IsDisplayRunning() || !HeadTracked())
                return;

            int sessionState = OpenXRSessionState.Current;
            bool focused = sessionState == OpenXRSessionState.XR_SESSION_STATE_FOCUSED;
            if (!focused)
            {
                if (sessionState != OpenXRSessionState.XR_SESSION_STATE_VISIBLE)
                {
                    visibleSince = -1f;
                    return;
                }
                if (visibleSince < 0f)
                    visibleSince = Time.unscaledTime;
                if (Time.unscaledTime - visibleSince < unfocusedFallbackSeconds)
                    return;
            }

            List<XRInputSubsystem> inputSubsystems = new List<XRInputSubsystem>();
            SubsystemManager.GetInstances(inputSubsystems);
            foreach (XRInputSubsystem inputSubsystem in inputSubsystems)
            {
                if (!inputSubsystem.running)
                    continue;

                float headHeightBefore = GetHeadHeight();
                // Switching to Device first makes the runtime rebuild the space instead of treating Floor as unchanged
                inputSubsystem.TrySetTrackingOriginMode(TrackingOriginModeFlags.Device);
                bool floorSet = inputSubsystem.TrySetTrackingOriginMode(TrackingOriginModeFlags.Floor);
                Plugin.MyLog.LogInfo($"[OpenXR] Floor origin requested again: success {floorSet}, mode {inputSubsystem.GetTrackingOriginMode()}, "
                    + $"head height before {headHeightBefore:0.00} m, " + (focused ? "session focused" : $"session unfocused for {unfocusedFallbackSeconds:0} s"));
            }
            floorRequested = true;
            logHeadHeightTime = Time.unscaledTime + 1f;

            // Already in the hideout or a raid: the starting height was taken in the old space, so it's taken again
            // (the same as the automatic one on loading in)
            if (VRGlobals.vrPlayer != null && VRGlobals.vrPlayer.initPos.y != 0f)
            {
                VRGlobals.vrPlayer.initPos = Vector3.zero;
                Plugin.MyLog.LogInfo("[OpenXR] The floor came in after loading in: starting height taken again");
            }
        }

        private static bool IsDisplayRunning()
        {
            List<XRDisplaySubsystem> displaySubsystems = new List<XRDisplaySubsystem>();
            SubsystemManager.GetInstances(displaySubsystems);
            foreach (XRDisplaySubsystem displaySubsystem in displaySubsystems)
            {
                if (displaySubsystem.running)
                    return true;
            }
            return false;
        }

        // The headset has a pose: a position of exactly zero is what an untracked head reads
        private static bool HeadTracked()
        {
            InputDevice headset = InputDevices.GetDeviceAtXRNode(XRNode.CenterEye);
            if (!headset.isValid)
                return false;
            if (headset.TryGetFeatureValue(CommonUsages.isTracked, out bool tracked) && !tracked)
                return false;
            return headset.TryGetFeatureValue(CommonUsages.centerEyePosition, out Vector3 headPosition) && headPosition != Vector3.zero;
        }

        private static float GetHeadHeight()
        {
            InputDevice headset = InputDevices.GetDeviceAtXRNode(XRNode.CenterEye);
            if (headset.TryGetFeatureValue(CommonUsages.centerEyePosition, out Vector3 headPosition))
                return headPosition.y;
            return float.NaN;
        }
    }
}
