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
        public readonly PhoneticLetters PreferredFlightCallsign;
        public readonly string[] DonorVehiclePriority;

        public AircraftProfile(
            string vehicleName,
            string displayTag,
            string campaignPrefix,
            string standaloneTitle,
            string standaloneDescription,
            PhoneticLetters preferredFlightCallsign,
            string[] donorVehiclePriority)
        {
            VehicleName = vehicleName;
            DisplayTag = displayTag;
            CampaignPrefix = campaignPrefix;
            StandaloneCampaignId = campaignPrefix + "standalone";
            StandaloneTitle = standaloneTitle;
            StandaloneDescription = standaloneDescription;
            PreferredFlightCallsign = preferredFlightCallsign;
            DonorVehiclePriority = donorVehiclePriority;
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
                "Installed single-player Steam Workshop scenarios adapted for the F-22A Raptor.",
                PhoneticLetters.Romeo,
                new string[] { "F-45A", "F/A-26B", "EF-24G", "T-55", "AV-42C" }),

            new AircraftProfile(
                "F-16",
                "[F-16]",
                "f16_ws_",
                "[F-16] Workshop Scenarios",
                "Installed single-player Steam Workshop scenarios adapted for the F-16 Viper.",
                PhoneticLetters.Victor,
                new string[] { "F/A-26B", "F-45A", "T-55", "EF-24G", "AV-42C" }),

            new AircraftProfile(
                "A-10D",
                "[A-10D]",
                "a10_ws_",
                "[A-10D] Workshop Scenarios",
                "Installed single-player Steam Workshop scenarios adapted for the A-10D Warthog.",
                PhoneticLetters.Whiskey,
                new string[] { "AV-42C", "T-55", "F/A-26B", "EF-24G", "F-45A" })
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
            SanitizeNetworkMissileOverrides();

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

        private static readonly HashSet<string> LoggedProtectedMissiles =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly FieldInfo OverriddenResourcesField =
            AccessTools.Field(typeof(VTNetworkManager), "overriddenResources");

        /// <summary>
        /// Prevents pre-v1.13 custom aircraft asset bundles from overwriting native v1.13 vanilla
        /// missile prefabs in VTNetworkManager (e.g. Weapons/Missiles/AGM-161 where legacy bundles
        /// carry unstable altitudeControlPID kp=12/kd=-16 instead of v1.13 kp=1/kd=-0.01, plus
        /// stale AIM-120D/AIM-120/GBU-39/HARM/etc.). Custom missiles not present in Unity Resources
        /// (AIM-260A, GBU-32, GBU-31, MK84, etc.) are untouched.
        /// </summary>
        public static bool TryPreserveVanillaMissilePrefab(string path, ref GameObject prefab)
        {
            if (string.IsNullOrEmpty(path) ||
                !path.StartsWith("Weapons/Missiles/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            GameObject vanillaPrefab = Resources.Load<GameObject>(path);
            if (vanillaPrefab == null || prefab == vanillaPrefab)
                return false;

            prefab = vanillaPrefab;
            if (LoggedProtectedMissiles.Add(path))
            {
                Main.Log("Preserved native v1.13 vanilla missile '" + path + "' against stale legacy bundle override.");
            }
            return true;
        }

        /// <summary>
        /// Retroactively restores any vanilla Weapons/Missiles/* entries in VTNetworkManager that
        /// were already overwritten by a legacy aircraft bundle before our hook ran.
        /// </summary>
        public static void SanitizeNetworkMissileOverrides()
        {
            try
            {
                if (OverriddenResourcesField == null)
                    return;

                var dict = OverriddenResourcesField.GetValue(null) as Dictionary<string, GameObject>;
                if (dict == null || dict.Count == 0)
                    return;

                var keys = new List<string>(dict.Keys);
                int restored = 0;
                for (int i = 0; i < keys.Count; i++)
                {
                    string key = keys[i];
                    GameObject current = dict[key];
                    if (TryPreserveVanillaMissilePrefab(key, ref current))
                    {
                        dict[key] = current;
                        restored++;
                    }
                }

                if (restored > 0)
                {
                    Main.Log("Restored " + restored + " vanilla v1.13 missile prefab(s) in VTNetworkManager.");
                }
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error sanitizing VTNetworkManager missile overrides: " + ex.Message);
            }
        }

        /// <summary>
        /// Upgrades stale pre-v1.13 vanilla missile prefabs directly on legacy custom aircraft
        /// equips so Singleplayer matches Multiplayer 100%:
        /// - Any equip whose missileResourcePath starts with "Weapons/Missiles/" and resolves to a
        ///   native v1.13 prefab in Unity Resources (AGM-161, AGM-89, AIM-120D, AIM-120, AIM-9+,
        ///   AIM-9, AIM-9E, AIM-7, HARM, SideARM, Maverick, GBU-38, GBU-39, GBU-12, CBU-97, MK82,
        ///   APKWS, etc.) has ml.missilePrefab swapped to that native v1.13 prefab.
        /// - Truly custom missiles not present in Unity Resources (AIM-260A, GBU-32, GBU-31, GBU-10,
        ///   MK84, MK82SnakeEyes, etc.) are untouched, with a belt-and-suspenders PID check for any
        ///   custom cruise/anti-ship missile carrying legacy kp=12/kd=-16 gains.
        /// </summary>
        private static void UpgradeLegacyVanillaMissiles(PlayerVehicle pv)
        {
            if (pv == null || pv.allEquipPrefabs == null)
                return;

            int swapped = 0;
            int patched = 0;

            for (int i = 0; i < pv.allEquipPrefabs.Count; i++)
            {
                GameObject eqGo = pv.allEquipPrefabs[i];
                if (eqGo == null) continue;

                HPEquipMissileLauncher hpml = eqGo.GetComponent<HPEquipMissileLauncher>();
                if (hpml == null || hpml.ml == null || hpml.ml.missilePrefab == null)
                    continue;

                string mPath = hpml.missileResourcePath;
                if (!string.IsNullOrEmpty(mPath) &&
                    mPath.StartsWith("Weapons/Missiles/", StringComparison.OrdinalIgnoreCase))
                {
                    GameObject vanillaPrefab = Resources.Load<GameObject>(mPath);
                    if (vanillaPrefab != null && hpml.ml.missilePrefab != vanillaPrefab)
                    {
                        hpml.ml.missilePrefab = vanillaPrefab;
                        swapped++;
                        continue;
                    }
                }

                // Fallback PID guard for any custom/non-Resources cruise or anti-ship missile
                AntiSurfaceCruiseGuidance ascg = hpml.ml.missilePrefab.GetComponent<AntiSurfaceCruiseGuidance>();
                if (ascg != null && ascg.altitudeControlPID != null &&
                    (ascg.altitudeControlPID.kp > 5f || ascg.altitudeControlPID.kd < -1f))
                {
                    ascg.altitudeControlPID.kp = 1.0f;
                    ascg.altitudeControlPID.ki = 0.0f;
                    ascg.altitudeControlPID.kd = -0.01f;
                    if (ascg.maxAscendAngle < 10f) ascg.maxAscendAngle = 15.0f;
                    if (ascg.maxPathVertexAngle < 5f) ascg.maxPathVertexAngle = 7.0f;
                    patched++;
                }

                AntiShipGuidance asg = hpml.ml.missilePrefab.GetComponent<AntiShipGuidance>();
                if (asg != null && asg.altitudeControlPID != null &&
                    (asg.altitudeControlPID.kp > 8f || asg.altitudeControlPID.kd < -5f))
                {
                    asg.altitudeControlPID.kp = 5.0f;
                    asg.altitudeControlPID.ki = 0.0f;
                    asg.altitudeControlPID.kd = -1.0f;
                    if (asg.maxPathVertexAngle < 3f) asg.maxPathVertexAngle = 5.0f;
                    patched++;
                }
            }

            if (swapped > 0 || patched > 0)
            {
                Main.Log("Upgraded legacy bundled vanilla missiles on " + pv.vehicleName +
                         " to native v1.13 prefabs (swapped=" + swapped + ", pidPatched=" + patched + ").");
            }
        }

        /// <summary>
        /// Repairs v1.13 compatibility bugs on any loaded external aircraft prefab:
        /// 1. Stale legacy bundled vanilla Weapons/Missiles/* prefabs (SP + MP VTNetworkManager).
        /// 2. Legacy MissileDLZData on equip launchers & custom missile prefabs (prevents black-screen spawn crash).
        /// 3. Null DashMapDisplay.heightDisplay on MapMFDPage (prevents OnLoadVehicleData NRE on spawn).
        /// 4. Out-of-bounds WeaponManager.symmetryIndices (e.g. A-10D centerline HP 11 = 12 -> -1).
        /// 5. Legacy 3D hangar displayLabel meshes & missing UI sprites on EquipButton/DetachButton
        ///    in pre-v1.11 briefing configurators (e.g. F-16 & A-10D) that Z-occlude the buttons.
        /// </summary>
        public static void RepairExternalVehicle(PlayerVehicle pv)
        {
            if (pv == null) return;

            SanitizeNetworkMissileOverrides();
            UpgradeLegacyVanillaMissiles(pv);
            DlzFix.TryRepairPlayerVehicle(pv);

            if (pv.vehiclePrefab != null)
            {
                WireDashMapHeightDisplays(pv.vehiclePrefab, pv.vehicleName);
                SanitizeSymmetryIndices(pv.vehiclePrefab, pv.vehicleName);
                MfdDepthFix.RepairExternalVehicleMfds(pv.vehiclePrefab, pv.vehicleName);
            }

            if (pv.uiOnlyConfiguratorPrefab != null)
            {
                RepairConfiguratorPrefab(pv.uiOnlyConfiguratorPrefab, true, pv.vehicleName);
            }
            if (pv.loadoutConfiguratorPrefab != null)
            {
                RepairConfiguratorPrefab(pv.loadoutConfiguratorPrefab, false, pv.vehicleName);
            }

            EnsurePilotCampaignWeaponArraysSized(pv);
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
        private static bool searchedBriefingButtonSprite;

        private static Sprite GetVanillaBriefingButtonSprite()
        {
            if (searchedBriefingButtonSprite)
                return cachedBriefingButtonSprite;

            searchedBriefingButtonSprite = true;
            string[] donors = new string[] { "F/A-26B", "F-45A", "AV-42C", "EF-24G" };
            for (int i = 0; i < donors.Length; i++)
            {
                PlayerVehicle pv = FindPlayerVehicleQuiet(donors[i]);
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
            if (lc == null || lc.fullInfo == null || lc.fullInfo.displayObject == null)
                return;

            Transform displayTf = lc.fullInfo.displayObject.transform;
            int fixedButtons = 0;

            fixedButtons += RepairActionButton(
                displayTf.Find("EquipButton"),
                isBriefing,
                new Color(0.08448267f, 0.7205882f, 0f, 1f),
                "Equip");

            fixedButtons += RepairActionButton(
                displayTf.Find("DetachButton"),
                isBriefing,
                new Color(0.7205882f, 0f, 0f, 1f),
                "Detach");

            if (fixedButtons > 0 && !string.IsNullOrEmpty(contextName))
            {
                Main.Log("Repaired " + fixedButtons + " briefing/configurator action button(s) on " +
                         contextName + (isBriefing ? " (Briefing)." : " (Hangar)."));
            }
        }

        private static int RepairActionButton(Transform btnTf, bool isBriefing, Color defaultColor, string defaultLabel)
        {
            if (btnTf == null)
                return 0;

            int changes = 0;
            if (!btnTf.gameObject.activeSelf)
            {
                btnTf.gameObject.SetActive(true);
                changes++;
            }

            VRInteractable vri = btnTf.GetComponent<VRInteractable>();
            if (vri != null && !vri.enabled)
            {
                vri.enabled = true;
                changes++;
            }

            // Pre-v1.11 briefing configurator prefabs (e.g. F-16 & A-10D) still carry active 3D
            // hangar bezel MeshRenderers (displayLabel / displayLabel (1)) that Z-occlude the 2D
            // Equip/Detach UI button Graphics in the briefing room. Vanilla v1.13 briefing prefabs
            // remove displayLabel and render the sliced UI Image + Text directly.
            if (isBriefing)
            {
                MeshRenderer[] meshes = btnTf.GetComponentsInChildren<MeshRenderer>(true);
                for (int i = 0; i < meshes.Length; i++)
                {
                    if (meshes[i] != null && meshes[i].gameObject.activeSelf)
                    {
                        meshes[i].gameObject.SetActive(false);
                        changes++;
                    }
                }
            }

            Transform imgTf = btnTf.Find("Image");
            if (imgTf != null)
            {
                if (!imgTf.gameObject.activeSelf)
                {
                    imgTf.gameObject.SetActive(true);
                    changes++;
                }

                RectTransform rt = imgTf as RectTransform;
                if (rt != null)
                {
                    Vector3 lp = rt.localPosition;
                    Vector2 ap = rt.anchoredPosition;
                    float targetX = ap.x > 0.45f ? ap.x : 0.51f;
                    if (lp.x < 0.45f)
                    {
                        rt.localPosition = new Vector3(targetX, ap.y, lp.z);
                        changes++;
                    }
                }

                Image img = imgTf.GetComponent<Image>();
                if (img != null)
                {
                    if (!img.enabled)
                    {
                        img.enabled = true;
                        changes++;
                    }
                    if (isBriefing && img.sprite == null)
                    {
                        Sprite panelSprite = GetVanillaBriefingButtonSprite();
                        if (panelSprite != null)
                        {
                            img.sprite = panelSprite;
                            img.type = Image.Type.Sliced;
                            changes++;
                        }
                    }
                    if (img.color.a < 0.5f)
                    {
                        img.color = defaultColor;
                        changes++;
                    }
                }
            }

            Transform txtTf = btnTf.Find("HPTitle (1)");
            if (txtTf != null)
            {
                if (!txtTf.gameObject.activeSelf)
                {
                    txtTf.gameObject.SetActive(true);
                    changes++;
                }

                RectTransform trt = txtTf as RectTransform;
                if (trt != null)
                {
                    Vector3 tlp = trt.localPosition;
                    Vector2 tap = trt.anchoredPosition;
                    float targetX = (tap.x > 0.45f ? tap.x : 0.51f) + 0.005f;
                    if (tlp.x < 0.45f)
                    {
                        trt.localPosition = new Vector3(targetX, tap.y, tlp.z);
                        changes++;
                    }
                }

                // Guarantee text renders after (on top of) the button background Image
                if (imgTf != null && txtTf.GetSiblingIndex() < imgTf.GetSiblingIndex())
                {
                    txtTf.SetSiblingIndex(imgTf.GetSiblingIndex() + 1);
                    changes++;
                }

                Text txt = txtTf.GetComponent<Text>();
                if (txt != null)
                {
                    if (!txt.enabled)
                    {
                        txt.enabled = true;
                        changes++;
                    }
                    if (string.IsNullOrEmpty(txt.text))
                    {
                        txt.text = defaultLabel;
                        changes++;
                    }
                    if (txt.color.a < 0.5f)
                    {
                        txt.color = Color.white;
                        changes++;
                    }
                }
            }

            return changes > 0 ? 1 : 0;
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
        private static void Prefix(string path, ref GameObject prefab)
        {
            try
            {
                LegacyAircraftFix.TryPreserveVanillaMissilePrefab(path, ref prefab);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error guarding vanilla missile override '" + path + "': " + ex.Message);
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
        private static void Postfix(PlayerVehicle pv)
        {
            try
            {
                if (LegacyAircraftFix.IsExternalVehicle(pv))
                {
                    LegacyAircraftFix.RepairExternalVehicle(pv);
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
                if (__instance == null)
                    return;

                LegacyAircraftFix.EnsureRecommendedArraysSized(__instance);

                PlayerVehicle cur = PilotSaveManager.currentVehicle;
                bool isExternal = LegacyAircraftFix.IsExternalVehicle(cur);
                if (!isExternal && __instance.gameObject != null && __instance.gameObject.name != null)
                {
                    string n = __instance.gameObject.name;
                    isExternal = n.IndexOf("F16", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 n.IndexOf("A10", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 n.IndexOf("F22", StringComparison.OrdinalIgnoreCase) >= 0;
                }

                if (isExternal)
                {
                    string name = cur != null ? cur.vehicleName : __instance.gameObject.name;
                    LegacyAircraftFix.RepairConfiguratorInstance(__instance, __instance.uiOnly, name);
                }
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error repairing LoadoutConfigurator buttons in Initialize Postfix: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(HPConfiguratorFullInfo), "OpenInfo")]
    internal static class HPConfiguratorFullInfo_OpenInfo_ButtonFix_Patch
    {
        private static void Postfix(HPConfiguratorFullInfo __instance)
        {
            try
            {
                if (__instance == null || __instance.configurator == null)
                    return;

                LoadoutConfigurator lc = __instance.configurator;
                LegacyAircraftFix.EnsureRecommendedArraysSized(lc);

                if (LegacyAircraftFix.IsExternalVehicle(PilotSaveManager.currentVehicle))
                {
                    LegacyAircraftFix.RepairConfiguratorInstance(lc, lc.uiOnly, null);
                }
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error verifying Equip/Detach buttons in OpenInfo Postfix: " + ex.Message);
            }
        }
    }
}
