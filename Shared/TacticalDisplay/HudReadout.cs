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

        // The viewing axis moves independently of the aircraft. Keep the previous
        // side within about 0.1 degree of center to avoid flicker from head jitter.
        internal static bool LabelOnRight(Vector3 direction, Vector3 viewRight, bool previousRight)
        {
            float side = Vector3.Dot(direction, viewRight);
            return side * side <= direction.sqrMagnitude * .000004f ? previousRight : side > 0f;
        }
    }

    internal enum HudDesignation { None, Selection, Radar, Hoj }

    internal sealed class HudReadout
    {
        internal string Tag;
        private char lastCode;
        private int lastBearing, lastTenths;
        private string lastUnit;

        // Match native TSD SOI vs STT/PDT priority. Reuse a matching radar marker
        // even with TSD SOI; never add another designation to the same target.
        internal static HudDesignation Pick(bool selected, bool soi, bool radar, bool sameTrack, bool homing)
        {
            if (radar && (!selected || !soi || sameTrack)) return HudDesignation.Radar;
            if (selected) return HudDesignation.Selection;
            return homing ? HudDesignation.Hoj : HudDesignation.None;
        }

        internal void Clear() => Tag = null;

        internal void SetHoj(bool receiverReady, float signal, Vector3 direction)
        {
            // The antenna initially points forward and coasts briefly after loss.
            // Neither direction is a received bearing.
            if (receiverReady && signal > 0f) Set('H', direction, null, 0);
            else Clear();
        }

        internal void SetTrack(string source, bool surface, Vector3 delta, Units units, Source feed, float confidence)
        {
            char code;
            switch (source)
            {
                case "APG77": case "AESA": code = surface ? 'S' : 'A'; break;
                case "ALR94": case "DRWR": case "RWR": case "ESM": code = 'E'; break;
                case "EO": code = 'O'; break;
                default: code = source[0]; break;
            }

            // Forwarding a passive bearing over Link 16 doesn't create a fix.
            // A separate radar or pod measurement of the same emitter can.
            if ((code == 'E' || code == 'L') &&
                (feed == Source.RWR || (feed == Source.RWRTriangulated && !(confidence > 0f))))
            {
                Set(code, delta, null, 0);
                return;
            }
            float range = TsdReadout.ScaleValue(delta.magnitude, units);
            Set(code, delta, TsdReadout.ScaleUnit(units), Mathf.RoundToInt(range * 10f));
        }

        private void Set(char code, Vector3 delta, string unit, int tenths)
        {
            bool vertical = delta.x == 0f && delta.z == 0f;
            if (vertical && unit == null) { Clear(); return; }
            int bearing = vertical ? -1 : TsdReadout.BearingDegrees(delta);
            // Format only when something the pilot sees actually changes.
            if (Tag != null && code == lastCode && bearing == lastBearing && tenths == lastTenths && unit == lastUnit) return;
            lastCode = code;
            lastBearing = bearing;
            lastTenths = tenths;
            lastUnit = unit;
            string top = vertical ? code.ToString() : code + " " + bearing.ToString("000", CultureInfo.InvariantCulture) + "°";
            Tag = unit == null ? top : top + "\n" + (tenths / 10f).ToString("0.0", CultureInfo.InvariantCulture) + " " + unit;
        }
    }
}
