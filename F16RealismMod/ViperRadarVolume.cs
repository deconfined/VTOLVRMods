using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace F16RealismMod
{
    // Keep listening across FORWARD and GND: a rudder gesture can outlast a
    // mode change. The native switcher still owns the saved elevation mode.
    internal sealed class ViperRadarVolume
    {
        internal const int SearchBars = 4;
        private static readonly Dictionary<AdvancedRadarController, ViperRadarVolume> Local =
            new Dictionary<AdvancedRadarController, ViperRadarVolume>();
        private readonly AdvancedRadarController steering;
        private readonly RadarScopeSwitcher switcher;
        private readonly FlightInfo flight;
        private bool stickHeld, waitForNeutral;
        private int nativeBars;
        private bool ground;
        private float? pilotCommand;
        private int displayedDegrees;
        private string cachedLabel;

        internal static ViperRadarVolume For(AdvancedRadarController controller) =>
            Local.TryGetValue(controller, out var volume) ? volume : null;

        internal ViperRadarVolume(AdvancedRadarController steering, RadarScopeSwitcher switcher, FlightInfo flight)
        {
            this.steering = steering;
            this.switcher = switcher;
            this.flight = flight;
            Local[steering] = this;
            nativeBars = steering.elevationBars;
            switcher.OnSetManualSlew += OnModeChanged;
            SetGround(false);
        }

        private void OnModeChanged(bool _)
        {
            // The game assigns its own bar count before raising this event.
            waitForNeutral = stickHeld;
            nativeBars = steering.elevationBars;
            SetGround(ground);
        }

        internal void SetGround(bool enabled)
        {
            if (ground != enabled) waitForNeutral = stickHeld;
            ground = enabled;
            steering.elevationBars = enabled ? nativeBars : SearchBars;
        }

        internal void Restore()
        {
            Local.Remove(steering);
            switcher.OnSetManualSlew -= OnModeChanged;
            steering.elevationBars = nativeBars;
        }

        internal bool Manual => !steering.lockForward;
        private bool ManualSearch => Manual && !ground && !steering.boresightMode &&
            !steering.overrideLookatTransform && !(steering.lockingRadar && steering.lockingRadar.IsLocked());

        internal bool AcceptElevation(Vector3 axis)
        {
            // VRThrottle emits a single zero when the thumb returns to its radial
            // deadzone. Small Y on the way out of a turn is not that release.
            float x = Mathf.Abs(axis.x), y = Mathf.Abs(axis.y);
            stickHeld = x > 0f || y > 0f;
            if (!stickHeld)
            {
                waitForNeutral = false;
                return false;
            }
            if (waitForNeutral) return false;

            // Keep deliberate preflight slew while stopped. In flight require a
            // predominantly vertical gesture, not the trailing edge of rudder.
            bool rolling = flight?.isLanded == true && flight.surfaceSpeed > .5f;
            if (rolling || !ManualSearch || x >= .3f || (x >= .1f && 2f * x >= y))
            {
                waitForNeutral = true;
                return false;
            }
            return y >= .12f;
        }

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
            waitForNeutral = stickHeld;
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
            if (!ManualSearch) return;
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

    // Filter only the radar listener. The same event's VehicleInputManager
    // listener must receive the unmodified stick for rudder and nosewheel.
    [HarmonyPatch(typeof(AdvancedRadarController), nameof(AdvancedRadarController.OnElevationInputAxisY))]
    internal static class ViperElevationPatch
    {
        private static bool Prefix(AdvancedRadarController __instance, Vector3 axis) =>
            ViperRadarVolume.For(__instance)?.AcceptElevation(axis) ?? true;
    }

    // Only registered local Vipers in manual AIR search use the correction. The
    // finalizer restores the real slew input even if the native Update throws.
    [HarmonyPatch(typeof(AdvancedRadarController), "Update")]
    internal static class ViperSlewPatch
    {
        private static void Prefix(AdvancedRadarController __instance) => ViperRadarVolume.For(__instance)?.BeginSweep();

        private static void Finalizer(AdvancedRadarController __instance) => ViperRadarVolume.For(__instance)?.EndSweep();
    }
}
