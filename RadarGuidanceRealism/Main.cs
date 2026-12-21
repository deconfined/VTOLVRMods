using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace RadarGuidanceRealism
{
    [ItemId("deconfined.radarguidancerealism")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[RadarGuidanceRealism] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[RadarGuidanceRealism] " + message);
        }

        public void Awake()
        {
            Instance = this;
            RadarGuidanceState.Cleanup();
            Log("Awake - Pulse-Doppler MLC/MDV clutter gate active for A/A radars, TSD datalink AAMs, and active/maddog radar seekers.");
        }

        public override void UnLoad()
        {
            if (!ReferenceEquals(Instance, this))
                return;

            Instance = null;
            RadarGuidanceState.Cleanup();
            Log("Unloading RadarGuidanceRealism.");
        }
    }
}
