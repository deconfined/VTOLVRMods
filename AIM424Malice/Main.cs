using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ModLoader.Framework;
using ModLoader.Framework.Attributes;
using UnityEngine;
using VTOLVR.Multiplayer;

namespace AIM424Malice
{
    [ItemId(ModId)]
    public sealed class Main : VtolMod
    {
        internal const string ModId = "deconfined.aim424malice";
        private static readonly FieldInfo Vehicles = AccessTools.Field(typeof(VTResources), "finalPVList");
        internal static Main Active { get; private set; }
        private MaliceCatalog catalog;
        private bool smsPatched;
        private VTScenarioInfo scenario;
        private List<string> original, extended;

        public void Awake()
        {
            try
            {
                catalog = new MaliceCatalog();
                Active = this;
                VTResources.OnLoadingPlayerVehicles += RefreshVehicles;
                RefreshVehicles();
                Debug.Log("[AIM424Malice] Ready: fleet model and radar AAM registered.");
            }
            catch (Exception ex)
            {
                UnLoad();
                Debug.LogError("[AIM424Malice] Initialization failed: " + ex);
            }
        }

        private void Start()
        {
            // Other load-on-start mods can add wing stations after our Awake.
            if (Active == this) RefreshVehicles();
        }

        private void RefreshVehicles()
        {
            // GetPlayerVehicleList would start synchronous loading during asynchronous startup.
            if (Vehicles.GetValue(null) is List<PlayerVehicle> loaded)
                foreach (PlayerVehicle vehicle in loaded) Register(vehicle);
        }

        internal void Register(PlayerVehicle vehicle)
        {
            if (!vehicle) return;
            catalog.Register(vehicle);
            if (!smsPatched && vehicle.vehicleName == "F-16") TryBindMiniSms();
        }

        private void TryBindMiniSms()
        {
            // Optional: an unmodified Viper Mini-SMS truncates unknown designations to AIM4.
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var type = assembly.GetType("F16RealismMod.ViperCpdSmsLogic");
                if (type == null) continue;
                var target = AccessTools.DeclaredMethod(type, "AbbreviateStoreName",
                    new[] { typeof(string), typeof(string), typeof(string) });
                if (target == null || target.ReturnType != typeof(string)) return;
                try
                {
                    // Use the loader's owner ID so its UnpatchSelf also removes this binding.
                    new Harmony(ModId).Patch(target, postfix: new HarmonyMethod(typeof(Main), nameof(CompactLabel)));
                    smsPatched = true;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[AIM424Malice] Optional Mini-SMS unavailable: " + ex);
                }
                return;
            }
        }

        private static void CompactLabel(string __0, ref string __result)
        {
            if (__0 == MaliceStore.Designation) __result = "424";
        }

        internal void PrepareScenario(VTScenarioInfo next)
        {
            // Standalone missions discard saved weapons missing from allowedEquips before
            // LoadoutConfigurator.Initialize. Give that check an extended list, not a save edit.
            RestoreScenario();
            if (next == null || next.multiplayer || next.forceEquips || !next.equipsConfigurable ||
                next.allowedEquips == null || !next.vehicle) return;
            Register(next.vehicle);
            var choices = new List<string>(next.allowedEquips);
            catalog.SetChoices(next.vehicle, choices, false);
            if (choices.Count == next.allowedEquips.Count) return;
            scenario = next;
            original = next.allowedEquips;
            next.allowedEquips = extended = choices;
        }

        private void RestoreScenario()
        {
            if (scenario != null && scenario.allowedEquips == extended) scenario.allowedEquips = original;
            scenario = null;
            original = extended = null;
        }

        internal void Configure(LoadoutConfigurator config)
        {
            PlayerVehicle vehicle = PilotSaveManager.currentVehicle;
            Register(vehicle);
            bool mp = VTOLMPUtils.IsMultiplayer();
            var info = VTScenario.currentScenarioInfo;
            if (!mp && info != null && (info.forceEquips || !info.equipsConfigurable)) return;
            catalog.SetChoices(vehicle, config.availableEquipStrings, mp);
        }

        public override void UnLoad()
        {
            VTResources.OnLoadingPlayerVehicles -= RefreshVehicles;
            if (Active == this) Active = null;
            RestoreScenario();
            catalog?.Dispose();
            catalog = null;
        }
    }

    [HarmonyPatch(typeof(VTResources), "SetupExternalVehicle")]
    internal static class ExternalSetup
    {
        [HarmonyAfter("deconfined.f16realism", "deconfined.f22realism")]
        private static void Postfix(PlayerVehicle pv) => Main.Active?.Register(pv);
    }

    [HarmonyPatch(typeof(PlayerVehicle), "CreateEquipDictionary")]
    internal static class RebuildStations
    {
        // Raptor wing racks may be installed or unloaded after the aircraft was registered.
        private static void Postfix(PlayerVehicle __instance) => Main.Active?.Register(__instance);
    }

    [HarmonyPatch(typeof(VTScenario), "currentScenarioInfo", MethodType.Setter)]
    internal static class ScenarioChanged
    {
        private static void Postfix(VTScenarioInfo __0) => Main.Active?.PrepareScenario(__0);
    }

    [HarmonyPatch(typeof(LoadoutConfigurator), "Initialize")]
    internal static class ConfiguratorSetup
    {
        [HarmonyAfter("deconfined.f16realism", "deconfined.f22realism")]
        private static void Prefix(LoadoutConfigurator __instance) => Main.Active?.Configure(__instance);
    }

    [HarmonyPatch(typeof(Missile), "CheckMiss")]
    internal static class Pulse2MissGuard
    {
        private static bool Prefix(Missile __instance)
        {
            if (Main.Active == null || !__instance || !__instance.isLocal || !__instance.fired || __instance.missed)
                return true;
            var motor = __instance.GetComponent<MaliceMotor>();
            if (!motor) return true;
            float age = Time.time - __instance.timeFired - __instance.thrustDelay;
            Vector3 vel = __instance.rb ? __instance.rb.velocity : __instance.transform.forward;
            return !MaliceFlight.ShouldSuppressStockCheckMiss(
                motor.PulseState,
                age,
                __instance.transform.position,
                vel,
                __instance.estTargetPos);
        }
    }
}
