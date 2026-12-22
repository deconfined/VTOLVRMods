using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using VTNetworking;
using VTOLVR.Multiplayer;

namespace F16RealismMod
{
    /// <summary>
    /// Passive AN/ASG-34 Legion Pod IRST21 equipment mounted on left chin (HP 5) or centerline (HP 6).
    /// Clones the lightweight ViperHTS pod geometry at runtime (zero copied assets) and enables
    /// F16IrstController passive long-range infrared search &amp; track while equipped.
    /// </summary>
    internal sealed class F16LegionPodEquip : HPEquippable, IMassObject
    {
        public float podMass = 0.25f;

        // Matches stock VTOL VR pods (HPEquipOpticalTargeter / HPEquipJammer) so stock SMS shows "x1" instead of "x0".
        public override int GetCount() { return 1; }
        public override int GetMaxCount() { return 1; }
        public override float GetEstimatedMass() { return podMass; }
        public float GetMass() { return podMass; }
    }

    /// <summary>
    /// Mountable Block 70/72 450-gal Conformal Fuel Tanks (CFT) on dedicated dorsal mountpoint E12.
    /// Integrates natively with VTOL VR's HPEquipFuelTank, MassObject, LoadoutConfigurator weight/TWR,
    /// FuelTank maxFuel (+1,703 L), WeaponManager equipDrag (+0.0025), and saved loadouts.
    /// Non-jettisonable in flight; meshless under the zero-asset policy.
    /// </summary>
    internal sealed class F16CftEquip : HPEquipFuelTank
    {
        public float dryMass = F16AirframeLogic.CftDryMassTonnes;

        // Returns dry structure mass so 2D briefing room (uiOnly) matches 3D rearming bay exact mass
        // (uiOnly already accounts for fuel mass separately via fuelKnob * ui_maxFuel * fuelDensity).
        public override float GetEstimatedMass()
        {
            return dryMass;
        }
    }

    /// <summary>
    /// Modern F-16C/D Block 70/72 (F-16V) realism loadout expansion for the F-16 Viper mod (3346173029):
    /// - AIM-120D on wingtips/outboard (HP 1,2,10,11) &amp; mid-wing rails (HP 3,9) with Link-16 allowDatalink=true
    /// - IRIS-T (AIRS-T) export Block 70/72 HOBS IR missiles (HP 1,2,10,11 &amp; 3,9) with VR head-track
    /// - Single GBU-38 x1 JDAM (HP 3,4,8,9)
    /// - GBU-54 LJDAM x1 &amp; x2 dual-mode GPS + Laser terminal-guided JDAMs (HP 3,4,8,9)
    /// - GBU-53/B StormBreaker SDB II x4 (HP 3,4,8,9)
    /// - Dual CBU-97 SFW x2 on twin rack (HP 3,9) preserving native HPEquipSFBombRack physics
    /// - AGM-88E AARGM upgraded SEAD missile with active MMW terminal lock fallback (HP 3,4,8,9)
    /// - AN/ASG-34 Legion Pod IRST21 passive long-range IRST pod (HP 5,6)
    /// - Polished labels/descriptions (M61A1 Vulcan, AN/AAQ-33 Sniper XR with 65 km range, AIM-9X Block II
    ///   with JHMCS VR head-track, APKWS II, 370-gal tank description fix)
    /// Completely decoupled from CustomAircraftAdapter; contains zero assets/code from the original mod.
    /// </summary>
    internal static class F16LoadoutPatch
    {
        public const string F16VehicleName = F16VehicleUtil.F16VehicleName;
        private const string EquipPrefix = "f16_ext_";
        internal const string LegionPodEquipName = "f16_ext_legion_irst";
        internal const string CftEquipName = "f16_ext_cft_450";
        internal const int CftHardpointIndex = 12;
        private const float SniperXrLockRangeMeters = 65000f;

        private struct LabelBackup
        {
            internal bool Localize;
            internal string FullName;
            internal string ShortName;
            internal string Description;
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
        private static readonly Dictionary<HPEquippable, LabelBackup> OriginalLabels = new Dictionary<HPEquippable, LabelBackup>();
        private static readonly Dictionary<HPEquipRadarML, bool> OriginalAllowDatalink = new Dictionary<HPEquipRadarML, bool>();
        private static readonly Dictionary<HPEquipIRML, bool> OriginalUseVrHead = new Dictionary<HPEquipIRML, bool>();
        private static readonly Dictionary<OpticalTargeter, float> OriginalTgpRange = new Dictionary<OpticalTargeter, float>();
        private static readonly System.Reflection.MethodInfo CreateDictionary =
            AccessTools.Method(typeof(PlayerVehicle), "CreateEquipDictionary");

        // Reversible backup for dedicated E12 CFT mountpoint on F-16 prefab & both configurators
        private static bool cftMountInstalled;
        private static int origPvHardpointCount;
        private static ExternalVehicleInfo patchedExtInfo;
        private static int origExtHardpointCount;
        private static WeaponManager patchedPrefabWm;
        private static Transform[] origHardpointTransforms;
        private static int[] origSymmetryIndices;
        private static GameObject cftPrefabAnchorGo;
        private static readonly System.Reflection.MethodInfo NodeApplyLocalization =
            AccessTools.Method(typeof(HPConfiguratorNode), "ApplyLocalization");

        public static void Cleanup()
        {
            F16EngineAndAirframePatch.CleanupPrefab();
            CleanupCftMountpoint();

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
                eq.description = entry.Value.Description;
            }
            OriginalLabels.Clear();

            foreach (var entry in OriginalAllowDatalink)
            {
                if (entry.Key != null) entry.Key.allowDatalink = entry.Value;
            }
            OriginalAllowDatalink.Clear();

            foreach (var entry in OriginalUseVrHead)
            {
                if (entry.Key != null) entry.Key.useVrHead = entry.Value;
            }
            OriginalUseVrHead.Clear();

            foreach (var entry in OriginalTgpRange)
            {
                if (entry.Key != null) entry.Key.maxLockingDistance = entry.Value;
            }
            OriginalTgpRange.Clear();

            // The vehicle can be rebound to a new prefab or list before cleanup runs.
            foreach (GameObject clone in AddedEquipClones)
            {
                ownerEquips?.Remove(clone);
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
                F16EngineAndAirframePatch.ApplyToPrefab(f16);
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

            // 1. Correct existing F-16 equipment labels, Sniper XR range, AMRAAM datalink, and AIM-9X VR head-track
            PolishExistingEquips(f16);

            int added = 0;

            // 2. AIM-120D on wingtips & outboard rails (HP 1,2,10,11) and mid-wing rails (HP 3,9)
            //    with two-way Link-16 allowDatalink = true and native v1.13 DLZ.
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

            // 3. IRIS-T (AIRS-T) export Block 70/72 HOBS IR missile (HP 1,2,10,11 and 3,9)
            GameObject airstMissile = Resources.Load<GameObject>("Weapons/Missiles/AIRS-T");
            if (airstMissile != null)
            {
                added += CloneAirsTVariant(f16, extInfo, resBase, "viper_aim9x", "f16_ext_airst",
                    "1,2,10,11", airstMissile);
                added += CloneAirsTVariant(f16, extInfo, resBase, "viper_aim9x_rail", "f16_ext_airst_hp3_9",
                    "3,9", airstMissile);
            }

            // 4. Single GBU-38 x1 JDAM (HP 3,4,8,9) from stock F/A-26B rack
            GameObject gbu38x1Src = LoadStockEquip("F/A-26B", "fa26_gbu38x1", "HPEquips/AFighter/fa26_gbu38x1");
            if (gbu38x1Src != null)
            {
                added += CloneSimpleStore(f16, extInfo, resBase, gbu38x1Src, "f16_ext_gbu38x1",
                    "3,4,8,9", "GBU-38 Bomb x1", "GBU-38",
                    "500 lb GPS-guided JDAM bomb mounted on a single wing station.", alignTopFlush: false);

                // 5a. GBU-54 LJDAM x1 (dual-mode GPS + Laser terminal guidance for moving targets)
                added += CloneSimpleStore(f16, extInfo, resBase, gbu38x1Src, "f16_ext_gbu54x1",
                    "3,4,8,9", "GBU-54 LJDAM x1", "GBU-54",
                    "500 lb Laser JDAM combining all-weather GPS/INS guidance with live terminal laser homing onto moving targets.",
                    alignTopFlush: false);
            }

            // 5b. GBU-54 LJDAM x2 on F-16's twin rack (HP 3,4,8,9)
            GameObject gbu38x2Src = f16.GetEquipPrefab("viper_gbu38x2");
            if (gbu38x2Src != null)
            {
                added += CloneSimpleStore(f16, extInfo, resBase, gbu38x2Src, "f16_ext_gbu54x2",
                    "3,4,8,9", "GBU-54 LJDAM x2", "GBU-54",
                    "Twin rack carrying two 500 lb GBU-54 Laser JDAMs with dual GPS + terminal laser guidance for moving targets.",
                    alignTopFlush: false);
            }

            // 6. GBU-53/B StormBreaker SDB II x4 (HP 3,4,8,9) from stock F-45A rack
            GameObject gbu53Src = LoadStockEquip("F-45A", "f45-gbu53", "HPEquips/F45A/f45-gbu53");
            if (gbu53Src != null)
            {
                added += CloneSimpleStore(f16, extInfo, resBase, gbu53Src, "f16_ext_gbu53x4",
                    "3,4,8,9", "GBU-53/B StormBreaker x4", "GBU-53",
                    "External BRU-61 rack carrying four all-weather tri-mode GBU-53/B Small Diameter Bombs (MMW/GPS/Laser/Dumb).",
                    alignTopFlush: true);
            }

            // 7. Dual CBU-97 SFW x2 (HP 3,9) — built on F-16's own HPEquipSFBombRack
            added += BuildDualCbu97(f16, extInfo, resBase);

            // 8. AGM-88E AARGM (HP 3,4,8,9) — upgraded SEAD missile with active MMW terminal homing
            GameObject harmSrc = f16.GetEquipPrefab("f16_harmx1");
            if (harmSrc != null)
            {
                added += CloneSimpleStore(f16, extInfo, resBase, harmSrc, "f16_ext_aargm",
                    "3,4,8,9", "AGM-88E AARGM", "AARGM",
                    "Advanced Anti-Radiation Guided Missile with digital INS backup and active millimeter-wave (MMW) terminal seeker against shutdown SAM radars.",
                    alignTopFlush: false);
            }

            // 9. AN/ASG-34 Legion Pod IRST21 (HP 5,6) — passive long-range IR search & track
            added += BuildLegionIrstPod(f16, extInfo, resBase);

            // 10. Dedicated dorsal CFT mountpoint (E12) + 450-gal Conformal Fuel Tanks store
            if (InstallCftMountpoint(f16, extInfo))
            {
                added += BuildCftEquip(f16, extInfo, resBase);
            }

            CreateDictionary.Invoke(f16, null);
            Main.Log("F-16C/D Block 70/72 realism loadout ready: added " + added + " stores (" +
                     f16.allEquipPrefabs.Count + " total equips).");
        }

        private static bool InstallCftMountpoint(PlayerVehicle f16, ExternalVehicleInfo extInfo)
        {
            if (cftMountInstalled || f16 == null || f16.vehiclePrefab == null)
                return cftMountInstalled;

            WeaponManager wm = f16.vehiclePrefab.GetComponent<WeaponManager>();
            if (wm == null || wm.hardpointTransforms == null || wm.hardpointTransforms.Length != CftHardpointIndex)
                return false;

            origPvHardpointCount = f16.hardpointCount;
            patchedExtInfo = extInfo;
            if (extInfo != null) origExtHardpointCount = extInfo.hardpointCount;
            patchedPrefabWm = wm;
            origHardpointTransforms = wm.hardpointTransforms;
            origSymmetryIndices = wm.symmetryIndices;

            // Keep a persistent DontDestroyOnLoad placeholder transform under prefabContainer for the
            // AssetBundle vehiclePrefab (never parent a runtime GameObject onto a serialized prefab asset,
            // as Unity destroys MainMenu scene objects on scene load). Every spawned F-16 scene instance
            // receives its own local child "HP12_CFT" in EnsureLocalCftHardpoint.
            cftPrefabAnchorGo = new GameObject("F16RealismMod_HP12_PrefabAnchor");
            cftPrefabAnchorGo.transform.SetParent(prefabContainer.transform, false);
            cftPrefabAnchorGo.transform.localPosition = Vector3.zero;
            cftPrefabAnchorGo.transform.localRotation = Quaternion.identity;
            cftPrefabAnchorGo.transform.localScale = Vector3.one;

            var expandedHps = new Transform[origHardpointTransforms.Length + 1];
            Array.Copy(origHardpointTransforms, expandedHps, origHardpointTransforms.Length);
            expandedHps[CftHardpointIndex] = cftPrefabAnchorGo.transform;
            wm.hardpointTransforms = expandedHps;

            if (origSymmetryIndices != null && origSymmetryIndices.Length == CftHardpointIndex)
            {
                var expandedSym = new int[origSymmetryIndices.Length + 1];
                Array.Copy(origSymmetryIndices, expandedSym, origSymmetryIndices.Length);
                expandedSym[CftHardpointIndex] = -1;
                wm.symmetryIndices = expandedSym;
            }

            f16.hardpointCount = CftHardpointIndex + 1;
            if (extInfo != null) extInfo.hardpointCount = CftHardpointIndex + 1;

            // NOTE: Never mutate loadoutConfiguratorPrefab / uiOnlyConfiguratorPrefab with runtime
            // Instantiate() children — Unity destroys scene-owned clones on scene transitions, leaving
            // hpNodes[12] == null in the next scene. Instead, EnsureLiveCftConfiguratorNode creates the
            // E12 CFT node on each live instantiated LoadoutConfigurator inside Initialize Prefix.
            cftMountInstalled = true;
            return true;
        }

        internal static void EnsureLocalCftHardpoint(WeaponManager wm)
        {
            if (!cftMountInstalled || wm == null || wm == patchedPrefabWm)
                return;
            if (!F16VehicleUtil.IsF16GameObject(wm.gameObject))
                return;

            Transform[] hps = wm.hardpointTransforms;
            if (hps == null || hps.Length < CftHardpointIndex)
                return;

            if (hps.Length == CftHardpointIndex)
            {
                var expanded = new Transform[CftHardpointIndex + 1];
                Array.Copy(hps, expanded, hps.Length);
                hps = expanded;
                wm.hardpointTransforms = hps;
            }

            if (wm.symmetryIndices != null && wm.symmetryIndices.Length == CftHardpointIndex)
            {
                var expandedSym = new int[CftHardpointIndex + 1];
                Array.Copy(wm.symmetryIndices, expandedSym, wm.symmetryIndices.Length);
                expandedSym[CftHardpointIndex] = -1;
                wm.symmetryIndices = expandedSym;
            }

            Transform existing = hps[CftHardpointIndex];
            if (existing != null && existing.parent == wm.transform)
                return;

            Transform localHp12 = wm.transform.Find("HP12_CFT");
            if (localHp12 == null)
            {
                GameObject hpGo = new GameObject("HP12_CFT");
                localHp12 = hpGo.transform;
                localHp12.SetParent(wm.transform, false);
                localHp12.localPosition = new Vector3(0f, 0.55f, 0.20f);
                localHp12.localRotation = Quaternion.identity;
                localHp12.localScale = Vector3.one;
            }

            hps[CftHardpointIndex] = localHp12;
        }

        private static void EnsureLiveCftConfiguratorNode(LoadoutConfigurator lc)
        {
            if (!cftMountInstalled || lc == null || lc.hpNodes == null || lc.hpNodes.Length < CftHardpointIndex)
                return;

            if (lc.hpNodes.Length > CftHardpointIndex && lc.hpNodes[CftHardpointIndex] != null)
                return;

            HPConfiguratorNode template = lc.hpNodes[0];
            if (template == null || template.transform == null || template.transform.parent == null)
                return;

            const string cftNodeName = "HardpointInfo (12) CFT";
            Transform parentTf = template.transform.parent;
            Transform existingTf = parentTf.Find(cftNodeName);
            GameObject nodeGo = existingTf != null
                ? existingTf.gameObject
                : UnityEngine.Object.Instantiate(template.gameObject, parentTf, false);

            nodeGo.name = cftNodeName;
            nodeGo.SetActive(true);

            RectTransform rt = nodeGo.GetComponent<RectTransform>();
            if (rt != null)
            {
                rt.anchoredPosition = new Vector2(1.5f, -74.2f);
            }

            // Strip any pointer line if present and relabel the "CANNON" header to "CFT"
            Transform lineTf = nodeGo.transform.Find("line");
            if (lineTf != null) lineTf.gameObject.SetActive(false);

            Transform subTitleTf = nodeGo.transform.Find("HPTitle (1)");
            if (subTitleTf != null)
            {
                VTLocalizationComponentKey locKey = subTitleTf.GetComponent<VTLocalizationComponentKey>();
                if (locKey != null) UnityEngine.Object.DestroyImmediate(locKey);
                Text subTitle = subTitleTf.GetComponent<Text>();
                if (subTitle != null) subTitle.text = "CFT";
            }

            HPConfiguratorNode newNode = nodeGo.GetComponent<HPConfiguratorNode>();
            if (newNode == null)
            {
                if (existingTf == null) UnityEngine.Object.Destroy(nodeGo);
                return;
            }

            // Ensure localized strings (s_hardpoint / s_mass / s_none) are populated even if parent is inactive during Initialize
            if (NodeApplyLocalization != null)
            {
                try { NodeApplyLocalization.Invoke(newNode, null); }
                catch { }
            }
            newNode.configurator = lc;

            if (lc.hpNodes.Length == CftHardpointIndex)
            {
                var expandedNodes = new HPConfiguratorNode[CftHardpointIndex + 1];
                Array.Copy(lc.hpNodes, expandedNodes, lc.hpNodes.Length);
                expandedNodes[CftHardpointIndex] = newNode;
                lc.hpNodes = expandedNodes;
            }
            else
            {
                lc.hpNodes[CftHardpointIndex] = newNode;
            }
        }

        private static void CleanupCftMountpoint()
        {
            if (!cftMountInstalled) return;
            cftMountInstalled = false;

            if (patchedPrefabWm != null)
            {
                if (origHardpointTransforms != null) patchedPrefabWm.hardpointTransforms = origHardpointTransforms;
                if (origSymmetryIndices != null) patchedPrefabWm.symmetryIndices = origSymmetryIndices;
            }
            if (cftPrefabAnchorGo != null)
                UnityEngine.Object.Destroy(cftPrefabAnchorGo);

            if (owner != null) owner.hardpointCount = origPvHardpointCount;
            if (patchedExtInfo != null) patchedExtInfo.hardpointCount = origExtHardpointCount;

            patchedPrefabWm = null;
            patchedExtInfo = null;
            origHardpointTransforms = null;
            origSymmetryIndices = null;
            cftPrefabAnchorGo = null;
        }

        private static int BuildCftEquip(PlayerVehicle f16, ExternalVehicleInfo extInfo, string resBase)
        {
            if (f16.GetEquipPrefab(CftEquipName) != null) return 0;

            // Keep activeSelf == true under inactive prefabContainer so instantiated CFTs on HP 12 stay active
            GameObject go = new GameObject(CftEquipName);
            go.transform.SetParent(prefabContainer.transform, false);

            F16CftEquip cft = go.AddComponent<F16CftEquip>();
            cft.fullName = "450-gal Conformal Fuel Tanks";
            cft.shortName = "CFT";
            cft.description = "Block 70/72 dorsal conformal fuel tank pair adding 1,703 L (450 US gal) of fuel (+270 kg dry, +1,700 kg full) with minimal drag and RCS penalty. Cannot be jettisoned in flight. (No 3D mesh under zero-asset policy.)";
            cft.localize = false;
            cft.allowedHardpoints = CftHardpointIndex.ToString();
            cft.fuelCapacity = F16AirframeLogic.CftFuelLiters;
            cft.dryMass = F16AirframeLogic.CftDryMassTonnes;
            cft.baseDrag = F16AirframeLogic.CftDragDelta;
            cft.baseRadarCrossSection = F16AirframeLogic.CftRcsDelta;
            cft.jettisonable = false;
            cft.armable = false;
            cft.jettisonOnHPDied = false;
            cft.unitCost = 400f;

            MassObject massObj = go.AddComponent<MassObject>();
            massObj.mass = F16AirframeLogic.CftDryMassTonnes;

            EnsureEquipNetEntity(go);
            RegisterEquip(f16, extInfo, resBase, go);
            return 1;
        }

        private static void PolishExistingEquips(PlayerVehicle f16)
        {
            SetEquipText(f16, "viper_gun", "M61A1 Vulcan 20mm", null, null);
            SetEquipText(f16, "viper_tgp2", "AN/AAQ-33 Sniper XR Targeting Pod", "SNIPER",
                "Block 70/72 long-range EO/IR targeting pod (65 km lock range) fused into the HSD/TSD.");
            SetEquipText(f16, "viper_aim9x", "AIM-9X Block II Sidewinder", "AIM-9X", null);
            SetEquipText(f16, "viper_aim9x_rail", "AIM-9X Block II Sidewinder", "AIM-9X", null);
            SetEquipText(f16, "Viper370Gal", null, null, "External 370-gallon underwing drop tank.");
            SetEquipText(f16, "viper_apkws-x7", "APKWS II Laser Rocket x7", "APKWS",
                "Seven-tube LAU-131 pod firing laser-guided 70mm APKWS II precision rockets.");
            SetEquipText(f16, "viper_apkws-x19", "APKWS II Laser Rocket x19", "APKWS",
                "Nineteen-tube LAU-131 pod firing laser-guided 70mm APKWS II precision rockets.");

            // Upgrade Sniper XR optical locking range above legacy AN/AAQ-28 Litening
            GameObject sniperGo = f16.GetEquipPrefab("viper_tgp2");
            if (sniperGo != null)
            {
                OpticalTargeter tgp = sniperGo.GetComponentInChildren<OpticalTargeter>(true);
                if (tgp != null && tgp.maxLockingDistance < SniperXrLockRangeMeters)
                {
                    if (!OriginalTgpRange.ContainsKey(tgp))
                        OriginalTgpRange.Add(tgp, tgp.maxLockingDistance);
                    tgp.maxLockingDistance = SniperXrLockRangeMeters;
                }
            }

            // Enable Link-16 datalink mid-course updates on base AMRAAM rails too
            EnableDatalinkOnEquip(f16, "viper_amraamRail");
            EnableDatalinkOnEquip(f16, "viper_amraamRail_hp3_9");

            // Enable JHMCS II VR head-tracking on base AIM-9X rails
            EnableVrHeadOnEquip(f16, "viper_aim9x");
            EnableVrHeadOnEquip(f16, "viper_aim9x_rail");
        }

        private static void EnableDatalinkOnEquip(PlayerVehicle f16, string name)
        {
            GameObject go = f16.GetEquipPrefab(name);
            if (go == null) return;
            HPEquipRadarML rml = go.GetComponent<HPEquipRadarML>();
            if (rml == null || rml.allowDatalink) return;
            if (!OriginalAllowDatalink.ContainsKey(rml))
                OriginalAllowDatalink.Add(rml, rml.allowDatalink);
            rml.allowDatalink = true;
        }

        private static void EnableVrHeadOnEquip(PlayerVehicle f16, string name)
        {
            GameObject go = f16.GetEquipPrefab(name);
            if (go == null) return;
            HPEquipIRML irml = go.GetComponent<HPEquipIRML>();
            if (irml == null || irml.useVrHead) return;
            if (!OriginalUseVrHead.ContainsKey(irml))
                OriginalUseVrHead.Add(irml, irml.useVrHead);
            irml.useVrHead = true;
        }

        private static void SetEquipText(PlayerVehicle f16, string name, string fullName, string shortName, string description)
        {
            GameObject go = f16.GetEquipPrefab(name);
            if (go == null) return;
            HPEquippable eq = go.GetComponent<HPEquippable>();
            if (eq == null) return;
            if (!OriginalLabels.ContainsKey(eq))
            {
                OriginalLabels.Add(eq, new LabelBackup
                {
                    Localize = eq.localize,
                    FullName = eq.fullName,
                    ShortName = eq.shortName,
                    Description = eq.description
                });
            }
            eq.localize = false;
            if (fullName != null) eq.fullName = fullName;
            if (shortName != null) eq.shortName = shortName;
            if (description != null) eq.description = description;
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
            hpml.description = "Long-range active radar-guided air-to-air missile with two-way Link-16 datalink.";
            hpml.missileResourcePath = "Weapons/Missiles/AIM-120D";
            hpml.perMissileCost = Mathf.Max(hpml.perMissileCost, 500f);

            HPEquipRadarML radarMl = hpml as HPEquipRadarML;
            if (radarMl != null)
            {
                radarMl.allowDatalink = true;
            }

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

        private static int CloneAirsTVariant(
            PlayerVehicle f16,
            ExternalVehicleInfo extInfo,
            string resBase,
            string srcEquipName,
            string newEquipName,
            string allowedHardpoints,
            GameObject airstMissilePrefab)
        {
            if (f16.GetEquipPrefab(newEquipName) != null)
                return 0;

            GameObject src = f16.GetEquipPrefab(srcEquipName);
            if (src == null)
                return 0;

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
            hpml.fullName = "IRIS-T (AIRS-T) IR Missile";
            hpml.shortName = "IRIS-T";
            hpml.description = "Thrust-vectoring high-off-boresight imaging-IR short-range missile for Block 70/72 export configurations.";
            hpml.missileResourcePath = "Weapons/Missiles/AIRS-T";
            hpml.perMissileCost = Mathf.Max(hpml.perMissileCost, 900f);

            HPEquipIRML irml = hpml as HPEquipIRML;
            if (irml != null)
            {
                irml.useVrHead = true;
            }

            if (hpml.ml != null)
            {
                hpml.ml.missilePrefab = airstMissilePrefab;
                hpml.ml.openAndCloseBayOnLaunch = false;
            }

            Missile mComp = airstMissilePrefab.GetComponent<Missile>();
            if (hpml.dlz != null && mComp != null && mComp.dlzData != null)
            {
                hpml.dlz.missileDlzData = mComp.dlzData;
            }

            RegisterEquip(f16, extInfo, resBase, clone);
            return 1;
        }

        private static int BuildLegionIrstPod(PlayerVehicle f16, ExternalVehicleInfo extInfo, string resBase)
        {
            if (f16.GetEquipPrefab(LegionPodEquipName) != null)
                return 0;

            GameObject src = f16.GetEquipPrefab("ViperHTS");
            if (src == null)
                return 0;

            GameObject clone = UnityEngine.Object.Instantiate(src, prefabContainer.transform, false);
            clone.name = LegionPodEquipName;
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;

            // Remove the cloned HPEquipHTS behavior so Legion Pod never modifies RWR/HTS logic
            HPEquippable[] existingEqs = clone.GetComponents<HPEquippable>();
            for (int i = 0; i < existingEqs.Length; i++)
            {
                UnityEngine.Object.DestroyImmediate(existingEqs[i]);
            }

            F16LegionPodEquip legion = clone.AddComponent<F16LegionPodEquip>();
            legion.localize = false;
            legion.fullName = "AN/ASG-34 Legion Pod (IRST21)";
            legion.shortName = "IRST";
            legion.description = "Passive long-range Infrared Search and Track pod. Silently detects fighters, stealth aircraft, and missiles without radar emissions and fuses tracks into the HSD/TSD.";
            legion.allowedHardpoints = "5,6";
            legion.unitCost = 12000f;
            legion.jettisonable = false;
            legion.armable = false;
            legion.podMass = 0.25f;
            legion.baseDrag = 5.0e-5f;
            legion.baseRadarCrossSection = 0.15f;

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
                // Symmetric fallback twin lugs on mk2TripleRack.001 (rotated -90 deg X)
                hp0.localPosition = new Vector3(0.090f, 0f, -0.020f);
                hp0.localRotation = new Quaternion(0.65f, -0.27f, 0.27f, 0.65f);
                hp1.localPosition = new Vector3(-0.090f, 0f, -0.020f);
                hp1.localRotation = new Quaternion(0.65f, 0.27f, -0.27f, 0.65f);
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

        private static void EnsureEquipNetEntity(GameObject go)
        {
            if (go == null || go.GetComponent<VTNetEntity>() != null)
                return;

            VTNetEntity netEntity = go.AddComponent<VTNetEntity>();
            netEntity.isSceneEntity = false;
            EquippableSync eqSync = go.GetComponent<EquippableSync>() ?? go.AddComponent<EquippableSync>();
            netEntity.netSyncs = new List<VTNetSync> { eqSync };
        }

        private static void RegisterEquip(PlayerVehicle f16, ExternalVehicleInfo extInfo, string resBase, GameObject clone)
        {
            // Every equip registered with VTNetworkManager MUST have a VTNetEntity; without one,
            // WeaponManagerSync.NetEqRoutine throws in GenerateIDList and aborts before ReattachWeapons().
            EnsureEquipNetEntity(clone);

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

            // Expand legacy 12-hardpoint CampaignSave.currentWeapons cleanly to 13 slots for E12 CFT
            int targetHps = owner != null ? owner.hardpointCount : (CftHardpointIndex + 1);
            if (save.currentWeapons != null && save.currentWeapons.Length < targetHps)
            {
                var resized = new string[targetHps];
                Array.Copy(save.currentWeapons, resized, save.currentWeapons.Length);
                save.currentWeapons = resized;
            }
        }

        internal static void PrepareConfiguratorForF16(LoadoutConfigurator cfg)
        {
            if (cfg == null || cfg.wm == null || !F16VehicleUtil.IsF16GameObject(cfg.wm.gameObject))
                return;

            if (!cfg.uiOnly)
            {
                EnsureLocalCftHardpoint(cfg.wm);
            }
            else if (cftMountInstalled && cftPrefabAnchorGo != null &&
                     cfg.wm.hardpointTransforms != null &&
                     cfg.wm.hardpointTransforms.Length > CftHardpointIndex &&
                     cfg.wm.hardpointTransforms[CftHardpointIndex] == null)
            {
                cfg.wm.hardpointTransforms[CftHardpointIndex] = cftPrefabAnchorGo.transform;
            }

            EnsureLiveCftConfiguratorNode(cfg);

            int hpCount = cfg.wm.hardpointTransforms != null ? cfg.wm.hardpointTransforms.Length : 0;
            if (hpCount > 0)
            {
                PadStringArrayIfNeeded(cfg, hpCount);
            }

            // Ensure E12 CFT option is selectable in free-flight / custom scenarios whenever equips are open
            if (cftMountInstalled &&
                cfg.availableEquipStrings != null &&
                cfg.availableEquipStrings.Count > 0 &&
                (cfg.lockedHardpoints == null || !cfg.lockedHardpoints.Contains(CftHardpointIndex)) &&
                !cfg.availableEquipStrings.Contains(CftEquipName))
            {
                cfg.availableEquipStrings.Add(CftEquipName);
            }
        }

        internal static void PadRecommendedArraysForFullInfo(LoadoutConfigurator cfg)
        {
            if (cfg == null || cfg.equips == null) return;
            PadStringArrayIfNeeded(cfg, cfg.equips.Length);
        }

        private static void PadStringArrayIfNeeded(LoadoutConfigurator cfg, int minLength)
        {
            string[] recShort = cfg.recommendedEquipShortnames;
            if (recShort != null && recShort.Length < minLength)
            {
                var padded = new string[minLength];
                Array.Copy(recShort, padded, recShort.Length);
                cfg.recommendedEquipShortnames = padded;
            }

            string[] recIds = cfg.recommendedEquipIds;
            if (recIds != null && recIds.Length < minLength)
            {
                var padded = new string[minLength];
                Array.Copy(recIds, padded, recIds.Length);
                cfg.recommendedEquipIds = padded;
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
        private static void Prefix(LoadoutConfigurator __instance, CampaignSave campaignSave)
        {
            try
            {
                F16LoadoutPatch.EnsureF16Upgraded();
                F16LoadoutPatch.EnsureStoresUnlockedInSave(campaignSave);
                F16LoadoutPatch.PrepareConfiguratorForF16(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error upgrading F-16 in LoadoutConfigurator.Initialize Prefix: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(WeaponManager), "Awake")]
    internal static class WeaponManager_Awake_F16Cft_Patch
    {
        private static void Prefix(WeaponManager __instance)
        {
            try
            {
                F16LoadoutPatch.EnsureLocalCftHardpoint(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error ensuring F-16 CFT hardpoint in WeaponManager.Awake: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(WeaponManager), "EquipWeapons")]
    internal static class WeaponManager_EquipWeapons_F16Cft_Patch
    {
        private static void Prefix(WeaponManager __instance)
        {
            try
            {
                F16LoadoutPatch.EnsureLocalCftHardpoint(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error ensuring F-16 CFT hardpoint in WeaponManager.EquipWeapons: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(HPConfiguratorFullInfo), "UpdateUI")]
    internal static class HPConfiguratorFullInfo_UpdateUI_F16Cft_Patch
    {
        private static void Prefix(HPConfiguratorFullInfo __instance)
        {
            if (__instance != null && __instance.configurator != null)
            {
                F16LoadoutPatch.PadRecommendedArraysForFullInfo(__instance.configurator);
            }
        }
    }
}
