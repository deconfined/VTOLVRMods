using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using VTNetworking;

namespace A10RealismMod
{
    /// <summary>
    /// Modern A-10C+ realism loadout expansion for the A-10D Warthog mod (3421380376):
    /// Additions:
    /// - GBU-38 x2 and GBU-38 x3 (TER-9A) JDAM racks (HP 3,4,7,8)
    /// - Centerline HP 11 (real Sta 6, 5,000 lb) GPS bomb clearance (GBU-31, GBU-38 x1, GBU-39 x4)
    /// - 19-shot APKWS x19 and Hydra-70 x19 rocket pods (HP 3,4,7,8)
    /// - Dual AIM-9X (AIM-9+) x2 DRA rails (HP 1,10)
    /// - AN/AAQ-33 Sniper XR targeting pod with extra ultra-narrow optical zoom step (HP 2,9)
    /// - Litening TGP expanded to HP 2,9; AN/ALQ-184 ECM jammer expanded to HP 1,10
    /// Realistic station limits (keeping SideARM & CAGM-6 for versatility):
    /// - 2,000 lb bombs (GBU-31, GBU-10, Mk-84) restricted to the three 5,000 lb heavy pylons (HP 4,7,11)
    /// - Triple 500 lb racks (Mk-82 x3, Mk-82AIR x3) removed from tight belly HP 5,6 to prevent centerline clipping
    /// Completely decoupled from CustomAircraftAdapter; contains zero assets/code from any original mod.
    /// </summary>
    internal static class A10LoadoutPatch
    {
        public const string A10VehicleName = "A-10D";
        private const string EquipPrefix = "a10_ext_";
        private const string SniperEquipName = "a10_ext_sniper_tgp";
        private const float SniperExtraZoomFovDeg = 0.8f;

        private static PlayerVehicle owner;
        private static GameObject ownerPrefab;
        private static List<GameObject> ownerEquips;
        private static List<GameObject> externalEquips;
        private static bool upgrading;
        private static GameObject prefabContainer;
        private static readonly List<string> LocalPaths = new List<string>();
        private static readonly List<string> NetworkPaths = new List<string>();
        private static readonly List<GameObject> AddedEquipClones = new List<GameObject>();
        private static readonly Dictionary<HPEquippable, string> OriginalStations = new Dictionary<HPEquippable, string>();
        private static readonly System.Reflection.MethodInfo CreateDictionary =
            AccessTools.Method(typeof(PlayerVehicle), "CreateEquipDictionary");

        public static void Cleanup()
        {
            SniperZoomOwner.RestoreAll();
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

            foreach (var entry in OriginalStations)
            {
                if (entry.Key != null) entry.Key.allowedHardpoints = entry.Value;
            }
            OriginalStations.Clear();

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

        public static PlayerVehicle TryGetA10Vehicle()
        {
            return FindPlayerVehicleQuiet(A10VehicleName);
        }

        public static bool EnsureA10Upgraded(PlayerVehicle a10Override = null)
        {
            if (upgrading) return false;
            upgrading = true;
            try
            {
                PlayerVehicle a10 = a10Override != null ? a10Override : TryGetA10Vehicle();
                if (a10 == null) return false;
                GameObject prefab = a10.vehiclePrefab;
                if (!ReferenceEquals(owner, null))
                {
                    if (owner == a10 && prefab != null && ownerPrefab == prefab &&
                        ownerEquips == a10.allEquipPrefabs && ownerEquips.Count > 0 && prefabContainer != null)
                        return true;

                    A10EnginePatch.Cleanup();
                    Cleanup();
                }

                if (prefab == null || a10.allEquipPrefabs == null || a10.allEquipPrefabs.Count == 0)
                    return false;
                foreach (GameObject equip in a10.allEquipPrefabs)
                    if (equip == null) return false;

                WeaponManager wm = prefab.GetComponent<WeaponManager>();
                string resBase = wm != null && !string.IsNullOrEmpty(wm.resourcePath)
                    ? wm.resourcePath : a10.equipsResourcePath;
                if (string.IsNullOrEmpty(resBase) || CreateDictionary == null) return false;

                ExternalVehicleInfo extInfo = prefab.GetComponent<ExternalVehicleInfo>();
                owner = a10;
                ownerPrefab = prefab;
                ownerEquips = a10.allEquipPrefabs;
                externalEquips = extInfo != null ? extInfo.allEquipPrefabs : null;
                // A replacement vehicle can have cached entries from a shared prefab list.
                CreateDictionary.Invoke(a10, null);
                A10EnginePatch.EnsureApplied(a10);
                ApplyUpgrade(a10, extInfo, resBase);
                return true;
            }
            catch
            {
                A10EnginePatch.Cleanup();
                Cleanup();
                throw;
            }
            finally
            {
                upgrading = false;
            }
        }

        private static void ApplyUpgrade(PlayerVehicle a10, ExternalVehicleInfo extInfo, string resBase)
        {
            EnsureContainer();

            // 1. Update existing A-10C+ station clearances (heavy 2,000 lb -> 4,7,11; centerline HP11 GPS;
            //    prevent belly HP 5,6 triple-rack clipping; flexible pod stations; preserve SideARM & CAGM-6)
            UpdateExistingStations(a10);

            int added = 0;

            // 2. TER-9A GBU-38 x2 & x3 JDAM racks (HP 3,4,7,8) from stock F/A-26B racks (identical geometry!)
            GameObject gbu38x2Src = LoadStockEquip("F/A-26B", "fa26_gbu38x2", "HPEquips/AFighter/fa26_gbu38x2");
            if (gbu38x2Src != null)
            {
                added += CloneSimpleStore(a10, extInfo, resBase, gbu38x2Src, "a10_ext_gbu38x2",
                    "3,4,7,8", "GBU-38 Bomb x2", "GBU-38",
                    "Dual rack carrying two 500 lb GPS-guided JDAM bombs.", alignTopFlush: false);
            }

            GameObject gbu38x3Src = LoadStockEquip("F/A-26B", "fa26_gbu38x3", "HPEquips/AFighter/fa26_gbu38x3");
            if (gbu38x3Src != null)
            {
                added += CloneSimpleStore(a10, extInfo, resBase, gbu38x3Src, "a10_ext_gbu38x3",
                    "3,4,7,8", "GBU-38 Bomb x3", "GBU-38",
                    "TER-9A triple rack carrying three 500 lb GPS-guided JDAM bombs.", alignTopFlush: false);
            }

            // 3. 19-shot APKWS x19 & Hydra-70 x19 pods (HP 3,4,7,8) from stock VTOL VR resources
            GameObject apkws19Src = LoadStockEquip("AH-94", "apkws-x19", "HPEquips/AH-94/apkws-x19");
            if (apkws19Src != null)
            {
                added += CloneSimpleStore(a10, extInfo, resBase, apkws19Src, "a10_ext_apkwsx19",
                    "3,4,7,8", "AGM-27 APKWS x19", "AGM-27",
                    "19-tube LAU-61 pod firing laser-guided 70mm APKWS precision rockets.", alignTopFlush: true);
            }
            else
            {
                Main.LogWarn("Stock HPEquips/AH-94/apkws-x19 not available; skipping APKWS x19.");
            }

            GameObject h70x19Src = LoadStockEquip("AV-42C", "h70-x19", "HPEquips/VTOL/h70-x19");
            if (h70x19Src != null)
            {
                added += CloneSimpleStore(a10, extInfo, resBase, h70x19Src, "a10_ext_h70x19",
                    "3,4,7,8", "Hydra-70 x19 Rocket Pod", "Hydra70",
                    "19-tube LAU-61 unguided 70mm Hydra rocket pod.", alignTopFlush: false);
            }

            // 4. Dual AIM-9X (AIM-9+) x2 on A-10's own DRA rail (HP 1,10) for millimeter-exact fit
            added += CloneAim9XDual(a10, extInfo, resBase);

            // 5. AN/AAQ-33 Sniper XR targeting pod (HP 2,9) cloned from A-10's own pod mount
            //    with extended optical lock range & extra Sniper XR high-magnification zoom step
            added += BuildSniperTgp(a10, extInfo, resBase);

            CreateDictionary.Invoke(a10, null);
            Main.Log("A-10C+ realism expansion ready: added " + added + " stores (" +
                     a10.allEquipPrefabs.Count + " total equips).");
        }

        private static void UpdateExistingStations(PlayerVehicle a10)
        {
            // Centerline HP 11 (real Sta 6, 5,000 lb) GPS bomb clearance + 2,000 lb heavy station limits (4,7,11)
            SetAllowedHardpoints(a10, "warthog_gbu31", "4,7,11");
            SetAllowedHardpoints(a10, "warthog_gbu10", "4,7,11");
            SetAllowedHardpoints(a10, "warthog_mk84x1", "4,7,11");

            SetAllowedHardpoints(a10, "warthog_gbu38x1", "3,4,5,6,7,8,11");
            SetAllowedHardpoints(a10, "warthog_gbu39x4", "3,4,5,6,7,8,11");

            // Prevent triple 500 lb racks from clipping into centerline HP 11 on tight belly stations HP 5,6
            SetAllowedHardpoints(a10, "warthog_mk82x3", "3,4,7,8");
            SetAllowedHardpoints(a10, "warthog_mk82HDx3", "3,4,7,8");

            // Realistic dual-side pod flexibility (TGP on Sta 2 or 10; ALQ-184 jammer on Sta 1 or 11)
            SetAllowedHardpoints(a10, "warthog_tgp", "2,9");
            SetAllowedHardpoints(a10, "a10_jammer", "1,10");
        }

        private static void SetAllowedHardpoints(PlayerVehicle pv, string equipName, string allowedHps)
        {
            GameObject go = pv.GetEquipPrefab(equipName);
            if (go == null) return;
            HPEquippable eq = go.GetComponent<HPEquippable>();
            if (eq != null)
            {
                if (!OriginalStations.ContainsKey(eq)) OriginalStations.Add(eq, eq.allowedHardpoints);
                eq.allowedHardpoints = allowedHps;
            }
        }

        private static int CloneAim9XDual(PlayerVehicle a10, ExternalVehicleInfo extInfo, string resBase)
        {
            const string newEquipName = "a10_ext_aim9x_x2";
            if (a10.GetEquipPrefab(newEquipName) != null)
                return 0;

            GameObject srcRail = a10.GetEquipPrefab("warthog_aim9x2");
            GameObject aim9xMissile = Resources.Load<GameObject>("Weapons/Missiles/AIM-9+");
            if (srcRail == null || aim9xMissile == null)
                return 0;

            GameObject clone = UnityEngine.Object.Instantiate(srcRail, prefabContainer.transform, false);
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

            hpml.allowedHardpoints = "1,10";
            hpml.localize = false;
            hpml.fullName = "AIM-9X Sidewinder x2";
            hpml.shortName = "AIM-9X";
            hpml.description = "Dual DRA rail carrying two high-off-boresight AIM-9X IR air-to-air missiles for self-defense.";
            hpml.missileResourcePath = "Weapons/Missiles/AIM-9+";
            hpml.perMissileCost = Mathf.Max(hpml.perMissileCost, 400f);

            if (hpml.ml != null)
            {
                hpml.ml.missilePrefab = aim9xMissile;
                hpml.ml.openAndCloseBayOnLaunch = false;
            }

            Missile mComp = aim9xMissile.GetComponent<Missile>();
            if (hpml.dlz != null && mComp != null && mComp.dlzData != null)
            {
                hpml.dlz.missileDlzData = mComp.dlzData;
            }

            RegisterEquip(a10, extInfo, resBase, clone);
            return 1;
        }

        private static int BuildSniperTgp(PlayerVehicle a10, ExternalVehicleInfo extInfo, string resBase)
        {
            if (a10.GetEquipPrefab(SniperEquipName) != null)
                return 0;

            GameObject srcTgp = a10.GetEquipPrefab("warthog_tgp");
            if (srcTgp == null)
                return 0;

            GameObject clone = UnityEngine.Object.Instantiate(srcTgp, prefabContainer.transform, false);
            clone.name = SniperEquipName;
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;

            HPEquipOpticalTargeter eqTgp = clone.GetComponent<HPEquipOpticalTargeter>();
            if (eqTgp == null)
            {
                UnityEngine.Object.Destroy(clone);
                return 0;
            }

            eqTgp.allowedHardpoints = "2,9";
            eqTgp.localize = false;
            eqTgp.fullName = "AN/AAQ-33 Sniper XR Targeting Pod";
            eqTgp.shortName = "SNIPER";
            eqTgp.description = "Advanced long-range electro-optical/IR targeting pod with extended lock range and high-magnification zoom.";
            eqTgp.unitCost = Mathf.Max(eqTgp.unitCost, 16000f);

            OpticalTargeter ot = eqTgp.targeter ?? clone.GetComponentInChildren<OpticalTargeter>(true);
            if (ot != null)
            {
                ot.maxLockingDistance = Mathf.Max(ot.maxLockingDistance, 30000f);
                if (ot.actorLockingSizeRequirement > 0.01f)
                    ot.actorLockingSizeRequirement *= 0.70f;
            }

            RegisterEquip(a10, extInfo, resBase, clone);
            return 1;
        }

        /// <summary>
        /// When the Sniper XR pod is equipped on the A-10C+, append an extra ultra-narrow
        /// high-magnification zoom step (0.8 deg) to TargetingMFDPage.fovs.
        /// </summary>
        public static void ApplySniperZoomIfEquipped(HPEquipOpticalTargeter tgp)
        {
            if (tgp == null || tgp.gameObject == null || tgp.gameObject.name == null)
                return;

            if (tgp.gameObject.name.IndexOf(SniperEquipName, StringComparison.OrdinalIgnoreCase) < 0)
                return;

            Transform root = tgp.transform.root;
            if (root == null) return;

            TargetingMFDPage[] pages = root.GetComponentsInChildren<TargetingMFDPage>(true);
            for (int i = 0; i < pages.Length; i++)
            {
                TargetingMFDPage page = pages[i];
                if (page == null || page.fovs == null || page.fovs.Length == 0)
                    continue;

                bool alreadyHasExtra = false;
                for (int f = 0; f < page.fovs.Length; f++)
                {
                    if (page.fovs[f] <= SniperExtraZoomFovDeg + 0.05f)
                    {
                        alreadyHasExtra = true;
                        break;
                    }
                }

                if (!alreadyHasExtra)
                {
                    float[] updated = new float[page.fovs.Length + 1];
                    Array.Copy(page.fovs, updated, page.fovs.Length);
                    updated[page.fovs.Length] = SniperExtraZoomFovDeg;
                    SniperZoomOwner.Apply(tgp, page, updated);
                    Main.Log("Added Sniper XR ultra-narrow zoom (" + SniperExtraZoomFovDeg + " deg) to A-10 TargetingMFDPage.");
                }
            }
        }

        private static int CloneSimpleStore(
            PlayerVehicle a10,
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
            if (a10.GetEquipPrefab(newEquipName) != null)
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

            RegisterEquip(a10, extInfo, resBase, clone);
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
            if (Mathf.Abs(deltaY) > 0.03f)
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

        private static void RegisterEquip(PlayerVehicle a10, ExternalVehicleInfo extInfo, string resBase, GameObject clone)
        {
            AddedEquipClones.Add(clone);
            a10.allEquipPrefabs.Add(clone);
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
            prefabContainer = new GameObject("A10RealismMod_EquipPrefabs");
            prefabContainer.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(prefabContainer);
        }

        private static List<string> GetAddedEquipNames(PlayerVehicle a10)
        {
            var names = new List<string>();
            if (a10 == null || a10.allEquipPrefabs == null) return names;
            for (int i = 0; i < a10.allEquipPrefabs.Count; i++)
            {
                GameObject eq = a10.allEquipPrefabs[i];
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
            if (campaign == null || !string.Equals(campaign.vehicle, A10VehicleName, StringComparison.OrdinalIgnoreCase))
                return;

            if (!EnsureA10Upgraded()) return;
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
            if (save == null || !string.Equals(save.vehicleName, A10VehicleName, StringComparison.OrdinalIgnoreCase))
                return;

            if (!EnsureA10Upgraded()) return;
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

    internal sealed class SniperZoomOwner : MonoBehaviour
    {
        private struct Change
        {
            internal TargetingMFDPage Page;
            internal float[] Original;
            internal float[] Applied;
        }

        private static readonly List<SniperZoomOwner> Active = new List<SniperZoomOwner>();
        private readonly List<Change> changes = new List<Change>();
        private HPEquipOpticalTargeter equipment;

        // GetComponent can still return a retired owner until the end of the frame.
        internal static SniperZoomOwner FindOwner(HPEquippable tgp)
        {
            foreach (SniperZoomOwner owner in Active)
                if (owner != null && owner.equipment == tgp) return owner;
            return null;
        }

        internal static void Apply(HPEquipOpticalTargeter tgp, TargetingMFDPage page, float[] updated)
        {
            SniperZoomOwner owner = FindOwner(tgp);
            if (owner == null)
            {
                owner = tgp.gameObject.AddComponent<SniperZoomOwner>();
                owner.equipment = tgp;
                Active.Add(owner);
            }
            owner.changes.Add(new Change { Page = page, Original = page.fovs, Applied = updated });
            page.fovs = updated;
        }

        internal static void RestoreAll()
        {
            for (int i = Active.Count - 1; i >= 0; i--)
                if (Active[i] != null) Active[i].Restore();
            Active.Clear();
        }

        private void Update()
        {
            if (equipment == null || !equipment.isActiveAndEnabled || !equipment.isEquipped)
                Restore();
        }

        private void OnDisable()
        {
            Restore();
        }

        internal void Restore()
        {
            if (changes.Count == 0) return;
            for (int i = changes.Count - 1; i >= 0; i--)
            {
                Change change = changes[i];
                if (change.Page != null && change.Page.fovs == change.Applied)
                    change.Page.fovs = change.Original;
            }
            changes.Clear();
            Active.Remove(this);
            equipment = null;
            Destroy(this);
        }
    }

    [HarmonyPatch(typeof(HPEquippable), nameof(HPEquippable.OnUnequip))]
    internal static class HPEquippable_OnUnequip_Patch
    {
        private static void Postfix(HPEquippable __instance)
        {
            if (__instance is HPEquipOpticalTargeter && __instance != null)
            {
                SniperZoomOwner owner = SniperZoomOwner.FindOwner(__instance);
                if (owner != null) owner.Restore();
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
                if (pv != null && string.Equals(pv.vehicleName, A10LoadoutPatch.A10VehicleName, StringComparison.OrdinalIgnoreCase))
                {
                    A10LoadoutPatch.EnsureA10Upgraded(pv);
                }
            }
            catch (Exception ex)
            {
                Main.LogError("Error upgrading A-10D in SetupExternalVehicle Postfix: " + ex);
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
                A10LoadoutPatch.EnsureStoresUnlockedInCampaign(__result);
            }
            catch (Exception ex)
            {
                Main.LogError("Error unlocking A-10C+ realism stores on loaded campaign: " + ex);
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
                A10LoadoutPatch.EnsureA10Upgraded();
                A10LoadoutPatch.EnsureStoresUnlockedInSave(campaignSave);
            }
            catch (Exception ex)
            {
                Main.LogError("Error upgrading A-10D in LoadoutConfigurator.Initialize Prefix: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(HPEquipOpticalTargeter), "OnEquip")]
    internal static class HPEquipOpticalTargeter_OnEquip_Patch
    {
        private static void Postfix(HPEquipOpticalTargeter __instance)
        {
            try
            {
                A10LoadoutPatch.ApplySniperZoomIfEquipped(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error applying Sniper XR zoom on A-10D: " + ex);
            }
        }
    }
}
