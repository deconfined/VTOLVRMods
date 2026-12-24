using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using Transmitter = RadarJammer.JTransmitter;

#if RAPTOR
using PageButton = F22RealismMod.F22PageButton;
using RadarPatch = F22RealismMod.AirGroundRadarPatch;
#else
using PageButton = F16RealismMod.F16PageButton;
using RadarPatch = F16RealismMod.AnApg83RadarPatch;
#endif

namespace TacticalDisplay
{
    // A receiver bearing is a direction, never a TSC contact or a range estimate.
    internal sealed class JamPlot
    {
        internal const float Start = 3f;
        private const float Inset = 3.5f;
        private const float PickRadius = 2.5f;
        private const float CursorDeadzone = 6f;

        internal readonly struct Ray
        {
            internal readonly Vector2 Tip; // relative to ownship
            internal readonly Transmitter Source; // null for the antenna's own HOJ solution

            internal Ray(Vector2 tip, Transmitter source)
            {
                Tip = tip;
                Source = source;
            }
        }

        private readonly List<Ray> rays = new List<Ray>(4);
        internal int Count => rays.Count;
        internal Ray this[int i] => rays[i];
        internal void Clear() => rays.Clear();

        internal static Vector3 Horizontal(Vector3 direction) => new Vector3(direction.x, 0f, direction.z).normalized;

        // MFDRadarUI.BeginHOJProgram expects X right, Y ahead of the radar's
        // azimuth pivot, not the heading-up TSD or the instantaneous scanning beam.
        internal static Vector3 RadarPoint(Vector3 direction, Vector3 pivotForward)
        {
            Vector3 fwd = Horizontal(pivotForward);
            return new Vector3(direction.x * fwd.z - direction.z * fwd.x,
                direction.x * fwd.x + direction.z * fwd.z, 0f);
        }

        internal static bool InField(Vector3 direction, Vector3 antennaForward, float field) =>
            direction.sqrMagnitude > 0f && Vector3.Dot(direction, antennaForward) >= Mathf.Cos(field * .5f * Mathf.Deg2Rad);

        internal string ButtonLabel(bool homing, float receivedSignal) =>
            homing ? (receivedSignal > 0f ? "HOJ*" : "ACQ") : Count > 0 ? "HOJ" : "HOJ-";

        internal static bool MatchesReceiver(RadarJammer.TransmitModes mode, EMBands band, EMBands receiver,
            float frequencyError, float drfmWidth) => (band & receiver) != 0 &&
            (mode == RadarJammer.TransmitModes.NOISE ||
             (mode == RadarJammer.TransmitModes.DRFM && Mathf.Abs(frequencyError) <= drfmWidth));

        internal void Add(Vector3 direction, Vector3 forward, Vector3 right, float ownY, Transmitter source)
        {
            Vector2 axis = new Vector2(Vector3.Dot(direction, right), Vector3.Dot(direction, forward));
            if (axis.sqrMagnitude < .0001f) return;
            // Extend to the mask, not the selected range ring. DEP has less room aft.
            float vertical = TsdLabels.Height * .5f - Inset - (axis.y < 0f ? -ownY : ownY);
            float scale = Mathf.Max(Mathf.Abs(axis.x) / (TsdLabels.Width * .5f - Inset), Mathf.Abs(axis.y) / vertical);
            Vector2 tip = axis / scale;
            // Multiple channels from a pod can lie on the same line. The live
            // antenna solution is inserted first and wins over its received echoes.
            for (int i = 0; i < rays.Count; i++)
                if ((rays[i].Tip - tip).sqrMagnitude < PickRadius * PickRadius) return;
            rays.Add(new Ray(tip, source));
        }

        internal int Pick(Vector2 fromOwnship, bool allowSingle)
        {
            if (allowSingle && rays.Count == 1) return 0;
            if (fromOwnship.sqrMagnitude < CursorDeadzone * CursorDeadzone) return -1;
            int best = -1;
            float distance = PickRadius * PickRadius;
            for (int i = 0; i < rays.Count; i++)
            {
                Vector2 tip = rays[i].Tip;
                float t = Mathf.Clamp01(Vector2.Dot(fromOwnship, tip) / tip.sqrMagnitude);
                float d = (fromOwnship - tip * t).sqrMagnitude;
                if (d >= distance) continue;
                distance = d;
                best = i;
            }
            return best;
        }
    }

    internal sealed partial class TacticalScope
    {
        private sealed class JamLine
        {
            internal Image Stem;
            internal Text Letter;
        }

        private readonly JamPlot jamPlot = new JamPlot();
        private readonly List<JamLine> jamLines = new List<JamLine>(4);
        private HomeOnJamAntenna antenna;
        private PageButton hojButton;
        private bool tsdOwnsHoj;
        private string hojNotice;
        private float hojNoticeUntil;

        private void BindHoj()
        {
            if (!radarUI || radarUI.isRemoteUI || !radarUI.hojAvailable || !radarUI.hojAntenna) return;
            antenna = radarUI.hojAntenna;
            antenna.OnHOJStopped += OnHojStopped;
            radarUI.OnToggledAGMode += OnHojRadarMode;
            hojButton = MakeBtn(tsdPage, MFD.MFDButtons.R1, "HOJ-", "Tag Received Jamming Bearing", TagHoj);
        }

        private void ReleaseHoj()
        {
            if (radarUI) radarUI.OnToggledAGMode -= OnHojRadarMode;
            if (antenna) antenna.OnHOJStopped -= OnHojStopped;
            StopTsdHoj();
            antenna = null;
            hojButton = null;
            jamPlot.Clear();
            jamLines.Clear();
        }

        private void OnHojStopped()
        {
            if (tsdOwnsHoj) HojNotice("LOST");
            tsdOwnsHoj = false;
        }

        private void OnHojRadarMode(bool ground)
        {
            if (ground) StopTsdHoj();
        }

        private void StopTsdHoj(bool explicitClear = false)
        {
            // CLR can also release a visible RADAR-originated tag. Passive cleanup
            // and unrelated TSC selections only cancel a tag started on this page.
            if (!tsdOwnsHoj && !explicitClear) return;
            tsdOwnsHoj = false;
            if (radarUI && antenna && antenna.homingOnJam) radarUI.StopHOJProgram(true);
        }

        private void HojNotice(string text)
        {
            hojNotice = text;
            hojNoticeUntil = Time.time + 1.5f;
        }

        private bool ReceiverReady => antenna && antenna.isActiveAndEnabled && radarUI && radarUI.playerRadar &&
            radarUI.playerRadar.radarEnabled && !radarUI.playerRadar.destroyed && !radarUI.playerRadar.haltedForExternalReason;

        private bool Received(Transmitter tx, Vector3 origin, bool recheckPath)
        {
            if (tx == null || !tx.rj || !tx.transform || !tx.isTransmitting) return false;
            Radar radar = radarUI.playerRadar;
            float error = tx.mode == RadarJammer.TransmitModes.DRFM ? tx.drfmFrequency - radar.GetFrequency() : 0f;
            if (!JamPlot.MatchesReceiver(tx.mode, tx.emBand, antenna.emBand, error, VTOLVRConstants.DRFM_FREQ_FILTER_WIDTH)) return false;
            // The receiver already excludes self, burn-through and masked sources.
            // Recheck line of sight on a tag, not on every draw of its cached list.
            return tx.GetSignalStrength(origin, recheckPath, false) > .0001f;
        }

        private void UpdateJamLines(Vector3 origin, Vector3 forward, Vector3 right)
        {
            if (hojButton == null) return;
            int previous = jamPlot.Count;
            jamPlot.Clear();
            bool homing = antenna && antenna.homingOnJam;
            if (homing) jamPlot.Add(antenna.hojDirection, forward, right, activeOwnY, null);
            if (ReceiverReady)
            {
                var incoming = myActor.jammerReceiver.GetIncomingTransmitters();
                for (int i = 0; i < incoming.Count; i++)
                {
                    var tx = incoming[i];
                    if (Received(tx, origin, false)) jamPlot.Add(tx.transform.position - origin, forward, right, activeOwnY, tx);
                }
            }
            for (int i = 0; i < jamPlot.Count; i++) DrawJamLine(i, jamPlot[i]);
            for (int i = jamPlot.Count; i < previous; i++)
            {
                jamLines[i].Stem.enabled = false;
                jamLines[i].Letter.enabled = false;
            }
            string label = Time.time < hojNoticeUntil ? hojNotice :
                jamPlot.ButtonLabel(homing, homing ? antenna.avgHojSignal : 0f);
            if (hojButton.Button.label == label) return;
            hojButton.Button.label = label;
            hojButton.Refresh();
        }

        private void DrawJamLine(int index, JamPlot.Ray ray)
        {
            if (index == jamLines.Count)
            {
                RectTransform stem = CreateBarObj(scopeClipRt, "JamBearing", Color.white, Vector2.zero);
                stem.pivot = new Vector2(.5f, 0f);
                stem.SetSiblingIndex(ownshipRt.GetSiblingIndex());
                Text letter = CreateSmallText(scopeClipRt, "JamTag", Vector2.zero, new Vector2(5f, 4f), ringInnerLbl.font, 3.1f, Color.white);
                letter.transform.SetSiblingIndex(ownshipRt.GetSiblingIndex());
                jamLines.Add(new JamLine { Stem = stem.GetComponent<Image>(), Letter = letter });
            }
            JamLine line = jamLines[index];
            bool selected = ray.Source == null;
            Vector2 origin = new Vector2(0f, activeOwnY);
            Vector2 tip = origin + ray.Tip;
            float length = ray.Tip.magnitude;
            var rt = line.Stem.rectTransform;
            rt.anchoredPosition = origin + ray.Tip * (JamPlot.Start / length);
            rt.sizeDelta = new Vector2(selected ? .58f : .32f, length - JamPlot.Start - 2f);
            rt.localEulerAngles = new Vector3(0f, 0f, -Mathf.Atan2(ray.Tip.x, ray.Tip.y) * Mathf.Rad2Deg);
            line.Stem.color = selected ? MfdTable.Cyan : new Color(1f, .65f, .15f, .7f);
            line.Stem.enabled = true;
            line.Letter.text = selected ? "H" : "J";
            line.Letter.color = selected ? MfdTable.Cyan : MfdTable.Amber;
            line.Letter.rectTransform.anchoredPosition = tip;
            line.Letter.enabled = declutter ? selected : labels.ReserveBearing(origin, tip);
        }

        private int PickJamLine(bool allowSingle) => jamPlot.Pick(cursorPos - new Vector2(0f, activeOwnY), allowSingle);

        private void TagHoj()
        {
            int index = PickJamLine(true);
            if (index >= 0) SelectJamLine(index);
            else HojNotice(!ReceiverReady ? "PWR" : jamPlot.Count > 1 ? "PICK" : "NONE");
            RefreshDisplay();
        }

        private void SelectJamLine(int index)
        {
            if (!ReceiverReady) { HojNotice("PWR"); return; }
            Transmitter tx = jamPlot[index].Source;
            if (tx == null)
            {
                // An already tracked line is the native program, not a second source.
                if (antenna.homingOnJam)
                {
                    tsdOwnsHoj = true;
                    hojNoticeUntil = 0f;
                    tsc.Deselect();
                }
                else HojNotice("LOST");
                return;
            }
            Vector3 origin = myActor.position;
            if (!myActor.jammerReceiver.GetIncomingTransmitters().Contains(tx) || !Received(tx, origin, true))
            { HojNotice("LOST"); return; }
            Vector3 direction = (tx.transform.position - origin).normalized;
            if (!JamPlot.InField(direction, antenna.hojTf.parent.forward, antenna.fovLimit))
            { HojNotice("FOV"); return; }

            Vector3 point = JamPlot.RadarPoint(JamPlot.Horizontal(direction), radarUI.playerRadar.radarTransform.parent.forward);
            if (point.sqrMagnitude < .0001f) { HojNotice("FOV"); return; }

            // As with TSD LOCK, change domain only on a deliberate, valid request.
            // Native launch priority is TSC, hard lock, TWS, then HOJ. The native
            // HOJ command clears TWS and handles HUD, RADAR and signal loss itself.
            if (RadarPatch.IsAgMode(radarUI))
            {
                if (!radarUI.canToggleAG) { HojNotice("GND"); return; }
                radarUI.ToggleAGMode();
                if (RadarPatch.IsAgMode(radarUI)) { HojNotice("GND"); return; }
            }
            if (radarUI.boresightMode) radarUI.SetBoresightMode(false);
            if (radarUI.lockingRadar.IsLocked()) radarUI.Unlock();
            radarUI.BeginHOJProgram(point);
            if (!antenna.homingOnJam) { HojNotice("NONE"); return; }
            tsdOwnsHoj = true;
            hojNoticeUntil = 0f;
            tsc.Deselect();
        }
    }
}
