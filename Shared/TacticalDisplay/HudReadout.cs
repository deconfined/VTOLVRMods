using System.Globalization;
using UnityEngine;
using Source = TacticalSituationController.DataSources;
using Units = MeasurementManager.DistanceModes;

namespace TacticalDisplay
{
    internal static partial class ScopeLogic
    {
        internal static bool Surface(Actor.Roles role) => role == Actor.Roles.Ground ||
            role == Actor.Roles.GroundArmor || role == Actor.Roles.Ship;

        internal static bool IsSurface(Actor actor) =>
            Surface(actor.finalCombatRole != Actor.Roles.None ? actor.finalCombatRole : actor.role);

        internal static bool IsTargetOffHudBoresight(Vector3 direction, Vector3 forward, bool masked, float halfAngle) =>
            !masked && halfAngle > 0f && Vector3.Angle(forward, direction) > halfAngle;
    }

    internal enum HudDesignation { None, Selection, Radar, Hoj }

    // Cache the displayed value, not the sensor reading. A moving target need not
    // allocate two strings on every VR frame just to keep showing the same range.
    internal sealed class HudReadout
    {
        internal string Row, Tag;
        private string lastSource, lastUnit;
        private float lastValue;

        // Match native TSD SOI vs STT/PDT priority. Reuse a matching radar marker
        // even with TSD SOI; never add another designation to the same target.
        internal static HudDesignation Pick(bool selected, bool soi, bool radar, bool sameTrack, bool homing)
        {
            if (radar && (!selected || !soi || sameTrack)) return HudDesignation.Radar;
            if (selected) return HudDesignation.Selection;
            return homing ? HudDesignation.Hoj : HudDesignation.None;
        }

        internal void Clear()
        {
            Row = Tag = lastSource = null;
        }

        internal void SetHoj(bool receiverReady, float signal, Vector3 direction)
        {
            // The native program starts at the antenna's forward vector and also
            // stays alive briefly after a lost signal. Neither is a measured bearing.
            if (receiverReady && signal > 0f) SetBearing("HOJ", direction);
            else Clear();
        }

        private void SetBearing(string source, Vector3 direction)
        {
            if (direction.x == 0f && direction.z == 0f) { Clear(); return; }
            Set(source, TsdReadout.BearingDegrees(direction), "°");
        }

        internal void SetTrack(string source, bool surface, Vector3 delta, Units units, Source feed, float confidence)
        {
            switch (source)
            {
                case "APG77": case "AESA": source = surface ? "SAR" : "AESA"; break;
                case "ALR94": case "DRWR": case "RWR": source = "ESM"; break;
            }
            // A forwarding link doesn't turn an emitter bearing into a range.
            // An independent radar/optical fix for that emitter does give range.
            if ((source == "ESM" || source == "L16") &&
                (feed == Source.RWR || (feed == Source.RWRTriangulated && !(confidence > 0f))))
            {
                SetBearing(source, delta);
                return;
            }
            float range = TsdReadout.ScaleValue(delta.magnitude, units);
            float value = range < 9.95f ? Mathf.Max(1, Mathf.RoundToInt(range * 10f)) / 10f : Mathf.RoundToInt(range);
            Set(source, value, TsdReadout.ScaleUnit(units));
        }

        private void Set(string source, float value, string unit)
        {
            if (source == lastSource && value == lastValue && unit == lastUnit) return;
            lastSource = source;
            lastValue = value;
            lastUnit = unit;
            bool bearing = unit == "°";
            string number = value.ToString(bearing ? "000" : "0.#", CultureInfo.InvariantCulture);
            Row = source + " " + number + unit;
            Tag = source[0] + " " + number + (bearing ? unit : "");
        }
    }
}
