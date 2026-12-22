using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using VTNetworking;

namespace CustomAircraftAdapter
{
    internal sealed class AircraftProfile
    {
        public readonly string VehicleName;
        public readonly string DisplayTag;
        public readonly string CampaignPrefix;
        public readonly string StandaloneCampaignId;
        public readonly string StandaloneTitle;
        public readonly string StandaloneDescription;

        public AircraftProfile(
            string vehicleName,
            string displayTag,
            string campaignPrefix,
            string standaloneTitle,
            string standaloneDescription)
        {
            VehicleName = vehicleName;
            DisplayTag = displayTag;
            CampaignPrefix = campaignPrefix;
            StandaloneCampaignId = campaignPrefix + "standalone";
            StandaloneTitle = standaloneTitle;
            StandaloneDescription = standaloneDescription;
        }
    }

    /// <summary>
    /// Thread-local stack of active VTResources.SetupExternalVehicle scopes.
    /// HarmonyX on VTOL VR's Mono runtime throws PlatformNotSupportedException on `out/ref __state`
    /// (stub System.Reflection.Emit.ILGeneration.dll), so Prefix/Postfix/Finalizer coordinate here.
    /// </summary>
    internal static class SetupScopeTracker
    {
        private sealed class Scope
        {
            internal readonly PlayerVehicle Vehicle;
            internal bool Active = true;

            internal Scope(PlayerVehicle vehicle)
            {
                Vehicle = vehicle;
            }
        }

        [ThreadStatic] private static List<Scope> scopes;

        internal static PlayerVehicle Current
        {
            get
            {
                if (scopes == null) return null;
                for (int i = scopes.Count - 1; i >= 0; i--)
                {
                    if (scopes[i].Active)
                        return scopes[i].Vehicle;
                }
                return null;
            }
        }

        internal static void Begin(PlayerVehicle pv)
        {
            if (scopes == null)
                scopes = new List<Scope>();
            scopes.Add(new Scope(pv));
        }

        internal static void End(PlayerVehicle pv)
        {
            if (scopes == null) return;
            for (int i = scopes.Count - 1; i >= 0; i--)
            {
                if (scopes[i].Active && ReferenceEquals(scopes[i].Vehicle, pv))
                {
                    scopes[i].Active = false;
                    return;
                }
            }
        }

        internal static void Pop(PlayerVehicle pv)
        {
            if (scopes == null || scopes.Count == 0) return;
            int last = scopes.Count - 1;
            if (ReferenceEquals(scopes[last].Vehicle, pv))
                scopes.RemoveAt(last);
        }

        internal static void Clear()
        {
            if (scopes != null)
                scopes.Clear();
        }
    }

    /// <summary>
    /// Shared registry of supported pre-v1.13 external custom aircraft plus universal v1.13
    /// prefab & DashMapDisplay runtime compatibility fixes (no gameplay/balance modifications).
    /// </summary>
    internal static class LegacyAircraftFix
    {
        public static readonly AircraftProfile[] SupportedAircraft = new AircraftProfile[]
        {
            new AircraftProfile(
                "F-22A",
                "[F-22A]",
                "f22_ws_",
                "[F-22A] Workshop Scenarios",
                "Installed single-player Steam Workshop scenarios adapted for the F-22A Raptor."),

            new AircraftProfile(
                "F-16",
                "[F-16]",
                "f16_ws_",
                "[F-16] Workshop Scenarios",
                "Installed single-player Steam Workshop scenarios adapted for the F-16 Viper."),

            new AircraftProfile(
                "A-10D",
                "[A-10D]",
                "a10_ws_",
                "[A-10D] Workshop Scenarios",
                "Installed single-player Steam Workshop scenarios adapted for the A-10D Warthog.")
        };

        private static readonly HashSet<string> VanillaVehicles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AV-42C",
            "F/A-26B",
            "F-45A",
            "AH-94",
            "T-55",
            "EF-24G"
        };

        /// <summary>
        /// Quietly retrieves a loaded PlayerVehicle by exact vehicleName without triggering
        /// VTResources.GetPlayerVehicle's noisy AV-42C fallback log when not installed/loaded.
        /// </summary>
        public static PlayerVehicle FindPlayerVehicleQuiet(string vehicleName)
        {
            if (string.IsNullOrEmpty(vehicleName))
                return null;

            try
            {
                List<PlayerVehicle> list = VTResources.GetPlayerVehicleList();
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        PlayerVehicle pv = list[i];
                        if (pv != null && string.Equals(pv.vehicleName, vehicleName, StringComparison.OrdinalIgnoreCase))
                        {
                            return pv;
                        }
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        public static bool IsExternalVehicle(PlayerVehicle pv)
        {
            return pv != null && !string.IsNullOrEmpty(pv.vehicleName) && !VanillaVehicles.Contains(pv.vehicleName);
        }

        internal static bool IsSupported(string vehicleName)
        {
            foreach (AircraftProfile profile in SupportedAircraft)
                if (string.Equals(profile.VehicleName, vehicleName, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        public static List<AircraftProfile> GetLoadedSupportedProfiles()
        {
            var loaded = new List<AircraftProfile>();
            for (int i = 0; i < SupportedAircraft.Length; i++)
            {
                if (FindPlayerVehicleQuiet(SupportedAircraft[i].VehicleName) != null)
                {
                    loaded.Add(SupportedAircraft[i]);
                }
            }
            return loaded;
        }

        public static AircraftProfile FindProfileByCampaignId(string campaignId)
        {
            if (string.IsNullOrEmpty(campaignId))
                return null;

            for (int i = 0; i < SupportedAircraft.Length; i++)
            {
                if (campaignId.StartsWith(SupportedAircraft[i].CampaignPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return SupportedAircraft[i];
                }
            }
            return null;
        }

        public static void RepairAllLoadedExternalVehicles()
        {
            try
            {
                List<PlayerVehicle> list = VTResources.GetPlayerVehicleList();
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    PlayerVehicle pv = list[i];
                    if (IsExternalVehicle(pv))
                    {
                        RepairExternalVehicle(pv);
                    }
                }
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error scanning external vehicles for repair: " + ex.Message);
            }
        }

        private static readonly FieldInfo OverriddenResourcesField =
            AccessTools.Field(typeof(VTNetworkManager), "overriddenResources");

        // Setup can nest. Only a registration made by the current setup for the exact
        // bundled asset is eligible; never walk or rewrite the network registry.
        internal static PlayerVehicle SettingUp => SetupScopeTracker.Current;

        private static GameObject NativeReplacement(PlayerVehicle owner, string path, GameObject bundled)
        {
            if (owner == null || !IsSupported(owner.vehicleName) || owner.allEquipPrefabs == null ||
                bundled == null || string.IsNullOrEmpty(path) ||
                !path.StartsWith("Weapons/Missiles/", StringComparison.OrdinalIgnoreCase))
                return null;

            Missile source = bundled.GetComponent<Missile>();
            if (source == null || source.dlzData == null || DlzFix.IsValidV113(source.dlzData))
                return null;

            for (int i = 0; i < owner.allEquipPrefabs.Count; i++)
            {
                GameObject equip = owner.allEquipPrefabs[i];
                if (equip == null) continue;
                var launcher = equip.GetComponent<HPEquipMissileLauncher>();
                if (launcher == null || launcher.ml == null || launcher.ml.missilePrefab != bundled ||
                    !string.Equals(launcher.missileResourcePath, path, StringComparison.OrdinalIgnoreCase))
                    continue;

                GameObject native = Resources.Load<GameObject>(path);
                if (native == null || native == bundled || native.name != bundled.name) return null;
                Missile replacement = native.GetComponent<Missile>();
                return replacement != null && DlzFix.IsValidV113(replacement.dlzData) ? native : null;
            }
            return null;
        }

        internal static bool IsLegacyRegistration(string path, GameObject prefab)
        {
            return SettingUp != null && NativeReplacement(SettingUp, path, prefab) != null;
        }

        // Never write through an equip or missile prefab: both may be shared by other mods.
        internal static bool RepairInstanceResource(PlayerVehicle owner, HPEquipMissileLauncher launcher)
        {
            if (launcher.ml == null || !launcher.ml.transform.IsChildOf(launcher.transform)) return false;
            string path = launcher.missileResourcePath;
            if (string.IsNullOrEmpty(path)) return true;
            if (OverriddenResourcesField == null) return false;

            var overrides = OverriddenResourcesField.GetValue(null) as Dictionary<string, GameObject>;
            if (overrides != null && overrides.TryGetValue(path, out GameObject current) &&
                current != null && current != Resources.Load<GameObject>(path))
                return false;

            GameObject native = NativeReplacement(owner, path, launcher.ml.missilePrefab);
            if (native != null) launcher.ml.missilePrefab = native;
            return true;
        }

        private static bool IsPrivatePrefab(PlayerVehicle owner, GameObject prefab)
        {
            if (prefab == null) return false;
            var vehicles = VTResources.GetPlayerVehicleList();
            if (vehicles == null) return false;
            foreach (PlayerVehicle other in vehicles)
            {
                if (other == null || other == owner) continue;
                if (other.vehiclePrefab == prefab || other.uiOnlyConfiguratorPrefab == prefab ||
                    other.loadoutConfiguratorPrefab == prefab)
                    return false;
            }
            return true;
        }

        public static void RepairExternalVehicle(PlayerVehicle pv)
        {
            if (pv == null) return;
            EnsurePilotCampaignWeaponArraysSized(pv);
            if (!IsSupported(pv.vehicleName)) return;

            DlzFix.TryRepairPlayerVehicle(pv);

            if (IsPrivatePrefab(pv, pv.vehiclePrefab))
            {
                WireDashMapHeightDisplays(pv.vehiclePrefab, pv.vehicleName);
                SanitizeSymmetryIndices(pv.vehiclePrefab, pv.vehicleName);
                MfdDepthFix.RepairExternalVehicleMfds(pv.vehiclePrefab, pv.vehicleName);
            }

            if (IsPrivatePrefab(pv, pv.uiOnlyConfiguratorPrefab))
                RepairConfiguratorPrefab(pv.uiOnlyConfiguratorPrefab, true, pv.vehicleName);
        }

        private static readonly FieldInfo PilotVehicleSavesField =
            AccessTools.Field(typeof(PilotSave), "vehicleSaves");

        /// <summary>
        /// Prevents VTOL VR's startup race from silently wiping hardpoints >= 7 (e.g., F-16C HP7-HP11
        /// = entire left half of the briefing loadout UI, F-22A external wings HP7-HP10, A-10D HP7-HP10).
        /// When PilotSaveManager.LoadPilotsFromFile() runs before custom aircraft finish async-loading,
        /// CampaignSave.LoadFromConfigNode() falls back to AV-42C (hardpointCount = 7) and drops all
        /// weapon entries with idx >= 7. This Postfix expands currentWeapons to fit all saved indices
        /// directly from the raw ConfigNode before anything is lost.
        /// </summary>
        public static void PreserveTruncatedCampaignWeapons(ConfigNode cNode, CampaignSave cs)
        {
            if (cNode == null || cs == null)
                return;

            ConfigNode cwNode = cNode.GetNode("currentWeapons");
            if (cwNode == null)
                return;

            IEnumerable<ConfigNode> rawNodes = cwNode.GetNodes("weapon");
            if (rawNodes == null)
                return;

            List<ConfigNode> wNodes = new List<ConfigNode>(rawNodes);
            if (wNodes.Count == 0)
                return;

            int maxIdx = -1;
            for (int i = 0; i < wNodes.Count; i++)
            {
                ConfigNode wn = wNodes[i];
                if (wn == null || !wn.HasValue("idx"))
                    continue;

                int idx;
                if (int.TryParse(wn.GetValue("idx"), out idx) && idx > maxIdx)
                {
                    maxIdx = idx;
                }
            }

            int oldLen = cs.currentWeapons != null ? cs.currentWeapons.Length : 0;
            if (maxIdx + 1 <= oldLen)
                return;

            string[] expanded = new string[maxIdx + 1];
            if (oldLen > 0)
            {
                Array.Copy(cs.currentWeapons, expanded, oldLen);
            }

            int restored = 0;
            for (int i = 0; i < wNodes.Count; i++)
            {
                ConfigNode wn = wNodes[i];
                if (wn == null || !wn.HasValue("idx"))
                    continue;

                int idx;
                if (!int.TryParse(wn.GetValue("idx"), out idx) || idx < oldLen || idx >= expanded.Length)
                    continue;

                string weapon = wn.HasValue("weapon") ? wn.GetValue("weapon") : null;
                expanded[idx] = weapon;
                if (!string.IsNullOrEmpty(weapon))
                {
                    restored++;
                }
            }

            cs.currentWeapons = expanded;
            Main.Log("Preserved " + restored + " saved weapon(s) across " + expanded.Length +
                     " hardpoints for '" + (cs.vehicleName ?? "?") + "' in campaign '" +
                     (cs.campaignName ?? cs.campaignID ?? "?") +
                     "' (prevented AV-42C " + oldLen + "-hardpoint startup truncation).");
        }

        /// <summary>
        /// Ensures any already-loaded CampaignSave for an external aircraft has currentWeapons
        /// sized to at least pv.hardpointCount once the aircraft finishes loading.
        /// </summary>
        public static void EnsurePilotCampaignWeaponArraysSized(PlayerVehicle pv)
        {
            if (pv == null || string.IsNullOrEmpty(pv.vehicleName) || pv.hardpointCount <= 0)
                return;

            try
            {
                if (PilotSaveManager.pilots == null || PilotVehicleSavesField == null)
                    return;

                foreach (PilotSave pilot in PilotSaveManager.pilots.Values)
                {
                    if (pilot == null) continue;
                    var vSaves = PilotVehicleSavesField.GetValue(pilot) as Dictionary<string, VehicleSave>;
                    if (vSaves == null) continue;

                    VehicleSave vs;
                    if (!vSaves.TryGetValue(pv.vehicleName, out vs) || vs == null || vs.campaignSaves == null)
                        continue;

                    for (int i = 0; i < vs.campaignSaves.Count; i++)
                    {
                        CampaignSave cs = vs.campaignSaves[i];
                        if (cs == null) continue;
                        int curLen = cs.currentWeapons != null ? cs.currentWeapons.Length : 0;
                        if (curLen < pv.hardpointCount)
                        {
                            string[] resized = new string[pv.hardpointCount];
                            if (curLen > 0)
                            {
                                Array.Copy(cs.currentWeapons, resized, curLen);
                            }
                            cs.currentWeapons = resized;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error sizing CampaignSave.currentWeapons for " + pv.vehicleName + ": " + ex.Message);
            }
        }

        private static Sprite cachedBriefingButtonSprite;
        private static readonly string[] SpriteDonors = { "F/A-26B", "F-45A", "AV-42C", "EF-24G" };

        internal static void Cleanup()
        {
            cachedBriefingButtonSprite = null;
            SetupScopeTracker.Clear();
        }

        private static Sprite GetVanillaBriefingButtonSprite()
        {
            if (cachedBriefingButtonSprite != null)
                return cachedBriefingButtonSprite;

            foreach (string donor in SpriteDonors)
            {
                PlayerVehicle pv = FindPlayerVehicleQuiet(donor);
                if (pv == null || pv.uiOnlyConfiguratorPrefab == null)
                    continue;

                LoadoutConfigurator lc = pv.uiOnlyConfiguratorPrefab.GetComponent<LoadoutConfigurator>();
                if (lc == null || lc.fullInfo == null || lc.fullInfo.displayObject == null)
                    continue;

                Transform imgTf = lc.fullInfo.displayObject.transform.Find("EquipButton/Image");
                if (imgTf == null) continue;

                Image img = imgTf.GetComponent<Image>();
                if (img != null && img.sprite != null)
                {
                    cachedBriefingButtonSprite = img.sprite;
                    return cachedBriefingButtonSprite;
                }
            }
            return null;
        }

        public static void RepairConfiguratorPrefab(GameObject configPrefab, bool isBriefing, string vehicleName)
        {
            if (configPrefab == null) return;
            LoadoutConfigurator lc = configPrefab.GetComponent<LoadoutConfigurator>();
            if (lc == null) return;
            RepairConfiguratorInstance(lc, isBriefing, vehicleName);
        }

        public static void RepairConfiguratorInstance(LoadoutConfigurator lc, bool isBriefing, string contextName)
        {
            if (!isBriefing || !IsSupported(contextName) || lc == null ||
                lc.fullInfo == null || lc.fullInfo.displayObject == null)
                return;

            Transform display = lc.fullInfo.displayObject.transform;
            if (!display.IsChildOf(lc.transform)) return;
            RepairActionButton(display.Find("EquipButton"));
            RepairActionButton(display.Find("DetachButton"));
        }

        private static void RepairActionButton(Transform button)
        {
            if (button == null) return;
            RectTransform background = button.Find("Image") as RectTransform;
            RectTransform caption = button.Find("HPTitle (1)") as RectTransform;
            if (background == null || caption == null) return;
            Image image = background.GetComponent<Image>();
            if (image == null) return;

            // Only the pre-v1.11 briefing layout has these leftover 3D hangar bezels.
            // The game owns all button, text, image and interactable state.
            bool legacy = false;
            foreach (MeshRenderer mesh in button.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (mesh == null || (mesh.name != "displayLabel" && mesh.name != "displayLabel (1)"))
                    continue;
                legacy = true;
                mesh.enabled = false;
            }
            if (!legacy) return;

            if (image.sprite == null)
            {
                Sprite donor = GetVanillaBriefingButtonSprite();
                if (donor != null)
                {
                    image.sprite = donor;
                    image.type = Image.Type.Sliced;
                }
            }

            AlignButtonGraphic(background, 0f);
            AlignButtonGraphic(caption, 0.005f);
            if (caption.GetSiblingIndex() < background.GetSiblingIndex())
                caption.SetSiblingIndex(background.GetSiblingIndex());
        }

        private static void AlignButtonGraphic(RectTransform graphic, float offset)
        {
            Vector3 position = graphic.localPosition;
            if (position.x >= 0.45f) return;
            float x = graphic.anchoredPosition.x;
            position.x = (x > 0.45f ? x : 0.51f) + offset;
            graphic.localPosition = position;
        }

        internal static void RepairInitializedConfigurator(LoadoutConfigurator lc)
        {
            if (lc == null || lc.wm == null) return;
            VehicleMaster master = lc.wm.GetComponentInParent<VehicleMaster>();
            PlayerVehicle owner = master != null ? master.playerVehicle : null;
            if (owner == null || !IsSupported(owner.vehicleName)) return;
            GameObject prefab = lc.uiOnly ? owner.uiOnlyConfiguratorPrefab : owner.loadoutConfiguratorPrefab;
            if (!IsPrivatePrefab(owner, prefab)) return;

            EnsureRecommendedArraysSized(lc);
            RepairConfiguratorInstance(lc, lc.uiOnly, owner.vehicleName);
        }

        public static void EnsureRecommendedArraysSized(LoadoutConfigurator lc)
        {
            if (lc == null || lc.equips == null)
                return;

            int needed = lc.equips.Length;
            if (lc.recommendedEquipShortnames != null && lc.recommendedEquipShortnames.Length < needed)
            {
                string[] resized = new string[needed];
                Array.Copy(lc.recommendedEquipShortnames, resized, lc.recommendedEquipShortnames.Length);
                lc.recommendedEquipShortnames = resized;
            }
            if (lc.recommendedEquipIds != null && lc.recommendedEquipIds.Length < needed)
            {
                string[] resized = new string[needed];
                Array.Copy(lc.recommendedEquipIds, resized, lc.recommendedEquipIds.Length);
                lc.recommendedEquipIds = resized;
            }
        }

        private static void SanitizeSymmetryIndices(GameObject root, string vehicleName)
        {
            if (root == null) return;
            WeaponManager wm = root.GetComponent<WeaponManager>();
            if (wm == null || wm.symmetryIndices == null || wm.hardpointTransforms == null)
                return;

            int hpLen = wm.hardpointTransforms.Length;
            for (int i = 0; i < wm.symmetryIndices.Length; i++)
            {
                int sym = wm.symmetryIndices[i];
                if (sym >= hpLen || sym < -1 || sym == i)
                {
                    wm.symmetryIndices[i] = -1;
                    Main.Log("Fixed invalid symmetryIndices[" + i + "] (" + sym + " -> -1) on " + vehicleName + ".");
                }
            }
        }

        public static int WireDashMapHeightDisplays(GameObject root, string contextName)
        {
            if (root == null) return 0;

            int wired = 0;
            DashMapDisplay[] maps = root.GetComponentsInChildren<DashMapDisplay>(true);
            for (int i = 0; i < maps.Length; i++)
            {
                if (maps[i] != null && maps[i].heightDisplay == null)
                {
                    DashMapHeightDisplay hd = maps[i].GetComponentInChildren<DashMapHeightDisplay>(true);
                    if (hd != null)
                    {
                        maps[i].heightDisplay = hd;
                        wired++;
                    }
                }
            }

            if (wired > 0 && !string.IsNullOrEmpty(contextName))
            {
                Main.Log("Wired DashMapDisplay.heightDisplay on " + wired + " map display(s) for " + contextName + ".");
            }
            return wired;
        }
    }

    [HarmonyPatch(typeof(VTNetworkManager), "RegisterOverrideResource")]
    internal static class VTNetworkManager_RegisterOverrideResource_Patch
    {
        private static bool Prefix(string path, GameObject prefab)
        {
            try
            {
                // Decline just the stale registration. Any existing override stays in place.
                return !LegacyAircraftFix.IsLegacyRegistration(path, prefab);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error checking legacy resource '" + path + "': " + ex.Message);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(CampaignSave), "LoadFromConfigNode")]
    internal static class CampaignSave_LoadFromConfigNode_HardpointFix_Patch
    {
        private static void Postfix(ConfigNode cNode, CampaignSave __result)
        {
            try
            {
                LegacyAircraftFix.PreserveTruncatedCampaignWeapons(cNode, __result);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error preserving campaign saved hardpoints: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(VTResources), "SetupExternalVehicle")]
    internal static class VTResources_SetupExternalVehicle_Patch
    {
        [HarmonyPriority(Priority.Last)]
        private static void Prefix(PlayerVehicle pv)
        {
            SetupScopeTracker.Begin(pv);
        }

        private static void Finalizer(PlayerVehicle pv)
        {
            SetupScopeTracker.Pop(pv);
        }

        [HarmonyPriority(Priority.First)]
        private static void Postfix(PlayerVehicle pv)
        {
            // Limit the registration scope to the game call, not downstream mod handlers.
            SetupScopeTracker.End(pv);
            try
            {
                if (LegacyAircraftFix.IsExternalVehicle(pv))
                {
                    LegacyAircraftFix.RepairExternalVehicle(pv);
                    WorkshopCampaignAdapter.OnVehicleReady(pv);
                }
            }
            catch (Exception ex)
            {
                Main.LogError("Error repairing external vehicle in SetupExternalVehicle Postfix: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(DashMapDisplay), "OnLoadVehicleData")]
    internal static class DashMapDisplay_OnLoadVehicleData_Patch
    {
        private static bool Prefix(DashMapDisplay __instance, ConfigNode vDataNode)
        {
            try
            {
                if (__instance == null)
                    return true;

                if (__instance.heightDisplay == null)
                {
                    __instance.heightDisplay = __instance.GetComponentInChildren<DashMapHeightDisplay>(true);
                }

                // If a custom aircraft genuinely has no DashMapHeightDisplay child at all, prevent
                // DashMapDisplay.OnLoadVehicleData from dereferencing null heightDisplay.SetColorMode(...)
                if (__instance.heightDisplay == null && vDataNode != null)
                {
                    ConfigNode node = vDataNode.GetNode("DashMapDisplay");
                    if (node != null && node.HasValue("colorMode"))
                    {
                        Main.LogWarn("DashMapDisplay on '" + __instance.gameObject.name + "' has no DashMapHeightDisplay; skipping colorMode restore to avoid NRE.");
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                Main.LogWarn("DashMapDisplay.OnLoadVehicleData guard failed: " + ex.Message);
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(LoadoutConfigurator), "Initialize")]
    internal static class LoadoutConfigurator_Initialize_ButtonFix_Patch
    {
        private static void Postfix(LoadoutConfigurator __instance)
        {
            try
            {
                LegacyAircraftFix.RepairInitializedConfigurator(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error repairing LoadoutConfigurator buttons in Initialize Postfix: " + ex.Message);
            }
        }
    }
}
