using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace AH94StabilityMod
{
    [ItemId("deconfined.ah94stability")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[AH94StabilityMod] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[AH94StabilityMod] " + message);
        }

        internal static void LogError(string message)
        {
            Debug.LogError("[AH94StabilityMod] " + message);
        }

        public void Awake()
        {
            Instance = this;
            AH94StabilityPatch.Cleanup();
            AH94StabilityPatch.AttachToExistingAH94s();
            Log("Awake - AH-94 FMC stability & center-stick ergonomics active (FMC: ACAH/SAS/RAW on OPT->L1, Center Stick throw on OPT->R1).");
        }

        public override void UnLoad()
        {
            if (!ReferenceEquals(Instance, this))
                return;

            Instance = null;
            AH94StabilityPatch.Cleanup();
            Log("Unloading AH94StabilityMod - restored stock AH-94 FlightAssist, center stick, and MFD controls.");
        }
    }
}
