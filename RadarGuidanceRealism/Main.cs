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
            ModernBvrDatalink.Cleanup();
            Log("Awake - Pulse-Doppler clutter, no-IFF active seekers, chaff rejection, HOJ handoff (120C/D, 260A, 424) and modern BVR datalink/loft active.");
        }

        public override void UnLoad()
        {
            if (!ReferenceEquals(Instance, this))
                return;

            Instance = null;
            ModernBvrDatalink.Cleanup();
            RadarGuidanceState.Cleanup();
            Log("Unloading RadarGuidanceRealism.");
        }
    }
}
