using System;
using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;

namespace A10RealismMod
{
    [ItemId("deconfined.a10realism")]
    public class Main : VtolMod
    {
        public static Main Instance { get; private set; }

        internal static void Log(string message)
        {
            Debug.Log("[A10RealismMod] " + message);
        }

        internal static void LogWarn(string message)
        {
            Debug.LogWarning("[A10RealismMod] " + message);
        }

        internal static void LogError(string message)
        {
            Debug.LogError("[A10RealismMod] " + message);
        }

        public void Awake()
        {
            Instance = this;
            Log("Awake - A-10C+ realism upgrade (TF34-100+ propulsion & high-bypass curve, GBU-38 x2/x3, HP11 GPS, APKWS/Hydra x19, AIM-9X x2, Sniper XR, heavy/belly limits) active.");

            try
            {
                A10LoadoutPatch.EnsureA10Upgraded();
            }
            catch (Exception ex)
            {
                LogError("Error during initialization: " + ex);
            }
        }

        public override void UnLoad()
        {
            Log("Unloading A10RealismMod.");
            Aim9XRealismPatch.Cleanup();
            A10EnginePatch.Cleanup();
            A10LoadoutPatch.Cleanup();
        }
    }
}
