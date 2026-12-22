using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AGM89SeaskimFix
{
    /// <summary>
    /// Fixes vanilla VTOL VR's AGM-89 (AntiShipGuidance) "Seaskim Evasive" terminal mode
    /// splashing into the ocean or overflying the target.
    ///
    /// Verified root causes from Player.log + Missile.SteerToTarget + AntiShipGuidance IL:
    /// 1. Search/acquisition parameters starve terminal maneuvering:
    ///    - targetCertaintyRadius=100 m and maxSearchRadius=2,500 m fail on moving warships (which
    ///      travel 1-2 km during a 20 nmi shot), forcing TargetAcquireRoutine to stay in
    ///      isSearching=true all the way down to decisionDistance=3,000 m while NewWaypointRoutine
    ///      dives steeply (-59 deg, vy=-286 m/s) toward the sea-level GPS endpoint.
    ///    - AGM-89's OmniWing max net pull-up is ~19 m/s^2 (~2G net / ~3G aero); recovering from
    ///      vy=-286 m/s requires >2,100 m of vertical room, making splashdown unavoidable once
    ///      it drops below 1,400 m in a steep dive.
    /// 2. OmniWing torque normalization & pitch-down authority:
    ///    - Missile.SteerToTarget applies ONE normalized torque axis (Cross(velDir, guidedDir))
    ///      scaled by Clamp01(angleDeg). Vanilla SSEvasive's +-1,500 m lateral offset starves
    ///      vertical +1G lift; conversely, clamping net downward accel to -10 m/s^2 leaves only
    ///      -0.19 m/s^2 aero (-0.008 deg -> 0.8% torque), preventing pitch-down so high-altitude
    ///      missiles glide at -29 m/s and overfly the ship.
    /// 3. DeployClearanceRoutine halves missile.steerMult (8 -> 4) without restoring it, and
    ///    TargetAcquireRoutine divides by unclamped closingSpeed when passing abeam a ship.
    ///
    /// Fix (strictly scoped to ASMTerminalBehaviors.SSEvasive; Direct, SeaSkim, and Popup untouched):
    /// - Upgrades SSEvasive acquisition parameters (decisionDistance 3->7.5 km, certaintyRadius
    ///   100->500 m, maxSearchRadius 2.5->5 km, searchRadar detectionRange 10->16 km).
    /// - Enforces a safe parabolic dive envelope (a_flare = 8.0 m/s^2, max 120 m/s sink) during
    ///   pre-terminal descent and radar search so NewWaypointRoutine can never enter an
    ///   unrecoverable steep dive, while actively descending high-altitude missiles toward 35 m
    ///   during isSearching so they arrive ready to skim and weave.
    /// - Uses 3D aerodynamic lift-vector steering (0.0012 rad per m/s^2) with full negative-G
    ///   pushover authority (-1.25G aero when high, -1.8G in high-dive impact) so high launches
    ///   descend cleanly without overflying, while keeping >= +1G lift near the ocean during
    ///   +-22 deg S-turns and punching dead-center into the hull (4.5 m above waterline).
    /// </summary>
    internal static class AGM89SeaskimLogic
    {
        // Resolve as a unit on first use. Cleanup never needs to initialize Harmony.
        private static class Fields
        {
            internal static readonly AccessTools.FieldRef<AntiShipGuidance, bool> DeployClearanceComplete;
            internal static readonly AccessTools.FieldRef<AntiShipGuidance, bool> WaypointComplete;
            internal static readonly AccessTools.FieldRef<AntiShipGuidance, bool> IsSearching;
            internal static readonly AccessTools.FieldRef<AntiShipGuidance, bool> FoundIncoming;
            internal static readonly AccessTools.FieldRef<AntiShipGuidance, float> NoiseRand;
            internal static readonly AccessTools.FieldRef<AntiShipGuidance, float> OriginalSteerMult;
            internal static readonly AccessTools.FieldRef<AntiShipGuidance, Actor> TargetActor;
            internal static readonly bool Available;

            static Fields()
            {
                try
                {
                    DeployClearanceComplete = Bind<bool>("deployClearanceComplete");
                    WaypointComplete = Bind<bool>("waypointRoutineComplete");
                    IsSearching = Bind<bool>("isSearching");
                    FoundIncoming = Bind<bool>("foundIncomingMissile");
                    NoiseRand = Bind<float>("noiseRand");
                    OriginalSteerMult = Bind<float>("originalSteerMult");
                    TargetActor = Bind<Actor>("targetActor");
                    Available = true;
                }
                catch (Exception ex)
                {
                    Main.LogWarn("Patch disabled: could not bind AntiShipGuidance fields. " + ex);
                }
            }

            private static AccessTools.FieldRef<AntiShipGuidance, T> Bind<T>(string name)
            {
                return AccessTools.FieldRefAccess<AntiShipGuidance, T>(name)
                    ?? throw new MissingFieldException(typeof(AntiShipGuidance).FullName, name);
            }
        }

        private sealed class FlightState
        {
            // Reference identity survives instance ID reuse; missed disables don't retain owners.
            private static ConditionalWeakTable<object, FlightState> states =
                new ConditionalWeakTable<object, FlightState>();

            internal static FlightState For(object owner)
            {
                if (!states.TryGetValue(owner, out FlightState state))
                {
                    state = new FlightState();
                    states.Add(owner, state);
                }
                return state;
            }

            internal static FlightState Release(object owner)
            {
                if (!states.TryGetValue(owner, out FlightState state))
                    return null;

                states.Remove(owner);
                return state;
            }

            internal static void Clear()
            {
                states = new ConditionalWeakTable<object, FlightState>();
            }

            public bool loggedEntry;
            public bool breakingOut;
            public float lastAlt;
            public float lastVy;
            public float lastSpeed;
            public float lastHorizDist;
            public string lastPhase;
        }

        internal static void Cleanup()
        {
            FlightState.Clear();
        }

        internal static void OnBeginGuidancePostfix(AntiShipGuidance asg)
        {
            if (asg == null || asg.terminalBehavior != AntiShipGuidance.ASMTerminalBehaviors.SSEvasive ||
                !Fields.Available)
                return;

            FlightState.Release(asg);

            // Upgrade radar acquisition envelope so moving warships are acquired early (7.5-10 km)
            // instead of diving steeply down to 3 km in isSearching=true before committing.
            if (asg.decisionDistance < 7500f)
                asg.decisionDistance = 7500f;
            if (asg.targetCertaintyRadius < 500f)
                asg.targetCertaintyRadius = 500f;
            if (asg.maxSearchRadius < 5000f)
                asg.maxSearchRadius = 5000f;
            if (asg.searchRadar != null && asg.searchRadar.detectionRange < 16000f)
                asg.searchRadar.detectionRange = 16000f;

            // Safety guard in case a legacy modded AGM-89 carries pre-v1.13 unstable PID gains
            if (asg.altitudeControlPID != null &&
                (asg.altitudeControlPID.kp > 8f || asg.altitudeControlPID.kd < -5f))
            {
                asg.altitudeControlPID.kp = 5.0f;
                asg.altitudeControlPID.ki = 0.0f;
                asg.altitudeControlPID.kd = -1.0f;
            }
        }

        internal static void OnDisablePrefix(AntiShipGuidance asg)
        {
            if (asg == null) return;
            FlightState st = FlightState.Release(asg);
            if (st != null && st.loggedEntry)
            {
                Main.Log("SSEvasive ended [" + st.lastPhase +
                         "]: alt=" + st.lastAlt.ToString("F1") +
                         "m, vy=" + st.lastVy.ToString("F1") +
                         "m/s, spd=" + st.lastSpeed.ToString("F0") +
                         "m/s, dist=" + st.lastHorizDist.ToString("F0") + "m.");
            }
        }

        internal static void AdjustGuidedPoint(AntiShipGuidance asg, ref Vector3 guidedPt)
        {
            if (asg == null || !asg.enabled || !asg.gameObject.activeInHierarchy)
                return;
            if (asg.terminalBehavior != AntiShipGuidance.ASMTerminalBehaviors.SSEvasive || !Fields.Available)
                return;

            Missile m = asg.missile;
            if (m == null || !m.fired || m.rb == null || m.rb.isKinematic)
                return;

            Vector3 vel = m.rb.velocity;
            float speedSq = vel.sqrMagnitude;
            if (speedSq < 25f)
                return;

            float speed = Mathf.Sqrt(speedSq);
            Vector3 velDir = vel / speed;
            Vector3 pos = m.transform.position;
            float waterH = WaterPhysics.instance != null ? WaterPhysics.instance.height : 0f;
            float alt = WaterPhysics.GetAltitude(pos);
            float vy = vel.y;

            Vector3 velHoriz = new Vector3(vel.x, 0f, vel.z);
            float velHorizMag = velHoriz.magnitude;
            Vector3 velHorizDir = (velHorizMag > 10f)
                ? (velHoriz / velHorizMag)
                : new Vector3(m.transform.forward.x, 0f, m.transform.forward.z).normalized;
            if (velHorizDir.sqrMagnitude < 0.01f)
                velHorizDir = Vector3.forward;

            // Phase 0: Pre-terminal flight (waypoint route & radar target acquisition).
            // Protect against vanilla NewWaypointRoutine diving at -60 deg (-286 m/s) toward the
            // sea-level GPS endpoint before TargetAcquireRoutine locks onto the ship.
            bool waypointDone = Fields.WaypointComplete(asg);
            bool isSearching = Fields.IsSearching(asg);
            if (!waypointDone || isSearching)
            {
                if (!Fields.DeployClearanceComplete(asg))
                    return;

                // Restore steer authority once radar search starts so pull-out / descent has full torque
                if (isSearching)
                {
                    float origSteerPre = Fields.OriginalSteerMult(asg);
                    if (origSteerPre > m.steerMult)
                        m.steerMult = origSteerPre;
                }

                float floorAlt = Mathf.Max(asg.terrainHeight + 25.0f, 35.0f);
                float altAboveFloor = Mathf.Max(alt - floorAlt, 0f);
                // Safe parabolic sink limit (a_flare = 7.5 m/s^2, well inside AGM-89's ~19 m/s^2 pull-up)
                float maxSafeSink = Mathf.Min(Mathf.Sqrt(2.0f * 7.5f * altAboveFloor), 115.0f);

                bool divingTooFast = (vy < -(maxSafeSink + 6.0f)) || (alt < floorAlt && vy < -3.0f);
                if (isSearching || divingTooFast)
                {
                    // Keep vanilla horizontal course toward guidedPt while enforcing safe vertical profile
                    Vector3 horizToGuided = guidedPt - pos;
                    horizToGuided.y = 0f;
                    Vector3 desiredHoriz = (horizToGuided.sqrMagnitude > 4f) ? horizToGuided.normalized : velHorizDir;

                    float aVertAero = ComputeVerticalAeroAccel(alt, vy, floorAlt, allowPushover: isSearching);
                    float errRad = Vector3.SignedAngle(velHorizDir, desiredHoriz, Vector3.up) * Mathf.Deg2Rad;
                    float maxLat = divingTooFast ? 8.0f : 22.0f;
                    float aLatAero = Mathf.Clamp(errRad * speed * 1.3f, -maxLat, maxLat);

                    guidedPt = ComputeGuidedPointFromAeroAccel(pos, velDir, velHorizDir, aVertAero, aLatAero);
                }
                return;
            }

            // Restore full terminal steering authority (DeployClearanceRoutine halved steerMult to 4.0)
            float origSteer = Fields.OriginalSteerMult(asg);
            if (origSteer > m.steerMult)
            {
                m.steerMult = origSteer;
            }

            // Use targetActor directly when alive so vanilla's unclamped (dist / closingSpeed)
            // lead bug in TargetAcquireRoutine can never teleport the aimpoint when abeam a ship.
            Vector3 tgtPos;
            Vector3 tgtVel;
            Actor tgtActor = Fields.TargetActor(asg);
            if (tgtActor != null && tgtActor.alive)
            {
                tgtPos = tgtActor.position;
                tgtVel = tgtActor.velocity;
            }
            else
            {
                tgtPos = m.estTargetPos;
                tgtVel = m.estTargetVel;
            }

            Vector3 rawHoriz = tgtPos - pos;
            rawHoriz.y = 0f;
            float rawHorizDist = rawHoriz.magnitude;

            if (rawHorizDist >= asg.approachRadius || rawHorizDist < 1f)
                return;

            // Safe clamped lead for moving ships
            float safeLeadT = Mathf.Clamp(rawHorizDist / Mathf.Max(speed, 100f), 0f, 10.0f);
            Vector3 aimTgt = tgtPos + tgtVel * safeLeadT;

            Vector3 toTgtHoriz = aimTgt - pos;
            toTgtHoriz.y = 0f;
            float horizDist = toTgtHoriz.magnitude;
            if (horizDist < 1f)
            {
                toTgtHoriz = rawHoriz;
                horizDist = rawHorizDist;
            }
            Vector3 fwdHoriz = toTgtHoriz / horizDist;

            float headingDot = Vector3.Dot(velHorizDir, fwdHoriz);

            FlightState st = FlightState.For(asg);
            if (!st.loggedEntry)
            {
                st.loggedEntry = true;
                string tgtName = (tgtActor != null) ? tgtActor.actorName : "GPS";
                Main.Log("SSEvasive terminal active [" + tgtName +
                         "]: alt=" + alt.ToString("F1") +
                         "m, vy=" + vy.ToString("F1") +
                         "m/s, spd=" + speed.ToString("F0") +
                         "m/s, dist=" + horizDist.ToString("F0") + "m.");
            }

            // 1. Direct terminal impact inside 450 m, OR inside finalRadius (1,000 m) if still
            //    above 40 m AGL (high-altitude dive strike). Full negative-G pushover authority
            //    (-28 m/s^2 net) guarantees high approaches dive cleanly into the hull instead of
            //    overflying, while gravity compensation prevents sea-skim shots from splashing short.
            bool directHighDive = (horizDist < asg.finalRadius && alt > 40.0f && headingDot > 0.35f);
            bool finalImpact = (horizDist < 450.0f && headingDot > 0.25f);
            if (directHighDive || finalImpact)
            {
                st.breakingOut = false;
                st.lastAlt = alt;
                st.lastVy = vy;
                st.lastSpeed = speed;
                st.lastHorizDist = horizDist;
                st.lastPhase = directHighDive ? "HighDiveImpact" : "FinalImpact";

                float tti = Mathf.Clamp(rawHorizDist / Mathf.Max(speed, 60f), 0.05f, 4.5f);
                Vector3 impactPt = tgtPos + tgtVel * tti;
                float minImpactY = waterH + (directHighDive ? 3.5f : 4.5f);
                if (impactPt.y < minImpactY)
                    impactPt.y = minImpactY;

                Vector3 toImpact = impactPt - pos;
                float reqVy = Mathf.Clamp(toImpact.y / tti, -140.0f, 35.0f);
                float aVertNet = Mathf.Clamp((reqVy - vy) * 3.5f, -28.0f, 55.0f);
                if (!directHighDive && alt < 8.0f && horizDist > 120.0f)
                {
                    aVertNet = Mathf.Max(aVertNet, (8.0f - alt) * 6.0f);
                }
                float aVertAero = aVertNet + 9.81f;

                Vector3 impHoriz = new Vector3(toImpact.x, 0f, toImpact.z);
                Vector3 impHorizDir = (impHoriz.sqrMagnitude > 1f) ? impHoriz.normalized : fwdHoriz;
                float errRad = Vector3.SignedAngle(velHorizDir, impHorizDir, Vector3.up) * Mathf.Deg2Rad;
                float aLatAero = Mathf.Clamp(errRad * speed * 2.2f, -40.0f, 40.0f);

                guidedPt = ComputeGuidedPointFromAeroAccel(pos, velDir, velHorizDir, aVertAero, aLatAero);
                return;
            }

            // 2. Anti-orbit guard: if a near-miss ever puts the ship inside the missile's turn circle
            //    (< 900 m while pointed abeam/away), fly outbound at 35 m to 2,200 m then re-attack.
            if (!st.breakingOut && horizDist < 900.0f && headingDot < 0.25f)
            {
                st.breakingOut = true;
            }
            else if (st.breakingOut && horizDist >= 2200.0f)
            {
                st.breakingOut = false;
            }

            if (st.breakingOut)
            {
                Vector3 outDir = (Vector3.Dot(velHorizDir, fwdHoriz) < -0.3f) ? velHorizDir : -fwdHoriz;
                float breakAlt = Mathf.Max(35.0f, asg.terrainHeight + 15.0f);
                float aVertAero = ComputeVerticalAeroAccel(alt, vy, breakAlt, allowPushover: true);
                float errRad = Vector3.SignedAngle(velHorizDir, outDir, Vector3.up) * Mathf.Deg2Rad;
                float aLatAero = Mathf.Clamp(errRad * speed * 1.4f, -25.0f, 25.0f);

                st.lastAlt = alt;
                st.lastVy = vy;
                st.lastSpeed = speed;
                st.lastHorizDist = horizDist;
                st.lastPhase = "AntiOrbitBreakout";

                guidedPt = ComputeGuidedPointFromAeroAccel(pos, velDir, velHorizDir, aVertAero, aLatAero);
                return;
            }

            // 3. Determine sea-skimming target altitude
            bool rwrThreat = Fields.FoundIncoming(asg) ||
                             (asg.rwr != null && asg.rwr.missileDetected) ||
                             (asg.mRWR != null && (asg.mRWR.isLocked || asg.mRWR.isMissileLocked));
            bool evasiveTriggered = (horizDist < asg.evasiveRadius) || rwrThreat;

            if (m.flyRoll)
            {
                m.rollUpBias = (alt < 45.0f && headingDot > 0.70f) ? 0.90f : 0.40f;
            }

            float weaveAlt = Mathf.Max(asg.approachAltitude + 8.7f, 16.0f); // ~52 ft AGL during S-turns
            float finalAlt = Mathf.Max(asg.approachAltitude + 1.2f, 8.5f);  // ~28 ft AGL on final line-up
            float baseTargetAlt;
            string phaseName;

            if (headingDot < 0.70f)
            {
                baseTargetAlt = 32.0f;
                phaseName = "ReAttackTurn";
            }
            else if (horizDist < 800f)
            {
                baseTargetAlt = Mathf.Lerp(6.5f, finalAlt, Mathf.InverseLerp(450f, 800f, horizDist));
                phaseName = "FinalLineup";
            }
            else if (evasiveTriggered)
            {
                baseTargetAlt = Mathf.Lerp(finalAlt, weaveAlt, Mathf.InverseLerp(800f, 1700f, horizDist));
                phaseName = "EvasiveWeave";
            }
            else
            {
                baseTargetAlt = Mathf.Max(asg.approachAltitude + 4.7f, 12.0f);
                phaseName = "SeaSkimApproach";
            }

            float targetAlt = Mathf.Max(baseTargetAlt, asg.terrainHeight + 14.0f);

            // 4. Vertical aerodynamic acceleration (parabolic flare + full pushover when high)
            float aVertAeroCmd = ComputeVerticalAeroAccel(alt, vy, targetAlt, allowPushover: true);

            // 5. Horizontal desired heading (smooth +-22 deg sinusoidal weave once flared near sea-skim)
            Vector3 desiredHorizDir = fwdHoriz;
            if (evasiveTriggered && horizDist > 800f && headingDot > 0.70f && alt < 55.0f && alt >= 12.0f && vy > -6.0f)
            {
                float phase = (Fields.NoiseRand(asg) + Time.time * asg.evasiveRate) * Mathf.PI;
                float weave = Mathf.Sin(phase) * Mathf.Clamp(asg.evasiveMagnitude, 0.0f, 1.3f);

                float altSafe = Mathf.InverseLerp(11.5f, targetAlt - 1.0f, alt);
                float sinkSafe = Mathf.InverseLerp(-6.0f, -1.2f, vy);
                float distTaper = Mathf.InverseLerp(800.0f, 1800.0f, horizDist);

                float weaveAngleDeg = weave * 22.0f * altSafe * sinkSafe * distTaper;
                desiredHorizDir = (Quaternion.AngleAxis(weaveAngleDeg, Vector3.up) * fwdHoriz).normalized;
            }

            float horizErrRad = Vector3.SignedAngle(velHorizDir, desiredHorizDir, Vector3.up) * Mathf.Deg2Rad;

            // Budget lateral acceleration behind vertical recovery so OmniWing torque NEVER starves lift
            float maxLatAero;
            if (alt < 40.0f && headingDot >= 0.70f)
            {
                float latAltGate = Mathf.InverseLerp(10.0f, 14.5f, alt);
                float latSinkGate = Mathf.InverseLerp(-7.0f, -2.0f, vy);
                maxLatAero = 16.0f * latAltGate * latSinkGate;
            }
            else
            {
                maxLatAero = 32.0f;
            }

            float aLatAeroCmd = Mathf.Clamp(horizErrRad * speed * 1.5f, -maxLatAero, maxLatAero);

            st.lastAlt = alt;
            st.lastVy = vy;
            st.lastSpeed = speed;
            st.lastHorizDist = horizDist;
            st.lastPhase = phaseName;

            guidedPt = ComputeGuidedPointFromAeroAccel(pos, velDir, velHorizDir, aVertAeroCmd, aLatAeroCmd);
        }

        /// <summary>
        /// Computes total upward aerodynamic acceleration (including +9.81 m/s^2 gravity compensation):
        /// - Parabolic stopping envelope v_sink <= sqrt(2 * 8.0 * altAbove) capped at 120 m/s (~21 deg),
        ///   which leaves >2.4x margin inside AGM-89's measured ~19 m/s^2 net pull-up capability.
        /// - When well above targetAlt (> 30 m), allows real negative-G pushover (-1.25G aero) so
        ///   high-altitude missiles rapidly get down to sea-skim instead of gliding high and overflying.
        /// - Near the ocean (< 30 m), enforces >= +4.5 m/s^2 upward lift + strong hard-deck protection.
        /// </summary>
        private static float ComputeVerticalAeroAccel(float alt, float vy, float targetAlt, bool allowPushover)
        {
            float altAbove = alt - targetAlt;
            float desiredVy;
            if (altAbove >= 0.0f)
            {
                float safeSink = Mathf.Min(Mathf.Sqrt(2.0f * 8.0f * altAbove), 120.0f);
                desiredVy = -Mathf.Min(altAbove * 0.85f, safeSink);
            }
            else
            {
                desiredVy = Mathf.Clamp(-altAbove * 1.8f, 0.0f, 38.0f);
            }

            float aVertNet = (desiredVy - vy) * 2.8f;

            // Hard deck protection: strong emergency climb below 12 m AGL or sinking rapidly below 30 m
            if (alt < 12.0f)
                aVertNet += (12.0f - alt) * 7.5f;
            if (alt < 30.0f && vy < -3.0f)
                aVertNet += (-vy - 3.0f) * 3.8f;

            // Allow crisp -1.25G aero pushover when high so missile descends promptly; disallow near water
            float minNetAccel = (allowPushover && altAbove > 25.0f && alt > 40.0f) ? -22.0f : -6.0f;
            aVertNet = Mathf.Clamp(aVertNet, minNetAccel, 55.0f);

            float aVertAero = aVertNet + 9.81f;
            if (alt < 32.0f && aVertAero < 4.5f)
                aVertAero = 4.5f;

            return aVertAero;
        }

        /// <summary>
        /// Converts desired aerodynamic lift acceleration (aVertAero upward, aLatAero rightward)
        /// into a guidedPt 1,000 m ahead whose Cross(velDir, guidedDir) aligns OmniWing lift in
        /// the exact 3D direction of the required acceleration vector.
        /// </summary>
        private static Vector3 ComputeGuidedPointFromAeroAccel(
            Vector3 pos,
            Vector3 velDir,
            Vector3 velHorizDir,
            float aVertAero,
            float aLatAero)
        {
            Vector3 horizRight = Vector3.Cross(Vector3.up, velHorizDir);
            Vector3 accelVec = Vector3.up * aVertAero + horizRight * aLatAero;
            Vector3 accelPerp = Vector3.ProjectOnPlane(accelVec, velDir);
            float accelMag = accelPerp.magnitude;

            Vector3 steerDir = velDir;
            if (accelMag > 0.05f)
            {
                // Missile.SteerToTarget saturates V_9 = Clamp01(angleDeg) at 1.0 deg (0.01745 rad).
                // 0.0012 rad per m/s^2 (0.069 deg per m/s^2) overcomes angularDrag=20 cleanly:
                // - 1G level (9.81 m/s^2) -> 0.67 deg -> V_9 = 0.67 (firm 1G trim, zero droop)
                // - Pushover (-12 m/s^2) -> 0.83 deg -> crisp immediate nose-down onto descent slope
                // - Full S-turn / pull-up (>= 14.5 m/s^2) -> >= 1.0 deg -> V_9 = 1.00 (full authority)
                float deflectRad = Mathf.Min(accelMag * 0.0012f, 0.55f);
                steerDir = (velDir * Mathf.Cos(deflectRad) + (accelPerp / accelMag) * Mathf.Sin(deflectRad)).normalized;
            }

            return pos + steerDir * 1000.0f;
        }
    }

    [HarmonyPatch(typeof(AntiShipGuidance), "OnBeginGuidance")]
    internal static class Patch_AntiShipGuidance_OnBeginGuidance
    {
        private static void Postfix(AntiShipGuidance __instance)
        {
            try
            {
                AGM89SeaskimLogic.OnBeginGuidancePostfix(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error in AntiShipGuidance.OnBeginGuidance postfix: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(AntiShipGuidance), "OnDisable")]
    internal static class Patch_AntiShipGuidance_OnDisable
    {
        private static void Prefix(AntiShipGuidance __instance)
        {
            try
            {
                AGM89SeaskimLogic.OnDisablePrefix(__instance);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error in AntiShipGuidance.OnDisable prefix: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(AntiShipGuidance), "GetGuidedPoint")]
    internal static class Patch_AntiShipGuidance_GetGuidedPoint
    {
        private static void Postfix(AntiShipGuidance __instance, ref Vector3 __result)
        {
            try
            {
                AGM89SeaskimLogic.AdjustGuidedPoint(__instance, ref __result);
            }
            catch (Exception ex)
            {
                Main.LogWarn("Error in AntiShipGuidance.GetGuidedPoint postfix: " + ex.Message);
            }
        }
    }
}
