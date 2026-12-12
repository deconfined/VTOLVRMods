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
            Log("Awake - F-16C Block 50+ realism loadout expansion (AIM-120D, GBU-38 x1, GBU-53 x4, CBU-97 x2) + Auto-GCAS active.");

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
            AutoGcasRegistry.Cleanup();
            F16LoadoutPatch.Cleanup();
        }
    }
}
