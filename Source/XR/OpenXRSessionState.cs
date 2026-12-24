using UnityEngine.XR.OpenXR.Features;

namespace TarkovVR.Source.XR
{
    // The OpenXR session's state (XrSessionState), for code that has to wait until the game runs in the headset with focus
    public class OpenXRSessionState : OpenXRFeature
    {
        public const int XR_SESSION_STATE_VISIBLE = 4;
        public const int XR_SESSION_STATE_FOCUSED = 5;

        public static int Current { get; private set; }

        protected override void OnSessionStateChange(int oldState, int newState)
        {
            Current = newState;
        }
    }
}
