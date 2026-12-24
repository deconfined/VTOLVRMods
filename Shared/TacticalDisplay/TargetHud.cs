using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using Source = TacticalSituationController.DataSources;
using Units = MeasurementManager.DistanceModes;

namespace TacticalDisplay
{
    internal static class HudColumn
    {
        // Align with the right edge of the weapon count. The Raptor has only
        // the gap between its ammo and speed rows; the Viper also has an EW row.
#if RAPTOR
        internal const float RightEdge = -228f;
        internal const float TargetY = 110f;
#else
        internal const float RightEdge = -259f;
        internal const float EwY = 148f;
        internal const float TargetY = 119f;
#endif
        internal const int FontSize = 22;
        internal const float RowHeight = 26f;
        internal const float Width = 216f;
        internal const float TagY = -54f;
        internal const float HojTagY = -72f;
        internal const int TagSize = 20;

        internal static Text Create(Transform hud, string name, float y)
        {
            var source = hud.Find("WeaponInfo/AmmoCount")?.GetComponent<Text>() ?? hud.GetComponentInChildren<Text>(true);
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            go.layer = hud.gameObject.layer;
            go.SetActive(false);
            var label = go.GetComponent<Text>();
            var rt = label.rectTransform;
            rt.SetParent(hud, false);
            rt.pivot = new Vector2(1f, .5f);
            rt.anchoredPosition = new Vector2(RightEdge, y);
            rt.sizeDelta = new Vector2(Width, RowHeight);
            label.font = source ? source.font : MfdUi.FindCockpitFont(hud);
            label.material = source?.material;
            label.color = source ? source.color : Color.green;
            label.fontSize = FontSize;
            label.alignment = TextAnchor.MiddleRight;
            label.supportRichText = false;
            label.horizontalOverflow = HorizontalWrapMode.Overflow;
            label.verticalOverflow = VerticalWrapMode.Overflow;
            label.raycastTarget = false;
            return label;
        }
    }

    internal sealed partial class TacticalScope
    {
        private static readonly FieldInfo TrackIcons = AccessTools.Field(typeof(HUDRadarLock), "trackIcons");
        private readonly HudReadout hudReading = new HudReadout();
        private HUDRadarLock hudRadarLock;
        private HUDRadarTrackIcon[] hudTracks;
        private CollimatedHUDUI collHudUi;
        private HUDMaskToggler hudMask;
        private Text hudSource, hudTag, nativeHojLabel;
        private bool replacedHojLabel;

        private void BindTargetHud(Transform local)
        {
            hudRadarLock = local.GetComponentInChildren<HUDRadarLock>(true);
            if (!hudRadarLock) return;
            // Both aircraft power-gate GlassMask. A cold start can bind before
            // the collimated parent becomes active; don't turn it on ourselves.
            collHudUi = hudRadarLock.GetComponentInParent<CollimatedHUDUI>(true);
            if (!collHudUi) return;
            hudMask = collHudUi.GetComponentInParent<HUDMaskToggler>(true);
            var hud = collHudUi.transform;
            hudSource = HudColumn.Create(hud, "TargetSource", HudColumn.TargetY);
            hudTag = HudColumn.Create(hud, "TargetSourceTag", 0f);
            hudTag.alignment = TextAnchor.MiddleCenter;
            hudTag.rectTransform.pivot = new Vector2(.5f, .5f);
            hudTag.fontSize = HudColumn.TagSize;
            if (radarUI && radarUI.hudHojIcon)
                nativeHojLabel = radarUI.hudHojIcon.Find("hojText")?.GetComponent<Text>();
            BindSelectionMarker(hud);
            // Include runtime graphics in subsequent visor layer changes, without
            // changing the pilot's mask or tactical symbol settings.
            if (hudMask) hudMask.RefreshDisplayObjects();
        }

        partial void HideSelectionMarker();

        // Use the very same return and icon as HUDRadarLock, not the actor's
        // true position. A soft lock without a designated track is not a target.
        private Actor RadarDesignation(out Vector3 position, out Transform marker)
        {
            position = default;
            marker = null;
            if (!RadarOn || radarUI.playerRadar.haltedForExternalReason) return null;
            var locking = hudRadarLock.radar;
            if (locking && locking.IsLocked())
            {
                var contact = locking.currentLock;
                if (contact == null || !contact.actor || !contact.actor.alive) return null;
                position = contact.position;
                if (hudRadarLock.iconObj) marker = hudRadarLock.iconObj.transform;
                return contact.actor;
            }

            int index = radarUI.playerRadar.designatedTwsTargetIdx;
            var tracks = radarUI.softLocks;
            if (index < 0 || tracks == null || index >= tracks.Length) return null;
            var track = tracks[index];
            if (track == null || !track.active || !track.actor || !track.actor.alive) return null;
            position = track.detectedPosition;
            if (hudTracks == null) hudTracks = TrackIcons?.GetValue(hudRadarLock) as HUDRadarTrackIcon[];
            if (hudTracks != null && index < hudTracks.Length && hudTracks[index]) marker = hudTracks[index].transform;
            return track.actor;
        }

        // Independent of MFD page refresh: track and receiver transitions can
        // happen with the scope closed, including during a same-frame retag.
        private void LateUpdate()
        {
            if (!hudSource) return;
            if (!initialized || shutdown || !myActor || !myActor.alive || !tsc || !hudRadarLock ||
                !collHudUi || !collHudUi.isActiveAndEnabled || (radarUI && radarUI.isRemoteUI))
            {
                ClearTargetHud();
                return;
            }

            var selected = tsc.GetCurrentSelectionActorInfo();
            if (selected != null && (!selected.actor || !selected.actor.alive ||
                tsc.GetTargetState(selected) == TacticalSituationController.TargetStates.Lost)) selected = null;
            var radarActor = RadarDesignation(out var position, out var marker);
            var kind = HudReadout.Pick(selected != null, tsc.isSoi, radarActor,
                selected != null && selected.actor == radarActor, antenna && antenna.homingOnJam);
            if (kind == HudDesignation.None) { ClearTargetHud(); return; }
            if (kind != HudDesignation.Selection) HideSelectionMarker();

            Units units = measurements ? measurements.distanceMode : Units.NautMiles;
            switch (kind)
            {
                case HudDesignation.Radar:
                    hudReading.SetTrack("AESA", ScopeLogic.IsSurface(radarActor), position - myActor.position, units, Source.Radar, 1f);
                    ShowTargetHud(marker, position - VRHead.position, false);
                    break;
                case HudDesignation.Selection:
                    bool friendly = selected.actor.team == myActor.team;
                    position = selected.estimatedPosition;
                    marker = SelectionMarker(position, friendly);
                    // Native TSC symbols follow the fused estimate. A better radar
                    // return may already be available for the range readout.
                    var fix = position;
                    bool painted = false;
                    if (!friendly && radarUI && ScopeLogic.TryOwnPaint(radarUI.playerRadar, selected.actor, out var paint))
                    {
                        fix = paint.estimatedPosition;
                        painted = true;
                    }
                    string source = TrackSource(selected, friendly, painted);
                    float confidence = selected.bestSource == Source.RWRTriangulated ? selected.confidence : 0f;
                    hudReading.SetTrack(source, ScopeLogic.IsSurface(selected.actor), fix - myActor.position, units,
                        selected.bestSource, confidence);
                    ShowTargetHud(marker, position - VRHead.position, false);
                    break;
                case HudDesignation.Hoj:
                    var direction = antenna.hojDirection;
                    hudReading.SetHoj(ReceiverReady, antenna.avgHojSignal, direction);
                    ShowTargetHud(radarUI ? radarUI.hudHojIcon : null, direction, true);
                    break;
            }
        }

        private void ShowTargetHud(Transform marker, Vector3 direction, bool hoj)
        {
            if (hudReading.Row == null) { ClearTargetHud(); return; }
            hudSource.text = hudReading.Row;
            if (!hudSource.gameObject.activeSelf) hudSource.gameObject.SetActive(true);

            bool show = marker && hudMask && ScopeLogic.IsTargetOffHudBoresight(direction,
                hudRadarLock.transform.forward, hudMask.isMasked, hudRadarLock.maxMaskedAngle);
            if (show)
            {
                // Parenting lets the native marker own collimation, blinking and
                // visibility regardless of the two components' LateUpdate order.
                var rt = hudTag.rectTransform;
                if (rt.parent != marker)
                {
                    rt.SetParent(marker, false);
                    float scale = 1f / marker.localScale.x;
                    rt.localScale = Vector3.one * scale;
                    rt.anchoredPosition = new Vector2(0f, (hoj ? HudColumn.HojTagY : HudColumn.TagY) * scale);
                }
                hudTag.text = hudReading.Tag;
            }
            if (hudTag.gameObject.activeSelf != show) hudTag.gameObject.SetActive(show);
            ReplaceHojLabel(hoj && show);
        }

        private void ReplaceHojLabel(bool replace)
        {
            if (!nativeHojLabel || replacedHojLabel == replace) return;
            if (replace && !nativeHojLabel.enabled) return;
            nativeHojLabel.enabled = !replace;
            replacedHojLabel = replace;
        }

        private void ClearTargetHud()
        {
            hudReading.Clear();
            if (hudSource && hudSource.gameObject.activeSelf) hudSource.gameObject.SetActive(false);
            if (hudTag && hudTag.gameObject.activeSelf) hudTag.gameObject.SetActive(false);
            ReplaceHojLabel(false);
            HideSelectionMarker();
        }

        private void OnDisable() => ClearTargetHud();

        private void ReleaseTargetHud()
        {
            ClearTargetHud();
            if (hudTag) Destroy(hudTag.gameObject);
            if (hudSource) Destroy(hudSource.gameObject);
        }
    }
}
