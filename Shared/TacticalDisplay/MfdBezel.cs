using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;

namespace TacticalDisplay
{
    // Bezel labels belong to the physical display, not the page. Each registered page
    // borrows its host's labels until Release, including when EW opens the POD subpage.
    internal sealed class MfdBezel
    {
        private const float CompactOsbFontScale = 0.67f;
        private const float CompactOsbBgHeightScale = 0.72f;

        private static readonly FieldInfo FiMfdButtonComps =
            typeof(MFD).GetField("buttonComps", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly Type MfdButtonCompType =
            typeof(MFD).GetNestedType("MFDButtonComp", BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo FiCompText =
            MfdButtonCompType != null ? MfdButtonCompType.GetField("text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;
        private static readonly FieldInfo FiCompSizeFitter =
            MfdButtonCompType != null ? MfdButtonCompType.GetField("sizeFitter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;
        private static readonly FieldInfo FiCompBgImage =
            MfdButtonCompType != null ? MfdButtonCompType.GetField("bgImage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;

        private struct SavedOsbVisual
        {
            internal Text Label;
            internal ContentSizeFitter SizeFitter;
            internal Image BgImage;
            internal int OrigFontSize;
            internal float OrigBgHeight;
            internal bool Repositioned;
            internal TextAnchor OrigAlignment;
            internal Vector3 OrigLabelLocalPos;
            internal Vector3 OrigBgLocalPos;
            internal GameObject StemObj;
            internal bool OrigStemActive;
        }

        private MFD host;
        private readonly List<SavedOsbVisual> saved = new List<SavedOsbVisual>(20);

        // Three Raptor screens place B1/B5 nearly 40 units off center, level
        // with L5/R5. Leave a full side-label gutter even on those displays.
        internal static float CornerX(float x) => Mathf.Clamp(x, -33.5f, 33.5f);

        internal void Apply(MFD hostMfd, Transform page)
        {
            if (hostMfd == null || FiMfdButtonComps == null || FiCompText == null) return;
            if (host == hostMfd && saved.Count > 0) return;

            Restore();

            var comps = FiMfdButtonComps.GetValue(hostMfd) as IDictionary;
            if (comps == null) return;

            // Sample baseline bottom-row transform and TextAnchor from B1 (or B3).
            // In f16.cal, B1/B3/B5 use TextAnchor.LowerCenter(7) while B2/B4 use TextAnchor.UpperCenter(1)
            // inside a 41.6px box (~7.8 MFD units tall) AND live under plain Transform button parents.
            // Matching BOTH localPosition.y (projected from B1 world pos) AND TextAnchor.LowerCenter eliminates
            // the full-line vertical stagger on Tall_MFD, MFD1, and MFD2.
            Text bRefLbl = null;
            object bRefComp = comps.Contains(MFD.MFDButtons.B1) ? comps[MFD.MFDButtons.B1] :
                              (comps.Contains(MFD.MFDButtons.B3) ? comps[MFD.MFDButtons.B3] : null);
            if (bRefComp != null)
                bRefLbl = FiCompText.GetValue(bRefComp) as Text;

            bool hasBottomRef = bRefLbl != null;
            TextAnchor bottomRowAlign = hasBottomRef ? bRefLbl.alignment : TextAnchor.LowerCenter;

            host = hostMfd;
            foreach (DictionaryEntry entry in comps)
            {
                object comp = entry.Value;
                if (comp == null) continue;

                Text lbl = FiCompText.GetValue(comp) as Text;
                if (lbl == null) continue;

                ContentSizeFitter fitter = FiCompSizeFitter != null ? FiCompSizeFitter.GetValue(comp) as ContentSizeFitter : null;
                Image bg = FiCompBgImage != null ? FiCompBgImage.GetValue(comp) as Image : null;

                int origFont = lbl.fontSize;
                TextAnchor origAlign = lbl.alignment;
                float origBgH = (bg != null && bg.rectTransform != null) ? bg.rectTransform.rect.height : 0f;
                Vector3 origLblPos = lbl.transform.localPosition;
                Vector3 origBgPos = bg != null ? bg.transform.localPosition : Vector3.zero;

                bool flattenBottom = hasBottomRef && entry.Key is MFD.MFDButtons &&
                    ((MFD.MFDButtons)entry.Key == MFD.MFDButtons.B2 || (MFD.MFDButtons)entry.Key == MFD.MFDButtons.B4);
                bool corner = entry.Key is MFD.MFDButtons slot &&
                    (slot == MFD.MFDButtons.B1 || slot == MFD.MFDButtons.B5);
                GameObject stemObj = null;
                bool origStemActive = false;
                if (flattenBottom)
                {
                    Transform stemTf = lbl.transform.Find("Image");
                    if (stemTf == null)
                    {
                        for (int c = 0; c < lbl.transform.childCount; c++)
                        {
                            Transform ch = lbl.transform.GetChild(c);
                            if (ch.GetComponent<Image>() != null)
                            {
                                stemTf = ch;
                                break;
                            }
                        }
                    }
                    if (stemTf != null)
                    {
                        stemObj = stemTf.gameObject;
                        origStemActive = stemObj.activeSelf;
                    }
                }

                saved.Add(new SavedOsbVisual
                {
                    Label = lbl,
                    SizeFitter = fitter,
                    BgImage = bg,
                    OrigFontSize = origFont,
                    OrigBgHeight = origBgH,
                    Repositioned = flattenBottom || corner,
                    OrigAlignment = origAlign,
                    OrigLabelLocalPos = origLblPos,
                    OrigBgLocalPos = origBgPos,
                    StemObj = stemObj,
                    OrigStemActive = origStemActive
                });

                lbl.fontSize = Mathf.Max(14, Mathf.RoundToInt(origFont * CompactOsbFontScale));
                if (flattenBottom)
                    lbl.alignment = bottomRowAlign;

                if (fitter != null) fitter.SetLayoutHorizontal();
                if (bg != null && bg.rectTransform != null)
                {
                    bg.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, lbl.rectTransform.rect.width);
                    if (origBgH > 0.1f)
                        bg.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, origBgH * CompactOsbBgHeightScale);
                }

                if (flattenBottom)
                {
                    Transform parentTf = lbl.transform.parent;
                    float targetY = parentTf != null
                        ? parentTf.InverseTransformPoint(bRefLbl.transform.position).y
                        : bRefLbl.transform.localPosition.y;
                    lbl.transform.localPosition = new Vector3(origLblPos.x, targetY, origLblPos.z);
                    if (bg != null)
                        bg.transform.localPosition = new Vector3(origBgPos.x, targetY, origBgPos.z);
                    if (stemObj != null)
                        stemObj.SetActive(false);
                }
                else if (corner)
                {
                    Vector3 p = page.InverseTransformPoint(lbl.transform.position);
                    float x = CornerX(p.x);
                    if (x == p.x) continue;
                    p.x = x;
                    Vector3 position = page.TransformPoint(p);
                    lbl.transform.position = position;
                    if (bg != null) bg.transform.position = position;
                }
            }
        }

        internal void Restore()
        {
            if (saved.Count == 0)
            {
                host = null;
                return;
            }

            for (int i = 0; i < saved.Count; i++)
            {
                SavedOsbVisual prior = saved[i];
                if (prior.Label != null)
                {
                    prior.Label.fontSize = prior.OrigFontSize;
                    if (prior.Repositioned)
                        prior.Label.alignment = prior.OrigAlignment;
                    if (prior.SizeFitter != null) prior.SizeFitter.SetLayoutHorizontal();
                    if (prior.BgImage != null && prior.BgImage.rectTransform != null)
                    {
                        prior.BgImage.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, prior.Label.rectTransform.rect.width);
                        if (prior.OrigBgHeight > 0.1f)
                            prior.BgImage.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, prior.OrigBgHeight);
                    }
                    if (prior.Repositioned)
                    {
                        prior.Label.transform.localPosition = prior.OrigLabelLocalPos;
                        if (prior.BgImage != null)
                            prior.BgImage.transform.localPosition = prior.OrigBgLocalPos;
                        if (prior.StemObj != null)
                            prior.StemObj.SetActive(prior.OrigStemActive);
                    }
                }
            }

            saved.Clear();
            host = null;
        }
    }
}
