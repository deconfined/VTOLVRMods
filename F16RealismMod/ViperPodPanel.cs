using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace F16RealismMod
{
    internal enum ViperPodMode { Manual, Auto }

    // MAN normally leaves the Viper's own three programs running. A direct pilot
    // assignment takes the pod out of that program until the pilot selects it again.
    internal sealed class ViperPodControl
    {
        internal ViperPodMode Mode { get; private set; }
        internal bool Direct { get; private set; }
        internal bool Warm { get; private set; }
        internal bool StopPending { get; private set; }
        internal bool NativeProgram => Mode == ViperPodMode.Manual && !Direct;
        internal bool ManualControls(bool powered) => Mode == ViperPodMode.Manual && powered && Warm;
        internal string Label => Mode == ViperPodMode.Auto ? "AUTO" : "MAN";

        private int panelProgram;

        // Apply the default once per fitted pod. Power cycling is not a new fit.
        internal void EquipmentChanged(bool fitted, int program)
        {
            Mode = fitted ? ViperPodMode.Auto : ViperPodMode.Manual;
            panelProgram = program;
            PowerChanged(false);
        }

        internal void Cycle()
        {
            Mode = Mode == ViperPodMode.Manual ? ViperPodMode.Auto : ViperPodMode.Manual;
            Direct = false;
        }

        internal bool SelectProgram(int program, bool explicitSelection)
        {
            // VRLever also publishes its unchanged state at startup and quickload.
            if (!explicitSelection && program == panelProgram) return false;
            panelProgram = program;
            Mode = ViperPodMode.Manual;
            Direct = false;
            return true;
        }

        internal void PowerChanged(bool powered)
        {
            Warm = false;
            StopPending = false;
            if (!powered) Direct = false;
        }

        // The aircraft grants consent when startup finishes. A STOP during
        // warm-up must withdraw that grant once, without moving the power switch.
        internal bool ShouldRevokeConsent(bool consent, bool stop)
        {
            if (!consent)
            {
                if (stop && !Warm) StopPending = true;
                return false;
            }
            Warm = true;
            bool revoke = stop || StopPending;
            StopPending = false;
            return revoke;
        }

        internal bool TakeManualControl()
        {
            if (Mode != ViperPodMode.Manual) return false;
            Direct = true;
            return true;
        }

        internal bool CanCoordinate(ViperShieldMode shield, bool master, bool powered, bool consent)
        {
            return Mode == ViperPodMode.Auto && master && powered && consent && !StopPending &&
                shield != ViperShieldMode.Standby && shield != ViperShieldMode.Manual;
        }

        // The physical switch is indexed from bottom to top; the placard reads 1, 2, 3.
        internal static string ProgramLabel(int lever) => lever == 2 ? "1 SAM" : lever == 1 ? "2 AIR" : "3 RGPO";
    }

    // The external aircraft assembly is optional and loads separately. Resolve the
    // actual controller from its serialized switch listeners, not a donor prefab.
    internal sealed class ViperPodPanel
    {
        private static readonly Harmony Hooks = new Harmony("deconfined.f16realism.pod");
        private static readonly HashSet<Type> Hooked = new HashSet<Type>();
        internal readonly MonoBehaviour System;
        internal readonly UnityEngine.Events.UnityEvent<int> PowerChanged;
        internal readonly VRLever Program;
        internal readonly Func<bool> Powered;
        internal readonly Func<bool> Consent;
        internal readonly Action ToggleConsent;

        private ViperPodPanel(MonoBehaviour system, VRLever power, VRLever program)
        {
            System = system;
            PowerChanged = power.OnSetState;
            Program = program;
            Powered = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), system, "get_jammingSystemEnabled");
            Consent = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), system, "get_consentGiven");
            ToggleConsent = (Action)Delegate.CreateDelegate(typeof(Action), system, "ToggleConsent");
        }

        internal static ViperPodPanel Bind(Transform local)
        {
            VRLever power = null, program = null;
            MonoBehaviour system = null;
            foreach (var lever in local.GetComponentsInChildren<VRLever>(true))
            {
                var calls = lever.OnSetState;
                if (calls == null) continue;
                for (int i = 0; i < calls.GetPersistentEventCount(); i++)
                {
                    string method = calls.GetPersistentMethodName(i);
                    if (method != "SetJammerEnabled" && method != "SetJammingMode") continue;
                    var target = calls.GetPersistentTarget(i) as MonoBehaviour;
                    if (target == null || target.GetType().Name != "ViperJammingSystem" || (system != null && system != target)) continue;
                    system = target;
                    if (method == "SetJammerEnabled") power = lever;
                    else program = lever;
                }
            }
            if (system == null || power == null || program == null) return null;
            var panel = new ViperPodPanel(system, power, program);
            var type = system.GetType();
            if (!Hooked.Contains(type))
            {
                // Leave warm-up, power, XMIT consent, the physical panel and network
                // events in the original controller. Gate only its two assignment paths.
                var noise = AccessTools.DeclaredMethod(type, "HandleNoisePriority", new[] { typeof(bool) });
                var rgpo = AccessTools.DeclaredMethod(type, "HandleRGPO", Type.EmptyTypes);
                if (noise == null || rgpo == null) return null;
                var prefix = new HarmonyMethod(typeof(ViperPodPanel), nameof(AllowNativeProgram));
                Hooks.Patch(noise, prefix: prefix);
                Hooks.Patch(rgpo, prefix: prefix);
                Hooked.Add(type);
            }
            return panel;
        }

        private static bool AllowNativeProgram(MonoBehaviour __instance)
        {
            var shield = __instance.GetComponentInParent<ViperShieldController>();
            return shield == null || !shield.ControlsPod(__instance);
        }

        internal static void Cleanup()
        {
            Hooks.UnpatchSelf();
            Hooked.Clear();
        }
    }
}
