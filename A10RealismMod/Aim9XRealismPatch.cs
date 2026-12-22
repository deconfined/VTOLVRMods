using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace A10RealismMod
{
    /// <summary>
    /// Upgrades the A-10C+'s dual DRA AIM-9X Block II launcher (a10_ext_aim9x_x2) directly on
    /// each equipped/loaded Missile instance without mutating vanilla AIM-9+ prefabs:
    /// - IIR imaging-grade flare rejection (ccm=6.0, tight 4.5 deg FOV, 180 deg HOBS gimbal, 10,000 sens)
    /// - 2D TVC maneuvering (50 deg maxAoA, 12.0 maxTorque at maxTorqueSpeed=300, steerMult=7.5,
    ///   0.10 s torqueDelay, 20/2.0 boost/cruise thrust)
    /// </summary>
    internal static class Aim9XRealismPatch
    {
        private static readonly HashSet<MissileLauncher> SubscribedLaunchers = new HashSet<MissileLauncher>();

        public static void Cleanup()
        {
            foreach (var launcher in SubscribedLaunchers)
            {
                if (launcher != null)
                    launcher.OnLoadMissile -= TuneAim9X;
            }
            SubscribedLaunchers.Clear();
        }

        private static string StripClone(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            int idx = name.IndexOf("(Clone)", StringComparison.Ordinal);
            return (idx >= 0) ? name.Substring(0, idx).Trim() : name.Trim();
        }

        internal static void OnEquipLauncher(HPEquipMissileLauncher hpml)
        {
            if (hpml == null || hpml.ml == null || hpml.gameObject == null)
                return;

            string baseName = StripClone(hpml.gameObject.name);
            if (!string.Equals(baseName, "a10_ext_aim9x_x2", StringComparison.OrdinalIgnoreCase))
                return;

            MissileLauncher ml = hpml.ml;
            SubscribedLaunchers.RemoveWhere(launcher => launcher == null);
            if (SubscribedLaunchers.Add(ml))
            {
                ml.OnLoadMissile += TuneAim9X;
            }

            if (ml.missiles != null)
            {
                for (int i = 0; i < ml.missiles.Length; i++)
                {
                    if (ml.missiles[i] != null)
                        TuneAim9X(ml.missiles[i]);
                }
            }
        }

        internal static void TuneAim9X(Missile m)
        {
            if (m == null) return;

            m.boostThrust = 20.0f;
            m.cruiseThrust = 2.0f;
            m.maxAoA = 50.0f;
            m.maxTorque = 12.0f;
            m.maxTorqueSpeed = 300.0f;
            m.steerMult = 7.5f;
            m.torqueDelay = 0.10f;
            m.torqueRampUpRate = 2.0f;
            m.proxyDetonateRange = 8.0f;
            m.explodeRadius = 18.0f;

            HeatSeeker hs = m.heatSeeker ?? m.GetComponentInChildren<HeatSeeker>(true);
            if (hs != null)
            {
                hs.allAspect = true;
                hs.ccm = 6.0f;
                hs.seekerFOV = 4.5f;
                hs.gimbalFOV = 180.0f;
                hs.sensitivity = 10000.0f;
                hs.seekerTrackRate = 30.0f;
            }
        }
    }

    [HarmonyPatch(typeof(HPEquipMissileLauncher), "OnEquip")]
    [HarmonyPriority(Priority.Last)]
    internal static class HPEquipMissileLauncher_OnEquip_A10Aim9X_Patch
    {
        private static void Postfix(HPEquipMissileLauncher __instance)
        {
            try
            {
                Aim9XRealismPatch.OnEquipLauncher(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error applying A-10C+ AIM-9X Block II tuning: " + ex.Message);
            }
        }
    }
}
