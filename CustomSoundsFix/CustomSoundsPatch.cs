using System;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace CustomSoundsFix
{
    internal static class AudioSelection
    {
        // Start can copy the stock lock clip to the loop. A different live clip belongs
        // to another patch and takes precedence over our pack fix.
        internal static T ChooseClip<T>(T original, T current, T custom, T stockLock = null) where T : class
        {
            if (current != null && current != original && current != stockLock)
                return current;

            return custom ?? current ?? original ?? stockLock;
        }
    }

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
        private static readonly System.Random random = new System.Random();
        private static SoundFields fields;
        private static bool warnedMissingField;
        private static ConditionalWeakTable<DashRWR, OriginalAudio> originals;

        private sealed class OriginalAudio
        {
            internal AudioClip Lock;
            internal AudioSource Source;
            internal AudioClip Loop;
        }

        // Reflection returns object, bypassing Unity's destroyed-object check.
        private static T Live<T>(T value) where T : class
        {
            return value is UnityEngine.Object unityObject && unityObject == null ? null : value;
        }

        private sealed class SoundFields
        {
            private readonly FieldInfo instance;
            private readonly FieldInfo voices;
            internal readonly FieldInfo Current;
            internal readonly FieldInfo Bettys;
            internal readonly FieldInfo Name;
            internal readonly FieldInfo LockBlip;

            internal SoundFields(Type main, Type customBetty, Type betty)
            {
                const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags member = any | BindingFlags.Instance;
                instance = main.GetField("instance", any | BindingFlags.Static);
                voices = main.GetField("bettyVoices", member);
                Current = customBetty.GetField("currentBetty", member);
                Bettys = customBetty.GetField("bettys", member);
                Name = betty.GetField("name", member);
                LockBlip = betty.GetField("lockBlip", member);
            }

            internal object GetVoices()
            {
                if (instance == null || voices == null || Current == null || Bettys == null)
                {
                    WarnMissing(instance == null ? "Main.instance" :
                        voices == null ? "Main.bettyVoices" :
                        Current == null ? "CustomBetty.currentBetty" : "CustomBetty.bettys");
                    return null;
                }

                object main = Live(instance.GetValue(null));
                return main == null ? null : Live(voices.GetValue(main));
            }
        }

        internal static void ResetCache()
        {
            fields = null;
            warnedMissingField = false;
            originals = null;
        }

        private static void WarnMissing(string key)
        {
            if (warnedMissingField)
                return;

            warnedMissingField = true;
            Main.LogWarn("CustomSounds is missing a required type or field: " + key + ".");
        }

        private static object ResolveVoices()
        {
            object voices = fields?.LockBlip != null ? fields.GetVoices() : null;
            if (voices != null)
                return voices;

            // A reload can leave the old assembly in Mono with a destroyed singleton.
            // Only cache a live match; a partial or not-yet-initialized load must retry.
            fields = null;
            object voicesOnly = null;
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = loaded.Length - 1; i >= 0; i--)
            {
                Type main = loaded[i].GetType("CheeseMods.CustomSounds.Main", false);
                if (main == null)
                    continue;

                Type customBetty = loaded[i].GetType("CheeseMods.CustomSounds.CustomBetty", false);
                Type betty = customBetty?.GetNestedType("Betty", BindingFlags.Public | BindingFlags.NonPublic);
                if (betty == null)
                {
                    WarnMissing(customBetty == null ? "CustomBetty" : "CustomBetty.Betty");
                    continue;
                }

                var candidate = new SoundFields(main, customBetty, betty);
                voices = candidate.GetVoices();
                if (voices == null)
                    continue;

                if (candidate.LockBlip == null)
                {
                    WarnMissing("Betty.lockBlip");
                    // Keep voice selection working, but prefer a complete binding on reload.
                    if (voicesOnly == null)
                    {
                        fields = candidate;
                        voicesOnly = voices;
                    }
                    continue;
                }

                fields = candidate;
                return voices;
            }

            return voicesOnly;
        }

        /// <summary>
        /// Ensures CustomBetty.currentBetty is populated if CustomSounds has loaded at least one
        /// Betty voice pack and currentBetty is currently null. Returns the active Betty object.
        /// </summary>
        internal static object EnsureCurrentBettySelected()
        {
            try
            {
                object bettyVoices = ResolveVoices();
                if (bettyVoices == null)
                    return null;

                object current = Live(fields.Current.GetValue(bettyVoices));
                if (current != null)
                    return current;

                IList bettys = fields.Bettys.GetValue(bettyVoices) as IList;
                if (bettys == null)
                    return null;

                // Sample only live packs, without changing Unity's shared random stream.
                object chosen = null;
                int count = 0;
                for (int i = 0; i < bettys.Count; i++)
                {
                    object pack = Live(bettys[i]);
                    if (pack != null && random.Next(++count) == 0)
                        chosen = pack;
                }

                if (chosen == null)
                    return null;

                fields.Current.SetValue(bettyVoices, chosen);
                string packName = fields.Name?.GetValue(chosen) as string;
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

        internal static void RememberAudio(DashRWR rwr)
        {
            if (rwr == null)
                return;

            // HarmonyX on VTOL's Mono cannot emit ref/out __state. Weak keys isolate
            // overlapping starts and don't root a component if Start throws.
            if (originals == null)
                originals = new ConditionalWeakTable<DashRWR, OriginalAudio>();

            OriginalAudio original = originals.GetOrCreateValue(rwr);
            original.Lock = rwr.lockBlip;
            original.Source = rwr.loopLockAudioSource;
            original.Loop = original.Source != null ? original.Source.clip : null;
        }

        internal static void ApplyMissingRwrLockBlip(DashRWR rwr)
        {
            if (rwr == null || originals == null || !originals.TryGetValue(rwr, out OriginalAudio original))
                return;

            originals.Remove(rwr);

            try
            {
                object current = EnsureCurrentBettySelected();
                if (current == null)
                    return;

                AudioClip custom = Live(fields.LockBlip?.GetValue(current) as AudioClip);
                AudioClip stock = Live(original.Lock);
                AudioClip clip = AudioSelection.ChooseClip(stock, Live(rwr.lockBlip), custom);
                if (clip != null && rwr.lockBlip != clip)
                    rwr.lockBlip = clip;

                if (rwr.loopLockAudioSource == null && original.Source != null)
                    rwr.loopLockAudioSource = original.Source;

                AudioSource source = rwr.loopLockAudioSource;
                if (source == null)
                    return;

                AudioClip loop = Live(source.clip);
                AudioClip replacement = AudioSelection.ChooseClip(Live(original.Loop), loop,
                    custom != null ? clip : null, stock);
                if (replacement != null && loop != replacement)
                    source.clip = replacement;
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
        private static void Prefix(DashRWR __instance)
        {
            CustomSoundsFixLogic.RememberAudio(__instance);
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
