using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace F16RealismMod
{
    // The native switcher owns FORWARD/SLEW and its saved preference. Only the
    // number of search bars belongs to the upgrade. GND borrows the stock settings.
    internal sealed class ViperRadarVolume
    {
        internal const int SearchBars = 4;
        private readonly AdvancedRadarController steering;
        private readonly RadarScopeSwitcher switcher;
        private int nativeBars;
        private bool ground;
        private float? pilotCommand;
        private int displayedDegrees;
        private string cachedLabel;

        internal ViperRadarVolume(AdvancedRadarController steering, RadarScopeSwitcher switcher)
        {
            this.steering = steering;
            this.switcher = switcher;
            nativeBars = steering.elevationBars;
            switcher.OnSetManualSlew += OnModeChanged;
            SetGround(false);
        }

        private void OnModeChanged(bool _)
        {
            // The game assigns its own bar count before raising this event.
            nativeBars = steering.elevationBars;
            SetGround(ground);
        }

        internal void SetGround(bool enabled)
        {
            ground = enabled;
            steering.elevationBars = enabled ? nativeBars : SearchBars;
            if (!enabled && !steering.lockForward) ViperSlewPatch.Manual[steering] = this;
            else ViperSlewPatch.Manual.Remove(steering);
        }

        internal void Restore()
        {
            ViperSlewPatch.Manual.Remove(steering);
            switcher.OnSetManualSlew -= OnModeChanged;
            steering.elevationBars = nativeBars;
        }

        internal bool Manual => !steering.lockForward;
        private float NosePitch => Mathf.Asin(Mathf.Clamp(steering.referenceForwardTf.forward.y, -1f, 1f)) * Mathf.Rad2Deg;

        internal string SearchLabel
        {
            get
            {
                // Show the centre of the volume, not the individual passing bar.
                float pitch = NosePitch;
                float center = Manual ? ScanCenter(pilotCommand ?? steering.currentElevationAdjust,
                    pitch, steering.maxElevationOffset, steering.radar.sweepFov) : pitch;
                int degrees = Mathf.RoundToInt(center);
                if (cachedLabel == null || degrees != displayedDegrees)
                {
                    displayedDegrees = degrees;
                    cachedLabel = Label(SearchBars, degrees);
                }
                return cachedLabel;
            }
        }

        internal bool Recenter()
        {
            if (ground || !Manual) return false;
            steering.currentElevationAdjust = 0f;
            return true;
        }

        internal static string Label(int bars, int degrees) =>
            bars + "B" + (degrees > 0 ? "+" : degrees == 0 ? " " : "") + degrees + "°";

        // Reserve room for both outer bar centres rather than collapsing multiple
        // passes onto the same mechanical stop when the pilot slews to the limit.
        internal static float ScanCenter(float command, float pitch, float limit, float step)
        {
            float room = Mathf.Max(0f, limit - (SearchBars - 1) * step * .5f);
            return Mathf.Clamp(command, pitch - room, pitch + room);
        }

        internal static float ScanInput(float command, float pitch, float limit, float step)
        {
            // Native SLEW adds (barIndex - bars / 2) * beam. Unlike FORWARD it
            // omits the half beam needed to centre an even number of bars.
            return ScanCenter(command, pitch, limit, step) + step * .5f;
        }

        internal void BeginSweep()
        {
            if (steering.boresightMode || steering.overrideLookatTransform ||
                (steering.lockingRadar && steering.lockingRadar.IsLocked())) return;
            pilotCommand = steering.currentElevationAdjust;
            steering.currentElevationAdjust = ScanInput(pilotCommand.Value, NosePitch, steering.maxElevationOffset, steering.radar.sweepFov);
        }

        internal void EndSweep()
        {
            if (!pilotCommand.HasValue) return;
            steering.currentElevationAdjust = pilotCommand.Value;
            pilotCommand = null;
        }
    }

    // Only registered local Vipers in manual AIR search use the correction. The
    // finalizer restores the real slew input even if the native Update throws.
    [HarmonyPatch(typeof(AdvancedRadarController), "Update")]
    internal static class ViperSlewPatch
    {
        internal static readonly Dictionary<AdvancedRadarController, ViperRadarVolume> Manual =
            new Dictionary<AdvancedRadarController, ViperRadarVolume>();

        private static void Prefix(AdvancedRadarController __instance)
        {
            if (Manual.TryGetValue(__instance, out var volume)) volume.BeginSweep();
        }

        private static void Finalizer(AdvancedRadarController __instance)
        {
            if (Manual.TryGetValue(__instance, out var volume)) volume.EndSweep();
        }
    }
}
