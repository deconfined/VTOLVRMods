using F22RealismMod;
using UnityEngine;
using ActorInfo = TacticalSituationController.TSActorTargetInfo;
using Source = TacticalSituationController.DataSources;
using TrackState = TacticalSituationController.TargetStates;

namespace TacticalDisplay
{
    internal static partial class ScopeLogic
    {
        // The final step includes the APG-77 sea-search envelope and distant Link 16 tracks.
        internal static readonly float[] RangeScalesMeters = { 10000f, 20000f, 40000f, 80000f, 120000f, 160000f };

        internal static bool HasGpsFix(Actor.Roles role, float speedSquared, Source source, float confidence) =>
            (Surface(role) || speedSquared < 25f) && (source > Source.RWR || confidence >= .05f);

        internal static string FormatSourceTag(Source source, bool ownRadar, bool local, bool surface)
        {
            if (ownRadar || (local && source == Source.Radar)) return surface ? "SAR" : "APG77";
            if (!local) return "L16";
            switch (source)
            {
                case Source.RWRTriangulated: return "ALR94";
                case Source.RWR: return "ESM";
                case Source.Optical: return "VIS";
                case Source.GPS: return "GPS";
                default: return "FUS";
            }
        }

        internal static string ScanLabel(bool powered, bool locked, bool bore, int bars)
        {
            if (!powered) return "--";
            if (locked) return "STT";
            if (bore) return "BST";
            switch (bars)
            {
                case 1: return "1B";
                case 5: return "5B";
                default: return bars > 0 ? bars + "B" : "--";
            }
        }
    }

    // The Raptor already projects TSC symbols on its collimated HUD. Feed that
    // controller directly instead of adding a second set of Viper HUD cues.
    internal sealed partial class TacticalScope
    {
        private const int InitialRange = 3;
        private const string PageName = "raptorTsd";
        private const string PageObjectName = "F22_FusedTSD";
        private const string RadarName = "APG-77";
        private const MFD.MFDButtons HomeKey = MFD.MFDButtons.T3;
        private RaptorApg77SarController sar;
        private F22LpiDefaultHelper lpi;
        private MFDPage originalPage;
        private F22PageButton lpiKey, sarKey, pointKey, jamKey;
        private readonly RaptorJammer jammer = new RaptorJammer();
        private HUDTSCTarget hudSelection;

        private void BindSelectionMarker(Transform hud)
        {
            hudSelection = hud.GetComponentInChildren<HUDTSCTarget>(true);
        }

        private Transform SelectionMarker(Vector3 position, bool friendly) =>
            hudSelection && hudSelection.isActiveAndEnabled && hudSelection.tsc == tsc &&
            !hudSelection.ewMode && hudSelection.iconObj ? hudSelection.iconObj.transform : null;

        internal static bool IsAircraft(GameObject root) => TsdPrecisionTargeting.IsF22GameObject(root);

        private void BindAircraft(GameObject root, Transform localTf)
        {
            sar = root.GetComponent<RaptorApg77SarController>();
            lpi = root.GetComponent<F22LpiDefaultHelper>();
            jammer.Bind(radarUI, tsc);
            foreach (var page in localTf.GetComponentsInChildren<MFDPage>(true))
            {
                if (page.pageName != "tsdPage") continue;
                originalPage = page;
                break;
            }
        }

        private void BuildAircraftKeys()
        {
            lpiKey = MakeBtn(tsdPage, MFD.MFDButtons.L2, "LPI", "Toggle APG-77 Low Probability of Intercept", ToggleLpi);
            sarKey = MakeBtn(tsdPage, MFD.MFDButtons.L3, "SAR", "Toggle APG-77 SAR and Sea Search", ToggleSar);
            jamKey = MakeBtn(tsdPage, MFD.MFDButtons.L5, "JAM", "Toggle Selected Emitter / Stop With No Selection", ToggleJammer);
            pointKey = MakeBtn(tsdPage, MFD.MFDButtons.B1, "PNT", "Toggle Automatic Radar Point Track", TogglePoint);
            if (!originalPage) return;
            MakeBtn(tsdPage, MFD.MFDButtons.B5, "BASE", "Original TSD, HUD and Radar Options", () => SwitchPage(tsdPage, originalPage));
            if (!F22PageButton.IsOccupied(originalPage, MFD.MFDButtons.R5))
                MakeBtn(originalPage, MFD.MFDButtons.R5, "FUSE", "Return to Fused TSD", () => SwitchPage(originalPage, tsdPage)).Refresh();
        }

        private static void SwitchPage(MFDPage from, MFDPage to)
        {
            if (!from || !to || !from.isOpen) return;
            bool transfer = from.isSOI;
            from.OpenPage(to.pageName);
            if (transfer && to.isOpen && !to.isSOI) to.ToggleInput();
        }

        private void ToggleLpi()
        {
            if (lpi) lpi.OnRadarLpiButtonPressed();
            RefreshAircraftKeys();
        }

        private void ToggleSar()
        {
            if (sar) sar.ToggleSar();
            RefreshAircraftKeys();
        }

        private void TogglePoint()
        {
            bool enable = !tsc.autoPointLock;
            if (enable && radarUI && radarUI.boresightMode) radarUI.SetBoresightMode(false);
            tsc.SetAutoPointLock(enable);
            RefreshButtonLabels();
        }

        private void ToggleJammer()
        {
            jammer.Toggle(tsc.GetCurrentSelectionActorInfo());
            RefreshAircraftKeys();
            UpdateSensorStrip();
        }

        partial void UpdateAircraft() => jammer.ReleaseLostTargets();

        private void RefreshAircraftKeys()
        {
            if (!lpi) lpi = myActor.GetComponent<F22LpiDefaultHelper>();
            SetKey(lpiKey, lpi ? lpi.LpiLabel : "---");
            SetKey(sarKey, sar ? sar.GetSarLabel() : "---");
            SetKey(pointKey, tsc.autoPointLock ? "PNT*" : "PNT");
            SetKey(jamKey, jammer.Label(tsc.GetCurrentSelectionActorInfo()));
        }

        private void UpdateSensorStrip()
        {
            bool on = RadarOn;
            bool held = on && radarUI.playerRadar.haltedForExternalReason;
            bool locked = on && radarUI.lockingRadar && radarUI.lockingRadar.IsLocked();
            int bars = on && radarUI.radarCtrlr ? radarUI.radarCtrlr.elevationBars : 0;
            string mode = !on ? "OFF" : held ? "HOLD" : AirGroundRadarPatch.IsAgMode(radarUI) ? "GND" : "AIR";
            readout.UpdateSensors(mode, held ? MfdTable.Amber : on ? MfdTable.Green : MfdTable.Dim,
                ScopeLogic.ScanLabel(on && !held, locked, on && radarUI.boresightMode, bars), MfdTable.Cyan, jammer.Status);
        }

        private static string TrackSource(ActorInfo info, bool friendly, bool painted) =>
            ScopeLogic.FormatSourceTag(info.bestSource, painted, info.isLocalSensor, ScopeLogic.IsSurface(info.actor));

        private static string AirSuffix(string source)
        {
            switch (source)
            {
                case "ALR94": case "ESM": return "E";
                case "L16": return "L";
                case "VIS": return "V";
                default: return "";
            }
        }

        private static string TrackFallback(ActorInfo info) => "UNK";
        private string GpsLabel() => CanSendGps(tsc.GetCurrentSelectionActorInfo()) ? "GPS-S" : "GPS-";
        private bool CanSendGps(ActorInfo info) => info != null && tsc.GetTargetState(info) != TrackState.Lost &&
            TsdPrecisionTargeting.HasGpsFix(info);
        private static Vector3 GpsPosition(ActorInfo info) => info.point;

        private static bool OwnshipPixel(float x, float y)
        {
            // Swept main wing, twin tails and a narrow forward fuselage.
            if (y > .88f || y < -.82f) return false;
            return x < .13f || (y <= .50f - x && y >= -.52f + x * .2f && x < .86f) ||
                   (y < -.35f - .55f * x && x > .18f && x < .54f);
        }

        private void ReleaseAircraft() => jammer.ReleaseAll();
    }
}
