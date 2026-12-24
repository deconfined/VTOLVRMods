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
#if !RAPTOR
        internal const float RightEdge = -259f;
        internal const float EwY = 148f;
        internal const int FontSize = 22;
        internal const float RowHeight = 26f;
        internal const float Width = 216f;

        internal static Text CreateEw(Transform hud)
        {
            var label = Create(hud, "ViperShieldHudIndicator", Width, RowHeight, FontSize);
            label.rectTransform.pivot = new Vector2(1f, .5f);
            label.rectTransform.anchoredPosition = new Vector2(RightEdge, EwY);
            label.alignment = TextAnchor.MiddleRight;
            return label;
        }
#endif
        internal const int TagSize = 20;
        internal const float TagWidth = 144f;
        internal const float TagHeight = 52f;

        internal static Text CreateTag(Transform hud) => Create(hud, "TargetSourceTag", TagWidth, TagHeight, TagSize);

        // The HOJ ring and the number on the right of a radar diamond both
        // extend about 52 HUD units from the center. Other marks fit within 32.
        internal static float TagOffset(HudDesignation kind, bool right)
        {
            float gap = kind == HudDesignation.Hoj || (kind == HudDesignation.Radar && right) ? 64f : 42f;
            return right ? gap : -gap;
        }

        private static Text Create(Transform hud, string name, float width, float height, int fontSize)
        {
            var source = hud.Find("WeaponInfo/AmmoCount")?.GetComponent<Text>() ?? hud.GetComponentInChildren<Text>(true);
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            go.layer = hud.gameObject.layer;
            go.SetActive(false);
            var label = go.GetComponent<Text>();
            var rt = label.rectTransform;
            rt.SetParent(hud, false);
            rt.sizeDelta = new Vector2(width, height);
            label.font = source ? source.font : MfdUi.FindCockpitFont(hud);
            label.material = source?.material;
            label.color = source ? source.color : Color.green;
            label.fontSize = fontSize;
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
        private Text hudTag, nativeHojLabel;
        private bool replacedHojLabel;
        private bool tagOnRight = true;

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
            hudTag = HudColumn.CreateTag(hud);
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
            if (!hudTag) return;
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
                    break;
                case HudDesignation.Hoj:
                    var direction = antenna.hojDirection;
                    hudReading.SetHoj(ReceiverReady, antenna.avgHojSignal, direction);
                    marker = radarUI ? radarUI.hudHojIcon : null;
                    break;
            }
            ShowTargetHud(marker, kind);
        }

        private void ShowTargetHud(Transform marker, HudDesignation kind)
        {
            if (!marker || hudReading.Tag == null) { ClearTargetHud(); return; }

            // Use the displayed marker (which may be clamped), not aircraft
            // boresight or world bearing. The pilot can turn or roll their head.
            Quaternion view = VRHead.rotation;
            bool right = ScopeLogic.LabelOnRight(marker.position - VRHead.position, view * Vector3.right, tagOnRight);
            var rt = hudTag.rectTransform;
            if (rt.parent != marker || tagOnRight != right)
            {
                rt.SetParent(marker, false);
                rt.localScale = Vector3.one / marker.localScale.x;
                rt.pivot = new Vector2(right ? 0f : 1f, .5f);
                hudTag.alignment = right ? TextAnchor.MiddleLeft : TextAnchor.MiddleRight;
                tagOnRight = right;
            }

            // Only the text moves. Keep its near edge beside the symbol, level
            // in the pilot's view, and inherit the native marker's visibility.
            Vector3 up = marker.InverseTransformDirection(view * Vector3.up);
            Quaternion roll = Quaternion.LookRotation(Vector3.forward, up);
            rt.localRotation = roll;
            rt.anchoredPosition = roll * Vector3.right * (HudColumn.TagOffset(kind, right) * rt.localScale.x);
            hudTag.text = hudReading.Tag;
            if (!hudTag.gameObject.activeSelf) hudTag.gameObject.SetActive(true);
            ReplaceHojLabel(kind == HudDesignation.Hoj);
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
            if (hudTag && hudTag.gameObject.activeSelf) hudTag.gameObject.SetActive(false);
            ReplaceHojLabel(false);
            HideSelectionMarker();
        }

        private void OnDisable() => ClearTargetHud();

        private void ReleaseTargetHud()
        {
            ClearTargetHud();
            if (hudTag) Destroy(hudTag.gameObject);
        }
    }
}
