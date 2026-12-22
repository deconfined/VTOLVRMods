using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace IRGuidanceRealism
{
    [ItemId("deconfined.irguidancerealism")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[IRGuidanceRealism] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[IRGuidanceRealism] " + message);
        }

        public void Awake()
        {
            Instance = this;
            IRGuidanceRealismLogic.Cleanup();
            Log("Awake - Tiered solar IR, water sun-glint, aspect/Mach heating, weather IR extinction, kinematic flare IRCCM, and look-down clutter active.");
        }

        public override void UnLoad()
        {
            if (!ReferenceEquals(Instance, this))
                return;

            Instance = null;
            IRGuidanceRealismLogic.Cleanup();
            Log("Unloading IRGuidanceRealism.");
        }
    }
}
