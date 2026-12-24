using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace F16RealismMod
{
    internal static class F16VehicleUtil
    {
        public const string F16VehicleName = "F-16";

        public static bool IsF16GameObject(GameObject go)
        {
            if (go == null) return false;

            ExternalVehicleInfo ext = go.GetComponent<ExternalVehicleInfo>();
            if (ext != null && !string.IsNullOrEmpty(ext.vehicleName))
            {
                return string.Equals(ext.vehicleName, F16VehicleName, StringComparison.OrdinalIgnoreCase);
            }

            string nm = go.name ?? string.Empty;
            return nm.StartsWith("F-16", StringComparison.OrdinalIgnoreCase) ||
                   nm.StartsWith("Viper", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsF16Root(Transform tf)
        {
            return tf != null && tf.root != null && IsF16GameObject(tf.root.gameObject);
        }

        public static Transform FindActiveLocalTransform(GameObject f16Root)
        {
            if (f16Root == null) return null;
            Transform localTf = f16Root.transform.Find("Local");
            if (localTf == null || !localTf.gameObject.activeInHierarchy)
                return null;
            return localTf;
        }

        public static string StripClone(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            int idx = name.IndexOf("(Clone)", StringComparison.Ordinal);
            return (idx >= 0) ? name.Substring(0, idx).Trim() : name.Trim();
        }

        public static MFDManager FindPrimaryMfdManager(Transform localTf)
        {
            if (localTf == null) return null;
            MFDManager[] managers = localTf.GetComponentsInChildren<MFDManager>(true);
            MFDManager fallback = null;
            int bestCount = -1;
            for (int i = 0; i < managers.Length; i++)
            {
                MFDManager mgr = managers[i];
                if (mgr == null || mgr.mfds == null || mgr.mfds.Count == 0) continue;

                // Never call mgr.GetPage(name) here: VTOL VR's MFDManager.GetPage throws
                // KeyNotFoundException on secondary managers (e.g. MiniMFDLeft/MMFDManager).
                MFDPage[] pages = mgr.GetComponentsInChildren<MFDPage>(true);
                for (int p = 0; p < pages.Length; p++)
                {
                    if (pages[p] == null) continue;
                    string pn = pages[p].pageName;
                    if (string.Equals(pn, "radar", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(pn, "options", StringComparison.OrdinalIgnoreCase))
                    {
                        return mgr;
                    }
                }

                if (pages.Length > bestCount)
                {
                    bestCount = pages.Length;
                    fallback = mgr;
                }
            }
            return fallback;
        }

        /// <summary>
        /// Creates a runtime MFDPage with all Unity-serialized collections and UnityEvents
        /// initialized (AddComponent&lt;MFDPage&gt;() leaves textFields and events null).
        /// </summary>
        public static MFDPage CreateRuntimeMfdPage(GameObject go, string pageName, bool canSOI)
        {
            MFDPage page = go.AddComponent<MFDPage>();
            page.pageName = pageName;
            page.canSOI = canSOI;
            page.buttons = new MFDPage.MFDButtonInfo[0];
            page.textFields = new List<UnityEngine.UI.Text>();
            page.OnActivatePage = new UnityEvent();
            page.OnDeactivatePage = new UnityEvent();
            page.OnInputAxis = new Vector3Event();
            page.OnInputAxisReleased = new UnityEvent();
            page.OnInputButton = new UnityEvent();
            page.OnInputButtonDown = new UnityEvent();
            page.OnInputButtonUp = new UnityEvent();
            return page;
        }

        public static Font FindCockpitFont(Transform localTf)
        {
            if (localTf == null) return null;
            UnityEngine.UI.Text[] texts = localTf.GetComponentsInChildren<UnityEngine.UI.Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                if (texts[i] != null && texts[i].font != null)
                    return texts[i].font;
            }
            return Resources.GetBuiltinResource<Font>("Arial.ttf");
        }
    }

    internal static class ViperHudColumn
    {
        // The stock ammo line is centred at y=181; the speed box reaches y=98.
        // Match the weapon label's right edge, not the middle of its 144-unit rect.
        internal const float RightEdge = -259f;
        internal const float EwY = 148f;
        internal const float TargetY = 119f;
        internal const int FontSize = 22;
        internal const float RowHeight = 26f;
        internal const float Width = 216f;

        internal static Text Create(Transform hud, string name, float y)
        {
            var vector = hud.Find("VelocityVector")?.GetComponent<Image>();
            var source = hud.Find("CollisionWarning/Text")?.GetComponent<Text>() ?? hud.GetComponentInChildren<Text>(true);
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            go.layer = hud.gameObject.layer;
            go.SetActive(false);
            var label = go.GetComponent<Text>();
            var rt = label.rectTransform;
            rt.SetParent(hud, false);
            rt.pivot = new Vector2(1f, 0.5f);
            rt.anchoredPosition = new Vector2(RightEdge, y);
            rt.sizeDelta = new Vector2(Width, RowHeight);
            label.font = source != null ? source.font : F16VehicleUtil.FindCockpitFont(hud);
            label.material = vector != null ? vector.material : source?.material;
            label.color = vector != null ? vector.color : new Color(0.15f, 1f, 0.25f, 0.95f);
            label.fontSize = FontSize;
            label.alignment = TextAnchor.MiddleRight;
            label.supportRichText = false;
            label.horizontalOverflow = HorizontalWrapMode.Overflow;
            label.verticalOverflow = VerticalWrapMode.Overflow;
            label.raycastTarget = false;
            return label;
        }
    }

    /// <summary>
    /// Reversible MFD bezel button binding that cleanly restores any displaced entry and
    /// updates live MFD button labels when the target page is currently open.
    /// </summary>
    internal sealed class F16PageButton
    {
        private readonly MFDPage page;
        private readonly MFDPage.MFDButtonInfo previous;
        private bool restored;

        internal readonly MFDPage.MFDButtonInfo Button;

        internal static bool IsOccupied(MFDPage page, MFD.MFDButtons slot)
        {
            if (page == null || page.buttons == null) return false;
            for (int i = 0; i < page.buttons.Length; i++)
            {
                if (page.buttons[i] != null && page.buttons[i].button == slot)
                    return true;
            }
            return false;
        }

        internal F16PageButton(MFDPage page, MFDPage.MFDButtonInfo button)
        {
            this.page = page;
            Button = button;
            if (page == null || button == null)
            {
                restored = true;
                return;
            }

            MFDPage.MFDButtonInfo[] existing = page.buttons ?? new MFDPage.MFDButtonInfo[0];
            int idx = -1;
            for (int i = 0; i < existing.Length; i++)
            {
                if (existing[i] != null && existing[i].button == button.button)
                {
                    idx = i;
                    break;
                }
            }

            if (idx >= 0)
            {
                previous = existing[idx];
                existing[idx] = button;
            }
            else
            {
                var expanded = new MFDPage.MFDButtonInfo[existing.Length + 1];
                Array.Copy(existing, expanded, existing.Length);
                expanded[existing.Length] = button;
                page.buttons = expanded;
            }

            Refresh();
        }

        internal void Refresh()
        {
            if (restored || page == null || Button == null) return;
            if (page.isOpen && page.mfd != null && page.mfd.activePage == page)
            {
                page.SetPageButton(Button);
            }
        }

        internal void Restore()
        {
            if (restored) return;
            restored = true;
            if (page == null || Button == null) return;

            MFDPage.MFDButtonInfo[] buttons = page.buttons;
            int idx = buttons != null ? Array.IndexOf(buttons, Button) : -1;
            if (idx < 0) return;

            if (previous != null)
            {
                buttons[idx] = previous;
            }
            else
            {
                var shrunk = new MFDPage.MFDButtonInfo[buttons.Length - 1];
                Array.Copy(buttons, shrunk, idx);
                Array.Copy(buttons, idx + 1, shrunk, idx, shrunk.Length - idx);
                page.buttons = shrunk;
            }

            if (page.isOpen && page.mfd != null && page.mfd.activePage == page)
            {
                if (previous != null)
                    page.SetPageButton(previous);
                else
                    page.mfd.SetButton(Button.button, string.Empty, string.Empty, null, null, null);
            }
        }
    }

    /// <summary>
    /// Registers a runtime-constructed MFDPage into an MFDManager and installs launch buttons
    /// onto every MFD's homePage (MFD1, MFD2, Tall_MFD), restoring everything cleanly on unload.
    /// </summary>
    internal sealed class F16RegisteredMfdPage
    {
        private static readonly FieldInfo PagesDicField =
            AccessTools.Field(typeof(MFDManager), "pagesDic");
        private static readonly FieldInfo SortedIndexField =
            AccessTools.Field(typeof(MFDPage), "<sortedIndex>k__BackingField");
        private static readonly FieldInfo MfdHomePageField =
            AccessTools.Field(typeof(MFD), "homePage");

        private static MFDPage GetHomePage(MFD mfd)
        {
            return mfd != null && MfdHomePageField != null
                ? MfdHomePageField.GetValue(mfd) as MFDPage
                : null;
        }

        private readonly MFDManager manager;
        private readonly MFDPage page;
        private readonly string pageName;
        private readonly F16MfdBezel bezel = new F16MfdBezel();
        private readonly List<F16PageButton> homeButtons = new List<F16PageButton>();
        private readonly List<Action> unbindListeners = new List<Action>();
        private bool restored;

        internal MFDPage Page => page;

        private void FitBezel() => bezel.Apply(page.mfd);

        // A subpage needs registration and a stable page index, but no HOME shortcut.
        internal F16RegisteredMfdPage(MFDManager manager, MFDPage page)
        {
            this.manager = manager;
            this.page = page;
            pageName = page != null ? page.pageName : string.Empty;
            if (manager == null || page == null || string.IsNullOrEmpty(pageName))
            {
                restored = true;
                return;
            }

            manager.EnsureReady();
            page.manager = manager;
            page.OnActivatePage.AddListener(FitBezel);
            page.OnDeactivatePage.AddListener(bezel.Restore);

            if (manager.mfdPages != null && !manager.mfdPages.Contains(page))
            {
                int idx = manager.mfdPages.Count;
                manager.mfdPages.Add(page);
                if (SortedIndexField != null)
                    SortedIndexField.SetValue(page, idx);
            }

            var dic = PagesDicField != null ? PagesDicField.GetValue(manager) as Dictionary<string, MFDPage> : null;
            if (dic != null)
            {
                dic[pageName] = page;
            }
        }

        internal F16RegisteredMfdPage(
            MFDManager manager,
            MFDPage page,
            MFD.MFDButtons homeSlot,
            string homeLabel,
            string homeTooltip,
            string replaceHomeLabel = null) : this(manager, page)
        {
            if (restored) return;
            if (manager.mfds != null)
            {
                for (int i = 0; i < manager.mfds.Count; i++)
                {
                    MFD mfd = manager.mfds[i];
                    MFDPage home = GetHomePage(mfd);
                    if (mfd == null || home == null) continue;
                    if (F16PageButton.IsOccupied(home, homeSlot) &&
                        (replaceHomeLabel == null || !Array.Exists(home.buttons, b => b != null &&
                            b.button == homeSlot && string.Equals(b.label, replaceHomeLabel, StringComparison.OrdinalIgnoreCase))))
                        continue;

                    MFD capturedMfd = mfd;
                    string capturedPageName = pageName;
                    var btnInfo = new MFDPage.MFDButtonInfo
                    {
                        button = homeSlot,
                        label = homeLabel,
                        toolTip = homeTooltip,
                        OnPress = new UnityEvent(),
                        OnHold = new UnityEvent(),
                        OnRelease = new UnityEvent()
                    };
                    UnityAction listener = () =>
                    {
                        if (capturedMfd != null)
                            capturedMfd.OpenPage(capturedPageName);
                    };
                    btnInfo.OnPress.AddListener(listener);
                    unbindListeners.Add(() => btnInfo.OnPress.RemoveListener(listener));
                    homeButtons.Add(new F16PageButton(home, btnInfo));
                }
            }
        }

        internal void Restore()
        {
            if (restored) return;
            restored = true;

            if (page != null)
            {
                page.OnActivatePage.RemoveListener(FitBezel);
                page.OnDeactivatePage.RemoveListener(bezel.Restore);
            }
            bezel.Restore();

            if (manager != null && manager.mfds != null && page != null)
            {
                for (int i = 0; i < manager.mfds.Count; i++)
                {
                    MFD mfd = manager.mfds[i];
                    if (mfd != null && mfd.activePage == page && GetHomePage(mfd) != null)
                    {
                        try { mfd.GoHome(); } catch { }
                    }
                }
            }

            for (int i = 0; i < unbindListeners.Count; i++)
            {
                try { unbindListeners[i](); } catch { }
            }
            unbindListeners.Clear();

            for (int i = 0; i < homeButtons.Count; i++)
            {
                try { homeButtons[i].Restore(); } catch { }
            }
            homeButtons.Clear();

            if (manager != null && page != null)
            {
                var dic = PagesDicField != null ? PagesDicField.GetValue(manager) as Dictionary<string, MFDPage> : null;
                MFDPage existing;
                if (dic != null && dic.TryGetValue(pageName, out existing) && ReferenceEquals(existing, page))
                {
                    dic.Remove(pageName);
                }
                if (manager.mfdPages != null)
                {
                    manager.mfdPages.Remove(page);
                }
            }

            if (page != null && page.gameObject != null)
            {
                page.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(page.gameObject);
            }
        }
    }
}
