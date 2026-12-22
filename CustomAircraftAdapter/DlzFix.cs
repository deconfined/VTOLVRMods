using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace CustomAircraftAdapter
{
    /// <summary>
    /// Keep shared assets read-only; repair launcher references on supported instances.
    /// </summary>
    internal static class DlzFix
    {
        private static readonly string[] VanillaVehicleNames = new string[]
        {
            "F-45A",
            "F/A-26B",
            "EF-24G",
            "T-55",
            "AV-42C",
            "AH-94"
        };

        private static readonly string[] KnownVanillaMissilePaths = new string[]
        {
            "Weapons/Missiles/AIM-120D",
            "Weapons/Missiles/AIM-120",
            "Weapons/Missiles/AIM-9+",
            "Weapons/Missiles/AIM-9",
            "Weapons/Missiles/AIM-9E",
            "Weapons/Missiles/AIRS-T",
            "Weapons/Missiles/AIM-54",
            "Weapons/Missiles/AIM-7",
            "Weapons/Missiles/AGM-89",
            "Weapons/Missiles/HARM",
            "Weapons/Missiles/HARM-SD"
        };

        private struct VelocityFallback
        {
            public MissileDLZData ReferenceDlz;
            public float SpeedMultiplier;
            public string Label;
        }

        private delegate float GetAverageVelDelegate(MissileDLZData instance, float initialSpeed, float altitude, float range);

        private static readonly GetAverageVelDelegate InvokeGetAverageVel = CreateGetAverageVelDelegate();

        private static GetAverageVelDelegate CreateGetAverageVelDelegate()
        {
            var mi = AccessTools.Method(typeof(MissileDLZData), "GetAverageVel");
            if (mi == null) return null;
            return (GetAverageVelDelegate)Delegate.CreateDelegate(typeof(GetAverageVelDelegate), mi);
        }

        private static readonly Dictionary<string, MissileDLZData> VanillaDlzByPath =
            new Dictionary<string, MissileDLZData>(StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<int, VelocityFallback> FallbackByInstanceId =
            new Dictionary<int, VelocityFallback>();

        private static readonly HashSet<int> LoggedDlzIds = new HashSet<int>();
        private static bool vanillaCacheBuilt;

        public static void Initialize()
        {
            TryBuildVanillaCache();
        }

        public static void Cleanup()
        {
            VanillaDlzByPath.Clear();
            FallbackByInstanceId.Clear();
            LoggedDlzIds.Clear();
            vanillaCacheBuilt = false;
        }

        public static bool IsValidV113(MissileDLZData d)
        {
            if (d == null) return false;
            if (d.data == null || d.data.rows == null || d.data.rows.Length == 0) return false;
            if (d.avgSpeedAlts == null || d.avgSpeedAlts.Length < 3) return false;
            if (d.avgVelocityRangeScale <= 0.001f || d.avgVelocityScale <= 0.001f) return false;
            return true;
        }

        public static bool HasValidRangeTable(MissileDLZData d)
        {
            if (d == null) return false;
            if (d.data == null || d.data.rows == null || d.data.rows.Length == 0) return false;
            if (d.data.rows[0] == null || d.data.rows[0].values == null || d.data.rows[0].values.Length == 0) return false;
            if (d.speedScale <= 0.001f || d.altitudeScale <= 0.001f || d.rangeScale <= 0.001f) return false;
            return true;
        }

        public static void TryBuildVanillaCache()
        {
            if (vanillaCacheBuilt && VanillaDlzByPath.Count >= 3)
                return;

            // 1. Load directly from Unity Resources (never overwritten by VTNetworkManager overrides)
            for (int i = 0; i < KnownVanillaMissilePaths.Length; i++)
            {
                string path = KnownVanillaMissilePaths[i];
                if (VanillaDlzByPath.ContainsKey(path))
                    continue;

                try
                {
                    GameObject prefab = Resources.Load<GameObject>(path);
                    if (prefab == null) continue;
                    Missile m = prefab.GetComponent<Missile>();
                    if (m != null && IsValidV113(m.dlzData))
                    {
                        VanillaDlzByPath[path] = m.dlzData;
                    }
                }
                catch
                {
                }
            }

            // 2. Scan vanilla PlayerVehicle equip prefabs for any remaining v1.13 DLZ assets
            for (int v = 0; v < VanillaVehicleNames.Length; v++)
            {
                PlayerVehicle pv = LegacyAircraftFix.FindPlayerVehicleQuiet(VanillaVehicleNames[v]);
                if (pv == null || pv.allEquipPrefabs == null)
                    continue;

                for (int e = 0; e < pv.allEquipPrefabs.Count; e++)
                {
                    GameObject eqPrefab = pv.allEquipPrefabs[e];
                    if (eqPrefab == null) continue;

                    HPEquipMissileLauncher hpml = eqPrefab.GetComponent<HPEquipMissileLauncher>();
                    if (hpml == null || string.IsNullOrEmpty(hpml.missileResourcePath))
                        continue;

                    if (VanillaDlzByPath.ContainsKey(hpml.missileResourcePath))
                        continue;

                    MissileDLZData candidate = null;
                    if (hpml.dlz != null && IsValidV113(hpml.dlz.missileDlzData))
                        candidate = hpml.dlz.missileDlzData;

                    if (candidate == null && hpml.ml != null && hpml.ml.missilePrefab != null)
                    {
                        Missile pm = hpml.ml.missilePrefab.GetComponent<Missile>();
                        if (pm != null && IsValidV113(pm.dlzData))
                            candidate = pm.dlzData;
                    }

                    if (candidate != null)
                    {
                        VanillaDlzByPath[hpml.missileResourcePath] = candidate;
                    }
                }
            }

            if (VanillaDlzByPath.Count > 0)
            {
                if (!vanillaCacheBuilt)
                {
                    Main.Log("Cached " + VanillaDlzByPath.Count + " native v1.13 MissileDLZData profiles: " +
                             string.Join(", ", new List<string>(VanillaDlzByPath.Keys).ToArray()));
                }
                vanillaCacheBuilt = true;
            }
        }

        public static void TryRepairAllExternalVehicles()
        {
            TryBuildVanillaCache();

            try
            {
                List<PlayerVehicle> list = VTResources.GetPlayerVehicleList();
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    PlayerVehicle pv = list[i];
                    if (pv != null && LegacyAircraftFix.IsSupported(pv.vehicleName))
                    {
                        TryRepairPlayerVehicle(pv);
                    }
                }
            }
            catch
            {
            }
        }

        public static void TryRepairVehiclePrefabs(string vehicleName)
        {
            PlayerVehicle pv = LegacyAircraftFix.FindPlayerVehicleQuiet(vehicleName);
            if (pv != null)
            {
                TryRepairPlayerVehicle(pv);
            }
        }

        public static void TryRepairPlayerVehicle(PlayerVehicle pv)
        {
            if (pv == null || !LegacyAircraftFix.IsSupported(pv.vehicleName) || pv.allEquipPrefabs == null)
                return;

            TryBuildVanillaCache();

            // Retain legacy fallback metadata for custom assets without writing to the
            // source launcher or any of its shared component and ScriptableObject references.
            foreach (GameObject equip in pv.allEquipPrefabs)
            {
                if (equip == null) continue;
                var launcher = equip.GetComponent<HPEquipMissileLauncher>();
                if (launcher == null) continue;
                string path = launcher.missileResourcePath ?? string.Empty;
                if (VanillaDlzByPath.ContainsKey(path)) continue;

                MissileDLZData data = launcher.dlz != null ? launcher.dlz.missileDlzData : null;
                if (data != null && !IsValidV113(data))
                    RegisterVelocityFallback(data, path, pv.vehicleName + "/" + equip.name);

                if (launcher.ml == null || launcher.ml.missilePrefab == null) continue;
                Missile source = launcher.ml.missilePrefab.GetComponent<Missile>();
                if (source != null && source.dlzData != null && !IsValidV113(source.dlzData))
                    RegisterVelocityFallback(source.dlzData, path, pv.vehicleName + "/" + equip.name);
            }
        }

        public static void RepairLauncher(HPEquipMissileLauncher hpml, string contextName = null)
        {
            if (hpml == null || !hpml.gameObject.scene.IsValid()) return;
            VehicleMaster master = hpml.GetComponentInParent<VehicleMaster>();
            if (master == null && hpml.weaponManager != null)
                master = hpml.weaponManager.GetComponentInParent<VehicleMaster>();
            PlayerVehicle owner = master != null ? master.playerVehicle : null;
            if (owner == null || !LegacyAircraftFix.IsSupported(owner.vehicleName)) return;
            if (!LegacyAircraftFix.RepairInstanceResource(owner, hpml)) return;

            TryBuildVanillaCache();

            string path = hpml.missileResourcePath ?? string.Empty;
            string equipLabel = contextName ?? hpml.gameObject.name;

            MissileDLZData vanillaMatch = null;
            if (!string.IsNullOrEmpty(path))
            {
                VanillaDlzByPath.TryGetValue(path, out vanillaMatch);
            }

            // Repair DynamicLaunchZone on the equip
            if (hpml.dlz != null && hpml.dlz.transform.IsChildOf(hpml.transform) &&
                hpml.dlz.missileDlzData != null && !IsValidV113(hpml.dlz.missileDlzData))
            {
                LogLegacyDlzOnce(hpml.dlz.missileDlzData, equipLabel + " (dlz, " + path + ")");
                if (vanillaMatch != null)
                {
                    hpml.dlz.missileDlzData = vanillaMatch;
                    Main.Log("Upgraded legacy DLZ on " + equipLabel + " -> native v1.13 " + path);
                }
                else
                {
                    RegisterVelocityFallback(hpml.dlz.missileDlzData, path, equipLabel);
                }
            }

            // Only descendants of this live launcher belong to the current rack.
            if (hpml.ml != null && hpml.ml.missiles != null)
            {
                Missile[] missiles = hpml.ml.missiles;
                for (int i = 0; i < missiles.Length; i++)
                {
                    Missile m = missiles[i];
                    if (m == null || !m.transform.IsChildOf(hpml.transform) ||
                        m.dlzData == null || IsValidV113(m.dlzData))
                        continue;

                    LogLegacyDlzOnce(m.dlzData, equipLabel + " (missile[" + i + "], " + path + ")");
                    if (vanillaMatch != null)
                    {
                        m.dlzData = vanillaMatch;
                    }
                    else
                    {
                        RegisterVelocityFallback(m.dlzData, path, equipLabel);
                    }
                }
            }
        }

        private static void RegisterVelocityFallback(MissileDLZData legacyDlz, string missilePath, string label)
        {
            if (legacyDlz == null) return;
            int id = legacyDlz.GetInstanceID();
            if (FallbackByInstanceId.ContainsKey(id)) return;

            MissileDLZData refDlz = null;
            float mult = 1.0f;

            string upper = (missilePath + " " + label + " " + legacyDlz.name).ToUpperInvariant();
            if (upper.Contains("AIM-260") || upper.Contains("260"))
            {
                // AIM-260A JATM: fast long-range AAM -> base on AIM-120D v1.13 velocity profile scaled +15%
                if (VanillaDlzByPath.TryGetValue("Weapons/Missiles/AIM-120D", out refDlz) ||
                    VanillaDlzByPath.TryGetValue("Weapons/Missiles/AIM-120", out refDlz) ||
                    VanillaDlzByPath.TryGetValue("Weapons/Missiles/AIM-54", out refDlz))
                {
                    mult = 1.15f;
                }
            }
            else if (upper.Contains("AIM-7") || upper.Contains("SPARROW"))
            {
                if (!VanillaDlzByPath.TryGetValue("Weapons/Missiles/AIM-7", out refDlz))
                    VanillaDlzByPath.TryGetValue("Weapons/Missiles/AIM-120", out refDlz);
                mult = 1.0f;
            }
            else if (upper.Contains("AIM-9") || upper.Contains("AIRS") || upper.Contains("IR"))
            {
                VanillaDlzByPath.TryGetValue("Weapons/Missiles/AIM-9+", out refDlz);
                if (refDlz == null) VanillaDlzByPath.TryGetValue("Weapons/Missiles/AIM-9", out refDlz);
                mult = 1.0f;
            }
            else
            {
                VanillaDlzByPath.TryGetValue("Weapons/Missiles/AIM-120", out refDlz);
                if (refDlz == null) VanillaDlzByPath.TryGetValue("Weapons/Missiles/AIM-120D", out refDlz);
                mult = 1.0f;
            }

            FallbackByInstanceId[id] = new VelocityFallback
            {
                ReferenceDlz = refDlz,
                SpeedMultiplier = mult,
                Label = label
            };

            Main.Log("Registered v1.13 avg-velocity fallback for legacy DLZ '" + legacyDlz.name +
                     "' (" + label + ") using ref=" + (refDlz != null ? refDlz.name : "analytic") +
                     " x" + mult.ToString("0.00"));
        }

        public static float ComputeFallbackAverageVel(MissileDLZData legacyDlz, float initialSpeed, float altitude, float range)
        {
            TryBuildVanillaCache();

            if (legacyDlz != null)
            {
                LogLegacyDlzOnce(legacyDlz, "GetAverageVel(" + legacyDlz.name + ")");

                VelocityFallback fb;
                if (!FallbackByInstanceId.TryGetValue(legacyDlz.GetInstanceID(), out fb))
                {
                    RegisterVelocityFallback(legacyDlz, legacyDlz.name ?? string.Empty, legacyDlz.name ?? "legacy");
                    FallbackByInstanceId.TryGetValue(legacyDlz.GetInstanceID(), out fb);
                }

                if (fb.ReferenceDlz != null && IsValidV113(fb.ReferenceDlz) && InvokeGetAverageVel != null)
                {
                    float refVel = InvokeGetAverageVel(fb.ReferenceDlz, initialSpeed, altitude, range);
                    if (!float.IsNaN(refVel) && !float.IsInfinity(refVel) && refVel > 50f)
                    {
                        return Mathf.Max(200f, refVel * fb.SpeedMultiplier);
                    }
                }
            }

            // Pure analytic safety net (never returns 0 / NaN / Infinity)
            float altBonus = Mathf.Clamp(altitude / 15000f, 0f, 1f) * 280f;
            float rangeDecay = Mathf.Clamp01(range / 90000f) * 180f;
            return Mathf.Max(250f, initialSpeed + 520f + altBonus - rangeDecay);
        }

        private static void LogLegacyDlzOnce(MissileDLZData d, string source)
        {
            if (d == null) return;
            int id = d.GetInstanceID();
            if (!LoggedDlzIds.Add(id)) return;

            int rowCount = (d.data != null && d.data.rows != null) ? d.data.rows.Length : -1;
            int altLen = (d.avgSpeedAlts != null) ? d.avgSpeedAlts.Length : -1;

            Main.Log(
                "Legacy MissileDLZData detected [" + source + "] name='" + d.name +
                "' rows=" + rowCount +
                " speedScale=" + d.speedScale +
                " rangeScale=" + d.rangeScale +
                " avgSpeedAltsLen=" + altLen);
        }
    }

    [HarmonyPatch(typeof(MissileDLZData), "GetAverageVel")]
    internal static class MissileDLZData_GetAverageVel_Patch
    {
        private static bool Prefix(
            MissileDLZData __instance,
            float initialSpeed,
            float altitude,
            float range,
            ref float __result)
        {
            if (DlzFix.IsValidV113(__instance))
                return true;

            __result = DlzFix.ComputeFallbackAverageVel(__instance, initialSpeed, altitude, range);
            return false;
        }
    }

    [HarmonyPatch(typeof(MissileDLZData), "GetDLZData")]
    internal static class MissileDLZData_GetDLZData_Patch
    {
        private static bool Prefix(
            MissileDLZData __instance,
            float initialSpeed,
            Vector3 myPos,
            Vector3 targetPos,
            Vector3 targetVel,
            float minTargetRTRSpeed,
            ref float minRange,
            ref float maxRange,
            ref float rangeTr,
            ref float timeToTarget)
        {
            if (DlzFix.HasValidRangeTable(__instance))
                return true;

            float dist = Vector3.Distance(myPos, targetPos);
            float avgVel = DlzFix.ComputeFallbackAverageVel(__instance, initialSpeed, WaterPhysics.GetAltitude(myPos), dist);
            minRange = Mathf.Max(500f, avgVel * (__instance != null && __instance.minManeuverTime > 0f ? __instance.minManeuverTime : 2f));
            maxRange = Mathf.Max(minRange + 1000f, (__instance != null && __instance.rangeScale > 1000f ? __instance.rangeScale * 0.7f : 35000f));
            rangeTr = Mathf.Max(minRange + 500f, maxRange * 0.45f);
            timeToTarget = dist / Mathf.Max(200f, avgVel);
            return false;
        }
    }

    [HarmonyPatch(typeof(HPEquipMissileLauncher), "OnEquip")]
    internal static class HPEquipMissileLauncher_OnEquip_Patch
    {
        private static void Prefix(HPEquipMissileLauncher __instance)
        {
            try
            {
                DlzFix.RepairLauncher(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("RepairLauncher Prefix error: " + ex);
            }
        }

        private static void Postfix(HPEquipMissileLauncher __instance)
        {
            try
            {
                DlzFix.RepairLauncher(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("RepairLauncher Postfix error: " + ex);
            }
        }
    }
}
