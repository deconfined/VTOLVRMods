using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using VTOLVR.Multiplayer;

namespace CustomAircraftAdapter
{
    /// <summary>
    /// Adds loaded custom aircraft (F-22A, F-16, A-10D) as selectable alternate spawns on every
    /// eligible fixed-wing multiplayer slot on either team, without replacing any vanilla slots.
    /// Each slot defaults to its original vanilla aircraft (altIdx = -1) and lets players switch
    /// between the vanilla aircraft and any installed custom aircraft in the MP briefing room.
    /// </summary>
    internal static class MultiplayerSlotAdapter
    {
        private static readonly HashSet<string> FixedWingDonors = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "F-45A",
            "F/A-26B",
            "EF-24G",
            "T-55",
            "AV-42C"
        };

        // Track only the scenario and alternate-spawn field dictionaries we created.
        private static WeakReference<VTScenario> adaptedScenario;
        private static ConditionalWeakTable<Dictionary<string, string>, AircraftProfile> addedAltFields;

        public static void Cleanup()
        {
            adaptedScenario = null;
            addedAltFields = null;
        }

        public static void AdaptCurrentMultiplayerScenario(VTScenario scenarioOverride = null)
        {
            GetOrAdaptMultiplayerSlots(scenarioOverride ?? VTScenario.current);
        }

        private static List<UnitSpawner> GetOrAdaptMultiplayerSlots(VTScenario scenario)
        {
            VTScenario previous;
            if (adaptedScenario != null &&
                (!adaptedScenario.TryGetTarget(out previous) || !ReferenceEquals(previous, scenario)))
                Cleanup();

            if (scenario == null || !scenario.multiplayer ||
                scenario.units == null || scenario.units.units == null)
                return null;

            var targetSpawners = new List<UnitSpawner>();
            bool alreadyAdapted = false;
            foreach (UnitSpawner spawner in scenario.units.units.Values)
            {
                if (spawner == null || !(spawner.prefabUnitSpawn is MultiplayerSpawn))
                    continue;

                targetSpawners.Add(spawner);
                if (!alreadyAdapted && HasAdapterAlternates(spawner))
                    alreadyAdapted = true;
            }

            if (targetSpawners.Count == 0)
                return null;
            if (alreadyAdapted)
                return targetSpawners;

            // Deterministic SupportedAircraft order so host and every client assign identical altSpawnIdx values.
            List<AircraftProfile> loadedProfiles = LegacyAircraftFix.GetLoadedSupportedProfiles();
            if (loadedProfiles.Count == 0)
                return null;

            LegacyAircraftFix.RepairAllLoadedExternalVehicles();
            adaptedScenario = new WeakReference<VTScenario>(scenario);
            var addedAltsByUnitId = AppendAlternates(targetSpawners, loadedProfiles, out int totalAltsAdded);
            if (addedAltsByUnitId.Count > 0)
            {
                int carriersUpdated = SyncCarrierSpawnPoints(scenario, addedAltsByUnitId);
                Main.Log("MP scenario '" + (scenario.scenarioName ?? "") + "': retained all " +
                         targetSpawners.Count + " stock slots and added " + totalAltsAdded +
                         " selectable custom-aircraft alt spawns across " + addedAltsByUnitId.Count +
                         " fixed-wing slots (carriers synced: " + carriersUpdated + ").");
            }
            return targetSpawners;
        }

        // Alternates belong to the original spawner, so team, flight and carrier stay with that slot.
        private static Dictionary<int, List<int>> AppendAlternates(
            List<UnitSpawner> targetSpawners, List<AircraftProfile> loadedProfiles, out int totalAltsAdded)
        {
            targetSpawners.Sort((a, b) => a.unitInstanceID.CompareTo(b.unitInstanceID));
            addedAltFields = new ConditionalWeakTable<Dictionary<string, string>, AircraftProfile>();
            var addedAltsByUnitId = new Dictionary<int, List<int>>();
            totalAltsAdded = 0;

            foreach (UnitSpawner spawner in targetSpawners)
            {
                var existingAltFieldList = CollectExistingAltFields(spawner);
                List<AircraftProfile> toAppend = GetProfilesToAppend(spawner.unitFields, existingAltFieldList, loadedProfiles);
                if (toAppend.Count == 0)
                    continue;

                bool wasSelectable = IsTruthyField(spawner.unitFields, "selectableAltSpawn");
                spawner.unitFields["selectableAltSpawn"] = "True";
                if (!wasSelectable)
                {
                    // Ensure the original vanilla aircraft (altIdx = -1) remains selectable in the picker.
                    spawner.mpSelectEnabled = true;
                }

                var mpSpawn = spawner.spawnedUnit as MultiplayerSpawn;
                if (mpSpawn != null)
                    mpSpawn.selectableAltSpawn = true;

                if (spawner.alternateSpawns == null)
                    spawner.alternateSpawns = new List<UnitSpawner.AlternateSpawn>(toAppend.Count);

                var addedIndices = new List<int>(toAppend.Count);
                for (int i = 0; i < toAppend.Count; i++)
                {
                    AircraftProfile profile = toAppend[i];
                    Dictionary<string, string> altFields = BuildAlternateFields(spawner.unitFields, profile);
                    addedAltFields.Add(altFields, profile);

                    var alt = new UnitSpawner.AlternateSpawn();
                    alt.globalPos = spawner.originalGlobalPos;
                    alt.rotation = spawner.spawnerRotation;
                    alt.onCarrier = spawner.onCarrier;
                    alt.placementMode = spawner.editorPlacementMode;
                    alt.weight = 0f;            // Never randomly rolled; vanilla aircraft stays the default spawn.
                    alt.mpSelectEnabled = true; // Selectable in the MP briefing room Select Spawn UI.
                    alt.unitFields = altFields;

                    int newIdx = spawner.alternateSpawns.Count;
                    spawner.alternateSpawns.Add(alt);
                    addedIndices.Add(newIdx);
                    totalAltsAdded++;
                }

                addedAltsByUnitId[spawner.unitInstanceID] = addedIndices;
            }
            return addedAltsByUnitId;
        }

        public static void EnforceUnrestrictedEquipment(VTScenario scenarioOverride = null)
        {
            VTScenario scenario = scenarioOverride ?? VTScenario.current;
            var slots = GetOrAdaptMultiplayerSlots(scenario);
            if (slots == null)
                return;

            foreach (UnitSpawner spawner in slots)
            {
                if (spawner == null || spawner.alternateSpawns == null)
                    continue;

                bool touchedSlot = false;
                for (int i = 0; i < spawner.alternateSpawns.Count; i++)
                {
                    var alt = spawner.alternateSpawns[i];
                    if (alt != null && GetAddedProfile(alt.unitFields) != null)
                    {
                        // In VTOL VR MP, MultiplayerSpawn.equipment is a blacklist: "" = all equips allowed.
                        alt.unitFields["equipment"] = "";
                        alt.unitFields["selectableAltSpawn"] = "True";
                        touchedSlot = true;
                    }
                }

                if (touchedSlot)
                {
                    var mpSpawn = spawner.spawnedUnit as MultiplayerSpawn;
                    if (mpSpawn != null)
                        mpSpawn.selectableAltSpawn = true;
                }
            }
        }

        internal static List<AircraftProfile> GetProfilesToAppend(
            Dictionary<string, string> baseFields,
            IList<Dictionary<string, string>> existingAltFields,
            IList<AircraftProfile> loadedProfiles)
        {
            var result = new List<AircraftProfile>();
            if (baseFields == null || loadedProfiles == null || loadedProfiles.Count == 0)
                return result;

            string baseVehicle = GetVehicleField(baseFields);
            if (!FixedWingDonors.Contains(baseVehicle))
                return result;

            var existingVehicles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            existingVehicles.Add(baseVehicle);

            if (existingAltFields != null)
            {
                for (int i = 0; i < existingAltFields.Count; i++)
                {
                    string altVehicle = GetVehicleField(existingAltFields[i]);
                    if (!string.IsNullOrEmpty(altVehicle))
                        existingVehicles.Add(altVehicle);
                }
            }

            for (int i = 0; i < loadedProfiles.Count; i++)
            {
                AircraftProfile profile = loadedProfiles[i];
                if (profile != null && !existingVehicles.Contains(profile.VehicleName))
                    result.Add(profile);
            }

            return result;
        }

        internal static Dictionary<string, string> BuildAlternateFields(
            Dictionary<string, string> baseFields,
            AircraftProfile profile)
        {
            var fields = new Dictionary<string, string>();
            if (baseFields != null)
            {
                foreach (var kv in baseFields)
                    fields[kv.Key] = kv.Value;
            }

            fields["vehicle"] = profile.VehicleName;
            fields["equipment"] = "";
            fields["slots"] = "1";
            fields["b_eqAssignmentMode"] = "False";
            fields["forcedEquipsList"] = "";
            fields["liveryRef"] = "";
            fields["selectableAltSpawn"] = "True";
            return fields;
        }

        /// <summary>
        /// Updates AICarrierSpawn.carrierSpawns entries (format: "bayIdx:unitID[:alt0:alt1...];...")
        /// so any carrier bay hosting a slot's base spawn (-1) also hosts our newly appended
        /// custom-aircraft alternate spawns on the same carrier deck/catapult bay.
        /// </summary>
        internal static string AppendCarrierSpawnAlts(
            string rawCarrierSpawns,
            Dictionary<int, List<int>> addedAltsByUnitId)
        {
            if (string.IsNullOrEmpty(rawCarrierSpawns) || addedAltsByUnitId == null || addedAltsByUnitId.Count == 0)
                return rawCarrierSpawns;

            List<string> entries = ConfigNodeUtils.ParseList(rawCarrierSpawns);
            if (entries == null || entries.Count == 0)
                return rawCarrierSpawns;

            bool changed = false;
            for (int i = 0; i < entries.Count; i++)
            {
                string entry = entries[i];
                if (string.IsNullOrEmpty(entry))
                    continue;

                string[] parts = entry.Split(':');
                if (parts.Length < 2)
                    continue;

                int unitId;
                if (!int.TryParse(parts[1], out unitId))
                    continue;

                List<int> addedAlts;
                if (!addedAltsByUnitId.TryGetValue(unitId, out addedAlts) || addedAlts == null || addedAlts.Count == 0)
                    continue;

                var existingAlts = new HashSet<int>();
                bool hostsBaseSpawn = false;

                if (parts.Length == 2)
                {
                    // VTOL VR CarrierSpawnPoint.ConstructFromValue defaults 2-part entries to alts = [-1].
                    hostsBaseSpawn = true;
                    existingAlts.Add(-1);
                }
                else
                {
                    for (int p = 2; p < parts.Length; p++)
                    {
                        int altIdx;
                        if (int.TryParse(parts[p], out altIdx))
                        {
                            existingAlts.Add(altIdx);
                            if (altIdx == -1)
                                hostsBaseSpawn = true;
                        }
                    }
                }

                if (!hostsBaseSpawn)
                    continue;

                var updated = entry;
                if (parts.Length == 2)
                    updated += ":-1";

                bool entryChanged = false;
                for (int a = 0; a < addedAlts.Count; a++)
                {
                    int newAlt = addedAlts[a];
                    if (existingAlts.Add(newAlt))
                    {
                        updated += ":" + newAlt;
                        entryChanged = true;
                    }
                }

                if (entryChanged)
                {
                    entries[i] = updated;
                    changed = true;
                }
            }

            return changed ? ConfigNodeUtils.WriteList(entries) : rawCarrierSpawns;
        }

        private static int SyncCarrierSpawnPoints(VTScenario scenario, Dictionary<int, List<int>> addedAltsByUnitId)
        {
            int updatedCount = 0;
            foreach (UnitSpawner unit in scenario.units.units.Values)
            {
                if (unit == null || unit.unitFields == null)
                    continue;

                string raw;
                if (!unit.unitFields.TryGetValue("carrierSpawns", out raw) || string.IsNullOrEmpty(raw))
                    continue;

                string updated = AppendCarrierSpawnAlts(raw, addedAltsByUnitId);
                if (!string.Equals(updated, raw, StringComparison.Ordinal))
                {
                    unit.unitFields["carrierSpawns"] = updated;
                    updatedCount++;
                }
            }
            return updatedCount;
        }

        private static List<Dictionary<string, string>> CollectExistingAltFields(UnitSpawner spawner)
        {
            if (spawner.alternateSpawns == null || spawner.alternateSpawns.Count == 0)
                return null;

            var list = new List<Dictionary<string, string>>(spawner.alternateSpawns.Count);
            for (int i = 0; i < spawner.alternateSpawns.Count; i++)
            {
                var alt = spawner.alternateSpawns[i];
                if (alt != null && alt.unitFields != null)
                    list.Add(alt.unitFields);
            }
            return list;
        }

        private static bool HasAdapterAlternates(UnitSpawner spawner)
        {
            if (spawner == null || spawner.alternateSpawns == null)
                return false;

            for (int i = 0; i < spawner.alternateSpawns.Count; i++)
            {
                var alt = spawner.alternateSpawns[i];
                if (alt != null && GetAddedProfile(alt.unitFields) != null)
                    return true;
            }
            return false;
        }

        private static AircraftProfile GetAddedProfile(Dictionary<string, string> fields)
        {
            AircraftProfile profile;
            if (fields != null && addedAltFields != null && addedAltFields.TryGetValue(fields, out profile) &&
                string.Equals(GetVehicleField(fields), profile.VehicleName, StringComparison.OrdinalIgnoreCase))
                return profile;
            return null;
        }

        private static bool IsTruthyField(Dictionary<string, string> fields, string key)
        {
            string val;
            return fields != null &&
                   fields.TryGetValue(key, out val) &&
                   string.Equals(val != null ? val.Trim() : "", "True", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetVehicleField(Dictionary<string, string> fields)
        {
            if (fields == null) return "";
            string val;
            if (!fields.TryGetValue("vehicle", out val) || string.IsNullOrEmpty(val))
                return "";
            return val.Trim();
        }
    }

    [HarmonyPatch(typeof(ScenarioUnits), "LoadFromScenarioNode")]
    internal static class ScenarioUnits_LoadFromScenarioNode_Patch
    {
        private static void Postfix(ScenarioUnits __instance)
        {
            try
            {
                VTScenario scenario = VTScenario.current;
                if (scenario != null && ReferenceEquals(scenario.units, __instance))
                    MultiplayerSlotAdapter.AdaptCurrentMultiplayerScenario(scenario);
            }
            catch (Exception ex)
            {
                Main.LogError("Error in AdaptCurrentMultiplayerScenario: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(VTScenario), "ResolveNewEquips")]
    internal static class VTScenario_ResolveNewEquips_Patch
    {
        private static void Postfix(VTScenario __instance)
        {
            try
            {
                MultiplayerSlotAdapter.EnforceUnrestrictedEquipment(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error in EnforceUnrestrictedEquipment: " + ex);
            }
        }
    }

    [HarmonyPatch(typeof(VTOLMPSceneManager), "SetupVehicleSlots")]
    internal static class VTOLMPSceneManager_SetupVehicleSlots_Patch
    {
        private static void Prefix()
        {
            try
            {
                LegacyAircraftFix.RepairAllLoadedExternalVehicles();
                MultiplayerSlotAdapter.EnforceUnrestrictedEquipment();
            }
            catch (Exception ex)
            {
                Main.LogError("Error in SetupVehicleSlots Prefix: " + ex);
            }
        }
    }
}
