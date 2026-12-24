using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

#if RAPTOR
using PageButton = F22RealismMod.F22PageButton;
#else
using PageButton = F16RealismMod.F16PageButton;
#endif

namespace TacticalDisplay
{
    internal static class MfdUi
    {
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

    /// <summary>
    /// Registers a runtime page and reversible HOME bindings on the main MFDs.
    /// </summary>
    internal sealed class MfdRegistration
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
        private readonly MfdBezel bezel = new MfdBezel();
        private readonly List<PageButton> homeButtons = new List<PageButton>();
        private readonly List<Action> unbindListeners = new List<Action>();
        private bool restored;

        internal MFDPage Page => page;

        private void FitBezel() => bezel.Apply(page.mfd, page.transform);

        // A subpage needs registration and a stable page index, but no HOME shortcut.
        internal MfdRegistration(MFDManager manager, MFDPage page)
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

        internal MfdRegistration(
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
                    if (PageButton.IsOccupied(home, homeSlot) &&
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
                    var binding = new PageButton(home, btnInfo);
                    homeButtons.Add(binding);
                    binding.Refresh();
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
