using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace CustomSoundsFix
{
    /// <summary>
    /// Pure-runtime reflection fix for CheeseMods.CustomSounds (3311941009) — zero compile-time
    /// dependency on CustomSounds.dll, zero copied code or audio assets:
    /// 1. CustomSounds only sets CustomBetty.currentBetty inside Main.SceneLoaded() for ReadyRoom (2)
    ///    and VehicleConfiguration (3). When CustomSounds finishes loading after the initial ReadyRoom
    ///    event and the player enters Multiplayer (CustomMapBase / CustomMapBase_OverCloud),
    ///    currentBetty remains null and all Betty/RWR packs stay silent/stock. We ensure currentBetty
    ///    is populated from loaded bettys before any vehicle sound component initializes.
    /// 2. CustomSounds' Patch_DashRWR_Start checks `betty.irMissileIncoming != null` instead of
    ///    `betty.lockBlip != null` before assigning `DashRWR.lockBlip`, breaking custom RWR lock
    ///    tones for any voice pack without an RWRIRMissileIncoming clip.
    /// </summary>
    internal static class CustomSoundsFixLogic
    {
        private static bool reflectionResolved;
        private static FieldInfo mainInstanceField;
        private static FieldInfo bettyVoicesField;
        private static FieldInfo currentBettyField;
        private static FieldInfo bettysListField;
        private static FieldInfo bettyNameField;
        private static FieldInfo bettyLockBlipField;

        internal static void ResetCache()
        {
            reflectionResolved = false;
            mainInstanceField = null;
            bettyVoicesField = null;
            currentBettyField = null;
            bettysListField = null;
            bettyNameField = null;
            bettyLockBlipField = null;
        }

        private static bool TryResolveCustomSoundsTypes()
        {
            if (reflectionResolved)
                return mainInstanceField != null && bettyVoicesField != null &&
                       currentBettyField != null && bettysListField != null;

            Type mainType = null;
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++)
            {
                Assembly asm = loaded[i];
                if (asm == null)
                    continue;

                mainType = asm.GetType("CheeseMods.CustomSounds.Main", false);
                if (mainType != null)
                    break;
            }

            if (mainType == null)
                return false; // CustomSounds not loaded yet (or not installed)

            Type customBettyType = mainType.Assembly.GetType("CheeseMods.CustomSounds.CustomBetty", false);
            Type bettyType = customBettyType != null
                ? customBettyType.GetNestedType("Betty", BindingFlags.Public | BindingFlags.NonPublic)
                : null;

            if (customBettyType == null || bettyType == null)
            {
                reflectionResolved = true;
                Main.LogWarn("Found CustomSounds assembly, but CustomBetty/Betty types were missing.");
                return false;
            }

            const BindingFlags anyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            mainInstanceField = mainType.GetField("instance", anyStatic);
            bettyVoicesField = mainType.GetField("bettyVoices", anyInstance);
            currentBettyField = customBettyType.GetField("currentBetty", anyInstance);
            bettysListField = customBettyType.GetField("bettys", anyInstance);
            bettyNameField = bettyType.GetField("name", anyInstance);
            bettyLockBlipField = bettyType.GetField("lockBlip", anyInstance);

            reflectionResolved = true;
            return mainInstanceField != null && bettyVoicesField != null &&
                   currentBettyField != null && bettysListField != null;
        }

        /// <summary>
        /// Ensures CustomBetty.currentBetty is populated if CustomSounds has loaded at least one
        /// Betty voice pack and currentBetty is currently null. Returns the active Betty object.
        /// </summary>
        internal static object EnsureCurrentBettySelected()
        {
            try
            {
                if (!TryResolveCustomSoundsTypes())
                    return null;

                object csMain = mainInstanceField.GetValue(null);
                if (csMain == null)
                    return null;

                object bettyVoices = bettyVoicesField.GetValue(csMain);
                if (bettyVoices == null)
                    return null;

                object current = currentBettyField.GetValue(bettyVoices);
                if (current != null)
                    return current;

                IList bettys = bettysListField.GetValue(bettyVoices) as IList;
                if (bettys == null || bettys.Count == 0)
                    return null;

                int idx = UnityEngine.Random.Range(0, bettys.Count);
                object chosen = bettys[idx];
                if (chosen == null)
                    return null;

                currentBettyField.SetValue(bettyVoices, chosen);
                string packName = bettyNameField != null ? (bettyNameField.GetValue(chosen) as string) : null;
                Main.Log("Auto-selected Betty voice pack '" + (packName ?? "<unnamed>") +
                         "' (fixes null currentBetty on first launch / Multiplayer).");
                return chosen;
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error ensuring CustomBetty.currentBetty: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Fixes CustomSounds' Patch_DashRWR_Start typo where `betty.irMissileIncoming != null`
        /// was checked instead of `betty.lockBlip != null`.
        /// </summary>
        internal static void ApplyMissingRwrLockBlip(DashRWR rwr)
        {
            if (rwr == null)
                return;

            try
            {
                object current = EnsureCurrentBettySelected();
                if (current == null || bettyLockBlipField == null)
                    return;

                AudioClip customLockBlip = bettyLockBlipField.GetValue(current) as AudioClip;
                if (customLockBlip == null)
                    return;

                bool updated = false;
                if (rwr.lockBlip != customLockBlip)
                {
                    rwr.lockBlip = customLockBlip;
                    updated = true;
                }

                if (rwr.loopLockAudioSource != null && rwr.loopLockAudioSource.clip != customLockBlip)
                {
                    rwr.loopLockAudioSource.clip = customLockBlip;
                    updated = true;
                }

                if (updated)
                {
                    Main.Log("Applied custom RWR lockBlip ('" + customLockBlip.name + "') to DashRWR on '" + rwr.gameObject.name + "'.");
                }
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error applying DashRWR lockBlip fix: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(FlightWarnings), "Awake")]
    internal static class Patch_FlightWarnings_EnsureBetty
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix()
        {
            CustomSoundsFixLogic.EnsureCurrentBettySelected();
        }
    }

    [HarmonyPatch(typeof(DashRWR), "Start")]
    internal static class Patch_DashRWR_EnsureBettyAndLockBlip
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix()
        {
            CustomSoundsFixLogic.EnsureCurrentBettySelected();
        }

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(DashRWR __instance)
        {
            CustomSoundsFixLogic.ApplyMissingRwrLockBlip(__instance);
        }
    }

    [HarmonyPatch(typeof(CountermeasureManager), "Start")]
    internal static class Patch_CountermeasureManager_EnsureBetty
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix()
        {
            CustomSoundsFixLogic.EnsureCurrentBettySelected();
        }
    }

    [HarmonyPatch(typeof(HUDCollisionWarning), "Start")]
    internal static class Patch_HUDCollisionWarning_EnsureBetty
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix()
        {
            CustomSoundsFixLogic.EnsureCurrentBettySelected();
        }
    }

    [HarmonyPatch(typeof(HUDStallWarning), "Start")]
    internal static class Patch_HUDStallWarning_EnsureBetty
    {
        [HarmonyPriority(Priority.First)]
        private static void Prefix()
        {
            CustomSoundsFixLogic.EnsureCurrentBettySelected();
        }
    }
}
