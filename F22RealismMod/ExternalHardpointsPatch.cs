using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using UnityEngine.UI.Extensions;
using VTNetworking;

namespace F22RealismMod
{
    /// <summary>
    /// Enables all 4x 5,000 lb underwing hardpoints on the F-22A Raptor (HP7/HP8 outboard,
    /// HP9/HP10 inboard) with stealth ExternalOptionalHardpoints pylons, symmetry, hangar &
    /// MP briefing configurator UI nodes/lines/labels, sleek cockpit SMS entries, and realistic
    /// non-optical external stores. Completely decoupled from CustomAircraftAdapter.
    /// </summary>
    internal static class ExternalHardpointsPatch
    {
        public const string F22VehicleName = "F-22A";
        public const string AllWingHardpoints = "7,8,9,10";

        // Wing-local coordinates on F-22_Exterior (10x scale => 0.001 = 1 cm)
        private static readonly Vector3 Hp9LeftInboardPos = new Vector3(-0.1571f, -0.0595f, -0.1819f);
        private static readonly Vector3 Hp10RightInboardPos = new Vector3(0.1571f, -0.0595f, -0.1819f);

        private static readonly Vector3 OutboardPylonLeftPos = new Vector3(-0.2770f, -0.0470f, -0.2800f);
        private static readonly Vector3 OutboardPylonRightPos = new Vector3(0.2770f, -0.0470f, -0.2800f);
        private static readonly Vector3 OutboardPylonScale = new Vector3(0.90f, 0.90f, 0.80f);
        private static readonly Vector3 Hp7LeftOutboardPos = new Vector3(-0.2770f, -0.0560f, -0.2800f);
        private static readonly Vector3 Hp8RightOutboardPos = new Vector3(0.2770f, -0.0560f, -0.2800f);
        private static readonly Vector3 WingHpScale = new Vector3(0.1f, 0.1f, 0.1f);

        // Equip screen (vtImage space) card positions & wing silhouette target bumps
        private const float ConfigCardScale = 0.81f;
        private const float ConfigCardHalfHeight = 20.4f;
        private static readonly Vector2 WingBumpRightOutboard = new Vector2(-182.0f, -28.0f);
        private static readonly Vector2 WingBumpRightInboard = new Vector2(-90.0f, -24.0f);
        private static readonly Vector2 WingBumpLeftInboard = new Vector2(90.0f, -24.0f);
        private static readonly Vector2 WingBumpLeftOutboard = new Vector2(182.0f, -28.0f);

        // Sleek cockpit SMS positions matching HP 1..3 (left margin) & HP 6..4 (right margin)
        private static readonly Vector3 SmsWingScale = new Vector3(0.36f, 0.36f, 1.0f);
        private static readonly Vector2 SmsHp9Pos = new Vector2(-37.4f, -28.0f);  // L4: Left Inboard
        private static readonly Vector2 SmsHp7Pos = new Vector2(-37.4f, -42.5f);  // L5: Left Outboard
        private static readonly Vector2 SmsHp10Pos = new Vector2(29.6f, -28.0f);  // R4: Right Inboard
        private static readonly Vector2 SmsHp8Pos = new Vector2(29.6f, -42.5f);   // R5: Right Outboard

        private static readonly Vector3 DropTankOffsetDelta = new Vector3(0f, -0.003f, -1.733f);

        private static bool prefabUpgraded;
        private static GameObject prefabContainer;
        private static readonly List<string> RegisteredResourcePaths = new List<string>();
        private static readonly List<GameObject> AddedEquipClones = new List<GameObject>();
        private static readonly List<GameObject> AdjustedDropTankPrefabs = new List<GameObject>();
        private static readonly HashSet<int> AdjustedDropTankIds = new HashSet<int>();

        public static void Cleanup()
        {
            for (int i = 0; i < RegisteredResourcePaths.Count; i++)
            {
                string path = RegisteredResourcePaths[i];
                try
                {
                    VTResources.ResetOverriddenResource(path);
                }
                catch
                {
                }
                try
                {
                    VTNetworkManager.UnregisterOverrideResource(path);
                }
                catch
                {
                }
            }
            RegisteredResourcePaths.Clear();

            // Remove our added clones from PlayerVehicle & ExternalVehicleInfo before destroying prefabContainer
            PlayerVehicle f22 = TryGetF22Vehicle();
            if (f22 != null && AddedEquipClones.Count > 0)
            {
                ExternalVehicleInfo extInfo = f22.vehiclePrefab != null
                    ? f22.vehiclePrefab.GetComponent<ExternalVehicleInfo>()
                    : null;

                for (int i = 0; i < AddedEquipClones.Count; i++)
                {
                    GameObject clone = AddedEquipClones[i];
                    if (clone == null) continue;
                    if (f22.allEquipPrefabs != null) f22.allEquipPrefabs.Remove(clone);
                    if (extInfo != null && extInfo.allEquipPrefabs != null) extInfo.allEquipPrefabs.Remove(clone);
                }

                var createDict = AccessTools.Method(typeof(PlayerVehicle), "CreateEquipDictionary");
                if (createDict != null)
                {
                    try { createDict.Invoke(f22, null); } catch { }
                }
            }
            AddedEquipClones.Clear();

            // Undo drop-tank child offset so re-enabling the mod in the same session never double-shifts
            for (int i = 0; i < AdjustedDropTankPrefabs.Count; i++)
            {
                GameObject tank = AdjustedDropTankPrefabs[i];
                if (tank == null) continue;
                Transform tf = tank.transform;
                for (int c = 0; c < tf.childCount; c++)
                {
                    tf.GetChild(c).localPosition -= DropTankOffsetDelta;
                }
            }
            AdjustedDropTankPrefabs.Clear();
            AdjustedDropTankIds.Clear();

            if (prefabContainer != null)
            {
                UnityEngine.Object.Destroy(prefabContainer);
                prefabContainer = null;
            }

            prefabUpgraded = false;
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

        public static PlayerVehicle TryGetF22Vehicle()
        {
            return FindPlayerVehicleQuiet(F22VehicleName);
        }

        /// <summary>
        /// Unlocks all F-22A external wing stores in any loaded F-22A campaign (native OR Layer 1 adapted).
        /// </summary>
        public static void EnsureExternalStoresUnlockedInCampaign(VTCampaignInfo campaign)
        {
            if (campaign == null || !string.Equals(campaign.vehicle, F22VehicleName, StringComparison.OrdinalIgnoreCase))
                return;

            EnsureF22Upgraded();
            PlayerVehicle f22 = TryGetF22Vehicle();
            if (f22 == null || f22.allEquipPrefabs == null)
                return;

            List<string> extNames = GetExternalEquipNames(f22);
            if (extNames.Count == 0)
                return;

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

        public static void EnsureExternalStoresUnlockedInSave(CampaignSave save)
        {
            if (save == null || !string.Equals(save.vehicleName, F22VehicleName, StringComparison.OrdinalIgnoreCase))
                return;

            EnsureF22Upgraded();
            PlayerVehicle f22 = TryGetF22Vehicle();
            if (f22 == null || f22.allEquipPrefabs == null)
                return;

            if (save.availableWeapons == null)
                save.availableWeapons = new List<string>();

            List<string> extNames = GetExternalEquipNames(f22);
            for (int i = 0; i < extNames.Count; i++)
            {
                if (!save.availableWeapons.Contains(extNames[i]))
                    save.availableWeapons.Add(extNames[i]);
            }
        }

        private static List<string> GetExternalEquipNames(PlayerVehicle f22)
        {
            var names = new List<string>();
            if (f22 == null || f22.allEquipPrefabs == null) return names;
            for (int i = 0; i < f22.allEquipPrefabs.Count; i++)
            {
                GameObject eq = f22.allEquipPrefabs[i];
                if (eq != null && eq.name != null &&
                    eq.name.StartsWith("f22_ext_", StringComparison.OrdinalIgnoreCase) &&
                    !names.Contains(eq.name))
                {
                    names.Add(eq.name);
                }
            }
            return names;
        }

        public static bool EnsureF22Upgraded(PlayerVehicle f22Override = null)
        {
            if (prefabUpgraded)
                return true;

            PlayerVehicle f22 = f22Override ?? TryGetF22Vehicle();
            if (f22 == null || f22.vehiclePrefab == null)
                return false;

            F22EnginePatch.EnsureApplied(f22);

            PlayerVehicle fa26 = FindPlayerVehicleQuiet("F/A-26B");
            if (fa26 == null || fa26.allEquipPrefabs == null || fa26.allEquipPrefabs.Count == 0)
            {
                Main.LogWarn("F/A-26B PlayerVehicle not yet loaded; deferring F-22A external hardpoints upgrade.");
                return false;
            }

            UpgradeF22PrefabHierarchy(f22.vehiclePrefab);
            UpgradeConfiguratorPrefab(f22.loadoutConfiguratorPrefab, false);
            UpgradeConfiguratorPrefab(f22.uiOnlyConfiguratorPrefab, true);
            RegisterExternalStores(f22, fa26);

            var createDict = AccessTools.Method(typeof(PlayerVehicle), "CreateEquipDictionary");
            if (createDict != null)
            {
                createDict.Invoke(f22, null);
            }

            prefabUpgraded = true;
            Main.Log("F-22A external wing hardpoints (HP7-HP10), stealth pylons, sleek SMS UI, and " +
                     f22.allEquipPrefabs.Count + " total equips ready.");
            return true;
        }

        public static void ApplyToSpawnedF22(GameObject f22Root)
        {
            if (!TsdPrecisionTargeting.IsF22GameObject(f22Root))
                return;

            EnsureF22Upgraded();
            AlignWingHardpoints(f22Root);
            WireCockpitSmsWingHardpoints(f22Root);
            StealthRealismPatch.ApplyToSpawnedF22(f22Root);
        }

        private static void UpgradeF22PrefabHierarchy(GameObject f22Prefab)
        {
            if (f22Prefab == null) return;

            AlignWingHardpoints(f22Prefab);
            StealthRealismPatch.ApplyToF22Prefab(f22Prefab);

            // Proactively upgrade AN/ALR-94 precision on prefab
            ModuleRWR[] rwrs = f22Prefab.GetComponentsInChildren<ModuleRWR>(true);
            for (int i = 0; i < rwrs.Length; i++)
            {
                if (rwrs[i] != null && rwrs[i].rwrPrecision > TsdPrecisionTargeting.Alr94PrecisionDeg)
                    rwrs[i].rwrPrecision = TsdPrecisionTargeting.Alr94PrecisionDeg;
            }

            // Keep unconverted F/A-26B HP 7..10 cards inactive on prefab (replaced on spawned instance
            // by sleek borderless clones of HP 1 / HP 6) and tuck Chaff/Flare neatly under the center bays.
            WeaponManagerUI wmui = f22Prefab.GetComponentInChildren<WeaponManagerUI>(true);
            if (wmui != null && wmui.hardpointInfos != null && wmui.hardpointInfos.Count >= 11)
            {
                for (int idx = 7; idx <= 10; idx++)
                {
                    if (wmui.hardpointInfos[idx] != null)
                        wmui.hardpointInfos[idx].gameObject.SetActive(false);
                }

                if (wmui.hardpointInfos[1] != null)
                {
                    NudgeSmsChaffFlareBoxes(wmui.hardpointInfos[1].transform.parent);
                }
            }
        }

        private static void AlignWingHardpoints(GameObject f22Root)
        {
            if (f22Root == null) return;

            WeaponManager wm = f22Root.GetComponent<WeaponManager>();
            if (wm == null || wm.hardpointTransforms == null || wm.hardpointTransforms.Length < 11)
                return;

            Transform wingLeft = f22Root.transform.Find("F-22_Exterior/Fuselage/WingGroup/wingLeftPart");
            Transform wingRight = f22Root.transform.Find("F-22_Exterior/Fuselage/WingGroup/wingRightPart");
            if (wingLeft == null || wingRight == null)
                return;

            Transform hp9 = wm.hardpointTransforms[9];
            Transform hp10 = wm.hardpointTransforms[10];
            if (hp9 != null)
            {
                if (hp9.parent != wingLeft) hp9.SetParent(wingLeft, false);
                hp9.localPosition = Hp9LeftInboardPos;
                hp9.localRotation = Quaternion.identity;
                hp9.localScale = WingHpScale;
            }
            if (hp10 != null)
            {
                if (hp10.parent != wingRight) hp10.SetParent(wingRight, false);
                hp10.localPosition = Hp10RightInboardPos;
                hp10.localRotation = Quaternion.identity;
                hp10.localScale = WingHpScale;
            }

            Transform hp7 = wm.hardpointTransforms[7];
            Transform hp8 = wm.hardpointTransforms[8];
            if (hp7 != null)
            {
                if (hp7.parent != wingLeft) hp7.SetParent(wingLeft, false);
                hp7.localPosition = Hp7LeftOutboardPos;
                hp7.localRotation = Quaternion.identity;
                hp7.localScale = WingHpScale;
            }
            if (hp8 != null)
            {
                if (hp8.parent != wingRight) hp8.SetParent(wingRight, false);
                hp8.localPosition = Hp8RightOutboardPos;
                hp8.localRotation = Quaternion.identity;
                hp8.localScale = WingHpScale;
            }

            if (wm.symmetryIndices != null && wm.symmetryIndices.Length >= 11)
            {
                wm.symmetryIndices[7] = 8;
                wm.symmetryIndices[8] = 7;
                wm.symmetryIndices[9] = 10;
                wm.symmetryIndices[10] = 9;
            }
        }

        public static void EnsureOutboardPylonsOnInstance(ExternalOptionalHardpoints extOpt)
        {
            if (extOpt == null) return;
            GameObject f22Root = extOpt.gameObject;
            if (!TsdPrecisionTargeting.IsF22GameObject(f22Root))
                return;

            EnsureF22Upgraded();
            AlignWingHardpoints(f22Root);

            Transform wingLeft = f22Root.transform.Find("F-22_Exterior/Fuselage/WingGroup/wingLeftPart");
            Transform wingRight = f22Root.transform.Find("F-22_Exterior/Fuselage/WingGroup/wingRightPart");
            if (wingLeft == null || wingRight == null)
                return;

            if (extOpt.hardpoints == null)
                extOpt.hardpoints = new List<ExternalOptionalHardpoints.Hardpoint>();

            Transform inboardPylonLeft = wingLeft.Find("ExternalPylonsLeft");
            if (inboardPylonLeft != null && wingLeft.Find("ExternalPylonsLeftOutboard") == null)
            {
                GameObject outLeft = UnityEngine.Object.Instantiate(inboardPylonLeft.gameObject, wingLeft, false);
                outLeft.name = "ExternalPylonsLeftOutboard";
                outLeft.transform.localPosition = OutboardPylonLeftPos;
                outLeft.transform.localRotation = Quaternion.identity;
                outLeft.transform.localScale = OutboardPylonScale;
                outLeft.SetActive(true);

                GameObject outLeftMesh = outLeft.transform.childCount > 0
                    ? outLeft.transform.GetChild(0).gameObject
                    : outLeft;
                if (outLeftMesh != outLeft)
                {
                    outLeftMesh.name = "L_ExternalPylonOutboard";
                    outLeftMesh.transform.localPosition = Vector3.zero;
                    outLeftMesh.transform.localRotation = Quaternion.identity;
                    outLeftMesh.transform.localScale = Vector3.one;
                }
                outLeftMesh.SetActive(false);

                if (!HasExternalPylonEntry(extOpt, 7))
                {
                    extOpt.hardpoints.Add(new ExternalOptionalHardpoints.Hardpoint
                    {
                        hpIdx = 7,
                        pylonModel = outLeftMesh,
                        invert = false,
                        jettisonWithEquip = true
                    });
                }
            }

            Transform inboardPylonRight = wingRight.Find("ExternalPylonsRightWing");
            if (inboardPylonRight != null && wingRight.Find("ExternalPylonsRightOutboard") == null)
            {
                GameObject outRight = UnityEngine.Object.Instantiate(inboardPylonRight.gameObject, wingRight, false);
                outRight.name = "ExternalPylonsRightOutboard";
                outRight.transform.localPosition = OutboardPylonRightPos;
                outRight.transform.localRotation = Quaternion.identity;
                outRight.transform.localScale = OutboardPylonScale;
                outRight.SetActive(true);

                GameObject outRightMesh = outRight.transform.childCount > 0
                    ? outRight.transform.GetChild(0).gameObject
                    : outRight;
                if (outRightMesh != outRight)
                {
                    outRightMesh.name = "R_ExternalPylonOutboard";
                    outRightMesh.transform.localPosition = Vector3.zero;
                    outRightMesh.transform.localRotation = Quaternion.identity;
                    outRightMesh.transform.localScale = Vector3.one;
                }
                outRightMesh.SetActive(false);

                if (!HasExternalPylonEntry(extOpt, 8))
                {
                    extOpt.hardpoints.Add(new ExternalOptionalHardpoints.Hardpoint
                    {
                        hpIdx = 8,
                        pylonModel = outRightMesh,
                        invert = false,
                        jettisonWithEquip = true
                    });
                }
            }
        }

        private static bool HasExternalPylonEntry(ExternalOptionalHardpoints extOpt, int hpIdx)
        {
            for (int i = 0; i < extOpt.hardpoints.Count; i++)
            {
                if (extOpt.hardpoints[i] != null && extOpt.hardpoints[i].hpIdx == hpIdx)
                    return true;
            }
            return false;
        }

        // =====================================================================
        // Equip Screen (Hangar & MP Briefing LoadoutConfigurator) UI Fixes
        // =====================================================================

        private static bool IsF22Configurator(LoadoutConfigurator lc)
        {
            if (lc == null || lc.hpNodes == null || lc.hpNodes.Length != 11)
                return false;

            if (lc.gameObject.name != null &&
                lc.gameObject.name.IndexOf("F22", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (lc.wm != null && TsdPrecisionTargeting.IsF22GameObject(lc.wm.gameObject))
            {
                return true;
            }

            return false;
        }

        private static void UpgradeConfiguratorPrefab(GameObject configPrefab, bool isBriefing)
        {
            if (configPrefab == null) return;
            LoadoutConfigurator lc = configPrefab.GetComponent<LoadoutConfigurator>();
            if (lc == null || lc.hpNodes == null || lc.hpNodes.Length < 11)
                return;

            ConfigureWingConfiguratorNodes(lc, isBriefing, allowInstantiate: false);
        }

        public static void UpgradeConfiguratorInstance(LoadoutConfigurator lc)
        {
            if (!IsF22Configurator(lc))
                return;

            ConfigureWingConfiguratorNodes(lc, lc.uiOnly, allowInstantiate: true);
        }

        private static void ConfigureWingConfiguratorNodes(LoadoutConfigurator lc, bool isBriefing, bool allowInstantiate)
        {
            float rowY = isBriefing ? 56.0f : 78.0f;
            Vector3 cardScale = new Vector3(ConfigCardScale, ConfigCardScale, 1.0f);

            Vector2 pos8 = new Vector2(-156.0f, rowY);  // Right Outboard
            Vector2 pos10 = new Vector2(-55.0f, rowY);  // Right Inboard
            Vector2 pos9 = new Vector2(55.0f, rowY);    // Left Inboard
            Vector2 pos7 = new Vector2(156.0f, rowY);   // Left Outboard

            HPConfiguratorNode n7 = lc.hpNodes[7];
            HPConfiguratorNode n8 = lc.hpNodes[8];
            HPConfiguratorNode n9 = lc.hpNodes[9];
            HPConfiguratorNode n10 = lc.hpNodes[10];

            PositionConfiguratorNode(n8, pos8, cardScale);
            PositionConfiguratorNode(n10, pos10, cardScale);
            PositionConfiguratorNode(n9, pos9, cardScale);
            PositionConfiguratorNode(n7, pos7, cardScale);

            GameObject lineTemplate = FindChildGameObject(n7, "line") ?? FindChildGameObject(n8, "line");
            GameObject labelTemplate = FindChildGameObject(n9, "extText") ?? FindChildGameObject(n10, "extText");

            ConfigureConfiguratorCardLine(n8, pos8, WingBumpRightOutboard, lineTemplate, allowInstantiate);
            ConfigureConfiguratorCardLine(n10, pos10, WingBumpRightInboard, lineTemplate, allowInstantiate);
            ConfigureConfiguratorCardLine(n9, pos9, WingBumpLeftInboard, lineTemplate, allowInstantiate);
            ConfigureConfiguratorCardLine(n7, pos7, WingBumpLeftOutboard, lineTemplate, allowInstantiate);

            ConfigureConfiguratorCardLabel(n8, "OUTBOARD R", labelTemplate, allowInstantiate);
            ConfigureConfiguratorCardLabel(n10, "INBOARD R", labelTemplate, allowInstantiate);
            ConfigureConfiguratorCardLabel(n9, "INBOARD L", labelTemplate, allowInstantiate);
            ConfigureConfiguratorCardLabel(n7, "OUTBOARD L", labelTemplate, allowInstantiate);
        }

        private static GameObject FindChildGameObject(HPConfiguratorNode node, string childName)
        {
            if (node == null) return null;
            Transform tf = node.transform.Find(childName);
            return tf != null ? tf.gameObject : null;
        }

        private static void PositionConfiguratorNode(HPConfiguratorNode node, Vector2 anchoredPos, Vector3 scale)
        {
            if (node == null) return;
            node.gameObject.SetActive(true);
            RectTransform rt = node.GetComponent<RectTransform>();
            if (rt != null)
            {
                rt.anchoredPosition = anchoredPos;
                rt.localScale = scale;
            }
        }

        private static void ConfigureConfiguratorCardLine(
            HPConfiguratorNode node,
            Vector2 cardPos,
            Vector2 targetVtPos,
            GameObject lineTemplate,
            bool allowInstantiate)
        {
            if (node == null) return;

            Transform lineTf = node.transform.Find("line");
            if (lineTf == null && allowInstantiate && lineTemplate != null)
            {
                GameObject cloned = UnityEngine.Object.Instantiate(lineTemplate, node.transform, false);
                cloned.name = "line";
                lineTf = cloned.transform;
            }

            if (lineTf == null)
                return;

            lineTf.gameObject.SetActive(true);

            RectTransform lineRt = lineTf.GetComponent<RectTransform>();
            if (lineRt != null)
            {
                lineRt.anchoredPosition = new Vector2(0f, -ConfigCardHalfHeight);
                lineRt.sizeDelta = Vector2.zero;
                lineRt.localRotation = Quaternion.identity;
                lineRt.localScale = Vector3.one;
            }

            UILineRenderer ulr = lineTf.GetComponent<UILineRenderer>();
            if (ulr != null)
            {
                Vector2 startVt = cardPos + new Vector2(0f, -ConfigCardHalfHeight * ConfigCardScale);
                Vector2 endLocal = (targetVtPos - startVt) / ConfigCardScale;

                ulr.relativeSize = false;
                ulr.UseMargins = false;
                ulr.LineThickness = 1.25f;
                ulr.Points = new Vector2[]
                {
                    Vector2.zero,
                    new Vector2(0f, endLocal.y * 0.14f),
                    new Vector2(endLocal.x, endLocal.y * 0.52f),
                    endLocal
                };
                ulr.SetVerticesDirty();
            }
        }

        private static void ConfigureConfiguratorCardLabel(
            HPConfiguratorNode node,
            string headerText,
            GameObject labelTemplate,
            bool allowInstantiate)
        {
            if (node == null) return;

            Transform lblTf = node.transform.Find("extText");
            if (lblTf == null && allowInstantiate && labelTemplate != null)
            {
                GameObject cloned = UnityEngine.Object.Instantiate(labelTemplate, node.transform, false);
                cloned.name = "extText";
                lblTf = cloned.transform;
            }

            if (lblTf == null)
                return;

            lblTf.gameObject.SetActive(true);
            DisableLocalizationComponents(lblTf.gameObject);

            RectTransform lblRt = lblTf.GetComponent<RectTransform>();
            if (lblRt != null)
            {
                lblRt.anchoredPosition = new Vector2(0f, 27.9f);
                lblRt.localRotation = Quaternion.identity;
                lblRt.localScale = new Vector3(0.41f, 0.41f, 1.0f);
            }

            Text txt = lblTf.GetComponent<Text>();
            if (txt != null)
            {
                txt.text = headerText;
            }
        }

        private static void DisableLocalizationComponents(GameObject go)
        {
            if (go == null) return;
            MonoBehaviour[] behaviours = go.GetComponents<MonoBehaviour>();
            for (int i = 0; i < behaviours.Length; i++)
            {
                if (behaviours[i] != null &&
                    behaviours[i].GetType().Name.IndexOf("Localization", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    behaviours[i].enabled = false;
                }
            }
        }

        // =====================================================================
        // Cockpit MFDSMSPage Sleek Wing Hardpoint Rebuild & Bezel Buttons
        // =====================================================================

        private static void NudgeSmsChaffFlareBoxes(Transform smsRoot)
        {
            if (smsRoot == null) return;
            Transform raptorIcon = smsRoot.Find("RaptorIcon");
            if (raptorIcon == null) return;

            Transform chaff = raptorIcon.Find("ChaffBox");
            if (chaff != null)
            {
                RectTransform crt = chaff.GetComponent<RectTransform>();
                if (crt != null)
                {
                    crt.anchoredPosition = new Vector2(-11.5f, crt.anchoredPosition.y);
                }
            }

            Transform flare = raptorIcon.Find("FlareBox");
            if (flare != null)
            {
                RectTransform frt = flare.GetComponent<RectTransform>();
                if (frt != null)
                {
                    frt.anchoredPosition = new Vector2(11.5f, frt.anchoredPosition.y);
                }
            }
        }

        public static void RebuildCockpitSmsWingHardpoints(WeaponManagerUI wmui)
        {
            if (wmui == null || wmui.hardpointInfos == null || wmui.hardpointInfos.Count < 11)
                return;

            GameObject root = wmui.transform.root != null ? wmui.transform.root.gameObject : null;
            if (!TsdPrecisionTargeting.IsF22GameObject(root))
                return;

            if (wmui.hardpointInfos[7] != null && wmui.hardpointInfos[7].gameObject.name == "HP 7 (F22Sleek)")
                return;

            MFDHardpointInfo leftTpl = wmui.hardpointInfos[1];
            MFDHardpointInfo rightTpl = wmui.hardpointInfos[6];
            if (leftTpl == null || rightTpl == null)
                return;

            Transform smsParent = leftTpl.transform.parent;
            if (smsParent == null)
                return;

            NudgeSmsChaffFlareBoxes(smsParent);

            for (int idx = 7; idx <= 10; idx++)
            {
                if (wmui.hardpointInfos[idx] != null)
                {
                    wmui.hardpointInfos[idx].gameObject.SetActive(false);
                }
            }

            wmui.hardpointInfos[9] = CloneSleekSmsEntry(leftTpl, smsParent, "HP 9 (F22Sleek)", SmsHp9Pos);
            wmui.hardpointInfos[7] = CloneSleekSmsEntry(leftTpl, smsParent, "HP 7 (F22Sleek)", SmsHp7Pos);
            wmui.hardpointInfos[10] = CloneSleekSmsEntry(rightTpl, smsParent, "HP 10 (F22Sleek)", SmsHp10Pos);
            wmui.hardpointInfos[8] = CloneSleekSmsEntry(rightTpl, smsParent, "HP 8 (F22Sleek)", SmsHp8Pos);
        }

        private static MFDHardpointInfo CloneSleekSmsEntry(
            MFDHardpointInfo template,
            Transform smsParent,
            string cloneName,
            Vector2 anchoredPos)
        {
            GameObject go = UnityEngine.Object.Instantiate(template.gameObject, smsParent, false);
            go.name = cloneName;
            go.SetActive(true);

            RectTransform rt = go.GetComponent<RectTransform>();
            if (rt != null)
            {
                rt.anchoredPosition = anchoredPos;
                rt.localRotation = Quaternion.identity;
                rt.localScale = SmsWingScale;
            }

            MFDHardpointInfo info = go.GetComponent<MFDHardpointInfo>();
            if (info != null)
            {
                info.equip = null;
            }
            return info;
        }

        private static void WireCockpitSmsWingHardpoints(GameObject f22Root)
        {
            if (f22Root == null) return;

            WeaponManagerUI wmui = f22Root.GetComponentInChildren<WeaponManagerUI>(true);
            if (wmui == null || wmui.mfdPage == null)
                return;

            RebuildCockpitSmsWingHardpoints(wmui);

            MFDPage smsPage = wmui.mfdPage;
            AddSmsHardpointButton(smsPage, wmui, MFD.MFDButtons.L4, 9, "HP 9 (Left Inboard)");
            AddSmsHardpointButton(smsPage, wmui, MFD.MFDButtons.L5, 7, "HP 7 (Left Outboard)");
            AddSmsHardpointButton(smsPage, wmui, MFD.MFDButtons.R4, 10, "HP 10 (Right Inboard)");
            AddSmsHardpointButton(smsPage, wmui, MFD.MFDButtons.R5, 8, "HP 8 (Right Outboard)");

            if (wmui.weaponManager != null)
            {
                wmui.UpdateDisplay();
            }
        }

        private static void AddSmsHardpointButton(
            MFDPage smsPage,
            WeaponManagerUI wmui,
            MFD.MFDButtons button,
            int hpIdx,
            string tooltip)
        {
            MFDPage.MFDButtonInfo[] existing = smsPage.buttons ?? new MFDPage.MFDButtonInfo[0];
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] != null && existing[i].button == button)
                    return;
            }

            int capturedIdx = hpIdx;
            var btn = new MFDPage.MFDButtonInfo
            {
                button = button,
                label = "",
                toolTip = tooltip,
                OnPress = new UnityEvent(),
                OnHold = new UnityEvent(),
                OnRelease = new UnityEvent()
            };
            btn.OnPress.AddListener(() => wmui.MFDHardpointButton(capturedIdx));

            var updated = new MFDPage.MFDButtonInfo[existing.Length + 1];
            Array.Copy(existing, updated, existing.Length);
            updated[existing.Length] = btn;
            smsPage.buttons = updated;

            if (smsPage.isOpen && smsPage.mfd != null)
            {
                smsPage.SetPageButton(btn);
            }
        }

        // =====================================================================
        // External Non-Optical Stores Registration (HP 7..10)
        // =====================================================================

        private static void EnsureContainer()
        {
            if (prefabContainer != null) return;
            prefabContainer = new GameObject("F22RealismMod_EquipPrefabs");
            prefabContainer.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(prefabContainer);
        }

        private static void RegisterExternalStores(PlayerVehicle f22, PlayerVehicle fa26)
        {
            EnsureContainer();

            WeaponManager f22Wm = f22.vehiclePrefab.GetComponent<WeaponManager>();
            ExternalVehicleInfo extInfo = f22.vehiclePrefab.GetComponent<ExternalVehicleInfo>();
            string resBase = (f22Wm != null && !string.IsNullOrEmpty(f22Wm.resourcePath))
                ? f22Wm.resourcePath
                : f22.equipsResourcePath;

            AdjustF22DropTank(f22.GetEquipPrefab("f22_droptank_left"), "7,9");
            AdjustF22DropTank(f22.GetEquipPrefab("f22_droptank_right"), "8,10");

            HPEquipMissileLauncher f22Aim260 = GetLauncherPrefab(f22, "f22_aim260x1");
            HPEquipMissileLauncher f22Aim120d = GetLauncherPrefab(f22, "f22_aim120x1");
            HPEquipMissileLauncher f22Aim9x = GetLauncherPrefab(f22, "f22_aim9x");
            HPEquipMissileLauncher f22Gbu32 = GetLauncherPrefab(f22, "f22_gbu32x1Internal_left");

            GameObject stockAim120d = Resources.Load<GameObject>("Weapons/Missiles/AIM-120D");
            GameObject stockAim9Plus = Resources.Load<GameObject>("Weapons/Missiles/AIM-9+");

            int added = 0;

            // External Air-to-Air Racks
            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "af_amraamRail", "f22_ext_aim260x1",
                AllWingHardpoints, f22Aim260, null, null, "AIM-260A Advanced Radar Missile", "AIM-260A",
                "External pylon-mounted AIM-260A JATM long-range active radar missile.", Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "af_amraamRailx2", "f22_ext_aim260x2",
                AllWingHardpoints, f22Aim260, null, null, "AIM-260A Advanced Radar Missile x2", "AIM-260A",
                "Dual external pylon rack carrying two AIM-260A JATM long-range active radar missiles.", Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "af_amraamRail", "f22_ext_aim120dx1",
                AllWingHardpoints, f22Aim120d, "Weapons/Missiles/AIM-120D", stockAim120d,
                "AIM-120D Advanced Radar Missile", "AIM-120D",
                "External pylon-mounted AIM-120D active radar-guided air-to-air missile.", Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "af_amraamRailx2", "f22_ext_aim120dx2",
                AllWingHardpoints, f22Aim120d, "Weapons/Missiles/AIM-120D", stockAim120d,
                "AIM-120D Advanced Radar Missile x2", "AIM-120D",
                "Dual external pylon rack carrying two AIM-120D active radar-guided air-to-air missiles.", Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "af_aim9", "f22_ext_aim9x_x1",
                AllWingHardpoints, f22Aim9x, "Weapons/Missiles/AIM-9+", stockAim9Plus,
                "AIM-9X Sidewinder", "AIM-9X",
                "External pylon-mounted AIM-9X high-off-boresight IR air-to-air missile.", Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_aim9x2", "f22_ext_aim9x_x2",
                AllWingHardpoints, f22Aim9x, "Weapons/Missiles/AIM-9+", stockAim9Plus,
                "AIM-9X Sidewinder x2", "AIM-9X",
                "Dual external pylon rack carrying two AIM-9X IR air-to-air missiles.", Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_iris-t-x1", "f22_ext_airst_x1",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_iris-t-x2", "f22_ext_airst_x2",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            // External GPS-Guided Precision Munitions (NO optical/laser guidance)
            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_gbu39x4uFront", "f22_ext_gbu39x4",
                AllWingHardpoints, null, null, null, "GBU-39 SD Bomb x4 (External)", "GBU-39",
                "External BRU-61 rack carrying four 250 lb GPS-guided Small Diameter Bombs.", new Vector3(0f, -0.31f, -0.35f));

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_gbu38x1", "f22_ext_gbu38x1",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_gbu38x2", "f22_ext_gbu38x2",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_gbu38x3", "f22_ext_gbu38x3",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_gbu38x1", "f22_ext_gbu32x1",
                AllWingHardpoints, f22Gbu32, null, null, "GBU-32 Bomb x1 (External)", "GBU-32",
                "External pylon-mounted 1,000 lb GPS-guided JDAM bomb.", Vector3.zero);

            // External SEAD / Anti-Radiation Missiles
            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_harmx1", "f22_ext_agm88x1",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_sidearmx1", "f22_ext_agm126x1",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_sidearmx2", "f22_ext_agm126x2",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            // External Standoff Cruise & Anti-Ship Missiles (GPS / Active Radar terminal)
            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_agm161", "f22_ext_agm161",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);
            Transform agm161Tf = prefabContainer != null ? prefabContainer.transform.Find("f22_ext_agm161") : null;
            if (agm161Tf != null)
            {
                TrimAgm161PylonAdapter(agm161Tf.gameObject);
            }

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_agm89x1", "f22_ext_agm89x1",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            // External Cluster & Unguided Bombs (CCIP HUD sight)
            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_cbu97x1", "f22_ext_cbu97x1",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_mk83x1", "f22_ext_mk83x1",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "af_mk82", "f22_ext_mk82x1",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_mk82x2", "f22_ext_mk82x2",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_mk82x3", "f22_ext_mk82x3",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_mk82HDx1", "f22_ext_mk82airx1",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_mk82HDx2", "f22_ext_mk82airx2",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            added += CloneAndRegisterStore(f22, extInfo, resBase, fa26, "fa26_mk82HDx3", "f22_ext_mk82airx3",
                AllWingHardpoints, null, null, null, null, null, null, Vector3.zero);

            Main.Log("Registered " + added + " external non-optical wing stores for F-22A (HP7-HP10).");
        }

        private static void AdjustF22DropTank(GameObject tankPrefab, string allowedHps)
        {
            if (tankPrefab == null) return;

            HPEquippable eq = tankPrefab.GetComponent<HPEquippable>();
            if (eq != null)
            {
                eq.allowedHardpoints = allowedHps;
            }

            int id = tankPrefab.GetInstanceID();
            if (!AdjustedDropTankIds.Add(id))
                return;

            AdjustedDropTankPrefabs.Add(tankPrefab);
            Transform tf = tankPrefab.transform;
            for (int i = 0; i < tf.childCount; i++)
            {
                tf.GetChild(i).localPosition += DropTankOffsetDelta;
            }
        }

        /// <summary>
        /// Vanilla fa26_agm161 ships with a 34 cm vertical drop-spacer pylon (launcher scale Z=2.44,
        /// hpTf Y=-0.326) to clear the F/A-26B / AV-42C wing mounts. Because the F-22A already has
        /// full-height underwing stealth pylons (bottom at ~-11 cm below HP), trim the cloned
        /// adapter shoe down to 13.5 cm and raise hpTf to -13.1 cm (matching fa26_agm89x1) so the
        /// AGM-161 tucks flush against the F-22A stealth pylon without double-stacking.
        /// </summary>
        private static void TrimAgm161PylonAdapter(GameObject agm161Clone)
        {
            if (agm161Clone == null) return;

            Transform launcher = agm161Clone.transform.Find("launcher");
            if (launcher != null)
            {
                // Rotated 90 deg: local X = width, local Y = fore-aft length, local Z = vertical drop
                launcher.localScale = new Vector3(0.72f, 1.65f, 0.98f);
            }

            Transform hpTf = agm161Clone.transform.Find("hpTf");
            if (hpTf != null)
            {
                Vector3 p = hpTf.localPosition;
                hpTf.localPosition = new Vector3(p.x, -0.131f, p.z);
            }

            Transform jetCol = agm161Clone.transform.Find("jettisonCollider");
            if (jetCol != null)
            {
                Vector3 p = jetCol.localPosition;
                jetCol.localPosition = new Vector3(p.x, -0.065f, p.z);
            }

            Main.Log("Trimmed f22_ext_agm161 pylon adapter (launcher Z=2.44->0.98, hpTf Y=-0.326->-0.131).");
        }

        private static HPEquipMissileLauncher GetLauncherPrefab(PlayerVehicle pv, string equipName)
        {
            if (pv == null || string.IsNullOrEmpty(equipName)) return null;
            GameObject go = pv.GetEquipPrefab(equipName);
            return go != null ? go.GetComponent<HPEquipMissileLauncher>() : null;
        }

        private static int CloneAndRegisterStore(
            PlayerVehicle f22,
            ExternalVehicleInfo extInfo,
            string resBase,
            PlayerVehicle sourceVehicle,
            string sourceEquipName,
            string newEquipName,
            string allowedHardpoints,
            HPEquipMissileLauncher missileSourceOverride,
            string nativeMissileResourcePath,
            GameObject nativeMissilePrefab,
            string customFullName,
            string customShortName,
            string customDescription,
            Vector3 childOffset)
        {
            if (f22.GetEquipPrefab(newEquipName) != null)
                return 0;

            GameObject srcPrefab = sourceVehicle.GetEquipPrefab(sourceEquipName);
            if (srcPrefab == null)
            {
                Main.LogWarn("Source equip '" + sourceEquipName + "' not found on " + sourceVehicle.vehicleName + ".");
                return 0;
            }

            GameObject clone = UnityEngine.Object.Instantiate(srcPrefab, prefabContainer.transform, false);
            clone.name = newEquipName;
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            clone.transform.localScale = Vector3.one;

            if (childOffset != Vector3.zero)
            {
                Transform ctf = clone.transform;
                for (int i = 0; i < ctf.childCount; i++)
                {
                    ctf.GetChild(i).localPosition += childOffset;
                }
            }

            HPEquippable eq = clone.GetComponent<HPEquippable>();
            if (eq == null)
            {
                UnityEngine.Object.Destroy(clone);
                return 0;
            }

            eq.allowedHardpoints = allowedHardpoints;
            eq.jettisonable = true;

            if (!string.IsNullOrEmpty(customFullName))
            {
                eq.localize = false;
                eq.fullName = customFullName;
            }
            if (!string.IsNullOrEmpty(customShortName))
            {
                eq.localize = false;
                eq.shortName = customShortName;
            }
            if (!string.IsNullOrEmpty(customDescription))
            {
                eq.localize = false;
                eq.description = customDescription;
            }

            HPEquipMissileLauncher hpml = clone.GetComponent<HPEquipMissileLauncher>();
            if (hpml != null)
            {
                if (nativeMissilePrefab != null)
                {
                    // Prefer native v1.13 vanilla missile prefab & DLZ directly from Resources so
                    // F22RealismMod is 100% standalone and load-order independent.
                    if (!string.IsNullOrEmpty(nativeMissileResourcePath))
                        hpml.missileResourcePath = nativeMissileResourcePath;

                    if (hpml.ml != null)
                        hpml.ml.missilePrefab = nativeMissilePrefab;

                    Missile nativeMsl = nativeMissilePrefab.GetComponent<Missile>();
                    if (hpml.dlz != null && nativeMsl != null && nativeMsl.dlzData != null)
                        hpml.dlz.missileDlzData = nativeMsl.dlzData;

                    if (missileSourceOverride != null && missileSourceOverride.perMissileCost > 0f)
                        hpml.perMissileCost = missileSourceOverride.perMissileCost;
                }
                else if (missileSourceOverride != null)
                {
                    if (!string.IsNullOrEmpty(missileSourceOverride.missileResourcePath))
                        hpml.missileResourcePath = missileSourceOverride.missileResourcePath;

                    if (hpml.ml != null && missileSourceOverride.ml != null && missileSourceOverride.ml.missilePrefab != null)
                        hpml.ml.missilePrefab = missileSourceOverride.ml.missilePrefab;

                    if (hpml.dlz != null && missileSourceOverride.dlz != null && missileSourceOverride.dlz.missileDlzData != null)
                        hpml.dlz.missileDlzData = missileSourceOverride.dlz.missileDlzData;

                    if (missileSourceOverride.perMissileCost > 0f)
                        hpml.perMissileCost = missileSourceOverride.perMissileCost;
                }
            }

            f22.allEquipPrefabs.Add(clone);
            AddedEquipClones.Add(clone);
            if (extInfo != null && extInfo.allEquipPrefabs != null && !extInfo.allEquipPrefabs.Contains(clone))
            {
                extInfo.allEquipPrefabs.Add(clone);
            }

            if (!string.IsNullOrEmpty(resBase))
            {
                string fullResPath = resBase + "/" + newEquipName;
                VTResources.RegisterOverriddenResource(fullResPath, clone);
                VTNetworkManager.RegisterOverrideResource(fullResPath, clone);
                RegisteredResourcePaths.Add(fullResPath);
            }

            return 1;
        }
    }

    [HarmonyPatch(typeof(VTResources), "SetupExternalVehicle")]
    internal static class VTResources_SetupExternalVehicle_Patch
    {
        private static void Postfix(PlayerVehicle pv)
        {
            try
            {
                if (pv != null && string.Equals(pv.vehicleName, ExternalHardpointsPatch.F22VehicleName, StringComparison.OrdinalIgnoreCase))
                {
                    ExternalHardpointsPatch.EnsureF22Upgraded(pv);
                }
            }
            catch (Exception ex)
            {
                Main.LogError("Error upgrading F-22A in SetupExternalVehicle Postfix: " + ex);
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
                ExternalHardpointsPatch.EnsureExternalStoresUnlockedInCampaign(__result);
            }
            catch (Exception ex)
            {
                Main.LogError("Error unlocking F-22A external stores on loaded campaign: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(ExternalOptionalHardpoints), "Awake")]
    internal static class ExternalOptionalHardpoints_Awake_Patch
    {
        private static void Prefix(ExternalOptionalHardpoints __instance)
        {
            try
            {
                ExternalHardpointsPatch.EnsureOutboardPylonsOnInstance(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error creating F-22A outboard pylons in ExternalOptionalHardpoints.Awake: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(WeaponManagerUI), "Awake")]
    internal static class WeaponManagerUI_Awake_Patch
    {
        private static void Prefix(WeaponManagerUI __instance)
        {
            try
            {
                ExternalHardpointsPatch.RebuildCockpitSmsWingHardpoints(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error rebuilding F-22A sleek SMS wing indicators in WeaponManagerUI.Awake: " + ex);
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
                ExternalHardpointsPatch.EnsureF22Upgraded();
                ExternalHardpointsPatch.EnsureExternalStoresUnlockedInSave(campaignSave);
            }
            catch (Exception ex)
            {
                Main.LogError("Error upgrading F-22A in LoadoutConfigurator.Initialize Prefix: " + ex);
            }
        }

        private static void Postfix(LoadoutConfigurator __instance)
        {
            try
            {
                ExternalHardpointsPatch.UpgradeConfiguratorInstance(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error upgrading F-22A configurator lines/labels in LoadoutConfigurator.Initialize Postfix: " + ex);
            }
        }
    }
}
