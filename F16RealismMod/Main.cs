using System;
using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace F16RealismMod
{
    [ItemId("deconfined.f16realism")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[F16RealismMod] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[F16RealismMod] " + message);
        }

        internal static void LogError(string message)
        {
            Debug.LogError("[F16RealismMod] " + message);
        }

        public void Awake()
        {
            Instance = this;
            Log("Awake - F-16C/D Block 70/72 (F-16V) realism upgrade active (AN/APG-83 SABR AESA + GPU SAR/LPI, internal AN/ALQ-254(V)1 Viper Shield EW, fused CPD HSD/TSD, Legion Pod IRST21, F110/F100 propulsion & 450-gal CFTs, Block 70/72 weapons, Auto-GCAS/ACAS/Deep-Stall).");

            try
            {
                F16LoadoutPatch.EnsureF16Upgraded();
            }
            catch (Exception ex)
            {
                LogError("Error during initialization: " + ex);
            }
        }

        public override void UnLoad()
        {
            Log("Unloading F16RealismMod.");
            Aim9XRealismPatch.Cleanup();
            F16WeaponGuidancePatch.Cleanup();
            AutoGcasRegistry.Cleanup();
            ViperCpdSmsPatch.Cleanup();
            ViperHsdTsdPatch.Cleanup();

            F16IrstSystem.Cleanup();
            ViperShieldEwPatch.Cleanup();
            AnApg83RadarPatch.Cleanup();
            F16LoadoutPatch.Cleanup();
        }
    }
}
