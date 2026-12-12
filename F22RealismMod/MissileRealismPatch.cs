using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace F22RealismMod
{
    /// <summary>
    /// Upgrades the F-22A's AIM-9X Block II and AIM-260A JATM tracking, countermeasure
    /// resistance, and maneuvering performance directly on each equipped/loaded Missile instance
    /// (zero mutation of shared vanilla prefabs, 100% MP resource-path compatible, immune to load order):
    ///
    /// 1. AIM-9X Block II (f22_aim9x, f22_ext_aim9x_x1, f22_ext_aim9x_x2):
    ///    - Replaces mid-tier AIM-9+ seeker stats (ccm=1.5, 8 deg FOV) with IIR imaging-grade
    ///      countermeasure rejection (ccm=6.0, tight 4.5 deg FOV, 180 deg HOBS gimbal, 10,000 sens).
    ///    - Upgrades maneuvering to 2D TVC Block II spec (50 deg maxAoA, 12.0 maxTorque at
    ///      maxTorqueSpeed=300, steerMult=7.5, 0.10 s torqueDelay, 20/2.0 boost/cruise thrust).
    ///
    /// 2. AIM-260A JATM (f22_aim260x1, f22_aim260x2_L/R, f22_ext_aim260x1/x2):
    ///    - True Dual-Pulse Solid Rocket Motor (Aim260DualPulseMotor):
    ///      * Pulse 1 (native ThrustRoutine): 29 kN boost (4.5 s) + 7.0 kN loft sustain (7.5 s) = 183 kN*s.
    ///      * Mid-course coast: silent, smokeless, low-drag wingless glide (dragArea = 8.0e-5) at altitude.
    ///      * Pulse 2 (delayed terminal pulse): 16.5 kN x 6.5 s (107.25 kN*s, ~11.1 G axial acceleration)
    ///        re-igniting exhaust plume, light, sound, and IR heat signature when entering the terminal
    ///        envelope (<= 19 km or <= 14 s TTI), upon Pitbull activation, or if speed drops below 520 m/s.
    ///    - Fixes the F22Mod DynamicPitbull component (which overwrote missile.pitbullRange back
    ///      down to 2,600 m every FixedUpdate whenever TSD confidence == 1.0, giving <1 s between
    ///      pitbull and Mach 4.5 impact!). Re-curves DynamicPitbull to 18,000 m (low confidence /
    ///      shooter went cold) -> 14,000 m (100% live datalink, ~7-9 s terminal active homing).
    ///    - Upgrades AESA seeker power & sensitivity (14,000 tx, 1,600 sens, 12 deg pitbull cone,
    ///      0.12 s sweep, chaffThreshold=30, LockingRadar maxRange=20,000 m + cached rangeSqr)
    ///      so it actually acquires both standard and stealth fighters well before terminal impact.
    ///    - Fixes high-altitude torque nerf (steerMult 5.0 -> 8.5, maxTorqueSpeed 600 -> 550).
    /// </summary>
    internal static class MissileRealismPatch
    {
        private static readonly HashSet<MissileLauncher> SubscribedAim9XLaunchers = new HashSet<MissileLauncher>();
        private static readonly HashSet<MissileLauncher> SubscribedAim260Launchers = new HashSet<MissileLauncher>();
        private static readonly List<(DynamicLaunchZone Zone, MissileDLZData Original)> ZoneOverrides =
            new List<(DynamicLaunchZone, MissileDLZData)>();
        private static readonly List<(Missile Missile, MissileDLZData Original)> MissileOverrides =
            new List<(Missile, MissileDLZData)>();

        private static readonly AccessTools.FieldRef<LockingRadar, float> LockingRadarRangeSqrRef =
            AccessTools.FieldRefAccess<LockingRadar, float>("rangeSqr");

        private static readonly AccessTools.FieldRef<Radar, float> RadarCosHalfSweepFovRef =
            AccessTools.FieldRefAccess<Radar, float>("cosHalfSweepFov");

        private static readonly HashSet<string> Aim9XEquipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "f22_aim9x",
            "f22_ext_aim9x_x1",
            "f22_ext_aim9x_x2"
        };

        private static readonly HashSet<string> Aim260EquipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "f22_aim260x1",
            "f22_aim260x2_L",
            "f22_aim260x2_R",
            "f22_ext_aim260x1",
            "f22_ext_aim260x2"
        };

        private static FieldInfo cachedDynPitbullCurveField;
        private static FieldInfo cachedDynPitbullMaxRangeField;
        private static bool dynPitbullReflectionResolved;
        private static MissileDLZData cachedAim260DlzData;

        public static void Cleanup()
        {
            foreach (var launcher in SubscribedAim9XLaunchers)
            {
                if (launcher != null)
                    launcher.OnLoadMissile -= TuneAim9X;
            }
            foreach (var launcher in SubscribedAim260Launchers)
            {
                if (launcher != null)
                    launcher.OnLoadMissile -= TuneAim260A;
            }
            SubscribedAim9XLaunchers.Clear();
            SubscribedAim260Launchers.Clear();

            // Leave replacements made by other mods alone.
            foreach (var entry in ZoneOverrides)
            {
                if (entry.Zone != null && entry.Zone.missileDlzData == cachedAim260DlzData)
                    entry.Zone.missileDlzData = entry.Original;
            }
            foreach (var entry in MissileOverrides)
            {
                if (entry.Missile != null && entry.Missile.dlzData == cachedAim260DlzData)
                    entry.Missile.dlzData = entry.Original;
            }
            ZoneOverrides.Clear();
            MissileOverrides.Clear();
            if (cachedAim260DlzData != null)
                UnityEngine.Object.Destroy(cachedAim260DlzData);
            cachedAim260DlzData = null;
        }

        /// <summary>
        /// Builds a dedicated, v1.13-native MissileDLZData ScriptableObject calibrated for our
        /// dual-pulse AIM-260A JATM by cloning vanilla v1.13 AIM-120D's DLZ table (never mutating
        /// the shared vanilla AIM-120D asset):
        /// - overallFactor x1.58: matches dual-pulse JATM Rmax (~17 nmi SL M1, ~45-65 nmi high-alt supercruise)
        /// - fleeFactor x1.08 (capped 0.95): reflects expanded No-Escape Zone (Rtr) from delayed Pulse 2 relight
        /// - avgVelocityScale x1.28 & avgVelocityRangeScale x1.55: keeps HUD TTI & lead geometry accurate
        /// </summary>
        private static MissileDLZData GetOrCreateAim260DlzData()
        {
            if (cachedAim260DlzData != null)
                return cachedAim260DlzData;

            MissileDLZData srcDlz = null;
            GameObject aim120dPrefab = Resources.Load<GameObject>("Weapons/Missiles/AIM-120D");
            if (aim120dPrefab != null)
            {
                Missile m = aim120dPrefab.GetComponent<Missile>();
                if (m != null && m.dlzData != null)
                {
                    srcDlz = m.dlzData;
                }
            }

            if (srcDlz == null)
                return null;

            MissileDLZData clone = UnityEngine.Object.Instantiate(srcDlz);
            clone.name = "AIM-260A_JATM_DualPulse_DLZ";
            clone.overallFactor = srcDlz.overallFactor * 1.58f;
            clone.fleeFactor = Mathf.Clamp(srcDlz.fleeFactor * 1.08f, srcDlz.fleeFactor, 0.95f);
            clone.avgVelocityRangeScale = srcDlz.avgVelocityRangeScale * 1.55f;
            clone.avgVelocityScale = srcDlz.avgVelocityScale * 1.28f;
            UnityEngine.Object.DontDestroyOnLoad(clone);

            cachedAim260DlzData = clone;
            Main.Log("Created calibrated AIM-260A JATM DLZ profile (overall=" +
                     clone.overallFactor.ToString("0.00") + ", flee=" + clone.fleeFactor.ToString("0.00") +
                     ", avgVelScale=" + clone.avgVelocityScale.ToString("0.0") +
                     ", avgVelRangeScale=" + clone.avgVelocityRangeScale.ToString("0") + ").");
            return cachedAim260DlzData;
        }

        private static string StripClone(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            int idx = name.IndexOf("(Clone)", StringComparison.Ordinal);
            return (idx >= 0) ? name.Substring(0, idx).Trim() : name.Trim();
        }

        internal static void OnEquipLauncher(HPEquipMissileLauncher hpml)
        {
            if (hpml == null || hpml.ml == null || hpml.gameObject == null)
                return;

            string baseName = StripClone(hpml.gameObject.name);
            bool isAim9X = Aim9XEquipNames.Contains(baseName);
            bool isAim260 = !isAim9X &&
                            (Aim260EquipNames.Contains(baseName) ||
                             baseName.IndexOf("aim260", StringComparison.OrdinalIgnoreCase) >= 0);
            if (!isAim9X && !isAim260)
                return;

            MissileLauncher ml = hpml.ml;
            SubscribedAim9XLaunchers.RemoveWhere(launcher => launcher == null);
            SubscribedAim260Launchers.RemoveWhere(launcher => launcher == null);
            ZoneOverrides.RemoveAll(entry => entry.Zone == null || entry.Zone.missileDlzData != cachedAim260DlzData);

            if (isAim9X)
            {
                if (SubscribedAim9XLaunchers.Add(ml))
                {
                    ml.OnLoadMissile += TuneAim9X;
                }
                TuneLoadedMissiles(ml, TuneAim9X);
            }
            else if (isAim260)
            {
                MissileDLZData jatmDlz = GetOrCreateAim260DlzData();
                if (jatmDlz != null && hpml.dlz != null && hpml.dlz.missileDlzData != jatmDlz)
                {
                    ZoneOverrides.Add((hpml.dlz, hpml.dlz.missileDlzData));
                    hpml.dlz.missileDlzData = jatmDlz;
                }

                if (SubscribedAim260Launchers.Add(ml))
                {
                    ml.OnLoadMissile += TuneAim260A;
                    Main.Log("Equipped AIM-260A JATM launcher '" + baseName +
                             "' (dual-pulse motor: P1 29/7kN 12s + P2 16.5kN 6.5s, calibrated DLZ=" +
                             (jatmDlz != null) + ", pitbull=14-18km, AESA tx=14000/sens=1600).");
                }
                TuneLoadedMissiles(ml, TuneAim260A);
            }
        }

        private static void TuneLoadedMissiles(MissileLauncher ml, Action<Missile> tuner)
        {
            if (ml == null || ml.missiles == null) return;
            Missile[] arr = ml.missiles;
            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i] != null)
                {
                    tuner(arr[i]);
                }
            }
        }

        internal static void TuneAim9X(Missile m)
        {
            if (m == null) return;

            // AIM-9X Block II 2D TVC kinematics & off-rail HOBS maneuvering
            m.boostThrust = 20.0f;
            m.cruiseThrust = 2.0f;
            m.maxAoA = 50.0f;
            m.maxTorque = 12.0f;
            m.maxTorqueSpeed = 300.0f;
            m.steerMult = 7.5f;
            m.torqueDelay = 0.10f;
            m.torqueRampUpRate = 2.0f;
            m.proxyDetonateRange = 8.0f;
            m.explodeRadius = 18.0f;

            // AIM-9X Block II 128x128 IIR focal-plane seeker (strong IRCCM flare rejection + HOBS)
            HeatSeeker hs = m.heatSeeker ?? m.GetComponentInChildren<HeatSeeker>(true);
            if (hs != null)
            {
                hs.allAspect = true;
                hs.ccm = 6.0f;
                hs.seekerFOV = 4.5f;
                hs.gimbalFOV = 180.0f;
                hs.sensitivity = 10000.0f;
                hs.seekerTrackRate = 30.0f;
            }
        }

        internal static void TuneAim260A(Missile m)
        {
            if (m == null) return;

            // AIM-260A JATM Dual-Pulse Motor — Pulse 1 (boost + loft sustain) & low-drag wingless airframe
            // Pulse 1: 29.0 kN x 4.5 s (130.5 kN*s) + 7.0 kN x 7.5 s (52.5 kN*s) = 183.0 kN*s
            // Pulse 2 (Aim260DualPulseMotor): 16.5 kN x 6.5 s (107.25 kN*s) delayed until terminal/pitbull/energy-floor
            m.boostThrust = 29.0f;
            m.boostTime = 4.5f;
            m.cruiseThrust = 7.0f;
            m.cruiseTime = 7.5f;
            m.maxTorque = 14.0f;
            m.maxTorqueSpeed = 550.0f;
            m.steerMult = 8.5f;
            m.maxAoA = 40.0f;
            m.torqueRampUpRate = 1.0f;

            if (m.simpleDrag != null)
            {
                m.simpleDrag.area = 0.000080f;
            }

            MissileDLZData jatmDlz = GetOrCreateAim260DlzData();
            MissileOverrides.RemoveAll(entry => entry.Missile == null || entry.Missile.dlzData != cachedAim260DlzData);
            if (jatmDlz != null && m.dlzData != jatmDlz)
            {
                MissileOverrides.Add((m, m.dlzData));
                m.dlzData = jatmDlz;
            }

            Aim260DualPulseMotor dualPulse = m.GetComponent<Aim260DualPulseMotor>();
            if (dualPulse == null)
            {
                dualPulse = m.gameObject.AddComponent<Aim260DualPulseMotor>();
            }
            dualPulse.Initialize(m);

            // Realistic JATM pitbull envelope (18 km autonomous / 14 km with 100% live datalink)
            m.pitbullRange = 18000.0f;
            m.pitbullFov = 12.0f;
            m.allowPrePitbullReacquire = true;
            m.allowAutoHOJ = true;

            // Re-curve F22Mod's DynamicPitbull script so it doesn't clobber pitbullRange back to 2,600 m
            // every FixedUpdate when TSD confidence == 1.0!
            TuneDynamicPitbull(m);

            // Upgrade AESA seeker tx power AND receiver sensitivity so it actually locks fighters
            // (including low-RCS stealth aircraft) cleanly at JATM pitbull distances!
            LockingRadar lr = m.lockingRadar ?? m.GetComponentInChildren<LockingRadar>(true);
            if (lr != null)
            {
                lr.maxRange = 20000.0f;
                LockingRadarRangeSqrRef(lr) = 20000.0f * 20000.0f;
                lr.transmissionStrength = 14000.0f;
                lr.receiverSensitivity = 1600.0f;
                lr.chaffThreshold = 30.0f;
                lr.fov = 110.0f;
            }

            Radar sr = m.aamSearchRadar ?? m.GetComponentInChildren<Radar>(true);
            if (sr != null)
            {
                sr.transmissionStrength = 14000.0f;
                sr.receiverSensitivity = 1600.0f;
                sr.detectionDeltaTime = 0.12f;
                sr.sweepFov = 12.0f;
                sr.rotationRange = 12.0f;
                RadarCosHalfSweepFovRef(sr) = Mathf.Cos(6.0f * Mathf.Deg2Rad);
            }
        }

        private static void TuneDynamicPitbull(Missile m)
        {
            MonoBehaviour[] mbs = m.GetComponents<MonoBehaviour>();
            for (int i = 0; i < mbs.Length; i++)
            {
                MonoBehaviour mb = mbs[i];
                if (mb == null) continue;

                Type t = mb.GetType();
                if (!string.Equals(t.Name, "DynamicPitbull", StringComparison.Ordinal))
                    continue;

                if (!dynPitbullReflectionResolved)
                {
                    dynPitbullReflectionResolved = true;
                    cachedDynPitbullCurveField = t.GetField(
                        "confidencePitbullCurve",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    cachedDynPitbullMaxRangeField = t.GetField(
                        "maxPitbullRange",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }

                if (cachedDynPitbullMaxRangeField != null)
                {
                    cachedDynPitbullMaxRangeField.SetValue(mb, 18000.0f);
                }

                if (cachedDynPitbullCurveField != null)
                {
                    // Maintain subtle datalink stealth without suicidal last-second activation:
                    // - confidence 0.00..0.85 (shooter went cold / drifting track): 18,000 m (~9.7 nmi)
                    // - confidence 1.00 (100% live F-22A datalink):               14,000 m (~7.6 nmi, ~7-9s TTI)
                    AnimationCurve curve = new AnimationCurve(
                        new Keyframe(0.00f, 18000.0f, 0f, 0f),
                        new Keyframe(0.85f, 18000.0f, 0f, 0f),
                        new Keyframe(1.00f, 14000.0f, 0f, 0f));
                    cachedDynPitbullCurveField.SetValue(mb, curve);
                }
                break;
            }
        }
    }

    /// <summary>
    /// Simulates the AIM-260A JATM's delayed second-stage solid rocket pulse (dual-pulse motor).
    /// After Pulse 1 (boost + loft sustain) burns out, the missile glides smokelessly in thin upper
    /// air, then ignites Pulse 2 (16.5 kN for 6.5 s, ~11.1 G axial acceleration) when entering the
    /// terminal endgame (<= 19 km or <= 14 s TTI), upon Pitbull activation, or if speed drops below
    /// 520 m/s — restoring full Mach 4.5-5+ endgame kinetic energy, plume, light, audio, and IR heat.
    /// </summary>
    internal class Aim260DualPulseMotor : MonoBehaviour
    {
        private const float Pulse2Thrust = 16.5f;
        private const float Pulse2Duration = 6.5f;
        private const float InterPulseBarrierDelay = 0.35f;
        private const float TerminalRangeTriggerMeters = 19000f;
        private const float TerminalRangeTriggerSqr = TerminalRangeTriggerMeters * TerminalRangeTriggerMeters;
        private const float TerminalTtiTriggerSeconds = 14.0f;
        private const float LowSpeedRelightThreshold = 520f;
        private const float LowSpeedRelightThresholdSqr = LowSpeedRelightThreshold * LowSpeedRelightThreshold;
        private const float RampDownDuration = 1.2f;

        private static readonly AccessTools.FieldRef<Missile, float> ThrustHeatRef =
            AccessTools.FieldRefAccess<Missile, float>("thrustHeat");

        private static readonly AccessTools.FieldRef<Missile, bool> DetonatedRef =
            AccessTools.FieldRefAccess<Missile, bool>("detonated");

        private enum PulseState
        {
            WaitingForPulse1End,
            BurningPulse2,
            RampingDown,
            BurnedOut
        }

        private Missile missile;
        private PulseState state = PulseState.WaitingForPulse1End;
        private float pulse2Remaining;
        private float rampDownTimer;

        private bool visualsSnapshotted;
        private ParticleSystem.MinMaxCurve[] origRates;
        private ParticleSystem.MinMaxCurve[] origSizes;
        private float origLightIntensity;

        public void Initialize(Missile m)
        {
            missile = m;
            state = PulseState.WaitingForPulse1End;
            pulse2Remaining = Pulse2Duration;
            rampDownTimer = 0f;
            SnapshotVisuals();
        }

        private void SnapshotVisuals()
        {
            if (visualsSnapshotted || missile == null)
                return;

            if (missile.ps != null && missile.ps.Length > 0)
            {
                int n = missile.ps.Length;
                origRates = new ParticleSystem.MinMaxCurve[n];
                origSizes = new ParticleSystem.MinMaxCurve[n];
                for (int i = 0; i < n; i++)
                {
                    ParticleSystem p = missile.ps[i];
                    if (p == null) continue;
                    origRates[i] = p.emission.rateOverTime;
                    origSizes[i] = p.main.startSize;
                }
            }

            if (missile.exhaustLight != null)
            {
                origLightIntensity = missile.exhaustLight.intensity;
            }

            visualsSnapshotted = true;
        }

        private void FixedUpdate()
        {
            if (missile == null || !missile.fired)
                return;

            if (state == PulseState.BurnedOut)
                return;

            if (missile.missed || DetonatedRef(missile))
            {
                StopPulse2Immediately();
                state = PulseState.BurnedOut;
                return;
            }

            if (state == PulseState.WaitingForPulse1End)
            {
                float pulse1End = missile.thrustDelay + missile.boostTime + missile.cruiseTime + InterPulseBarrierDelay;
                float elapsed = Time.time - missile.timeFired;
                if (elapsed < pulse1End)
                    return;

                string reason;
                if (ShouldIgnitePulse2(out reason))
                {
                    IgnitePulse2(reason, elapsed);
                }
            }
            else if (state == PulseState.BurningPulse2)
            {
                if (missile.isLocal && missile.rb != null)
                {
                    if (missile.enableTVC && missile.tvcTransform != null)
                    {
                        missile.rb.AddForceAtPosition(
                            missile.tvcTransform.forward * Pulse2Thrust,
                            missile.tvcTransform.position);
                    }
                    else
                    {
                        missile.rb.AddRelativeForce(Vector3.forward * Pulse2Thrust);
                    }
                }

                ThrustHeatRef(missile) = VTOLVRConstants.MISSILE_THRUST_HEAT_MULT * missile.thrustHeatMult * Pulse2Thrust;

                pulse2Remaining -= Time.fixedDeltaTime;
                if (pulse2Remaining <= 0f)
                {
                    BeginPulse2Shutdown();
                }
            }
        }

        private void Update()
        {
            if (missile == null || !missile.fired)
                return;

            if (state == PulseState.BurningPulse2)
            {
                // Maintain full exhaust plume & light every frame during Pulse 2 so any lingering
                // stock RampDownParticles coroutine from Pulse 1 cannot choke out Pulse 2 visuals.
                ApplyVisualScale(1.0f, true);
            }
            else if (state == PulseState.RampingDown)
            {
                rampDownTimer += Time.deltaTime;
                float frac = Mathf.Clamp01(1.0f - (rampDownTimer / RampDownDuration));
                if (frac > 0.01f)
                {
                    ApplyVisualScale(frac, true);
                }
                else
                {
                    ApplyVisualScale(0.0f, false);
                    state = PulseState.BurnedOut;
                }
            }
        }

        private bool ShouldIgnitePulse2(out string reason)
        {
            if (missile.isPitbull)
            {
                reason = "pitbull";
                return true;
            }

            if (missile.hasTarget)
            {
                float distSqr = (missile.estTargetPos - missile.transform.position).sqrMagnitude;
                if (distSqr <= TerminalRangeTriggerSqr)
                {
                    reason = "terminal-range";
                    return true;
                }

                float tti = missile.timeToImpact;
                if (tti > 0.1f && tti <= TerminalTtiTriggerSeconds)
                {
                    reason = "terminal-tti";
                    return true;
                }
            }

            if (missile.rb != null && missile.rb.velocity.sqrMagnitude < LowSpeedRelightThresholdSqr)
            {
                reason = "energy-floor";
                return true;
            }

            reason = null;
            return false;
        }

        private void IgnitePulse2(string reason, float elapsed)
        {
            state = PulseState.BurningPulse2;
            pulse2Remaining = Pulse2Duration;

            if (missile.ps != null)
            {
                for (int i = 0; i < missile.ps.Length; i++)
                {
                    ParticleSystem p = missile.ps[i];
                    if (p == null) continue;
                    if (!p.gameObject.activeSelf)
                        p.gameObject.SetActive(true);
                    if (!p.isPlaying)
                        p.Play();
                }
            }

            ApplyVisualScale(1.0f, true);

            if (missile.audioSource != null && !missile.audioSource.isPlaying)
            {
                missile.audioSource.Play();
            }

            float distKm = missile.hasTarget
                ? (missile.estTargetPos - missile.transform.position).magnitude * 0.001f
                : -1f;
            float speedMs = missile.rb != null ? missile.rb.velocity.magnitude : 0f;
            Main.Log("AIM-260A JATM Pulse 2 ignited (" + reason +
                     ", t=" + elapsed.ToString("0.1") + "s" +
                     ", dist=" + (distKm >= 0f ? distKm.ToString("0.1") + "km" : "n/a") +
                     ", v=" + speedMs.ToString("0") + "m/s).");
        }

        private void BeginPulse2Shutdown()
        {
            state = PulseState.RampingDown;
            rampDownTimer = 0f;

            if (missile != null)
            {
                ThrustHeatRef(missile) = 0f;
                if (missile.audioSource != null && missile.audioSource.isPlaying)
                {
                    missile.audioSource.Stop();
                }
            }
        }

        private void StopPulse2Immediately()
        {
            if (missile != null)
            {
                ThrustHeatRef(missile) = 0f;
                if (missile.audioSource != null && missile.audioSource.isPlaying)
                {
                    missile.audioSource.Stop();
                }
                ApplyVisualScale(0.0f, false);
            }
        }

        private void ApplyVisualScale(float scale, bool active)
        {
            if (missile == null || !visualsSnapshotted)
                return;

            if (missile.ps != null && origRates != null && origSizes != null)
            {
                int n = Mathf.Min(missile.ps.Length, origRates.Length);
                for (int i = 0; i < n; i++)
                {
                    ParticleSystem p = missile.ps[i];
                    if (p == null) continue;

                    ParticleSystem.EmissionModule em = p.emission;
                    em.enabled = active;
                    em.rateOverTime = ScaleMinMaxCurve(origRates[i], scale);

                    ParticleSystem.MainModule main = p.main;
                    main.startSize = ScaleMinMaxCurve(origSizes[i], Mathf.Max(scale, 0.01f));
                }
            }

            if (missile.exhaustLight != null)
            {
                missile.exhaustLight.intensity = origLightIntensity * scale;
                missile.exhaustLight.enabled = active && origLightIntensity > 0f;
            }
        }

        private static ParticleSystem.MinMaxCurve ScaleMinMaxCurve(ParticleSystem.MinMaxCurve orig, float mult)
        {
            switch (orig.mode)
            {
                case ParticleSystemCurveMode.Constant:
                    return new ParticleSystem.MinMaxCurve(orig.constant * mult);
                case ParticleSystemCurveMode.TwoConstants:
                    return new ParticleSystem.MinMaxCurve(orig.constantMin * mult, orig.constantMax * mult);
                default:
                    ParticleSystem.MinMaxCurve copy = orig;
                    copy.curveMultiplier = orig.curveMultiplier * mult;
                    return copy;
            }
        }

        private void OnDisable()
        {
            if (state == PulseState.BurningPulse2 || state == PulseState.RampingDown)
            {
                StopPulse2Immediately();
            }
        }
    }

    [HarmonyPatch(typeof(HPEquipMissileLauncher), "OnEquip")]
    [HarmonyPriority(Priority.Last)]
    internal static class HPEquipMissileLauncher_OnEquip_F22MissileRealism_Patch
    {
        private static void Postfix(HPEquipMissileLauncher __instance)
        {
            try
            {
                MissileRealismPatch.OnEquipLauncher(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error applying F-22A AIM-9X/AIM-260A realism tuning: " + ex.Message);
            }
        }
    }
}
