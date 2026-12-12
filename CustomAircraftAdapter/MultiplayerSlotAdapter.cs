using System;
using System.Collections.Generic;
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

        // unitInstanceID -> assigned AircraftProfile
        private static readonly Dictionary<int, AircraftProfile> ConvertedUnitProfiles =
            new Dictionary<int, AircraftProfile>();

        private static bool convertedSlotsGrouped;

        public static void Cleanup()
        {
            ConvertedUnitProfiles.Clear();
            convertedSlotsGrouped = false;
        }

        public static void AdaptCurrentMultiplayerScenario(VTScenario scenarioOverride = null)
        {
            ConvertedUnitProfiles.Clear();
            convertedSlotsGrouped = false;

            VTScenario scenario = scenarioOverride ?? VTScenario.current;
            if (scenario == null || !scenario.multiplayer)
                return;

            // Only adapt lobbies hosted by the local player (solo/private PvE sessions)
            if (!VTOLMPLobbyManager.isLobbyHost)
                return;

            List<AircraftProfile> loadedProfiles = LegacyAircraftFix.GetLoadedSupportedProfiles();
            if (loadedProfiles.Count == 0)
                return;

            LegacyAircraftFix.RepairAllLoadedExternalVehicles();

            if (scenario.units == null || scenario.units.units == null)
                return;

            var alliedSpawners = new List<UnitSpawner>();
            var enemySpawners = new List<UnitSpawner>();

            foreach (UnitSpawner spawner in scenario.units.units.Values)
            {
                if (spawner == null || !(spawner.prefabUnitSpawn is MultiplayerSpawn))
                    continue;

                if (spawner.team == Teams.Allied)
                    alliedSpawners.Add(spawner);
                else
                    enemySpawners.Add(spawner);
            }

            List<UnitSpawner> targetSpawners = alliedSpawners.Count > 0 ? alliedSpawners : enemySpawners;
            if (targetSpawners.Count == 0)
                return;

            targetSpawners.Sort((a, b) => a.unitInstanceID.CompareTo(b.unitInstanceID));

            // Exclude any custom aircraft already natively included in the scenario
            var existingVehicles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < targetSpawners.Count; i++)
            {
                string veh = GetVehicleField(targetSpawners[i].unitFields);
                if (!string.IsNullOrEmpty(veh))
                    existingVehicles.Add(veh);
            }

            var profilesToAdd = new List<AircraftProfile>();
            for (int i = 0; i < loadedProfiles.Count; i++)
            {
                if (!existingVehicles.Contains(loadedProfiles[i].VehicleName))
                    profilesToAdd.Add(loadedProfiles[i]);
            }

            if (profilesToAdd.Count == 0)
            {
                Main.Log("MP scenario already natively includes all loaded custom aircraft; skipping slot conversion.");
                return;
            }

            // Allocate up to 4 slots per installed custom aircraft from surplus fixed-wing slots
            Dictionary<AircraftProfile, List<UnitSpawner>> allocations =
                AllocateSlotsForProfiles(targetSpawners, profilesToAdd);

            int totalConverted = 0;
            for (int p = 0; p < profilesToAdd.Count; p++)
            {
                AircraftProfile profile = profilesToAdd[p];
                List<UnitSpawner> assigned;
                if (!allocations.TryGetValue(profile, out assigned) || assigned.Count == 0)
                    continue;

                for (int i = 0; i < assigned.Count; i++)
                {
                    UnitSpawner spawner = assigned[i];
                    string origVeh = GetVehicleField(spawner.unitFields);
                    ConvertSpawnerToProfile(spawner, profile);
                    ConvertedUnitProfiles[spawner.unitInstanceID] = profile;
                    totalConverted++;

                    int altCount = spawner.alternateSpawns != null ? spawner.alternateSpawns.Count : 0;
                    Main.Log("MP Slot adapted: unitID=" + spawner.unitInstanceID +
                             " (" + origVeh + " -> " + profile.VehicleName + ", altSpawns=" + altCount + ")");
                }
            }

            if (totalConverted > 0)
            {
                Main.Log("MP scenario '" + (scenario.scenarioName ?? "") + "': adapted " +
                         totalConverted + " of " + targetSpawners.Count + " player slots across " +
                         profilesToAdd.Count + " custom aircraft.");
            }
        }

        private static Dictionary<AircraftProfile, List<UnitSpawner>> AllocateSlotsForProfiles(
            List<UnitSpawner> targetSpawners,
            List<AircraftProfile> profiles)
        {
            var allocations = new Dictionary<AircraftProfile, List<UnitSpawner>>();
            for (int i = 0; i < profiles.Count; i++)
                allocations[profiles[i]] = new List<UnitSpawner>();

            // Partition fixed-wing slots into Surplus (slots beyond the 1st of each vanilla type,
            // popped from tail first so vanilla flight leads remain intact) and Reserve (the 1st slot
            // of each vanilla type, only touched if needed so every custom jet gets at least 1 slot).
            var byVeh = new Dictionary<string, List<UnitSpawner>>(StringComparer.OrdinalIgnoreCase);
            var nonFixedWing = new List<UnitSpawner>();

            for (int i = 0; i < targetSpawners.Count; i++)
            {
                UnitSpawner sp = targetSpawners[i];
                string veh = GetVehicleField(sp.unitFields);
                if (FixedWingDonors.Contains(veh))
                {
                    List<UnitSpawner> list;
                    if (!byVeh.TryGetValue(veh, out list))
                    {
                        list = new List<UnitSpawner>();
                        byVeh[veh] = list;
                    }
                    list.Add(sp);
                }
                else
                {
                    nonFixedWing.Add(sp);
                }
            }

            var surplusByVeh = new Dictionary<string, List<UnitSpawner>>(StringComparer.OrdinalIgnoreCase);
            var reserveByVeh = new Dictionary<string, List<UnitSpawner>>(StringComparer.OrdinalIgnoreCase);

            foreach (var kvp in byVeh)
            {
                List<UnitSpawner> list = kvp.Value;
                if (list.Count == 0) continue;

                // Keep index 0 in reserve (flight lead preserved while surplus exists)
                reserveByVeh[kvp.Key] = new List<UnitSpawner> { list[0] };

                if (list.Count >= 2)
                {
                    var surplus = new List<UnitSpawner>();
                    // Take from end of flight first (1-4, 1-3, 1-2) so remaining vanilla flight stays 1-1..1-k
                    for (int idx = list.Count - 1; idx >= 1; idx--)
                        surplus.Add(list[idx]);
                    surplusByVeh[kvp.Key] = surplus;
                }
            }

            // Round-robin up to MaxSlotsPerAircraft (4) slots per installed custom aircraft
            for (int round = 0; round < MaxSlotsPerAircraft; round++)
            {
                bool anyAssignedThisRound = false;

                for (int p = 0; p < profiles.Count; p++)
                {
                    AircraftProfile profile = profiles[p];
                    UnitSpawner picked = PopPreferredSlot(surplusByVeh, profile.DonorVehiclePriority);

                    // Only dip into reserve on round 0 so every installed custom aircraft gets at least 1 slot
                    if (picked == null && round == 0)
                    {
                        picked = PopPreferredSlot(reserveByVeh, profile.DonorVehiclePriority);
                        if (picked == null && nonFixedWing.Count > 0)
                        {
                            picked = nonFixedWing[nonFixedWing.Count - 1];
                            nonFixedWing.RemoveAt(nonFixedWing.Count - 1);
                        }
                    }

                    if (picked != null)
                    {
                        allocations[profile].Add(picked);
                        anyAssignedThisRound = true;
                    }
                }

                if (!anyAssignedThisRound)
                    break;
            }

            return allocations;
        }

        private static UnitSpawner PopPreferredSlot(
            Dictionary<string, List<UnitSpawner>> poolByVeh,
            string[] priorityOrder)
        {
            if (priorityOrder != null)
            {
                for (int i = 0; i < priorityOrder.Length; i++)
                {
                    List<UnitSpawner> list;
                    if (poolByVeh.TryGetValue(priorityOrder[i], out list) && list.Count > 0)
                    {
                        UnitSpawner sp = list[0];
                        list.RemoveAt(0);
                        return sp;
                    }
                }
            }

            foreach (var kvp in poolByVeh)
            {
                if (kvp.Value.Count > 0)
                {
                    UnitSpawner sp = kvp.Value[0];
                    kvp.Value.RemoveAt(0);
                    return sp;
                }
            }

            return null;
        }

        public static void EnforceUnrestrictedEquipmentAndGroupFlights(VTScenario scenarioOverride = null)
        {
            VTScenario scenario = scenarioOverride ?? VTScenario.current;
            if (scenario == null || !scenario.multiplayer || scenario.units == null || scenario.units.units == null)
                return;

            if (ConvertedUnitProfiles.Count == 0)
            {
                AdaptCurrentMultiplayerScenario(scenario);
                if (ConvertedUnitProfiles.Count == 0)
                    return;
            }

            foreach (int unitId in ConvertedUnitProfiles.Keys)
            {
                UnitSpawner spawner;
                if (!scenario.units.units.TryGetValue(unitId, out spawner) || spawner == null)
                    continue;

                if (spawner.unitFields != null)
                {
                    // In VTOL VR MP, MultiplayerSpawn.equipment is a blacklist: "" = all equips allowed
                    spawner.unitFields["equipment"] = "";
                }

                if (spawner.alternateSpawns != null)
                {
                    for (int i = 0; i < spawner.alternateSpawns.Count; i++)
                    {
                        var alt = spawner.alternateSpawns[i];
                        if (alt != null && alt.unitFields != null)
                            alt.unitFields["equipment"] = "";
                    }
                }
            }

            // Now that VTUnitGroup.LoadFromScenarioNode has finished loading scenario groups,
            // group each custom aircraft's adapted slots into its own dedicated phonetic flight!
            GroupConvertedFlights(scenario);
        }

        private static void GroupConvertedFlights(VTScenario scenario)
        {
            if (convertedSlotsGrouped || scenario == null || scenario.groups == null ||
                scenario.units == null || scenario.units.units == null || ConvertedUnitProfiles.Count == 0)
            {
                return;
            }

            var spawnersByProfile = new Dictionary<AircraftProfile, List<UnitSpawner>>();
            foreach (var kvp in ConvertedUnitProfiles)
            {
                UnitSpawner sp;
                if (!scenario.units.units.TryGetValue(kvp.Key, out sp) || sp == null)
                    continue;

                List<UnitSpawner> list;
                if (!spawnersByProfile.TryGetValue(kvp.Value, out list))
                {
                    list = new List<UnitSpawner>();
                    spawnersByProfile[kvp.Value] = list;
                }
                list.Add(sp);
            }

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
                            if (alt != null && alt.unitFields != null)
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
            if (fields == null || profile == null) return;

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
        private static void Postfix()
        {
            try
            {
                MultiplayerSlotAdapter.AdaptCurrentMultiplayerScenario();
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
