using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace CustomAircraftAdapter
{
    /// <summary>
    /// Adapts installed single-player Steam Workshop campaigns and standalone scenarios in memory
    /// for every loaded supported custom aircraft (F-22A, F-16, A-10D) without touching any files on disk.
    /// </summary>
    internal static class WorkshopCampaignAdapter
    {
        private struct AdaptedCampaignMeta
        {
            public LODCampaignInfo Lod;
            public string FilePath;
            public Dictionary<string, string> StandaloneFiles;
        }

        private static readonly FieldInfo CustomCampaignsLodField =
            AccessTools.Field(typeof(VTResources), "customCampaignsLOD");

        private static readonly Dictionary<AircraftProfile, Dictionary<string, AdaptedCampaignMeta>> AdaptedCampaigns =
            new Dictionary<AircraftProfile, Dictionary<string, AdaptedCampaignMeta>>();

        private static readonly HashSet<string> LoggedVehicles =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static bool loggedMissingWorkshopDir;

        public static void Cleanup()
        {
            RemoveRegistrations(GetCustomCampaignsDict());
            LoggedVehicles.Clear();
            loggedMissingWorkshopDir = false;
        }

        private static void RemoveRegistrations(
            Dictionary<string, LODCampaignInfo> customCampaigns,
            AircraftProfile onlyProfile = null)
        {
            if (customCampaigns != null)
            {
                foreach (var registrations in AdaptedCampaigns)
                {
                    if (onlyProfile != null && registrations.Key != onlyProfile)
                        continue;

                    // The game or another mod may have reused an ID since our last scan.
                    foreach (var entry in registrations.Value)
                    {
                        if (customCampaigns.TryGetValue(entry.Key, out var current) &&
                            ReferenceEquals(current, entry.Value.Lod))
                            customCampaigns.Remove(entry.Key);
                    }
                }
            }

            if (onlyProfile == null)
                AdaptedCampaigns.Clear();
            else
                AdaptedCampaigns.Remove(onlyProfile);
        }

        internal static Dictionary<string, LODCampaignInfo> GetCustomCampaignsDict()
        {
            if (CustomCampaignsLodField == null) return null;
            return CustomCampaignsLodField.GetValue(null) as Dictionary<string, LODCampaignInfo>;
        }

        internal static List<string> GetVehicleEquipNames(PlayerVehicle pv)
        {
            var names = new List<string>();
            if (pv != null && pv.allEquipPrefabs != null)
            {
                for (int i = 0; i < pv.allEquipPrefabs.Count; i++)
                {
                    GameObject eq = pv.allEquipPrefabs[i];
                    if (eq != null && !string.IsNullOrEmpty(eq.name) && !names.Contains(eq.name))
                        names.Add(eq.name);
                }
            }
            return names;
        }

        internal static string GetWorkshopContentDir()
        {
            string path = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "..", "workshop", "content", "667970"));
            if (Directory.Exists(path))
                return path;

            string fallback = @"C:\Program Files (x86)\Steam\steamapps\workshop\content\667970";
            if (Directory.Exists(fallback))
                return fallback;

            return null;
        }

        internal static ConfigNode ReadConfig(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return null;

            if (filePath.EndsWith(".vtcb", StringComparison.OrdinalIgnoreCase) ||
                filePath.EndsWith(".vtsb", StringComparison.OrdinalIgnoreCase))
            {
                return VTSteamWorkshopUtils.ReadWorkshopConfig(filePath);
            }

            return ConfigNode.LoadFromFile(filePath, true);
        }

        private static ConfigNode ReadAdaptableConfig(string path, AircraftProfile profile, out bool multiplayer)
        {
            multiplayer = false;
            ConfigNode node = ReadConfig(path);
            if (node == null)
                return null;

            ConfigNodeUtils.TryParseValue(node, "multiplayer", ref multiplayer);
            if (multiplayer || string.Equals(node.GetValue("vehicle"), profile.VehicleName, StringComparison.OrdinalIgnoreCase))
                return null;

            return node;
        }

        private static string[] GetWorkshopItemDirs()
        {
            string wsDir = GetWorkshopContentDir();
            if (string.IsNullOrEmpty(wsDir))
            {
                if (!loggedMissingWorkshopDir)
                {
                    Main.LogWarn("VTOL VR Steam Workshop folder (667970) not found.");
                    loggedMissingWorkshopDir = true;
                }
                return null;
            }
            return Directory.GetDirectories(wsDir);
        }

        public static void RegisterAdaptedWorkshopCampaigns()
        {
            RegisterAdaptedWorkshopCampaigns(repairVehicles: true);
        }

        internal static void RegisterAdaptedWorkshopCampaigns(bool repairVehicles)
        {
            if (Main.Instance == null)
                return;

            // Awake may run before the first LOD load, or after it on a mod reload.
            var customCampaigns = GetCustomCampaignsDict();
            RemoveRegistrations(customCampaigns);
            if (customCampaigns == null)
                return;

            string[] itemDirs = null;
            foreach (var profile in LegacyAircraftFix.SupportedAircraft)
            {
                PlayerVehicle pv = LegacyAircraftFix.FindPlayerVehicleQuiet(profile.VehicleName);
                if (pv == null)
                    continue;

                if (itemDirs == null)
                {
                    itemDirs = GetWorkshopItemDirs();
                    if (itemDirs == null)
                        return;
                }
                if (repairVehicles)
                    LegacyAircraftFix.RepairExternalVehicle(pv);
                RegisterForProfile(profile, pv, customCampaigns, itemDirs);
            }
        }

        internal static void OnVehicleReady(PlayerVehicle pv)
        {
            if (pv == null || Main.Instance == null)
                return;

            foreach (var profile in LegacyAircraftFix.SupportedAircraft)
            {
                if (!string.Equals(profile.VehicleName, pv.vehicleName, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Setup may finish before the vehicle is visible in GetPlayerVehicleList.
                var customCampaigns = GetCustomCampaignsDict();
                RemoveRegistrations(customCampaigns, profile);
                if (customCampaigns == null)
                    return;

                var itemDirs = GetWorkshopItemDirs();
                if (itemDirs != null)
                    RegisterForProfile(profile, pv, customCampaigns, itemDirs);
                return;
            }
        }

        private static void RegisterForProfile(
            AircraftProfile profile,
            PlayerVehicle pv,
            Dictionary<string, LODCampaignInfo> customCampaigns,
            string[] itemDirs)
        {

            List<string> equipNames = GetVehicleEquipNames(pv);
            if (equipNames.Count == 0)
                return;

            string equipsStr = ConfigNodeUtils.WriteList(equipNames);
            var standaloneLodScenarios = new List<LODScenarioInfo>();

            var standaloneFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var registrations = new Dictionary<string, AdaptedCampaignMeta>(customCampaigns.Comparer);
            bool canAddStandalone = !customCampaigns.ContainsKey(profile.StandaloneCampaignId);

            bool firstLog = !LoggedVehicles.Contains(profile.VehicleName);
            int addedCampaigns = 0;
            int skippedMp = 0;

            for (int d = 0; d < itemDirs.Length; d++)
            {
                string itemDir = itemDirs[d];
                string wsId = Path.GetFileName(itemDir);

                try
                {
                    string vtcPath = FindTopLevelCampaignFile(itemDir);
                    if (!string.IsNullOrEmpty(vtcPath))
                    {
                        string newId = profile.CampaignPrefix + wsId;
                        if (customCampaigns.ContainsKey(newId))
                            continue;

                        ConfigNode node = ReadAdaptableConfig(vtcPath, profile, out bool isMp);
                        if (node == null)
                        {
                            if (isMp) skippedMp++;
                            continue;
                        }

                        string origName = node.GetValue("campaignName");
                        if (string.IsNullOrEmpty(origName))
                            origName = Path.GetFileNameWithoutExtension(vtcPath);

                        string origVeh = node.GetValue("vehicle") ?? "";
                        string newName = profile.DisplayTag + " " + origName;
                        string origDesc = node.GetValue("description") ?? "";
                        string newDesc = "[Adapted for " + profile.VehicleName + " from " +
                                         (string.IsNullOrEmpty(origVeh) ? "Workshop" : origVeh) + "]\n" + origDesc;

                        node.SetValue("campaignID", newId);
                        node.SetValue("campaignName", newName);
                        node.SetValue("description", newDesc);
                        node.SetValue("vehicle", profile.VehicleName);
                        node.SetValue("startingEquips", equipsStr);
                        node.SetValue("availability", "All_Available");

                        LODCampaignInfo lod = new LODCampaignInfo(node, vtcPath);
                        lod.isWorkshop = false;
                        lod.multiplayer = false;
                        lod.vehicle = profile.VehicleName;
                        lod.campaignID = newId;
                        lod.campaignName = newName;
                        lod.weaponsOnStart = new List<string>(equipNames);
                        lod.availability = VTCampaignInfo.AvailabilityModes.All_Available;

                        if (lod.scenarios == null || lod.scenarios.Count == 0)
                            continue;

                        for (int s = 0; s < lod.scenarios.Count; s++)
                        {
                            LODScenarioInfo lsi = lod.scenarios[s];
                            if (lsi == null) continue;
                            lsi.vehicle = profile.VehicleName;
                            lsi.campaignID = newId;
                            lsi.equipmentOnComplete = new List<string>();
                            if (lsi.baseBudget < 100000f)
                                lsi.baseBudget = 100000f;
                        }

                        registrations.Add(newId, new AdaptedCampaignMeta { Lod = lod, FilePath = vtcPath });
                        addedCampaigns++;
                    }
                    else if (canAddStandalone)
                    {
                        string vtsPath = FindStandaloneScenarioFile(itemDir);
                        if (string.IsNullOrEmpty(vtsPath))
                            continue;

                        ConfigNode sNode = ReadAdaptableConfig(vtsPath, profile, out bool isMp);
                        if (sNode == null)
                        {
                            if (isMp) skippedMp++;
                            continue;
                        }

                        string scenarioId = wsId;
                        sNode.SetValue("scenarioID", scenarioId);
                        sNode.SetValue("campaignID", profile.StandaloneCampaignId);
                        sNode.SetValue("vehicle", profile.VehicleName);

                        var lsi = new LODScenarioInfo(null, sNode, vtsPath);
                        lsi.scenarioID = scenarioId;
                        lsi.campaignID = profile.StandaloneCampaignId;
                        lsi.vehicle = profile.VehicleName;
                        lsi.equipmentOnComplete = new List<string>();
                        if (lsi.baseBudget < 100000f)
                            lsi.baseBudget = 100000f;

                        standaloneFiles.Add(scenarioId, vtsPath);
                        standaloneLodScenarios.Add(lsi);
                    }
                }
                catch (Exception ex)
                {
                    if (firstLog)
                        Main.LogWarn("Failed scanning Workshop folder " + wsId + " for " + profile.VehicleName + ": " + ex.Message);
                }
            }

            if (standaloneLodScenarios.Count > 0)
            {
                var standaloneLod = new LODCampaignInfo();
                standaloneLod.campaignID = profile.StandaloneCampaignId;
                standaloneLod.campaignName = profile.StandaloneTitle;
                standaloneLod.description = profile.StandaloneDescription;
                standaloneLod.vehicle = profile.VehicleName;
                standaloneLod.multiplayer = false;
                standaloneLod.isBuiltIn = false;
                standaloneLod.isWorkshop = false;
                standaloneLod.isStandaloneScenarios = false;
                standaloneLod.availability = VTCampaignInfo.AvailabilityModes.All_Available;
                standaloneLod.weaponsOnStart = new List<string>(equipNames);
                standaloneLod.scenarios = new List<LODScenarioInfo>();
                standaloneLod.missions = new List<LODScenarioInfo>();
                standaloneLod.trainingMissions = new List<LODScenarioInfo>();

                var campaignField = AccessTools.Field(typeof(LODScenarioInfo), "c");
                for (int i = 0; i < standaloneLodScenarios.Count; i++)
                {
                    LODScenarioInfo lsi = standaloneLodScenarios[i];
                    if (campaignField != null)
                        campaignField.SetValue(lsi, standaloneLod);
                    standaloneLod.scenarios.Add(lsi);
                    if (lsi.isTraining)
                        standaloneLod.trainingMissions.Add(lsi);
                    else
                        standaloneLod.missions.Add(lsi);
                }

                registrations.Add(profile.StandaloneCampaignId, new AdaptedCampaignMeta
                {
                    Lod = standaloneLod,
                    StandaloneFiles = standaloneFiles
                });
            }

            if (registrations.Count > 0)
            {
                AdaptedCampaigns[profile] = registrations;
                foreach (var entry in registrations)
                    customCampaigns.Add(entry.Key, entry.Value.Lod);
            }

            if (firstLog)
            {
                LoggedVehicles.Add(profile.VehicleName);
                Main.Log("Workshop SP scan for " + profile.VehicleName + ": added " + addedCampaigns +
                         " campaigns + " + standaloneLodScenarios.Count + " standalone scenarios (" +
                         skippedMp + " MP items skipped).");
            }
        }

        public static bool TryLoadAdaptedCampaign(
            LODCampaignInfo lod,
            LODScenarioInfo singleScenario,
            bool loadSingle,
            out VTCampaignInfo result)
        {
            result = null;
            if (lod == null || string.IsNullOrEmpty(lod.campaignID))
                return false;

            AircraftProfile profile = LegacyAircraftFix.FindProfileByCampaignId(lod.campaignID);
            if (profile == null ||
                !AdaptedCampaigns.TryGetValue(profile, out var registrations) ||
                !registrations.TryGetValue(lod.campaignID, out var meta) ||
                !ReferenceEquals(lod, meta.Lod))
                return false;

            var customCampaigns = GetCustomCampaignsDict();
            if (customCampaigns == null || !customCampaigns.TryGetValue(lod.campaignID, out var current) ||
                !ReferenceEquals(lod, current))
                return false;

            if (meta.StandaloneFiles != null)
            {
                if (loadSingle && singleScenario == null)
                    return false;
                if (singleScenario != null && (string.IsNullOrEmpty(singleScenario.scenarioID) ||
                    !meta.StandaloneFiles.TryGetValue(singleScenario.scenarioID, out var path) || !File.Exists(path)))
                    return false;
            }

            PlayerVehicle pv = LegacyAircraftFix.FindPlayerVehicleQuiet(profile.VehicleName);
            if (pv == null)
            {
                Main.LogError("PlayerVehicle '" + profile.VehicleName + "' not found when loading adapted campaign " + lod.campaignID);
                return false;
            }

            LegacyAircraftFix.RepairExternalVehicle(pv);

            // Fetch live equip list at load time (automatically includes any stores added by companion mods like F22RealismMod)
            List<string> equipNames = GetVehicleEquipNames(pv);

            CampaignSelector.UnloadAllCampaignInfos();
            CampaignSelector.UnloadAllScenarioInfos();
            CampaignSelector.ReportTempAssetUsage(lod);

            if (meta.StandaloneFiles != null)
            {
                result = BuildStandaloneCampaignInfo(lod, singleScenario, loadSingle, profile, pv, equipNames, meta.StandaloneFiles);
                return result != null;
            }

            ConfigNode node = ReadAdaptableConfig(meta.FilePath, profile, out _);
            if (node == null)
            {
                Main.LogWarn("Workshop campaign missing or no longer adaptable: " + meta.FilePath);
                return false;
            }

            node.SetValue("campaignID", lod.campaignID);
            node.SetValue("campaignName", lod.campaignName);
            node.SetValue("description", lod.description ?? "");
            node.SetValue("vehicle", profile.VehicleName);
            node.SetValue("startingEquips", ConfigNodeUtils.WriteList(equipNames));
            node.SetValue("availability", "All_Available");
            node.SetValue("multiplayer", false);

            string forceId = (loadSingle && singleScenario != null) ? singleScenario.scenarioID : null;
            VTCampaignInfo campaign = new VTCampaignInfo(node, meta.FilePath, forceId);
            campaign.lodInfo = lod;
            campaign.campaignID = lod.campaignID;
            campaign.campaignName = lod.campaignName;
            campaign.vehicle = profile.VehicleName;
            campaign.startingEquips = new List<string>(equipNames);
            campaign.availability = VTCampaignInfo.AvailabilityModes.All_Available;
            campaign.multiplayer = false;
            campaign.isWorkshop = false;

            if (campaign.allScenarios != null)
            {
                for (int i = 0; i < campaign.allScenarios.Count; i++)
                {
                    PatchScenarioForVehicle(campaign.allScenarios[i], campaign, profile, pv, equipNames);
                }
            }

            Main.Log("Loaded adapted " + profile.VehicleName + " Workshop campaign '" + campaign.campaignName + "' (" +
                     (campaign.allScenarios != null ? campaign.allScenarios.Count : 0) + " scenarios).");
            result = campaign;
            return true;
        }

        private static VTCampaignInfo BuildStandaloneCampaignInfo(
            LODCampaignInfo lod,
            LODScenarioInfo singleScenario,
            bool loadSingle,
            AircraftProfile profile,
            PlayerVehicle pv,
            List<string> equipNames,
            Dictionary<string, string> standaloneFiles)
        {
            VTCampaignInfo campaign = (VTCampaignInfo)AccessTools.CreateInstance(typeof(VTCampaignInfo));
            campaign.lodInfo = lod;
            campaign.campaignID = lod.campaignID;
            campaign.campaignName = lod.campaignName;
            campaign.description = lod.description;
            campaign.vehicle = profile.VehicleName;
            campaign.startingEquips = new List<string>(equipNames);
            campaign.availability = VTCampaignInfo.AvailabilityModes.All_Available;
            campaign.multiplayer = false;
            campaign.isWorkshop = false;
            campaign.allScenarios = new List<VTScenarioInfo>();
            campaign.missionScenarios = new List<VTScenarioInfo>();
            campaign.trainingScenarios = new List<VTScenarioInfo>();
            campaign.config = new ConfigNode("CAMPAIGN");
            campaign.config.SetValue("campaignID", lod.campaignID);
            campaign.config.SetValue("campaignName", lod.campaignName);
            campaign.config.SetValue("vehicle", profile.VehicleName);

            bool selectedLoaded = singleScenario == null;
            foreach (var kvp in standaloneFiles)
            {
                bool selected = singleScenario != null &&
                    string.Equals(kvp.Key, singleScenario.scenarioID, StringComparison.OrdinalIgnoreCase);
                if (loadSingle && !selected)
                    continue;

                try
                {
                    ConfigNode sNode = ReadAdaptableConfig(kvp.Value, profile, out _);
                    if (sNode == null) continue;
                    sNode.SetValue("scenarioID", kvp.Key);

                    VTScenarioInfo sc = new VTScenarioInfo(sNode, kvp.Value);
                    PatchScenarioForVehicle(sc, campaign, profile, pv, equipNames);
                    campaign.allScenarios.Add(sc);
                    if (sc.isTraining)
                        campaign.trainingScenarios.Add(sc);
                    else
                        campaign.missionScenarios.Add(sc);
                    if (selected)
                        selectedLoaded = true;
                }
                catch (Exception ex)
                {
                    Main.LogWarn("Failed loading standalone Workshop scenario " + kvp.Key + ": " + ex.Message);
                }
            }

            if (!selectedLoaded || campaign.allScenarios.Count == 0)
                return null;

            CampaignSelector.ReportLoadedCampaignInfo(campaign);
            return campaign;
        }

        private static void PatchScenarioForVehicle(
            VTScenarioInfo sc,
            VTCampaignInfo campaign,
            AircraftProfile profile,
            PlayerVehicle pv,
            List<string> equipNames)
        {
            if (sc == null) return;

            sc.campaign = campaign;
            sc.campaignID = campaign.campaignID;
            sc.vehicle = pv;
            sc.isWorkshop = false;
            sc.equipsConfigurable = true;
            sc.forceEquips = false;
            sc.forcedEquips = new List<string>();
            sc.allowedEquips = new List<string>(equipNames);
            sc.equipsOnComplete = new List<string>();
            if (sc.baseBudget < 100000f)
                sc.baseBudget = 100000f;

            if (sc.config != null)
            {
                sc.config.SetValue("vehicle", profile.VehicleName);
                sc.config.SetValue("campaignID", campaign.campaignID);
                sc.config.SetValue("equipsConfigurable", true);
                sc.config.SetValue("forceEquips", false);
                sc.config.SetValue("forcedEquips", "");
                sc.config.SetValue("allowedEquips", ConfigNodeUtils.WriteList(equipNames));
                sc.config.SetValue("equipsOnComplete", "");
                sc.config.SetValue("baseBudget", sc.baseBudget);
            }
        }

        private static string FindTopLevelCampaignFile(string dir)
        {
            string[] files = Directory.GetFiles(dir, "*.vtc*", SearchOption.TopDirectoryOnly);
            for (int i = 0; i < files.Length; i++)
            {
                if (files[i].EndsWith(".vtcb", StringComparison.OrdinalIgnoreCase) ||
                    files[i].EndsWith(".vtc", StringComparison.OrdinalIgnoreCase))
                {
                    return files[i];
                }
            }
            return null;
        }

        private static string FindStandaloneScenarioFile(string dir)
        {
            string[] files = Directory.GetFiles(dir, "*.vts*", SearchOption.TopDirectoryOnly);
            for (int i = 0; i < files.Length; i++)
            {
                if (files[i].EndsWith(".vtsb", StringComparison.OrdinalIgnoreCase) ||
                    files[i].EndsWith(".vts", StringComparison.OrdinalIgnoreCase))
                {
                    return files[i];
                }
            }
            return null;
        }
    }

    [HarmonyPatch(typeof(VTResources), "LoadAllCustomCampaignsLOD")]
    internal static class VTResources_LoadAllCustomCampaignsLOD_Patch
    {
        private static void Postfix()
        {
            try
            {
                WorkshopCampaignAdapter.RegisterAdaptedWorkshopCampaigns();
            }
            catch (Exception ex)
            {
                Main.LogError("Error in RegisterAdaptedWorkshopCampaigns: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(LODCampaignInfo), "LoadCampaign")]
    internal static class LODCampaignInfo_LoadCampaign_Patch
    {
        private static bool Prefix(
            LODCampaignInfo __instance,
            LODScenarioInfo selectedScenario,
            bool forceSingle,
            ref VTCampaignInfo __result)
        {
            try
            {
                VTCampaignInfo loaded;
                if (WorkshopCampaignAdapter.TryLoadAdaptedCampaign(__instance, selectedScenario, forceSingle, out loaded))
                {
                    __result = loaded;
                    return false;
                }
            }
            catch (Exception ex)
            {
                Main.LogError("Error in TryLoadAdaptedCampaign: " + ex);
            }
            return true;
        }
    }
}
