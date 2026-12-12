using System;
using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace F22RealismMod
{
    [ItemId("deconfined.f22realism")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[F22RealismMod] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[F22RealismMod] " + message);
        }

        internal static void LogError(string message)
        {
            Debug.LogError("[F22RealismMod] " + message);
        }

        public void Awake()
        {
            Instance = this;
            Log("Awake - F-22A F119 supercruise, AN/ALR-94 ESM, AN/APG-77 SAR, 5th-gen all-aspect stealth/IR/LPI, Auto-GCAS, and 4x external wing hardpoints active.");

            try
            {
                ExternalHardpointsPatch.EnsureF22Upgraded();
            }
            catch (Exception ex)
            {
                LogError("Error during initialization: " + ex);
            }
        }

        public override void UnLoad()
        {
            Log("Unloading F22RealismMod.");
            AirGroundRadarPatch.Cleanup();
            MissileRealismPatch.Cleanup();
            AutoGcasRegistry.Cleanup();
            StealthRealismPatch.Cleanup();
            F22EnginePatch.Cleanup();
            ExternalHardpointsPatch.Cleanup();
        }
    }
}
