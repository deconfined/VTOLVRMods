using System.Globalization;
using UnityEngine;
using UnityEngine.UI;
using Column = TacticalDisplay.MfdTable.Column;
using Units = MeasurementManager.DistanceModes;

namespace TacticalDisplay
{
    // The 77 x 76 scope stays intact. The top strip fits between HOME and SOI;
    // the lower strip fits between the scope mask and the CPD's raised bottom keys.
    internal sealed class TsdReadout
    {
        internal const float StatusY = 44.7f;
        internal const float DetailY = -38.5f;
        internal const float StatusSize = 2.7f;
        internal const float DetailSize = 3f;
        internal const float StripHeight = 5f;
        internal static readonly Column[] Status =
        {
            new Column("Scale", -25.8f, -8.6f, TextAnchor.MiddleLeft),
            new Column("Link", -7.2f, -1.8f),
            new Column("LPI", -.4f, 6.6f),
            new Column("IR", 8f, 13.4f),
            new Column("EW", 14.8f, 26.7f, TextAnchor.MiddleRight)
        };
        internal static readonly Column[] Detail =
        {
            new Column("Identity", -37.5f, -18.5f, TextAnchor.MiddleLeft),
            new Column("Bearing", -16.9f, -9f, TextAnchor.MiddleRight),
            new Column("Range", -7.4f, 7.6f, TextAnchor.MiddleRight),
            new Column("Altitude", 9.2f, 17.2f, TextAnchor.MiddleRight),
            new Column("Mach", 18.8f, 26.9f, TextAnchor.MiddleRight),
            new Column("Source", 28.1f, 37.5f)
        };
        internal static readonly Column[] Summary =
        {
            new Column("Tracks", -37.5f, -19f), new Column("Air", -17f, -1f),
            new Column("Ground", 1f, 17f), new Column("SOI", 19f, 37.5f)
        };

        internal static readonly Color Passive = new Color(1f, .58f, .95f);
        private static readonly Color Strip = new Color(.025f, .115f, .095f);
        private static readonly Color Divider = new Color(.18f, .48f, .38f);
        private readonly Text[] status, detail, summary;
        private readonly GameObject selectionGroup, summaryGroup;
        private float lastRange;
        private Units lastUnits;
        private string lastEw, lastIdentity;
        private int lastTotal = -1, lastAir = -1, lastGround = -1;

        internal TsdReadout(RectTransform root, Font font)
        {
            var page = new MfdTable(root, font);
            status = StripRow(page, Status, StatusY, StatusSize);
            status[1].text = "L16";
            status[1].color = MfdTable.Cyan;
            var selected = page.Group("SelectedTrack");
            selectionGroup = selected.Root.gameObject;
            detail = StripRow(selected, Detail, DetailY, DetailSize);
            detail[1].color = detail[2].color = MfdTable.Amber;
            var idle = page.Group("TrackCounts");
            summaryGroup = idle.Root.gameObject;
            summary = StripRow(idle, Summary, DetailY, DetailSize);
            summary[1].color = MfdTable.Cyan;
            summary[2].color = MfdTable.Amber;
            selectionGroup.SetActive(false);
        }

        private static Text[] StripRow(MfdTable page, Column[] columns, float y, float size)
        {
            float left = columns[0].Left, right = columns[columns.Length - 1].Right;
            page.Band("Strip", y, Strip, StripHeight, right - left + 1f, (left + right) * .5f);
            for (int i = 1; i < columns.Length; i++)
                page.Band("Separator", y, Divider, 3.2f, .18f, (columns[i - 1].Right + columns[i].Left) * .5f);
            return page.Row(columns, y, Color.white, size);
        }

        internal static float ScaleValue(float meters, Units units)
        {
            switch (units)
            {
                case Units.NautMiles: return meters / 1852f;
                case Units.Miles: return meters / 1609.344f;
                case Units.Feet: return meters * .00328084f;
                default: return meters / 1000f;
            }
        }

        internal static string ScaleUnit(Units units) =>
            units == Units.Feet ? "KFT" : units == Units.Miles ? "MI" : units == Units.NautMiles ? "NM" : "KM";

        internal static string ScaleLabel(float meters, Units units)
        {
            float value = ScaleValue(meters, units);
            return "RNG " + value.ToString(units == Units.Feet ? "0" : "0.#", CultureInfo.InvariantCulture) + ScaleUnit(units);
        }

        // Keep the game's short-range unit changes and precision, without thousands
        // separators that would force six-digit feet readings onto a smaller font.
        internal static string TrackRange(float meters, Units units)
        {
            if (units == Units.Meters && meters <= 5000f)
                return meters.ToString("0", CultureInfo.InvariantCulture) + "M";
            if (units == Units.Feet || (units == Units.Miles && meters <= 1609.344f))
                return (meters * 3.28084f).ToString("0", CultureInfo.InvariantCulture) + "FT";
            return ScaleValue(meters, units).ToString("0.00", CultureInfo.InvariantCulture) + ScaleUnit(units);
        }

        internal static int BearingDegrees(Vector3 delta) =>
            (Mathf.RoundToInt(Mathf.Atan2(delta.x, delta.z) * Mathf.Rad2Deg) + 360) % 360;

        internal static string Bearing(Vector3 delta) =>
            BearingDegrees(delta).ToString("000", CultureInfo.InvariantCulture) + "°";

        internal static string Identity(string identity, string fallback)
        {
            string name = string.IsNullOrWhiteSpace(identity) ? fallback : identity;
            if (string.IsNullOrWhiteSpace(name)) return "UNK";
            name = name.Trim();
            if (name.Length > 10) name = name.Substring(0, 10).TrimEnd();
            return name.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').ToUpperInvariant();
        }

        internal void UpdateScale(float range, Units units, Text inner, Text outer)
        {
            if (range != lastRange || units != lastUnits)
            {
                lastRange = range;
                lastUnits = units;
                status[0].text = ScaleLabel(range, units);
                float full = ScaleValue(range, units);
                inner.text = Mathf.RoundToInt(full * .5f).ToString();
                outer.text = Mathf.RoundToInt(full).ToString();
            }
        }

        internal void UpdateSensors(string mode, Color modeColor, string sensor, Color sensorColor, string ew)
        {
            status[2].text = mode;
            status[2].color = modeColor;
            status[3].text = sensor;
            status[3].color = sensorColor;
            if (lastEw != ew)
            {
                lastEw = ew;
                status[4].text = "EW:" + ew;
                status[4].color = ew == "RDY" || ew == "OFF" ? MfdTable.Dim : MfdTable.Green;
            }
        }

        private void UseSummaryRow()
        {
            if (!selectionGroup.activeSelf) return;
            selectionGroup.SetActive(false);
            summaryGroup.SetActive(true);
        }

        internal void ShowHoj(Vector3 direction, bool received)
        {
            UseSummaryRow();
            lastTotal = lastAir = lastGround = -1;
            summary[0].text = "RX JAM";
            summary[1].text = "BRG " + Bearing(direction);
            summary[2].text = "NO RANGE";
            summary[3].text = received ? "HOJ" : "ACQ";
            summary[3].color = received ? MfdTable.Green : MfdTable.Amber;
        }

        internal void ShowSummary(int total, int air, int ground, bool soi)
        {
            UseSummaryRow();
            if (total != lastTotal) summary[0].text = "TRKS " + total;
            if (air != lastAir) summary[1].text = "AIR " + air;
            if (ground != lastGround) summary[2].text = "GND " + ground;
            lastTotal = total;
            lastAir = air;
            lastGround = ground;
            summary[3].text = soi ? "SOI ACT" : "SOI OFF";
            summary[3].color = soi ? MfdTable.Green : MfdTable.Dim;
        }

        internal void ShowTrack(string identity, string fallback, Vector3 delta, int altitudeKft,
            float mach, string source, bool friendly)
        {
            if (!selectionGroup.activeSelf)
            {
                summaryGroup.SetActive(false);
                selectionGroup.SetActive(true);
            }
            string name = string.IsNullOrWhiteSpace(identity) ? fallback : identity;
            if (name != lastIdentity || string.IsNullOrEmpty(detail[0].text))
            {
                lastIdentity = name;
                detail[0].text = Identity(identity, fallback);
            }
            detail[0].color = friendly ? MfdTable.Cyan : Color.white;
            detail[1].text = Bearing(delta);
            detail[2].text = TrackRange(delta.magnitude, lastUnits);
            detail[3].text = altitudeKft + "K";
            detail[4].text = "M" + mach.ToString("0.0", CultureInfo.InvariantCulture);
            detail[5].text = source;
            detail[5].color = source == "IRST" || source == "VIS" ? Passive :
                source == "L16" ? MfdTable.Cyan :
                source == "RWR" || source == "DRWR" || source == "ALR94" || source == "ESM" ? MfdTable.Amber : MfdTable.Green;
        }
    }
}
