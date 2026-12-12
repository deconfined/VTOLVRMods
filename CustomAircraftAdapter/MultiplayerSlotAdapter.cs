using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using VTOLVR.Multiplayer;

namespace CustomAircraftAdapter
{
    /// <summary>
    /// Adapts hosted multiplayer PvE scenarios in memory for every currently loaded custom aircraft
    /// (F-22A, F-16, A-10D), allocating up to a 4-ship flight per installed aircraft whenever surplus
    /// fixed-wing slots allow and grouping each aircraft into its own dedicated phonetic flight
    /// (Romeo = F-22A, Victor = F-16, Whiskey = A-10D).
    /// </summary>
    internal static class MultiplayerSlotAdapter
    {
        private const int MaxSlotsPerAircraft = 4;

        private static readonly HashSet<string> FixedWingDonors = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "F-45A",
            "F/A-26B",
            "EF-24G",
            "T-55",
            "AV-42C"
        };

        // IDs can be reused. Only fields we actually converted belong to us, including alternates.
        private static WeakReference<VTScenario> adaptedScenario;
        private static ConditionalWeakTable<Dictionary<string, string>, AircraftProfile> convertedFields;

        private static bool convertedSlotsGrouped;

        public static void Cleanup()
        {
            adaptedScenario = null;
            convertedFields = null;
            convertedSlotsGrouped = false;
        }

        public static void AdaptCurrentMultiplayerScenario(VTScenario scenarioOverride = null)
        {
            GetOrAdaptHostedSlots(scenarioOverride ?? VTScenario.current);
        }

        private static List<UnitSpawner> GetOrAdaptHostedSlots(VTScenario scenario)
        {
            VTScenario previous;
            if (adaptedScenario != null &&
                (!adaptedScenario.TryGetTarget(out previous) || !ReferenceEquals(previous, scenario)))
                Cleanup();

            if (scenario == null || !scenario.multiplayer || !VTOLMPLobbyManager.isLobbyHost ||
                scenario.units == null || scenario.units.units == null)
                return null;

            var targetSpawners = new List<UnitSpawner>();
            bool alreadyAdapted = false;
            foreach (UnitSpawner spawner in scenario.units.units.Values)
            {
                if (spawner == null || !(spawner.prefabUnitSpawn is MultiplayerSpawn))
                    continue;

                // A playable team on both sides means PvP, even if only one has donors.
                if (targetSpawners.Count != 0 && targetSpawners[0].team != spawner.team)
                    return null;

                targetSpawners.Add(spawner);
                if (!alreadyAdapted && GetConvertedProfile(spawner.unitFields) != null)
                    alreadyAdapted = true;
            }

            if (targetSpawners.Count == 0)
                return null;
            if (alreadyAdapted)
                return targetSpawners;

            List<AircraftProfile> loadedProfiles = LegacyAircraftFix.GetLoadedSupportedProfiles();
            if (loadedProfiles.Count == 0)
                return null;

            LegacyAircraftFix.RepairAllLoadedExternalVehicles();
            targetSpawners.Sort((a, b) => a.unitInstanceID.CompareTo(b.unitInstanceID));

            // A slot and its alternates must be safe to convert together.
            var slots = new List<Dictionary<string, string>>(targetSpawners.Count);
            foreach (UnitSpawner spawner in targetSpawners)
            {
                var fields = spawner.unitFields;
                if (spawner.alternateSpawns != null && FixedWingDonors.Contains(GetVehicleField(fields)))
                {
                    foreach (var alt in spawner.alternateSpawns)
                    {
                        if (alt == null || !FixedWingDonors.Contains(GetVehicleField(alt.unitFields)))
                        {
                            fields = null;
                            break;
                        }
                    }
                }
                slots.Add(fields);
            }

            var allocations = AllocateSlotsForProfiles(slots, loadedProfiles);
            if (allocations.Count == 0)
                return null;

            adaptedScenario = new WeakReference<VTScenario>(scenario);
            convertedFields = new ConditionalWeakTable<Dictionary<string, string>, AircraftProfile>();
            convertedSlotsGrouped = false;

            int totalConverted = 0;
            foreach (var allocation in allocations)
            {
                AircraftProfile profile = allocation.Key;
                foreach (int index in allocation.Value)
                {
                    UnitSpawner spawner = targetSpawners[index];
                    string origVeh = GetVehicleField(spawner.unitFields);
                    ConvertSpawnerToProfile(spawner, profile);
                    totalConverted++;

                    int altCount = spawner.alternateSpawns != null ? spawner.alternateSpawns.Count : 0;
                    Main.Log("MP Slot adapted: unitID=" + spawner.unitInstanceID +
                             " (" + origVeh + " -> " + profile.VehicleName + ", altSpawns=" + altCount + ")");
                }
            }

            Main.Log("MP scenario '" + (scenario.scenarioName ?? "") + "': adapted " +
                     totalConverted + " of " + targetSpawners.Count + " player slots across " +
                     allocations.Count + " custom aircraft.");
            return targetSpawners;
        }

        // Input order is ascending unit ID. Pop from the tail so the vanilla lead survives
        // unless a missing profile needs a first slot and all surplus has been exhausted.
        private static Dictionary<AircraftProfile, List<int>> AllocateSlotsForProfiles(
            List<Dictionary<string, string>> slots, IList<AircraftProfile> profiles)
        {
            var existingVehicles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var donors = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < slots.Count; i++)
            {
                string vehicle = GetVehicleField(slots[i]);
                if (!FixedWingDonors.Contains(vehicle))
                {
                    existingVehicles.Add(vehicle);
                    continue;
                }

                List<int> indices;
                if (!donors.TryGetValue(vehicle, out indices))
                    donors[vehicle] = indices = new List<int>();
                indices.Add(i);
            }

            var allocations = new Dictionary<AircraftProfile, List<int>>();
            for (int round = 0; round < MaxSlotsPerAircraft; round++)
            {
                for (int p = 0; p < profiles.Count; p++)
                {
                    AircraftProfile profile = profiles[p];
                    if (existingVehicles.Contains(profile.VehicleName))
                        continue;

                    int index = PopPreferredSlot(donors, profile.DonorVehiclePriority, 1);
                    if (index < 0 && round == 0)
                        index = PopPreferredSlot(donors, profile.DonorVehiclePriority, 0);
                    if (index < 0)
                        return allocations;

                    if (round == 0)
                        allocations[profile] = new List<int>(MaxSlotsPerAircraft);
                    allocations[profile].Add(index);
                }

                if (allocations.Count == 0)
                    break;
            }

            return allocations;
        }

        private static int PopPreferredSlot(
            Dictionary<string, List<int>> donors, string[] priorityOrder, int reserve)
        {
            List<int> selected = null;
            if (priorityOrder != null)
            {
                foreach (string vehicle in priorityOrder)
                {
                    if (donors.TryGetValue(vehicle, out selected) && selected.Count > reserve)
                        break;
                }
            }

            if (selected == null || selected.Count <= reserve)
            {
                foreach (var pool in donors.Values)
                {
                    if (pool.Count > reserve)
                    {
                        selected = pool;
                        break;
                    }
                }
            }

            if (selected == null || selected.Count <= reserve)
                return -1;

            int last = selected.Count - 1;
            int index = selected[last];
            selected.RemoveAt(last);
            return index;
        }

        private static AircraftProfile GetConvertedProfile(Dictionary<string, string> fields)
        {
            AircraftProfile profile;
            if (fields != null && convertedFields != null && convertedFields.TryGetValue(fields, out profile) &&
                string.Equals(GetVehicleField(fields), profile.VehicleName, StringComparison.OrdinalIgnoreCase))
                return profile;
            return null;
        }

        public static void EnforceUnrestrictedEquipmentAndGroupFlights(VTScenario scenarioOverride = null)
        {
            VTScenario scenario = scenarioOverride ?? VTScenario.current;
            var slots = GetOrAdaptHostedSlots(scenario);
            if (slots == null)
                return;

            var spawnersByProfile = !convertedSlotsGrouped && scenario.groups != null
                ? new Dictionary<AircraftProfile, List<UnitSpawner>>() : null;
            foreach (UnitSpawner spawner in slots)
            {
                AircraftProfile profile = GetConvertedProfile(spawner.unitFields);
                if (profile == null)
                    continue;

                // In VTOL VR MP, MultiplayerSpawn.equipment is a blacklist: "" = all equips allowed.
                spawner.unitFields["equipment"] = "";
                if (spawner.alternateSpawns != null)
                {
                    foreach (var alt in spawner.alternateSpawns)
                    {
                        if (alt != null && GetConvertedProfile(alt.unitFields) == profile)
                            alt.unitFields["equipment"] = "";
                    }
                }

                if (spawnersByProfile == null)
                    continue;

                List<UnitSpawner> list;
                if (!spawnersByProfile.TryGetValue(profile, out list))
                    spawnersByProfile[profile] = list = new List<UnitSpawner>();
                list.Add(spawner);
            }

            if (spawnersByProfile != null)
                GroupConvertedFlights(scenario, spawnersByProfile);
        }

        private static void GroupConvertedFlights(VTScenario scenario,
            Dictionary<AircraftProfile, List<UnitSpawner>> spawnersByProfile)
        {
            for (int p = 0; p < LegacyAircraftFix.SupportedAircraft.Length; p++)
            {
                AircraftProfile profile = LegacyAircraftFix.SupportedAircraft[p];
                List<UnitSpawner> spawners;
                if (!spawnersByProfile.TryGetValue(profile, out spawners) || spawners.Count == 0)
                    continue;

                // Sort deterministically by unitInstanceID (matching VTOLMPSceneManager.SlotComparer)
                spawners.Sort((a, b) => a.unitInstanceID.CompareTo(b.unitInstanceID));

                Teams team = spawners[0].team;
                PhoneticLetters chosenLetter;
                if (!TryPickUnusedFlightLetter(scenario.groups, team, profile.PreferredFlightCallsign, out chosenLetter))
                {
                    Main.LogWarn("No unused phonetic callsign available for " + profile.VehicleName + " flight grouping.");
                    continue;
                }

                for (int i = 0; i < spawners.Count; i++)
                {
                    UnitSpawner sp = spawners[i];
                    scenario.groups.RemoveUnitFromGroups(sp);
                    scenario.groups.AddUnitToGroup(sp, chosenLetter);

                    string grpValue;
                    if (sp.unitFields != null && sp.unitFields.TryGetValue("unitGroup", out grpValue) &&
                        sp.alternateSpawns != null)
                    {
                        for (int a = 0; a < sp.alternateSpawns.Count; a++)
                        {
                            var alt = sp.alternateSpawns[a];
                            if (alt != null && GetConvertedProfile(alt.unitFields) == profile)
                                alt.unitFields["unitGroup"] = grpValue;
                        }
                    }
                }

                Main.Log("Grouped " + spawners.Count + " " + profile.VehicleName + " MP slots into unified flight '" +
                         chosenLetter + "' (" + chosenLetter + " 1-1" +
                         (spawners.Count > 1 ? " .. " + chosenLetter + " 1-" + spawners.Count : "") + ").");
            }

            convertedSlotsGrouped = true;
        }

        private static bool TryPickUnusedFlightLetter(
            VTUnitGroup groups,
            Teams team,
            PhoneticLetters preferred,
            out PhoneticLetters chosen)
        {
            if (groups.GetUnitGroup(team, preferred) == null)
            {
                chosen = preferred;
                return true;
            }

            for (int idx = 0; idx < 26; idx++)
            {
                PhoneticLetters candidate = (PhoneticLetters)idx;
                if (groups.GetUnitGroup(team, candidate) == null)
                {
                    chosen = candidate;
                    return true;
                }
            }

            chosen = preferred;
            return false;
        }

        private static void ConvertSpawnerToProfile(UnitSpawner spawner, AircraftProfile profile)
        {
            if (spawner == null || profile == null) return;

            ApplyProfileFields(spawner.unitFields, profile);

            if (spawner.alternateSpawns != null)
            {
                for (int i = 0; i < spawner.alternateSpawns.Count; i++)
                {
                    var alt = spawner.alternateSpawns[i];
                    if (alt != null)
                        ApplyProfileFields(alt.unitFields, profile);
                }
            }
        }

        private static void ApplyProfileFields(Dictionary<string, string> fields, AircraftProfile profile)
        {
            if (!FixedWingDonors.Contains(GetVehicleField(fields))) return;

            convertedFields.Add(fields, profile);
            fields["vehicle"] = profile.VehicleName;
            fields["equipment"] = "";
            fields["slots"] = "1";
            fields["b_eqAssignmentMode"] = "False";
            fields["forcedEquipsList"] = "";
            fields["liveryRef"] = "";

            string oldLabel;
            fields.TryGetValue("slotLabel", out oldLabel);
            if (string.IsNullOrEmpty(oldLabel))
            {
                fields["slotLabel"] = profile.VehicleName;
            }
            else if (oldLabel.IndexOf(profile.VehicleName, StringComparison.OrdinalIgnoreCase) < 0)
            {
                fields["slotLabel"] = profile.DisplayTag + " " + oldLabel;
            }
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
                MultiplayerSlotAdapter.EnforceUnrestrictedEquipmentAndGroupFlights(__instance);
            }
            catch (Exception ex)
            {
                Main.LogError("Error in EnforceUnrestrictedEquipmentAndGroupFlights: " + ex);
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
                MultiplayerSlotAdapter.EnforceUnrestrictedEquipmentAndGroupFlights();
            }
            catch (Exception ex)
            {
                Main.LogError("Error in SetupVehicleSlots Prefix: " + ex);
            }
        }
    }
}
