using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace F22RealismMod
{
    /// <summary>
    /// Upgrades the F-22A's AIM-9X Block II tracking, countermeasure resistance, and 2D TVC
    /// maneuvering performance directly on each equipped/loaded Missile instance (zero mutation
    /// of shared vanilla prefabs, 100% MP resource-path compatible, immune to load order):
    ///
    /// AIM-9X Block II (f22_aim9x, f22_ext_aim9x_x1, f22_ext_aim9x_x2):
    /// - Replaces mid-tier AIM-9+ seeker stats (ccm=1.5, 8 deg FOV) with IIR imaging-grade
    ///   countermeasure rejection (ccm=6.0, tight 4.5 deg FOV, 180 deg HOBS gimbal, 10,000 sens).
    /// - Upgrades maneuvering to 2D TVC Block II spec (50 deg maxAoA, 12.0 maxTorque at
    ///   maxTorqueSpeed=300, steerMult=7.5, 0.10 s torqueDelay, 20/2.0 boost/cruise thrust).
    ///
    /// Note: AIM-260A JATM dual-pulse motor, AESA seeker, calibrated DLZ, and wingless 3D model
    /// are maintained solely in the standalone AIM260JATM mod (which upgrades F-22A's native and
    /// external AIM-260 racks in-place without duplicating code).
    /// </summary>
    internal static class MissileRealismPatch
    {
        private static readonly HashSet<MissileLauncher> SubscribedAim9XLaunchers = new HashSet<MissileLauncher>();

        private static readonly HashSet<string> Aim9XEquipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "f22_aim9x",
            "f22_ext_aim9x_x1",
            "f22_ext_aim9x_x2"
        };

        public static void Cleanup()
        {
            foreach (var launcher in SubscribedAim9XLaunchers)
            {
                if (launcher != null)
                    launcher.OnLoadMissile -= TuneAim9X;
            }
            SubscribedAim9XLaunchers.Clear();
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
            if (!Aim9XEquipNames.Contains(baseName))
                return;

            MissileLauncher ml = hpml.ml;
            SubscribedAim9XLaunchers.RemoveWhere(launcher => launcher == null);

            if (SubscribedAim9XLaunchers.Add(ml))
            {
                ml.OnLoadMissile += TuneAim9X;
            }

            if (ml.missiles == null) return;
            for (int i = 0; i < ml.missiles.Length; i++)
            {
                if (ml.missiles[i] != null)
                    TuneAim9X(ml.missiles[i]);
            }
        }

        internal static void TuneAim9X(Missile m)
        {
            if (m == null) return;

            // AIM-9X Block II 2D TVC kinematics & off-rail HOBS maneuvering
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

            // AIM-9X Block II 128x128 IIR focal-plane seeker (strong IRCCM flare rejection + HOBS)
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
    internal static class HPEquipMissileLauncher_OnEquip_F22MissileRealism_Patch
    {
        private static void Postfix(HPEquipMissileLauncher __instance)
        {
            try
            {
                MissileRealismPatch.OnEquipLauncher(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error applying F-22A AIM-9X realism tuning: " + ex.Message);
            }
        }
    }
}
