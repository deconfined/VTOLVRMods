using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using VTNetworking;

namespace F16RealismMod
{
    /// <summary>
    /// Modern Block 50+ realism loadout expansion for the F-16 Viper mod (3346173029):
    /// - AIM-120D on wingtips/outboard (HP 1,2,10,11) & mid-wing rails (HP 3,9) using native v1.13 DLZ
    /// - Single GBU-38 x1 JDAM (HP 3,4,8,9)
    /// - GBU-53/B StormBreaker SDB II x4 (HP 3,4,8,9)
    /// - Dual CBU-97 SFW x2 on twin rack (HP 3,9) preserving native HPEquipSFBombRack physics
    /// - Accurate M61A1 Vulcan & AN/AAQ-33 Sniper XR labels
    /// Completely decoupled from CustomAircraftAdapter; contains zero assets/code from the original mod.
    /// </summary>
    internal static class F16LoadoutPatch
    {
        public const string F16VehicleName = "F-16";
        private const string EquipPrefix = "f16_ext_";

        private struct Label
        {
            internal bool Localize;
            internal string FullName;
            internal string ShortName;
        }

        private static PlayerVehicle owner;
        private static GameObject ownerPrefab;
        private static List<GameObject> ownerEquips;
        private static List<GameObject> externalEquips;
        private static bool upgrading;
        private static GameObject prefabContainer;
        private static readonly List<string> LocalPaths = new List<string>();
        private static readonly List<string> NetworkPaths = new List<string>();
        private static readonly List<GameObject> AddedEquipClones = new List<GameObject>();
        private static readonly Dictionary<HPEquippable, Label> OriginalLabels = new Dictionary<HPEquippable, Label>();
        private static readonly System.Reflection.MethodInfo CreateDictionary =
            AccessTools.Method(typeof(PlayerVehicle), "CreateEquipDictionary");

        public static void Cleanup()
        {
            foreach (string path in NetworkPaths)
            {
                try { VTNetworkManager.UnregisterOverrideResource(path); }
                catch (Exception ex) { Main.LogWarn("Could not unregister " + path + ": " + ex); }
            }
            NetworkPaths.Clear();
            foreach (string path in LocalPaths)
            {
                try { VTResources.ResetOverriddenResource(path); }
                catch (Exception ex) { Main.LogWarn("Could not reset " + path + ": " + ex); }
            }
            LocalPaths.Clear();

            foreach (var entry in OriginalLabels)
            {
                HPEquippable eq = entry.Key;
                if (eq == null) continue;
                eq.localize = entry.Value.Localize;
                eq.fullName = entry.Value.FullName;
                eq.shortName = entry.Value.ShortName;
            }
            OriginalLabels.Clear();

            // The vehicle can be rebound to a new prefab or list before cleanup runs.
            foreach (GameObject clone in AddedEquipClones)
            {
                ownerEquips.Remove(clone);
                if (externalEquips != ownerEquips) externalEquips?.Remove(clone);
                if (owner != null && owner.allEquipPrefabs != ownerEquips)
                    owner.allEquipPrefabs?.Remove(clone);
            }
            AddedEquipClones.Clear();
            if (owner != null && owner.allEquipPrefabs != null)
            {
                try { CreateDictionary.Invoke(owner, null); }
                catch (Exception ex) { Main.LogWarn("Could not rebuild equipment dictionary: " + ex); }
            }
            owner = null;
            ownerPrefab = null;
            ownerEquips = null;
            externalEquips = null;
            if (prefabContainer != null) UnityEngine.Object.Destroy(prefabContainer);
            prefabContainer = null;
        }

        private static PlayerVehicle FindPlayerVehicleQuiet(string vehicleName)
        {
            try
            {
                List<PlayerVehicle> list = VTResources.GetPlayerVehicleList();
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        PlayerVehicle pv = list[i];
                        if (pv != null && string.Equals(pv.vehicleName, vehicleName, StringComparison.OrdinalIgnoreCase))
                            return pv;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        public static PlayerVehicle TryGetF16Vehicle()
        {
            return FindPlayerVehicleQuiet(F16VehicleName);
        }

        public static bool EnsureF16Upgraded(PlayerVehicle f16Override = null)
        {
            if (upgrading) return false;
            upgrading = true;
            try
            {
                PlayerVehicle f16 = f16Override != null ? f16Override : TryGetF16Vehicle();
                if (f16 == null) return false;
                GameObject prefab = f16.vehiclePrefab;
                if (!ReferenceEquals(owner, null))
                {
                    if (owner == f16 && prefab != null && ownerPrefab == prefab &&
                        ownerEquips == f16.allEquipPrefabs && ownerEquips.Count > 0 && prefabContainer != null)
                        return true;

                    Cleanup();
                }

                if (prefab == null || f16.allEquipPrefabs == null || f16.allEquipPrefabs.Count == 0)
                    return false;
                foreach (GameObject equip in f16.allEquipPrefabs)
                    if (equip == null) return false;

                WeaponManager wm = prefab.GetComponent<WeaponManager>();
                string resBase = wm != null && !string.IsNullOrEmpty(wm.resourcePath)
                    ? wm.resourcePath : f16.equipsResourcePath;
                if (string.IsNullOrEmpty(resBase) || CreateDictionary == null) return false;

                ExternalVehicleInfo extInfo = prefab.GetComponent<ExternalVehicleInfo>();
                owner = f16;
                ownerPrefab = prefab;
                ownerEquips = f16.allEquipPrefabs;
                externalEquips = extInfo != null ? extInfo.allEquipPrefabs : null;
                // A replacement vehicle can have cached entries from a shared prefab list.
                CreateDictionary.Invoke(f16, null);
                ApplyUpgrade(f16, extInfo, resBase);
                return true;
            }
            catch
            {
                Cleanup();
                throw;
            }
            finally
            {
                upgrading = false;
            }
        }

        private static void ApplyUpgrade(PlayerVehicle f16, ExternalVehicleInfo extInfo, string resBase)
        {
            EnsureContainer();

            // 1. Correct existing F-16 equipment labels (M61A1 Vulcan & AN/AAQ-33 Sniper XR)
            PolishExistingLabels(f16);

            int added = 0;

            // 2. AIM-120D on wingtips & outboard rails (HP 1,2,10,11) and mid-wing rails (HP 3,9)
            //    Clone F-16's own AMRAAM rail prefabs for millimeter-exact pylon/wingtip fit, then swap
            //    to VTOL VR's stock v1.13 Weapons/Missiles/AIM-120D missile & DLZ.
            GameObject aim120dMissile = Resources.Load<GameObject>("Weapons/Missiles/AIM-120D");
            if (aim120dMissile != null)
            {
                added += CloneAim120DVariant(f16, extInfo, resBase, "viper_amraamRail", "f16_ext_aim120d",
                    "1,2,10,11", aim120dMissile);
                added += CloneAim120DVariant(f16, extInfo, resBase, "viper_amraamRail_hp3_9", "f16_ext_aim120d_hp3_9",
                    "3,9", aim120dMissile);
            }
            else
            {
                Main.LogWarn("Stock Weapons/Missiles/AIM-120D not found in Resources; skipping AIM-120D.");
            }

            // 3. Single GBU-38 x1 JDAM (HP 3,4,8,9) from stock F/A-26B rack (identical mk2TripleRack.001 fit)
            GameObject gbu38x1Src = LoadStockEquip("F/A-26B", "fa26_gbu38x1", "HPEquips/AFighter/fa26_gbu38x1");
            if (gbu38x1Src != null)
            {
                added += CloneSimpleStore(f16, extInfo, resBase, gbu38x1Src, "f16_ext_gbu38x1",
                    "3,4,8,9", "GBU-38 Bomb x1", "GBU-38",
                    "500 lb GPS-guided JDAM bomb mounted on a single wing station.", alignTopFlush: false);
            }

            // 4. GBU-53/B StormBreaker SDB II x4 (HP 3,4,8,9) from stock F-45A rack
            //    Clear internal-bay launch flag and auto-align BRU-61 top flush under the F-16 pylon.
            GameObject gbu53Src = LoadStockEquip("F-45A", "f45-gbu53", "HPEquips/F45A/f45-gbu53");
            if (gbu53Src != null)
            {
                added += CloneSimpleStore(f16, extInfo, resBase, gbu53Src, "f16_ext_gbu53x4",
                    "3,4,8,9", "GBU-53/B StormBreaker x4", "GBU-53",
                    "External BRU-61 rack carrying four all-weather tri-mode GBU-53/B Small Diameter Bombs (GPS/EO/MMW).",
                    alignTopFlush: true);
            }

            // 5. Dual CBU-97 SFW x2 (HP 3,9) — built on F-16's own HPEquipSFBombRack so burst altitude,
            //    submunition physics, and CCIP cues work natively, using twin hardpoint offsets from viper_gbu38x2.
            added += BuildDualCbu97(f16, extInfo, resBase);

            CreateDictionary.Invoke(f16, null);
            Main.Log("F-16C Block 50+ realism expansion ready: added " + added + " stores (" +
                     f16.allEquipPrefabs.Count + " total equips).");
        }

        private static void PolishExistingLabels(PlayerVehicle f16)
        {
            SetLabel(f16, "viper_gun", "M61A1 Vulcan 20mm");
            SetLabel(f16, "viper_tgp2", "AN/AAQ-33 Sniper XR Targeting Pod", "SNIPER");
            SetLabel(f16, "viper_aim9x", "AIM-9X Sidewinder", "AIM-9X");
            SetLabel(f16, "viper_aim9x_rail", "AIM-9X Sidewinder", "AIM-9X");
        }

        private static void SetLabel(PlayerVehicle f16, string name, string fullName, string shortName = null)
        {
            GameObject go = f16.GetEquipPrefab(name);
            if (go == null) return;
            HPEquippable eq = go.GetComponent<HPEquippable>();
            if (eq == null) return;
            if (!OriginalLabels.ContainsKey(eq))
            {
                OriginalLabels.Add(eq, new Label
                {
                    Localize = eq.localize,
                    FullName = eq.fullName,
                    ShortName = eq.shortName
                });
            }
            eq.localize = false;
            eq.fullName = fullName;
            if (shortName != null) eq.shortName = shortName;
        }

        private static int CloneAim120DVariant(
            PlayerVehicle f16,
            ExternalVehicleInfo extInfo,
            string resBase,
            string srcEquipName,
            string newEquipName,
            string allowedHardpoints,
            GameObject aim120dMissilePrefab)
        {
            if (f16.GetEquipPrefab(newEquipName) != null)
                return 0;

            GameObject src = f16.GetEquipPrefab(srcEquipName);
            if (src == null)
            {
                Main.LogWarn("Source F-16 rail '" + srcEquipName + "' not found; skipping " + newEquipName);
                return 0;
            }

            GameObject clone = UnityEngine.Object.Instantiate(src, prefabContainer.transform, false);
            clone.name = newEquipName;
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;

            HPEquipMissileLauncher hpml = clone.GetComponent<HPEquipMissileLauncher>();
            if (hpml == null)
            {
                UnityEngine.Object.Destroy(clone);
                return 0;
            }

            hpml.allowedHardpoints = allowedHardpoints;
            hpml.localize = false;
            hpml.fullName = "AIM-120D Advanced Radar Missile";
            hpml.shortName = "AIM-120D";
            hpml.description = "Modern long-range active radar-guided air-to-air missile with two-way datalink.";
            hpml.missileResourcePath = "Weapons/Missiles/AIM-120D";
            hpml.perMissileCost = Mathf.Max(hpml.perMissileCost, 500f);

            if (hpml.ml != null)
            {
                hpml.ml.missilePrefab = aim120dMissilePrefab;
                hpml.ml.openAndCloseBayOnLaunch = false;
            }

            Missile mComp = aim120dMissilePrefab.GetComponent<Missile>();
            if (hpml.dlz != null && mComp != null && mComp.dlzData != null)
            {
                hpml.dlz.missileDlzData = mComp.dlzData;
            }

            RegisterEquip(f16, extInfo, resBase, clone);
            return 1;
        }

        private static int CloneSimpleStore(
            PlayerVehicle f16,
            ExternalVehicleInfo extInfo,
            string resBase,
            GameObject srcPrefab,
            string newEquipName,
            string allowedHardpoints,
            string fullName,
            string shortName,
            string description,
            bool alignTopFlush)
        {
            if (f16.GetEquipPrefab(newEquipName) != null)
                return 0;

            GameObject clone = UnityEngine.Object.Instantiate(srcPrefab, prefabContainer.transform, false);
            clone.name = newEquipName;
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;

            HPEquippable eq = clone.GetComponent<HPEquippable>();
            if (eq == null)
            {
                UnityEngine.Object.Destroy(clone);
                return 0;
            }

            eq.allowedHardpoints = allowedHardpoints;
            eq.jettisonable = true;

            if (!string.IsNullOrEmpty(fullName))
            {
                eq.localize = false;
                eq.fullName = fullName;
            }
            if (!string.IsNullOrEmpty(shortName))
            {
                eq.localize = false;
                eq.shortName = shortName;
            }
            if (!string.IsNullOrEmpty(description))
            {
                eq.localize = false;
                eq.description = description;
            }

            HPEquipMissileLauncher hpml = clone.GetComponent<HPEquipMissileLauncher>();
            if (hpml != null && hpml.ml != null)
            {
                hpml.ml.openAndCloseBayOnLaunch = false;
            }

            if (alignTopFlush)
            {
                AlignRackTopFlush(clone, 0.015f);
            }

            RegisterEquip(f16, extInfo, resBase, clone);
            return 1;
        }

        private static int BuildDualCbu97(PlayerVehicle f16, ExternalVehicleInfo extInfo, string resBase)
        {
            const string newEquipName = "f16_ext_cbu97x2";
            if (f16.GetEquipPrefab(newEquipName) != null)
                return 0;

            GameObject srcCbu = f16.GetEquipPrefab("viper_cbu97x1");
            GameObject twinRef = f16.GetEquipPrefab("viper_gbu38x2") ?? LoadStockEquip("F/A-26B", "fa26_gbu38x2", "HPEquips/AFighter/fa26_gbu38x2");
            if (srcCbu == null)
                return 0;

            GameObject clone = UnityEngine.Object.Instantiate(srcCbu, prefabContainer.transform, false);
            clone.name = newEquipName;
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;

            HPEquipSFBombRack sf = clone.GetComponent<HPEquipSFBombRack>();
            if (sf == null || sf.ml == null)
            {
                UnityEngine.Object.Destroy(clone);
                return 0;
            }

            // Copy exact twin-rack offset & dual hardpoint lug transforms from viper_gbu38x2 / fa26_gbu38x2
            Transform rackTf = clone.transform.Find("mk2TripleRack.001") ?? clone.transform;
            if (rackTf != clone.transform)
            {
                rackTf.localPosition = new Vector3(0f, -0.031f, 0f);
            }

            Transform[] refHps = null;
            if (twinRef != null)
            {
                HPEquipMissileLauncher twinMl = twinRef.GetComponent<HPEquipMissileLauncher>();
                if (twinMl != null && twinMl.ml != null && twinMl.ml.hardpoints != null && twinMl.ml.hardpoints.Length >= 2)
                {
                    refHps = twinMl.ml.hardpoints;
                }
            }

            Transform hp0 = new GameObject("hardPoint 0").transform;
            Transform hp1 = new GameObject("hardPoint 1").transform;
            hp0.SetParent(rackTf, false);
            hp1.SetParent(rackTf, false);

            if (refHps != null && refHps[0] != null && refHps[1] != null)
            {
                hp0.localPosition = refHps[0].localPosition;
                hp0.localRotation = refHps[0].localRotation;
                hp1.localPosition = refHps[1].localPosition;
                hp1.localRotation = refHps[1].localRotation;
            }
            else
            {
                // Fallback symmetric twin lugs on mk2TripleRack.001 (rotated -90 deg X)
                hp0.localPosition = new Vector3(0.064f, 0f, -0.045f);
                hp0.localRotation = new Quaternion(0.61f, -0.35f, 0.35f, 0.61f);
                hp1.localPosition = new Vector3(-0.114f, 0f, 0.005f);
                hp1.localRotation = new Quaternion(0.68f, 0.18f, -0.18f, 0.68f);
            }

            sf.ml.hardpoints = new Transform[] { hp0, hp1 };
            sf.ml.overrideDecoupleDirections = null;
            sf.ml.openAndCloseBayOnLaunch = false;

            sf.allowedHardpoints = "3,9";
            sf.jettisonable = true;
            sf.localize = false;
            sf.fullName = "CBU-97 Sensor Fuzed Weapon x2";
            sf.shortName = "CBU-97";
            sf.description = "Twin external rack carrying two CBU-97 anti-armor cluster bombs with smart Skeet submunitions.";
            sf.unitCost = Mathf.Max(sf.unitCost, 150f);

            RegisterEquip(f16, extInfo, resBase, clone);
            return 1;
        }

        private static void AlignRackTopFlush(GameObject clone, float targetTopY)
        {
            MeshFilter[] mfs = clone.GetComponentsInChildren<MeshFilter>(true);
            float maxY = float.NegativeInfinity;
            Matrix4x4 rootWorldToLocal = clone.transform.worldToLocalMatrix;

            for (int i = 0; i < mfs.Length; i++)
            {
                MeshFilter mf = mfs[i];
                if (mf == null || mf.sharedMesh == null) continue;

                Bounds b = mf.sharedMesh.bounds;
                Vector3 c = b.center;
                Vector3 e = b.extents;
                Matrix4x4 toRoot = rootWorldToLocal * mf.transform.localToWorldMatrix;

                for (int sx = -1; sx <= 1; sx += 2)
                {
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 corner = new Vector3(c.x + sx * e.x, c.y + sy * e.y, c.z + sz * e.z);
                            Vector3 localPt = toRoot.MultiplyPoint3x4(corner);
                            if (localPt.y > maxY) maxY = localPt.y;
                        }
                    }
                }
            }

            if (float.IsNegativeInfinity(maxY))
                return;

            float deltaY = targetTopY - maxY;
            if (Mathf.Abs(deltaY) > 0.02f)
            {
                Transform tf = clone.transform;
                for (int i = 0; i < tf.childCount; i++)
                {
                    tf.GetChild(i).localPosition += new Vector3(0f, deltaY, 0f);
                }
            }
        }

        private static GameObject LoadStockEquip(string vehicleName, string equipName, string resourcePath)
        {
            PlayerVehicle pv = FindPlayerVehicleQuiet(vehicleName);
            if (pv != null)
            {
                GameObject go = pv.GetEquipPrefab(equipName);
                if (go != null) return go;
            }
            return Resources.Load<GameObject>(resourcePath);
        }

        private static void RegisterEquip(PlayerVehicle f16, ExternalVehicleInfo extInfo, string resBase, GameObject clone)
        {
            AddedEquipClones.Add(clone);
            f16.allEquipPrefabs.Add(clone);
            if (extInfo != null && externalEquips != ownerEquips)
                externalEquips?.Add(clone);

            string fullResPath = resBase + "/" + clone.name;
            VTResources.RegisterOverriddenResource(fullResPath, clone);
            LocalPaths.Add(fullResPath);
            VTNetworkManager.RegisterOverrideResource(fullResPath, clone);
            NetworkPaths.Add(fullResPath);
        }

        private static void EnsureContainer()
        {
            if (prefabContainer != null) return;
            prefabContainer = new GameObject("F16RealismMod_EquipPrefabs");
            prefabContainer.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(prefabContainer);
        }

        private static List<string> GetAddedEquipNames(PlayerVehicle f16)
        {
            var names = new List<string>();
            if (f16 == null || f16.allEquipPrefabs == null) return names;
            for (int i = 0; i < f16.allEquipPrefabs.Count; i++)
            {
                GameObject eq = f16.allEquipPrefabs[i];
                if (eq != null && eq.name != null &&
                    eq.name.StartsWith(EquipPrefix, StringComparison.OrdinalIgnoreCase) &&
                    !names.Contains(eq.name))
                {
                    names.Add(eq.name);
                }
            }
            return names;
        }

        public static void EnsureStoresUnlockedInCampaign(VTCampaignInfo campaign)
        {
            if (campaign == null || !string.Equals(campaign.vehicle, F16VehicleName, StringComparison.OrdinalIgnoreCase))
                return;

            if (!EnsureF16Upgraded()) return;
            List<string> extNames = GetAddedEquipNames(owner);
            if (extNames.Count == 0) return;

            if (campaign.startingEquips != null)
            {
                for (int i = 0; i < extNames.Count; i++)
                {
                    if (!campaign.startingEquips.Contains(extNames[i]))
                        campaign.startingEquips.Add(extNames[i]);
                }
            }

            if (campaign.allScenarios != null)
            {
                for (int s = 0; s < campaign.allScenarios.Count; s++)
                {
                    VTScenarioInfo sc = campaign.allScenarios[s];
                    if (sc == null || sc.forceEquips || sc.allowedEquips == null)
                        continue;

                    for (int i = 0; i < extNames.Count; i++)
                    {
                        if (!sc.allowedEquips.Contains(extNames[i]))
                            sc.allowedEquips.Add(extNames[i]);
                    }
                }
            }
        }

        public static void EnsureStoresUnlockedInSave(CampaignSave save)
        {
            if (save == null || !string.Equals(save.vehicleName, F16VehicleName, StringComparison.OrdinalIgnoreCase))
                return;

            if (!EnsureF16Upgraded()) return;
            List<string> extNames = GetAddedEquipNames(owner);
            if (extNames.Count == 0) return;

            if (save.availableWeapons == null)
                save.availableWeapons = new List<string>();

            for (int i = 0; i < extNames.Count; i++)
            {
                if (!save.availableWeapons.Contains(extNames[i]))
                    save.availableWeapons.Add(extNames[i]);
            }
        }
    }

    [HarmonyPatch(typeof(VTResources), "SetupExternalVehicle")]
    internal static class VTResources_SetupExternalVehicle_Patch
    {
        private static void Postfix(PlayerVehicle pv)
        {
            try
            {
                if (pv != null && string.Equals(pv.vehicleName, F16LoadoutPatch.F16VehicleName, StringComparison.OrdinalIgnoreCase))
                {
                    F16LoadoutPatch.EnsureF16Upgraded(pv);
                }
            }
            catch (Exception ex)
            {
                Main.LogError("Error upgrading F-16 in SetupExternalVehicle Postfix: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(LODCampaignInfo), "LoadCampaign")]
    internal static class LODCampaignInfo_LoadCampaign_Patch
    {
        private static void Postfix(VTCampaignInfo __result)
        {
            try
            {
                F16LoadoutPatch.EnsureStoresUnlockedInCampaign(__result);
            }
            catch (Exception ex)
            {
                Main.LogError("Error unlocking F-16 realism stores on loaded campaign: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(LoadoutConfigurator), "Initialize")]
    internal static class LoadoutConfigurator_Initialize_Patch
    {
        private static void Prefix(CampaignSave campaignSave)
        {
            try
            {
                F16LoadoutPatch.EnsureF16Upgraded();
                F16LoadoutPatch.EnsureStoresUnlockedInSave(campaignSave);
            }
            catch (Exception ex)
            {
                Main.LogError("Error upgrading F-16 in LoadoutConfigurator.Initialize Prefix: " + ex);
            }
        }
    }
}
