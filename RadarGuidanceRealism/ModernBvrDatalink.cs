using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace RadarGuidanceRealism
{
    /// <summary>
    /// Tracks local airborne modern two-way datalink AAMs (AIM-120D, AIM-260A, AIM-424),
    /// provides range-adaptive high-altitude lofting (#5), automatic mid-course TSD retargeting
    /// when the original target dies/vanishes (#3), and unified collimated HUD telemetry (#3).
    /// Legacy one-way missiles (AIM-120C, AIM-54, AIM-7) are left untouched.
    /// </summary>
    internal static class ModernBvrDatalink
    {
        private static readonly List<ModernBvrFlight> Active = new List<ModernBvrFlight>(12);
        private static readonly List<ModernBvrHudTelemetry> Huds = new List<ModernBvrHudTelemetry>(4);
        private static readonly List<MonoBehaviour> MotorComponents = new List<MonoBehaviour>(16);

        private static readonly AccessTools.FieldRef<Missile, TacticalSituationController> DatalinkTscRef =
            AccessTools.FieldRefAccess<Missile, TacticalSituationController>("datalinkTSC");
        private static readonly AccessTools.FieldRef<Missile, int> DatalinkIdxRef =
            AccessTools.FieldRefAccess<Missile, int>("<datalinkTscIdx>k__BackingField");
        private static readonly AccessTools.FieldRef<Missile, Actor> DatalinkActorRef =
            AccessTools.FieldRefAccess<Missile, Actor>("<datalinkOnlyActor>k__BackingField");
        private static readonly AccessTools.FieldRef<Missile, bool> HojRef =
            AccessTools.FieldRefAccess<Missile, bool>("initiatedHojTravelDir");

        internal static int ActiveCount => Active.Count;

        internal static void AttachOnFire(Missile missile)
        {
            if (Main.Instance == null || !missile || !missile.isLocal || !missile.fired)
                return;

            if (!RadarGuidanceState.IsActiveRadarAam(missile))
                return;

            ModernAamClass aamClass = PulseDopplerPhysics.ClassifyModernBvrAam(missile.name);
            if (aamClass == ModernAamClass.None)
                return;

            ModernBvrFlight tracker = missile.GetComponent<ModernBvrFlight>();
            if (!tracker)
                tracker = missile.gameObject.AddComponent<ModernBvrFlight>();
            tracker.Begin(missile, aamClass);
        }

        internal static void Register(ModernBvrFlight flight)
        {
            if (flight && !Active.Contains(flight))
                Active.Add(flight);
        }

        internal static void Unregister(ModernBvrFlight flight)
        {
            Active.Remove(flight);
        }

        internal static void RegisterHud(ModernBvrHudTelemetry hud)
        {
            if (hud && !Huds.Contains(hud))
                Huds.Add(hud);
        }

        internal static void UnregisterHud(ModernBvrHudTelemetry hud)
        {
            Huds.Remove(hud);
        }

        internal static void Cleanup()
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                if (Active[i]) UnityEngine.Object.Destroy(Active[i]);
            }
            Active.Clear();
            for (int i = Huds.Count - 1; i >= 0; i--)
            {
                if (Huds[i]) Huds[i].DestroyOverlay();
            }
            Huds.Clear();
        }

        internal static TacticalSituationController GetDatalinkTsc(Missile m) =>
            m ? DatalinkTscRef(m) : null;

        internal static bool IsHojActive(Missile m) =>
            m && HojRef(m);

        // Both optional weapon mods put their motor on the projectile prefab. Bind once
        // at launch, not on every HUD refresh, and never guess the phase from flight time.
        internal static DualPulseReadout FindMotor(Missile missile)
        {
            missile.GetComponents(MotorComponents);
            DualPulseReadout motor = default;
            foreach (var component in MotorComponents)
            {
                if (!component) continue;
                motor = DualPulseReadout.Bind(component);
                if (motor.Available) break;
            }
            MotorComponents.Clear();
            return motor;
        }

        internal static bool TryMidCourseRetarget(Missile missile, ModernAamClass aamClass)
        {
            if (!missile || !missile.isLocal || !missile.fired || missile.hasDetonated ||
                missile.missed || missile.isPitbull)
                return false;

            TacticalSituationController tsc = DatalinkTscRef(missile);
            if (!tsc) return false;

            int currIdx = missile.datalinkTscIdx;
            var currInfo = tsc.GetActorInfo(currIdx);
            bool needsRetarget = currInfo == null || currInfo.actor == null || !currInfo.actor.alive ||
                                 tsc.GetTargetState(currInfo) == TacticalSituationController.TargetStates.Lost;
            if (!needsRetarget) return false;

            var selInfo = tsc.GetCurrentSelectionActorInfo();
            if (selInfo == null || selInfo.actor == null || selInfo.tscIdx == currIdx)
                return false;

            Actor cand = selInfo.actor;
            if (tsc.GetTargetState(selInfo) == TacticalSituationController.TargetStates.Lost)
                return false;

            if (RadarGuidanceState.IsBlockedForAamDatalink(cand))
                return false;

            bool isHostile = missile.actor == null || cand.team != missile.actor.team;
            bool isAir = cand.role == Actor.Roles.Air;
            Vector3 candPos = selInfo.estimatedPosition;
            // A Malice needs an actual track for a new assignment. Do not fill
            // missing range from the actor behind a receiver bearing.
            if (aamClass == ModernAamClass.Aim424)
            {
                if (selInfo.bestSource == TacticalSituationController.DataSources.RWR || candPos.sqrMagnitude <= 1f)
                    return false;
            }
            else if (candPos.sqrMagnitude <= 1f) candPos = cand.position;

            if (!PulseDopplerPhysics.CanMidCourseRetarget(
                    aamClass,
                    missile.transform.position,
                    missile.transform.forward,
                    candPos,
                    isHostile,
                    cand.alive,
                    isAir))
                return false;

            DatalinkIdxRef(missile) = selInfo.tscIdx;
            DatalinkActorRef(missile) = cand;
            float distKm = Vector3.Distance(missile.transform.position, candPos) / 1000f;
            float angleDeg = Vector3.Angle(missile.transform.forward, candPos - missile.transform.position);
            Main.Log($"{PulseDopplerPhysics.GetModernAamTag(aamClass)} #{missile.GetInstanceID()} mid-course retarget -> " +
                     $"{cand.DebugName()} (dist={distKm:F1}km, offNose={angleDeg:F1}deg)");
            return true;
        }

        internal static int CollectShooterFlights(Actor shooter, List<ModernBvrFlight> buffer)
        {
            buffer.Clear();
            if (!shooter) return 0;
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                ModernBvrFlight f = Active[i];
                if (!f || !f.Missile || !f.Missile.fired || f.Missile.hasDetonated || f.Missile.missed)
                {
                    Active.RemoveAt(i);
                    continue;
                }
                if (f.Missile.launchedByActor == shooter)
                    buffer.Add(f);
            }
            if (buffer.Count > 1)
                buffer.Sort((a, b) => a.TelemetryTti.CompareTo(b.TelemetryTti));
            return buffer.Count;
        }
    }

    internal readonly struct DualPulseReadout
    {
        private readonly Func<bool> waiting;
        private readonly Func<bool> burning;

        private DualPulseReadout(MonoBehaviour motor, MethodInfo wait, MethodInfo burn)
        {
            waiting = (Func<bool>)wait.CreateDelegate(typeof(Func<bool>), motor);
            burning = (Func<bool>)burn.CreateDelegate(typeof(Func<bool>), motor);
        }

        internal static DualPulseReadout Bind(MonoBehaviour motor)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var type = motor.GetType();
            var wait = type.GetProperty("IsPulse2Waiting", flags)?.GetGetMethod(true);
            if (wait?.ReturnType != typeof(bool)) return default;
            var burn = type.GetProperty("IsPulse2Burning", flags)?.GetGetMethod(true);
            return burn?.ReturnType == typeof(bool) ? new DualPulseReadout(motor, wait, burn) : default;
        }

        internal bool Available => waiting != null;

        // Live flights with both signals false have spent pulse two. An absent motor
        // has no phase at all, even on an aircraft with a different AIM-260 prefab.
        internal MotorPhase Phase => !Available ? MotorPhase.Unknown :
            waiting() ? MotorPhase.First : burning() ? MotorPhase.SecondBurn : MotorPhase.SecondCoast;
    }

    /// <summary>
    /// Attached at launch to local AIM-120D, AIM-260A, and AIM-424 missiles to drive
    /// range-adaptive lofting and mid-course TSD retargeting until impact or miss.
    /// </summary>
    internal sealed class ModernBvrFlight : MonoBehaviour
    {
        private Missile missile;
        private ModernAamClass aamClass;
        private DualPulseReadout motor;
        private bool retargeted;
        private string hudMessageId;

        internal Missile Missile => missile;
        internal bool IsMalice => aamClass == ModernAamClass.Aim424;
        internal string HudMessageId => hudMessageId ?? (hudMessageId = missile.GetInstanceID().ToString());
        internal float TelemetryTti => missile && missile.hasTarget ? missile.timeToImpact : 999f;

        internal void Begin(Missile m, ModernAamClass cls)
        {
            missile = m;
            aamClass = cls;
            motor = cls == ModernAamClass.Aim260 || cls == ModernAamClass.Aim424
                ? ModernBvrDatalink.FindMotor(m) : default;
            retargeted = false;
            hudMessageId = null;
            enabled = true;
            ModernBvrDatalink.Register(this);
        }

        private void FixedUpdate()
        {
            if (Main.Instance == null || !missile || !missile.isLocal || !missile.fired || missile.hasDetonated || missile.missed)
            {
                ModernBvrDatalink.Unregister(this);
                enabled = false;
                return;
            }

            if (ModernBvrDatalink.TryMidCourseRetarget(missile, aamClass))
                retargeted = true;

            // Malice disables the native ballistic calculation on final approach
            // and restores it on a longer retarget. Never reintroduce loft there.
            if (IsMalice && missile.maxBallisticOffset == 0f) return;

            float range = missile.hasTarget
                ? Vector3.Distance(missile.transform.position, missile.estTargetPos)
                : 0f;
            float alt = WaterPhysics.GetAltitude(missile.transform.position);
            PulseDopplerPhysics.ComputeAdaptiveLoftForClass(
                aamClass,
                range,
                alt,
                missile.isPitbull,
                out float loftDeg,
                out float ballisticOffset,
                out float altCap);
            missile.lowEnergyLoftAngle = loftDeg;
            missile.maxBallisticOffset = ballisticOffset;
            missile.maxLoftAltOverT = altCap;
        }

        internal string BuildTelemetryLine(string native)
        {
            bool hasLink = ModernBvrDatalink.GetDatalinkTsc(missile) != null;
            bool hoj = ModernBvrDatalink.IsHojActive(missile);
            float tti = missile && missile.hasTarget ? missile.timeToImpact : -1f;
            return PulseDopplerPhysics.FormatTwoWayTelemetry(
                aamClass,
                missile && missile.isPitbull,
                hoj,
                hasLink,
                retargeted,
                motor.Phase,
                tti,
                native);
        }

        private void OnDisable() => ModernBvrDatalink.Unregister(this);
        private void OnDestroy() => ModernBvrDatalink.Unregister(this);
    }

    // The F-16 and F-22A have a missile countdown below AoA. HUDMessages keys those rows
    // by missile instance ID. Only replace rows for our own shots, never the backing
    // messages, so the game retains its warnings, lifecycle and pitbull notifications.
    internal static class CountdownHudRows
    {
        // Match the aircraft designation, not a weapon's parenthesized owner.
        internal static bool UsesCountdown(string aircraft) =>
            !string.IsNullOrEmpty(aircraft) &&
            (aircraft.StartsWith("F-16", StringComparison.OrdinalIgnoreCase) ||
             aircraft.StartsWith("Viper", StringComparison.OrdinalIgnoreCase) ||
             (aircraft.StartsWith("F-22A", StringComparison.OrdinalIgnoreCase) &&
              (aircraft.Length == 5 || aircraft[5] == '(' || aircraft[5] == ' ')));

        internal static void AppendUntracked(StringBuilder output, Dictionary<string, string> messages,
            HashSet<string> flightIds)
        {
            foreach (var entry in messages)
                if (!flightIds.Contains(entry.Key)) output.Append(entry.Value).Append('\n');
        }

        internal static void AppendFlight(StringBuilder output, string line, float width)
        {
            // Vera Mono advances 0.602 em. Size just this row to fit the stock 185-unit
            // wrapping label; unrelated messages retain their original font and spacing.
            int size = Math.Min(24, (int)((width - 2f) / (line.Length * 0.62f)));
            output.Append("<size=").Append(size).Append('>').Append(line).Append("</size>");
        }
    }

    /// <summary>
    /// Unified collimated HUD two-way datalink telemetry readout attached to HUDWeaponInfo
    /// across all aircraft (shows airborne AIM-120D, AIM-260A, and AIM-424 flights together).
    /// Zero overhead when none are airborne.
    /// </summary>
    internal sealed class ModernBvrHudTelemetry : MonoBehaviour
    {
        private const int MaxLines = 4;
        private readonly List<ModernBvrFlight> airborne = new List<ModernBvrFlight>(8);
        private readonly StringBuilder sb = new StringBuilder(128);
        private HUDWeaponInfo weaponInfo;
        private Text telemetryText;
        private GameObject telemetryObj;
        private float nextUpdate;
        private bool countdownLayout;
        private Dictionary<string, string> nativeMessages;
        private HashSet<string> flightIds;
        private string nativeText, mergedText;

        private void Awake()
        {
            weaponInfo = GetComponent<HUDWeaponInfo>();
            ModernBvrDatalink.RegisterHud(this);
        }

        private void LateUpdate()
        {
            if (Main.Instance == null || ModernBvrDatalink.ActiveCount == 0 ||
                !weaponInfo || !weaponInfo.wm || !weaponInfo.wm.actor)
            {
                Hide();
                return;
            }

            // The game redraws the native column on its own clock. Recompose it on
            // that frame rather than briefly flashing the old, duplicate countdown.
            bool redrawn = mergedText != null && telemetryText && telemetryText.text != mergedText;
            if (!redrawn && Time.unscaledTime < nextUpdate) return;
            nextUpdate = Time.unscaledTime + 0.15f;

            int count = ModernBvrDatalink.CollectShooterFlights(weaponInfo.wm.actor, airborne);
            if (count == 0)
            {
                Hide();
                return;
            }

            EnsureText();
            if (!telemetryText) return;

            sb.Length = 0;
            if (nativeMessages != null)
            {
                if (mergedText == null || redrawn) nativeText = telemetryText.text;
                flightIds.Clear();
                for (int i = 0; i < count; i++) flightIds.Add(airborne[i].HudMessageId);
                CountdownHudRows.AppendUntracked(sb, nativeMessages, flightIds);
            }

            int shown = count < MaxLines ? count : MaxLines;
            for (int i = 0; i < shown; i++)
            {
                if (i > 0) sb.Append('\n');
                var flight = airborne[i];
                string native = null;
                nativeMessages?.TryGetValue(flight.HudMessageId, out native);
                string line = flight.BuildTelemetryLine(native);
                if (countdownLayout) CountdownHudRows.AppendFlight(sb, line, telemetryText.rectTransform.rect.width);
                else sb.Append(line);
            }
            if (count > MaxLines)
                sb.Append("\n+").Append(count - MaxLines).Append(" DL");

            string text = sb.ToString();
            if (nativeMessages != null) mergedText = text;
            telemetryText.text = text;
            if (telemetryObj && !telemetryObj.activeSelf) telemetryObj.SetActive(true);
        }

        private void EnsureText()
        {
            if (telemetryText || !weaponInfo || !weaponInfo.weaponNameText) return;
            var wm = weaponInfo.wm;
            var external = wm.actor.GetComponentInParent<ExternalVehicleInfo>();
            string aircraft = external && !string.IsNullOrEmpty(external.vehicleName) ? external.vehicleName : wm.actor.name;
            countdownLayout = CountdownHudRows.UsesCountdown(aircraft);
            nativeMessages = null;
            nativeText = mergedText = null;
            if (countdownLayout)
            {
                var messages = wm.vm ? wm.vm.hudMessages : null;
                if (!messages && weaponInfo.transform.parent)
                    messages = weaponInfo.transform.parent.Find("HUDMessages")?.GetComponent<HUDMessages>();
                if (messages && messages.messageText)
                {
                    // If the cockpit owns this space but can't be merged, leave it stock.
                    if (!messages.messageText.supportRichText ||
                        !(AccessTools.Field(typeof(HUDMessages), "messages")?.GetValue(messages) is Dictionary<string, string> rows))
                        return;
                    nativeMessages = rows;
                    if (flightIds == null) flightIds = new HashSet<string>();
                    telemetryText = messages.messageText;
                    return;
                }
            }

            Text src = weaponInfo.weaponNameText;
            telemetryObj = new GameObject("RadarGuidanceRealism_TwoWayDatalinkHUD");
            telemetryObj.layer = src.gameObject.layer;
            telemetryObj.transform.SetParent(src.transform.parent, false);

            RectTransform srcRt = src.rectTransform;
            RectTransform rt = telemetryObj.AddComponent<RectTransform>();
            rt.anchorMin = srcRt.anchorMin;
            rt.anchorMax = srcRt.anchorMax;
            rt.pivot = srcRt.pivot;
            rt.localRotation = srcRt.localRotation;
            rt.localScale = srcRt.localScale;

            if (countdownLayout)
            {
                // Without HUDMessages, mirror the stock label below AoA. On the Raptor
                // its center is (-393, -274.3) and its 185.3 x 321.6 rect scales by .7912.
                rt.pivot = new Vector2(1f, 1f);
                rt.sizeDelta = new Vector2(185.3f, 321.6f);
                rt.localScale = srcRt.localScale * 0.7912f;
                rt.anchoredPosition = new Vector2(-320f, -147f);
            }
            else
            {
                rt.sizeDelta = new Vector2(Mathf.Max(srcRt.sizeDelta.x, 190f), 110f);
                rt.anchoredPosition = srcRt.anchoredPosition + new Vector2(0f, -78f);
            }

            telemetryText = telemetryObj.AddComponent<Text>();
            telemetryText.font = src.font;
            telemetryText.fontStyle = src.fontStyle;
            telemetryText.fontSize = Mathf.Max(14, Mathf.RoundToInt(src.fontSize * 0.68f));
            telemetryText.material = src.material;
            telemetryText.color = src.color;
            telemetryText.alignment = countdownLayout || src.alignment == TextAnchor.MiddleRight ||
                                      src.alignment == TextAnchor.UpperRight ||
                                      src.alignment == TextAnchor.LowerRight
                ? TextAnchor.UpperRight
                : TextAnchor.UpperLeft;
            telemetryText.horizontalOverflow = HorizontalWrapMode.Overflow;
            telemetryText.verticalOverflow = VerticalWrapMode.Overflow;
            telemetryText.raycastTarget = false;
            telemetryText.supportRichText = countdownLayout;
            telemetryObj.SetActive(false);
        }

        private void Hide()
        {
            if (telemetryObj && telemetryObj.activeSelf) telemetryObj.SetActive(false);
            if (mergedText == null) return;
            if (telemetryText && telemetryText.text == mergedText) telemetryText.text = nativeText;
            nativeText = mergedText = null;
        }

        private void OnDisable() => Hide();

        internal void DestroyOverlay()
        {
            Hide();
            if (telemetryObj) Destroy(telemetryObj);
            telemetryObj = null;
            telemetryText = null;
            Destroy(this);
        }

        private void OnDestroy()
        {
            Hide();
            ModernBvrDatalink.UnregisterHud(this);
            if (telemetryObj) Destroy(telemetryObj);
        }
    }
}
