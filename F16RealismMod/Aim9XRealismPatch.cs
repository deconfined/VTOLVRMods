using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace F16RealismMod
{
    /// <summary>
    /// Upgrades the F-16C Block 70/72's AIM-9X Block II launchers (viper_aim9x, viper_aim9x_rail)
    /// directly on each equipped/loaded Missile instance so vanilla aircraft prefabs remain
    /// untouched and multiplayer resource paths stay 100% compatible:
    /// - IIR imaging-grade flare rejection (ccm=6.0, tight 4.5 deg FOV, 180 deg HOBS gimbal, 10,000 sens)
    /// - 2D TVC maneuvering (50 deg maxAoA, 12.0 maxTorque at maxTorqueSpeed=300, steerMult=7.5,
    ///   0.10 s torqueDelay, 20/2.0 boost/cruise thrust)
    /// - Enables JHMCS II VR head-track slaving (useVrHead = true) on viper_aim9x / viper_aim9x_rail
    /// - Cleanly restores all modified live missiles, heat seekers, and launcher flags on unload.
    /// </summary>
    internal static class Aim9XRealismPatch
    {
        private struct MissileBackup
        {
            internal float BoostThrust;
            internal float CruiseThrust;
            internal float MaxAoA;
            internal float MaxTorque;
            internal float MaxTorqueSpeed;
            internal float SteerMult;
            internal float TorqueDelay;
            internal float TorqueRampUpRate;
            internal float ProxyDetonateRange;
            internal float ExplodeRadius;
            internal HeatSeeker Seeker;
            internal bool AllAspect;
            internal float Ccm;
            internal float SeekerFov;
            internal float GimbalFov;
            internal float Sensitivity;
            internal float SeekerTrackRate;
        }

        private static readonly HashSet<MissileLauncher> SubscribedLaunchers = new HashSet<MissileLauncher>();
        private static readonly Dictionary<Missile, MissileBackup> Backups = new Dictionary<Missile, MissileBackup>();
        private static readonly Dictionary<HPEquipIRML, bool> OriginalUseVrHead = new Dictionary<HPEquipIRML, bool>();

        private static readonly HashSet<string> Aim9XEquipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "viper_aim9x",
            "viper_aim9x_rail"
        };

        public static void Cleanup()
        {
            foreach (var launcher in SubscribedLaunchers)
            {
                if (launcher != null)
                    launcher.OnLoadMissile -= TuneAim9X;
            }
            SubscribedLaunchers.Clear();

            foreach (var kv in Backups)
            {
                Missile m = kv.Key;
                if (m == null) continue;
                MissileBackup b = kv.Value;
                m.boostThrust = b.BoostThrust;
                m.cruiseThrust = b.CruiseThrust;
                m.maxAoA = b.MaxAoA;
                m.maxTorque = b.MaxTorque;
                m.maxTorqueSpeed = b.MaxTorqueSpeed;
                m.steerMult = b.SteerMult;
                m.torqueDelay = b.TorqueDelay;
                m.torqueRampUpRate = b.TorqueRampUpRate;
                m.proxyDetonateRange = b.ProxyDetonateRange;
                m.explodeRadius = b.ExplodeRadius;

                if (b.Seeker != null)
                {
                    b.Seeker.allAspect = b.AllAspect;
                    b.Seeker.ccm = b.Ccm;
                    b.Seeker.seekerFOV = b.SeekerFov;
                    b.Seeker.gimbalFOV = b.GimbalFov;
                    b.Seeker.sensitivity = b.Sensitivity;
                    b.Seeker.seekerTrackRate = b.SeekerTrackRate;
                }
            }
            Backups.Clear();

            foreach (var kv in OriginalUseVrHead)
            {
                if (kv.Key != null)
                    kv.Key.useVrHead = kv.Value;
            }
            OriginalUseVrHead.Clear();
        }

        internal static void OnEquipLauncher(HPEquipMissileLauncher hpml)
        {
            if (hpml == null || hpml.ml == null || hpml.gameObject == null)
                return;

            string baseName = F16VehicleUtil.StripClone(hpml.gameObject.name);
            if (!Aim9XEquipNames.Contains(baseName))
                return;

            HPEquipIRML irml = hpml as HPEquipIRML;
            if (irml != null && !irml.useVrHead)
            {
                if (!OriginalUseVrHead.ContainsKey(irml))
                    OriginalUseVrHead.Add(irml, irml.useVrHead);
                irml.useVrHead = true;
            }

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

            HeatSeeker hs = m.heatSeeker ?? m.GetComponentInChildren<HeatSeeker>(true);
            if (!Backups.ContainsKey(m))
            {
                Backups.Add(m, new MissileBackup
                {
                    BoostThrust = m.boostThrust,
                    CruiseThrust = m.cruiseThrust,
                    MaxAoA = m.maxAoA,
                    MaxTorque = m.maxTorque,
                    MaxTorqueSpeed = m.maxTorqueSpeed,
                    SteerMult = m.steerMult,
                    TorqueDelay = m.torqueDelay,
                    TorqueRampUpRate = m.torqueRampUpRate,
                    ProxyDetonateRange = m.proxyDetonateRange,
                    ExplodeRadius = m.explodeRadius,
                    Seeker = hs,
                    AllAspect = hs != null && hs.allAspect,
                    Ccm = hs != null ? hs.ccm : 0f,
                    SeekerFov = hs != null ? hs.seekerFOV : 0f,
                    GimbalFov = hs != null ? hs.gimbalFOV : 0f,
                    Sensitivity = hs != null ? hs.sensitivity : 0f,
                    SeekerTrackRate = hs != null ? hs.seekerTrackRate : 0f
                });
            }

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
    internal static class HPEquipMissileLauncher_OnEquip_F16Aim9X_Patch
    {
        private static void Postfix(HPEquipMissileLauncher __instance)
        {
            try
            {
                Aim9XRealismPatch.OnEquipLauncher(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error applying F-16C AIM-9X Block II tuning: " + ex.Message);
            }
        }
    }
}
