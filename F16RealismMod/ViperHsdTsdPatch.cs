using System;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using F16RealismMod;
using TacticalDisplay;

namespace TacticalDisplay
{
    internal static partial class ScopeLogic
    {
        internal static readonly float[] RangeScalesMeters = { 10000f, 20000f, 40000f, 80000f, 120000f };

        /// <summary>
        /// Resolves display sensor source tag using Block 70/72 fidelity precedence:
        /// active own-ship APG-83 AESA &gt; Sniper XR TGP optical lock &gt; passive Legion Pod IRST21
        /// &gt; Link-16 offboard &gt; Viper Shield DRWR &gt; RWR &gt; GPS.
        /// </summary>
        internal static string FormatSourceTag(
            TacticalSituationController.DataSources src,
            bool hasActiveOwnRadar,
            bool hasTgpOpticalLock,
            bool isIrstPassive,
            bool isLocal)
        {
            if (hasActiveOwnRadar) return "AESA";
            if (hasTgpOpticalLock) return "TGP";
            if (isIrstPassive) return "IRST";
            if (!isLocal) return "L16";
            switch (src)
            {
                case TacticalSituationController.DataSources.Radar: return "AESA";
                // A previously measured optical fix can coast after the pod drops lock.
                case TacticalSituationController.DataSources.Optical: return "EO";
                case TacticalSituationController.DataSources.RWRTriangulated: return "DRWR";
                case TacticalSituationController.DataSources.RWR: return "RWR";
                case TacticalSituationController.DataSources.GPS: return "GPS";
                default: return "FUS";
            }
        }

        /// <summary>
        /// Projects a 3D world target onto VTOL VR's optical-infinity collimated HUD / JHMCS sphere
        /// centered on VRHead.position (matching HUDRadarLock.LateUpdate).
        /// When isMasked is true (HMCS off), directions outside maxMaskedAngleDeg clamp to the HUD
        /// glass edge and blink at blinkRateHz; when unmasked (HMCS on), cues track full 360 deg.
        /// </summary>
        internal static bool ComputeCollimatedCuePose(
            Vector3 headPos,
            Vector3 targetPos,
            Vector3 hudForward,
            float depth,
            bool isMasked,
            float maxMaskedAngleDeg,
            float timeSeconds,
            float blinkRateHz,
            out Vector3 cuePos,
            out Vector3 cueDir,
            out bool isClamped,
            out bool isVisible)
        {
            cuePos = Vector3.zero;
            cueDir = Vector3.forward;
            isClamped = false;
            isVisible = false;

            Vector3 toTgt = targetPos - headPos;
            float distSqr = toTgt.sqrMagnitude;
            if (distSqr < 2500f || depth <= 1f)
                return false;

            Vector3 dir = toTgt / Mathf.Sqrt(distSqr);
            Vector3 fwd = hudForward.sqrMagnitude > 1e-6f ? hudForward.normalized : Vector3.forward;

            isVisible = true;
            if (isMasked && maxMaskedAngleDeg > 0.1f)
            {
                float dot = Mathf.Clamp(Vector3.Dot(fwd, dir), -1f, 1f);
                float offAngleDeg = Mathf.Acos(dot) * Mathf.Rad2Deg;
                if (offAngleDeg > maxMaskedAngleDeg)
                {
                    isClamped = true;
                    Vector3 tangent = dir - fwd * dot;
                    float tMag = tangent.magnitude;
                    if (tMag > 1e-5f)
                    {
                        tangent /= tMag;
                        float clampRad = maxMaskedAngleDeg * Mathf.Deg2Rad;
                        dir = (fwd * Mathf.Cos(clampRad) + tangent * Mathf.Sin(clampRad)).normalized;
                    }
                    else
                    {
                        dir = fwd;
                    }
                    if (blinkRateHz > 0f)
                        isVisible = (Mathf.RoundToInt(timeSeconds * blinkRateHz) % 2) == 0;
                }
            }

            cueDir = dir;
            cuePos = headPos + dir * depth;
            return true;
        }

    }

    internal sealed partial class TacticalScope
    {
        private const int InitialRange = 2;
        private const string PageName = "tsd";
        private const string PageObjectName = "F16_Block70_TSDPage";
        private const string RadarName = "APG-83";
        private const MFD.MFDButtons HomeKey = MFD.MFDButtons.T2;

        private F16PageButton sarBtn, irstBtn;
        private TargetingMFDPage tgpPage;
        private F16Apg83Controller apg83;
        private ViperShieldController viperShield;
        private F16IrstController irst;

        private GameObject hudCueRoot, hudCueHostileObj, hudCueFriendlyObj;

        internal static bool IsAircraft(GameObject root) => F16VehicleUtil.IsF16GameObject(root);

        private void BindAircraft(GameObject root, Transform localTf)
        {
            tgpPage = localTf.GetComponentInChildren<TargetingMFDPage>(true);
            SyncOpticalTargeterToTsc();
            wm.OnWeaponEquipped += OnWeaponInventoryChanged;
            wm.OnWeaponUnequipped += OnWeaponInventoryChanged;
        }

        private void OnWeaponInventoryChanged(HPEquippable _)
        {
            SyncOpticalTargeterToTsc();
            RefreshButtonLabels();
        }

        private void SyncOpticalTargeterToTsc()
        {
            if (tsc == null || wm == null) return;
            if (wm.opticalTargeter != null)
            {
                tsc.opticalTargeter = wm.opticalTargeter;
                return;
            }
            int count = wm.equipCount;
            for (int i = 0; i < count; i++)
            {
                HPEquipOpticalTargeter eq = wm.GetEquip(i) as HPEquipOpticalTargeter;
                if (eq != null && eq.targeter != null)
                {
                    tsc.opticalTargeter = eq.targeter;
                    return;
                }
            }
        }

        private void BuildAircraftKeys()
        {
            sarBtn = MakeBtn(tsdPage, MFD.MFDButtons.L2, "SAR*", "Toggle Interleaved APG-83 SAR/GMTI", ToggleSar);
            irstBtn = MakeBtn(tsdPage, MFD.MFDButtons.L3, "IRST", "Toggle Legion Pod IRST21 Passive Scan", ToggleIrst);
            MakeBtn(tsdPage, MFD.MFDButtons.L5, "JAM", "Assign Selected Track to Viper Shield EW", JamSelectedTrack);
            MakeBtn(tsdPage, MFD.MFDButtons.B1, "TGP", "Slew Sniper XR TGP to Selected Track", SlewTgpToSelected);
        }

        private void RefreshAircraftKeys()
        {
            EnsureControllers();
            SetKey(sarBtn, apg83 == null || !apg83.BackgroundSarEnabled ? "SAR" : RadarOn ? "SAR*" : "SAR-");
            SetKey(irstBtn, irst == null || !irst.PodEquipped ? "NO IR" : irst.IrstEnabled ? "IRST*" : "IRST");
        }

        private void UpdateSensorStrip()
        {
            bool lpi = apg83 != null && apg83.LpiEnabled;
            bool fitted = irst != null && irst.PodEquipped;
            bool ir = fitted && irst.IrstEnabled;
            readout.UpdateSensors(lpi ? "LPI+" : "LPI-", lpi ? MfdTable.Green : MfdTable.Dim,
                !fitted ? "--" : ir ? "IR+" : "IR-", ir ? TsdReadout.Passive : MfdTable.Dim,
                viperShield != null ? viperShield.TransmissionTag : "RDY");
        }

        private string TrackSource(TacticalSituationController.TSActorTargetInfo info, bool friendly, bool active)
        {
            OpticalTargeter tgp = tsc.opticalTargeter;
            bool optical = tgp != null && tgp.powered && tgp.locked && tgp.lockedActor == info.actor;
            // A passive hit can already be warm when the last APG-83 paint expires.
            bool passive = !friendly && !active && !optical && irst != null && irst.HasRecentPassiveTrack(info.actor.actorID);
            return ScopeLogic.FormatSourceTag(info.bestSource, active, optical, passive, info.isLocalSensor);
        }

        private static string AirSuffix(string source) => source == "IRST" ? "I" : source == "L16" ? "L" : "";
        private static string TrackFallback(TacticalSituationController.TSActorTargetInfo info) => info.actor.actorName;
        private static string GpsLabel() => "GPS-S";
        private bool CanSendGps(TacticalSituationController.TSActorTargetInfo info) =>
            tsc.GetTargetState(info) != TacticalSituationController.TargetStates.Lost;
        private static Vector3 GpsPosition(TacticalSituationController.TSActorTargetInfo info) =>
            info.actor != null && info.actor.alive ? info.actor.position : info.estimatedPosition;

        private static bool OwnshipPixel(float x, float y) =>
            (x <= .08f && y >= -.78f && y <= .85f) ||
            (y >= -.14f && y <= .10f && x <= .78f) ||
            (y >= -.72f && y <= -.54f && x <= .36f);

        // The Viper has no HUDTSCTarget. Only the TSC designation needs a custom
        // marker; STT, PDT and HOJ already have native markers on both aircraft.
        private void BindSelectionMarker(Transform hud)
        {
            if (hudRadarLock.trackTemplate)
            {
                hudCueRoot = Instantiate(hudRadarLock.trackTemplate, hud, false);
                var track = hudCueRoot.GetComponent<HUDRadarTrackIcon>();
                if (track)
                {
                    if (track.trackText) Destroy(track.trackText.gameObject);
                    Destroy(track);
                }
                hudCueHostileObj = hudCueRoot.transform.Find("trackDiamond")?.gameObject;
                hudCueFriendlyObj = hudCueRoot.transform.Find("trackCircle")?.gameObject;
            }
            else
            {
                hudCueRoot = new GameObject("TsdCue", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                hudCueRoot.layer = hud.gameObject.layer;
                var icon = hudCueRoot.GetComponent<Image>();
                icon.rectTransform.SetParent(hud, false);
                icon.rectTransform.sizeDelta = new Vector2(13f, 13f);
                icon.rectTransform.localScale = Vector3.one * 4.18f;
                icon.sprite = diamondSprite;
                icon.material = hudTag.material;
                icon.color = hudTag.color;
                icon.raycastTarget = false;
            }
            hudCueRoot.name = "F16_JhmcsTsdCue";
            hudCueRoot.SetActive(false);
        }

        private void EnsureControllers()
        {
            if (myActor == null) return;
            if (apg83 == null) apg83 = myActor.GetComponent<F16Apg83Controller>();
            if (viperShield == null) viperShield = myActor.GetComponent<ViperShieldController>();
            if (irst == null) irst = myActor.GetComponent<F16IrstController>();
            if (tsc != null && tsc.opticalTargeter == null && wm != null)
                SyncOpticalTargeterToTsc();
        }

        private void ToggleSar()
        {
            EnsureControllers();
            if (apg83 != null) apg83.ToggleBackgroundSar();
            RefreshButtonLabels();
            RefreshDisplay();
        }

        private void ToggleIrst()
        {
            EnsureControllers();
            if (irst != null) irst.ToggleIrst();
            RefreshButtonLabels();
            RefreshDisplay();
        }

        private void JamSelectedTrack()
        {
            EnsureControllers();
            if (tsc == null || viperShield == null) return;
            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel != null) viperShield.JamTscTarget(sel);
        }

        private void SlewTgpToSelected()
        {
            if (tsc == null || tgpPage == null) return;
            var sel = tsc.GetCurrentSelectionActorInfo();
            if (sel == null) return;

            if (sel.actor != null && sel.actor.alive)
                tgpPage.SlewAndLockActor(sel.actor, 100f);
            else
                tgpPage.SlewAndLockPosition(sel.estimatedPosition, 100f);
        }

        private Transform SelectionMarker(Vector3 position, bool friendly)
        {
            if (!hudCueRoot || !ScopeLogic.ComputeCollimatedCuePose(
                VRHead.position, position, hudRadarLock.transform.forward, collHudUi.depth,
                !hudMask || hudMask.isMasked, hudRadarLock.maxMaskedAngle, Time.time,
                hudRadarLock.outOfViewBlinkRate, out var cuePos, out var cueDir, out _, out bool visible) || !visible)
            {
                HideSelectionMarker();
                return null;
            }

            Quaternion rotation = Quaternion.LookRotation(cueDir, collHudUi.transform.up);
            hudCueRoot.transform.SetPositionAndRotation(cuePos, rotation);
            if (hudCueHostileObj && hudCueHostileObj.activeSelf == friendly) hudCueHostileObj.SetActive(!friendly);
            if (hudCueFriendlyObj && hudCueFriendlyObj.activeSelf != friendly) hudCueFriendlyObj.SetActive(friendly);
            if (!hudCueRoot.activeSelf) hudCueRoot.SetActive(true);

            // Keep the shoot cue aligned for a datalink shot without an STT lock.
            if (hudRadarLock.missileTargetObj && wm && wm.currentEquip is HPEquipRadarML launcher &&
                launcher.currentTargetMode == HPEquipRadarML.TargetModes.TSD &&
                (!hudRadarLock.radar || !hudRadarLock.radar.IsLocked()))
                hudRadarLock.missileTargetObj.transform.SetPositionAndRotation(cuePos, rotation);
            return hudCueRoot.transform;
        }

        partial void HideSelectionMarker()
        {
            if (hudCueRoot && hudCueRoot.activeSelf) hudCueRoot.SetActive(false);
        }

        private void ReleaseAircraft()
        {
            if (wm != null)
            {
                wm.OnWeaponEquipped -= OnWeaponInventoryChanged;
                wm.OnWeaponUnequipped -= OnWeaponInventoryChanged;
            }

            if (hudCueRoot) Destroy(hudCueRoot);
        }
    }
}

namespace F16RealismMod
{
    internal static class ViperHsdTsdPatch
    {
        internal static void ApplyToSpawnedF16(PlayerVehicleSetup pvs)
        {
            if (pvs && TacticalScope.IsAircraft(pvs.gameObject)) TacticalScope.Attach(pvs.gameObject);
        }

        internal static void Cleanup() => TacticalScope.Cleanup();
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_ViperHsd_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { ViperHsdTsdPatch.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing F-16 HSD/TSD: " + ex); }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_ViperHsd_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { ViperHsdTsdPatch.ApplyToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing MP F-16 HSD/TSD: " + ex); }
        }
    }

}
