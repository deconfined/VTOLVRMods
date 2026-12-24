using HarmonyLib;
using UnityEngine;
#if RAPTOR
using AircraftRadar = F22RealismMod.AirGroundRadarPatch;
#else
using AircraftRadar = F16RealismMod.AnApg83RadarPatch;
#endif

namespace TacticalDisplay
{
    // A live receiver alone isn't a pilot command (e.g. quickload or remote replication).
    // Follow only a successful local RADAR command, including one issued by the custom TSD.
    internal sealed class RadarHojIntent
    {
        private readonly MFDRadarUI ui;
        private HomeOnJamAntenna antenna;
        private TacticalSituationController tsc;
        private Radar radar;
        private int stoppedFrame = -1;

        internal RadarHojIntent(MFDRadarUI ui) => this.ui = ui;

        internal static bool TakeDesignation(TacticalSituationController controller, bool remote,
            bool ground, bool radarOn, bool receiverEnabled, bool homing)
        {
            // The first signal sample can be zero. Only the antenna knows whether acquisition started.
            if (remote || ground || !radarOn || !receiverEnabled || !homing) return false;

            // Deselect through the TSC, not just the weapon cache. This also removes POINT's
            // reacquisition source without changing the pilot's POINT setting or clearing GPS/EW.
            if (controller.GetCurrentSelectionActorInfo() != null) controller.Deselect();
            return true;
        }

        internal void OnBegin(bool radarOn)
        {
            var wm = ui.wm;
            var receiver = ui.hojAntenna;
            if (!ui.controlsRadar || !ui.hojAvailable || !receiver || !wm || !wm.tsc ||
                !ui.lockingRadar || wm.lockingRadar != ui.lockingRadar || wm.hojAntenna != receiver) return;
            if (!TakeDesignation(wm.tsc, ui.isRemoteUI, AircraftRadar.IsAgMode(ui), radarOn,
                    receiver.isActiveAndEnabled, receiver.homingOnJam)) return;

            // Native ClearSoftLocks skips the STT slot. Drop any retained lock and PDT before
            // OnStartFire can derive a TWS index even with currentTargetMode == None.
            if (ui.lockingRadar.IsLocked())
            {
                ui.Unlock();
                ui.ClearSoftLocks();
            }
            if (ui.playerRadar.designatedTwsTargetIdx >= 0) ui.playerRadar.DesignateTWSTarget(-1);

            antenna = receiver;
            tsc = wm.tsc;
            radar = ui.playerRadar;
            antenna.OnHOJStopped += OnStopped;
            tsc.OnUnitSelected += OnSelected;
            ui.OnHardLockActor += OnHardLock;
            radar.OnDesignatedTWSTarget += OnDesignated;
            ui.OnToggledAGMode += OnMode;
        }

        private void OnSelected(TacticalSituationController.TSTargetInfo info)
        {
            if (info != null) Stop();
        }

        private void OnHardLock(Radar.DetectedUnit unit) => Stop();
        private void OnDesignated(int index, Radar.DetectedUnit unit) { if (index >= 0) Stop(); }
        private void OnMode(bool ground) { if (ground) Stop(); }

        internal void Stop()
        {
            if (ReferenceEquals(antenna, null)) return;
            if (ui && !ui.isRemoteUI && antenna && antenna == ui.hojAntenna && antenna.homingOnJam)
                ui.StopHOJProgram(true);
            else
                OnStopped();
        }

        private void OnStopped()
        {
            stoppedFrame = Time.frameCount;
            Detach();
        }

        // Unloading the display must not cancel a RADAR-owned program.
        internal void Detach()
        {
            if (ReferenceEquals(antenna, null)) return;
            antenna.OnHOJStopped -= OnStopped;
            tsc.OnUnitSelected -= OnSelected;
            ui.OnHardLockActor -= OnHardLock;
            radar.OnDesignatedTWSTarget -= OnDesignated;
            ui.OnToggledAGMode -= OnMode;
            antenna = null;
            tsc = null;
            radar = null;
        }

        internal static bool NeedsRefresh(HPEquipRadarML.TargetModes cachedMode, bool tracking,
            bool stoppedThisFrame) => stoppedThisFrame || (tracking && cachedMode != HPEquipRadarML.TargetModes.None);

        internal bool RefreshForLaunch(HPEquipRadarML equip)
        {
            if (ui.isRemoteUI || equip.weaponManager != ui.wm) return false;
            if (antenna && (!antenna.isActiveAndEnabled || !antenna.homingOnJam)) Stop();
            if (!NeedsRefresh(equip.currentTargetMode, antenna, stoppedFrame == Time.frameCount)) return false;

            // OnStartFire consumes the cached mode *before* TryFireMissile. Run the game's own
            // selector (including our normal ground/surface sanitizer postfix) after a handoff,
            // also covering a retag between the last BPU tick and the trigger in this frame.
            equip.BPU_Update();
            return true;
        }
    }

    [HarmonyPatch(typeof(MFDRadarUI), "BeginHOJProgram")]
    internal static class RadarBeginHojPatch
    {
        // Native Begin clears TWS and lights the HUD even if an inactive receiver can't
        // start its coroutine. Leave the existing designation intact in that case.
        private static bool Prefix(MFDRadarUI __instance)
        {
            if (!AircraftRadar.IsRegisteredRadarUI(__instance) || __instance.isRemoteUI ||
                !__instance.controlsRadar || !__instance.hojAvailable) return true;
            return __instance.hojAntenna && __instance.hojAntenna.isActiveAndEnabled;
        }

        private static void Postfix(MFDRadarUI __instance, bool ___radarSetOn) =>
            AircraftRadar.GetHojIntent(__instance)?.OnBegin(___radarSetOn);
    }

#if RAPTOR
    // Native TSD clicking empty space normally does nothing with no selected icon. This is
    // an explicit CLR, unlike passive Deselect calls (including the one made when tagging HOJ).
    [HarmonyPatch(typeof(MFDPTacticalSituationDisplay), "M_OnInputButtonDown")]
    internal static class NativeTsdClearHojPatch
    {
        private static void Postfix(MFDPTacticalSituationDisplay __instance, TSDContactIcon ___snapIcon)
        {
            if (!__instance.ewSelectionMode && !___snapIcon)
                AircraftRadar.GetHojIntent(__instance.radarUI)?.Stop();
        }
    }
#endif
}
