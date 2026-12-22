using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace F16RealismMod
{
    /// <summary>
    /// Pure formatting and station-mapping logic for the F-16C/D Block 70/72 6x8" Center Pedestal
    /// Display (CPD) lower Mini-SMS (Stores Management System) strip.
    /// Testable offline without live Unity scene objects.
    /// </summary>
    internal static class ViperCpdSmsLogic
    {
        // Wing pylon hardpoint indices in left-to-right planform order (HP 1..4 left, HP 8..11 right).
        internal static readonly int[] WingHardpointOrder = { 1, 2, 3, 4, 8, 9, 10, 11 };

        // Symmetric DisplayObject-local X coordinates for the 8 wing stations:
        // HP 1 & HP 11 sit outboard beside the wingtip launcher rails (±39.2, rail tips at ±33.5);
        // HP 2,3,4 & HP 8,9,10 hang beneath the wing spar from the 6 underwing pylons (±28.2, ±19.0, ±9.8).
        internal static readonly float[] WingStationX = { -39.2f, -28.2f, -19.0f, -9.8f, 9.8f, 19.0f, 28.2f, 39.2f };

        // Safe horizontal inset for the bottom status row so GUN rounds and CFT CAT III
        // clear the Tall_MFD's curved lower-left / lower-right bezel corners.
        internal const float BottomCornerSafeX = 38.5f;

        internal static bool IsWingtipStation(int hardpointIdx)
        {
            return hardpointIdx == 1 || hardpointIdx == 11;
        }

        /// <summary>
        /// Formats Master Arm + weapon readiness badge inside the central CPD fuselage ring.
        /// </summary>
        internal static string FormatArmBadge(bool isMasterArmed, bool launchAuthorized)
        {
            if (!isMasterArmed) return "SAFE";
            return launchAuthorized ? "RDY" : "ARM";
        }

        /// <summary>
        /// Strips a trailing rack quantity indicator (e.g. "x4", "x2", "(x3)", "×4") from a store name
        /// so numeric model suffixes ending in 9 + "xN" (such as "viper_gbu39x4" or "agm89x2") never
        /// produce false "9X" matches. Leaves genuine model suffixes like "AIM-9X" intact.
        /// </summary>
        internal static string StripQuantitySuffix(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim().ToUpperInvariant();
            if (s.EndsWith("(CLONE)")) s = s.Substring(0, s.Length - 7).TrimEnd();

            int end = s.Length;
            while (end > 0)
            {
                int i = end;
                bool wrapped = false;
                if (i > 0 && s[i - 1] == ')')
                {
                    wrapped = true;
                    i--;
                    while (i > 0 && s[i - 1] == ' ') i--;
                }

                int digitsEnd = i;
                while (i > 0 && char.IsDigit(s[i - 1])) i--;
                if (i == digitsEnd) break;

                if (i > 0 && (s[i - 1] == 'X' || s[i - 1] == '×'))
                {
                    i--;
                    while (i > 0 && (s[i - 1] == ' ' || s[i - 1] == '_' || s[i - 1] == '-')) i--;
                    if (wrapped)
                    {
                        if (i > 0 && s[i - 1] == '(')
                        {
                            i--;
                            while (i > 0 && (s[i - 1] == ' ' || s[i - 1] == '_' || s[i - 1] == '-')) i--;
                        }
                        else break;
                    }
                    end = i;
                    continue;
                }
                break;
            }

            return s.Substring(0, end).TrimEnd();
        }

        /// <summary>
        /// Abbreviates an F-16 equip short/full name into a crisp 2-4 character SMS pylon code.
        /// </summary>
        internal static string AbbreviateStoreName(string shortName, string fullName, string resourceName)
        {
            string combined = StripQuantitySuffix(shortName) + " " + StripQuantitySuffix(fullName) + " " + StripQuantitySuffix(resourceName);

            if (string.IsNullOrWhiteSpace(combined)) return "---";

            // 1. Pods & external tanks first so pod names like "HARM Targeting System" (HTS)
            //    never collide with missile keywords ("HARM").
            if (combined.Contains("HTS")) return "HTS";
            if (combined.Contains("LEGION") || combined.Contains("IRST")) return "IRST";
            if (combined.Contains("SNIPER") || combined.Contains("LITENING") || combined.Contains("TGP")) return "TGP";
            if (combined.Contains("ALQ") || combined.Contains("JAM") || combined.Contains("ECM")) return "ECM";
            if (combined.Contains("CFT") || combined.Contains("450")) return "CFT";
            if (combined.Contains("370")) return "370G";
            if (combined.Contains("300")) return "300G";
            if (combined.Contains("TANK") || combined.Contains("FUEL") || combined.Contains("DROP")) return "TANK";
            if (combined.Contains("M61") || combined.Contains("VULCAN") || combined.Contains("GUN")) return "GUN";

            // 2. Precision bombs & rockets before short missile substrings so "viper_gbu39x4"
            //    ("39X4") never matches "9X" (AIM-9X).
            if (combined.Contains("GBU-54") || combined.Contains("GBU54") || combined.Contains("LJDAM")) return "54L";
            if (combined.Contains("GBU-53") || combined.Contains("GBU53") || combined.Contains("SDB II") || combined.Contains("SDB2") || combined.Contains("STORMBREAKER")) return "53B";
            if (combined.Contains("GBU-39") || combined.Contains("GBU39") || combined.Contains("SDB")) return "G39";
            if (combined.Contains("GBU-38") || combined.Contains("GBU38")) return "G38";
            if (combined.Contains("GBU-31") || combined.Contains("GBU31")) return "G31";
            if (combined.Contains("GBU-12") || combined.Contains("GBU12")) return "G12";
            if (combined.Contains("CBU-97") || combined.Contains("CBU97") || combined.Contains("CBU")) return "C97";
            if (combined.Contains("MK-82") || combined.Contains("MK82")) return "82";
            if (combined.Contains("MK-83") || combined.Contains("MK83")) return "83";
            if (combined.Contains("APKWS") || combined.Contains("HYDRA") || combined.Contains("ROCKET")) return "RKT";

            // 3. SEAD / Air-to-Surface missiles
            if (combined.Contains("88E") || combined.Contains("AARGM")) return "88E";
            if (combined.Contains("AGM-88") || combined.Contains("AGM88") || combined.Contains("HARM")) return "88C";
            if (combined.Contains("AGM-89") || combined.Contains("AGM89")) return "89";
            if (combined.Contains("AGM-158") || combined.Contains("AGM158") || combined.Contains("JASSM")) return "158";
            if (combined.Contains("AGM-154") || combined.Contains("AGM154") || combined.Contains("JSOW")) return "154";
            if (combined.Contains("AGM-65") || combined.Contains("AGM65") || combined.Contains("MAVERICK")) return "65";
            if (combined.Contains("AGM-145") || combined.Contains("AGM145")) return "145";
            if (combined.Contains("AGM-161") || combined.Contains("AGM161")) return "161";

            // 4. Air-to-Air missiles
            if (combined.Contains("120D")) return "120D";
            if (combined.Contains("120C") || combined.Contains("AMRAAM") || combined.Contains("AIM-120") || combined.Contains("AIM120")) return "120C";
            if (combined.Contains("AIM-7") || combined.Contains("AIM7") || combined.Contains("SPARROW")) return "7M";
            if (combined.Contains("IRIS") || combined.Contains("AIRS-T")) return "IR-T";
            if (combined.Contains("AIM-9X") || combined.Contains("AIM9X") || combined.Contains("9X")) return "9X";
            if (combined.Contains("AIM-9") || combined.Contains("AIM9") || combined.Contains("SIDEWINDER")) return "9M";

            // Fallback: compact first 4 alphanumeric chars of shortName
            string src = !string.IsNullOrWhiteSpace(shortName) ? shortName : fullName;
            if (string.IsNullOrWhiteSpace(src)) return "WPN";
            char[] buf = new char[4];
            int len = 0;
            for (int i = 0; i < src.Length && len < 4; i++)
            {
                char ch = char.ToUpperInvariant(src[i]);
                if (char.IsLetterOrDigit(ch)) buf[len++] = ch;
            }
            return len > 0 ? new string(buf, 0, len) : "WPN";
        }

        /// <summary>
        /// Formats the center bottom SMS weapon-mode string (e.g. "AIM-120D  4  DL", "AIM-9X  2  HMD").
        /// </summary>
        internal static string FormatActiveWeaponStatus(string weaponLabel, int combinedCount, string modeTag)
        {
            if (string.IsNullOrWhiteSpace(weaponLabel))
                return "NO WPN";

            string lbl = weaponLabel.Trim().ToUpperInvariant();
            if (lbl.Length > 10) lbl = lbl.Substring(0, 10).Trim();

            if (string.IsNullOrWhiteSpace(modeTag))
                return string.Format("{0}  {1}", lbl, Math.Max(0, combinedCount));

            return string.Format("{0}  {1}  {2}", lbl, Math.Max(0, combinedCount), modeTag.Trim().ToUpperInvariant());
        }

        /// <summary>
        /// Formats the right-hand airframe config tag ("CFT CAT I", "CAT III", etc.).
        /// </summary>
        internal static string FormatConfigTag(bool hasCft, float externalStoreMassTonnes)
        {
            string cat = externalStoreMassTonnes >= 2.2f ? "CAT III" : "CAT I";
            return hasCft ? ("CFT " + cat) : cat;
        }
    }

    /// <summary>
    /// Installs an authentic F-16C/D Block 70/72 Mini-SMS (Stores Management System) strip into the
    /// lower 100x31.25 pane of the F-16 6x8" Center Pedestal Display (Tall_MFD).
    /// - Displays live wing/chin/centerline stores, remaining counts, active firing station highlight,
    ///   paired combined-group highlights, Master Arm / RDY fuselage ring, gun rounds, weapon mode,
    ///   CFT status, and DFLCC CAT I/III category.
    /// - Wires the physical lower-left CPD bezel button (MFDC-Button-L7) to toggle the lower strip
    ///   losslessly between Mini-SMS (default) and the stock digital backup ADI/HSI instruments.
    /// </summary>
    internal static class ViperCpdSmsPatch
    {
        private static readonly List<ViperCpdSmsController> ActiveControllers = new List<ViperCpdSmsController>();

        public static void AttachToSpawnedF16(PlayerVehicleSetup setup)
        {
            if (setup == null || setup.gameObject == null || !F16VehicleUtil.IsF16GameObject(setup.gameObject)) return;
            if (F16VehicleUtil.FindActiveLocalTransform(setup.gameObject) == null) return;

            ViperCpdSmsController existing = setup.gameObject.GetComponent<ViperCpdSmsController>();
            if (existing != null)
            {
                existing.InitializeFor(setup.gameObject);
                return;
            }

            ViperCpdSmsController ctrl = setup.gameObject.AddComponent<ViperCpdSmsController>();
            ActiveControllers.Add(ctrl);
            ctrl.InitializeFor(setup.gameObject);
        }

        public static void Cleanup()
        {
            for (int i = ActiveControllers.Count - 1; i >= 0; i--)
            {
                ViperCpdSmsController ctrl = ActiveControllers[i];
                if (ctrl != null)
                {
                    try { ctrl.Shutdown(); } catch { }
                    try { UnityEngine.Object.Destroy(ctrl); } catch { }
                }
            }
            ActiveControllers.Clear();
        }

        internal static void Unregister(ViperCpdSmsController ctrl)
        {
            ActiveControllers.Remove(ctrl);
        }
    }

    internal sealed class ViperCpdSmsController : MonoBehaviour
    {
        private const float RefreshIntervalSeconds = 0.20f;

        // Palette matching Lockheed Martin Block 70/72 CPD Mini-SMS green/cyan/amber symbology
        private static readonly Color BgBlack = new Color(0.01f, 0.02f, 0.015f, 1.0f);
        private static readonly Color DividerColor = new Color(0.16f, 0.56f, 0.36f, 0.90f);
        private static readonly Color SparGreen = new Color(0.18f, 0.78f, 0.42f, 0.95f);
        private static readonly Color TextGreen = new Color(0.28f, 0.96f, 0.48f, 1.0f);
        private static readonly Color TextDim = new Color(0.26f, 0.52f, 0.36f, 0.85f);
        private static readonly Color TextActive = new Color(0.95f, 1.00f, 0.92f, 1.0f);
        private static readonly Color TextCyan = new Color(0.24f, 0.92f, 0.98f, 1.0f);
        private static readonly Color TextAmber = new Color(1.00f, 0.76f, 0.14f, 1.0f);
        private static readonly Color TextJett = new Color(1.00f, 0.36f, 0.20f, 1.0f);
        private static readonly Color ActiveBoxFill = new Color(0.12f, 0.46f, 0.24f, 0.52f);
        private static readonly Color GroupBoxFill = new Color(0.08f, 0.28f, 0.16f, 0.36f);
        private static readonly Color SoftkeyColor = new Color(0.82f, 0.86f, 0.26f, 0.95f);

        private sealed class WingStationSlot
        {
            internal int HardpointIdx;
            internal Image BoxBg;
            internal Image TickImg;
            internal Text CodeText;
            internal Text CountText;
        }

        private WeaponManager wm;
        private F16IrstController irstController;
        private Transform tallMfdTf;
        private Transform displayObjTf;
        private GameObject adiCanvasGo;
        private GameObject hsiGo;
        private GameObject mfdHomeTextGo;
        private bool origAdiActive = true;
        private bool origHsiActive = true;
        private bool origMfdHomeTextActive;

        private GameObject smsRootGo;
        private GameObject toggleTagGo;
        private GameObject clonedL7ButtonGo;
        private Text toggleTagText;

        private Image centerRingImg;
        private Text armBadgeText;
        private Text chinLeftText;
        private Text centerLineText;
        private Text chinRightText;
        private Text gunText;
        private Text activeWpnText;
        private Text configText;
        private readonly List<WingStationSlot> wingSlots = new List<WingStationSlot>(8);

        private Texture2D ringTex;
        private Sprite ringSprite;
        private Texture2D boxOutlineTex;
        private Sprite boxOutlineSprite;

        private bool smsModeActive = true;
        private bool initialized;
        private bool shutdown;
        private float nextRefreshTime;
        private Font uiFont;

        private readonly HashSet<int> combinedHpSet = new HashSet<int>();

        public void InitializeFor(GameObject f16Root)
        {
            if (initialized || shutdown || f16Root == null) return;
            StartCoroutine(SetupAfterFrame(f16Root));
        }

        private System.Collections.IEnumerator SetupAfterFrame(GameObject f16Root)
        {
            yield return null;
            if (shutdown || initialized || f16Root == null) yield break;

            Transform localTf = F16VehicleUtil.FindActiveLocalTransform(f16Root);
            if (localTf == null)
            {
                Destroy(this);
                yield break;
            }

            tallMfdTf = FindChildByName(localTf, "Tall_MFD");
            if (tallMfdTf == null)
            {
                Main.LogWarn("CPD Mini-SMS: Tall_MFD not found on F-16.");
                Destroy(this);
                yield break;
            }

            displayObjTf = tallMfdTf.Find("MFDMask/DisplayObject");
            if (displayObjTf == null)
            {
                Main.LogWarn("CPD Mini-SMS: Tall_MFD/MFDMask/DisplayObject not found.");
                Destroy(this);
                yield break;
            }

            wm = f16Root.GetComponent<WeaponManager>();
            irstController = f16Root.GetComponent<F16IrstController>();

            Transform adiTf = displayObjTf.Find("ADICanvas");
            Transform hsiTf = displayObjTf.Find("ILS/HSI Digital");
            Transform homeTxtTf = displayObjTf.Find("MFDHome/Text");
            adiCanvasGo = adiTf != null ? adiTf.gameObject : null;
            hsiGo = hsiTf != null ? hsiTf.gameObject : null;
            mfdHomeTextGo = homeTxtTf != null ? homeTxtTf.gameObject : null;

            if (adiCanvasGo != null) origAdiActive = adiCanvasGo.activeSelf;
            if (hsiGo != null) origHsiActive = hsiGo.activeSelf;
            if (mfdHomeTextGo != null) origMfdHomeTextActive = mfdHomeTextGo.activeSelf;

            uiFont = ResolveMfdFont(localTf);
            BuildSprites();
            BuildMiniSmsUi();
            InstallL7ToggleButton();

            if (wm != null)
            {
                wm.OnWeaponChanged.AddListener(ForceRefresh);
                wm.OnUserCycledWeapon.AddListener(ForceRefresh);
            }

            ApplyLowerMode(true);
            RefreshDisplay();
            initialized = true;
            Main.Log("F-16 Block 70/72 CPD Mini-SMS strip installed on Tall_MFD lower pane (press bezel L7 to toggle SMS/ADI).");
        }

        private void Update()
        {
            if (!initialized || shutdown || !smsModeActive) return;
            if (smsRootGo == null || !smsRootGo.activeInHierarchy) return;
            if (Time.time < nextRefreshTime) return;

            nextRefreshTime = Time.time + RefreshIntervalSeconds;
            RefreshDisplay();
        }

        private void ForceRefresh()
        {
            nextRefreshTime = 0f;
            if (initialized && !shutdown && smsModeActive)
                RefreshDisplay();
        }

        public void ToggleLowerMode()
        {
            if (shutdown || !initialized) return;
            ApplyLowerMode(!smsModeActive);
            if (smsModeActive) RefreshDisplay();
        }

        private void ApplyLowerMode(bool showSms)
        {
            smsModeActive = showSms;
            if (smsRootGo != null) smsRootGo.SetActive(showSms);
            if (adiCanvasGo != null) adiCanvasGo.SetActive(!showSms && origAdiActive);
            if (hsiGo != null) hsiGo.SetActive(!showSms && origHsiActive);
            if (mfdHomeTextGo != null) mfdHomeTextGo.SetActive(!showSms && origMfdHomeTextActive);
            if (toggleTagText != null)
            {
                toggleTagText.text = showSms ? "ADI" : "SMS";
                toggleTagText.color = showSms ? SoftkeyColor : TextCyan;
            }
        }

        private void BuildSprites()
        {
            // Crisp 128x128 circular ring for center Master Arm / RDY badge
            const int sz = 128;
            ringTex = new Texture2D(sz, sz, TextureFormat.RGBA32, false);
            ringTex.filterMode = FilterMode.Bilinear;
            Color[] px = new Color[sz * sz];
            float half = (sz - 1) * 0.5f;
            float rOuter = half - 2.0f;
            float rInner = rOuter - 5.0f;
            for (int y = 0; y < sz; y++)
            {
                for (int x = 0; x < sz; x++)
                {
                    float dx = x - half;
                    float dy = y - half;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    if (dist >= rInner && dist <= rOuter)
                        px[y * sz + x] = Color.white;
                    else if (dist < rInner)
                        px[y * sz + x] = new Color(0.02f, 0.06f, 0.03f, 0.92f);
                    else
                        px[y * sz + x] = Color.clear;
                }
            }
            ringTex.SetPixels(px);
            ringTex.Apply();
            ringSprite = Sprite.Create(ringTex, new Rect(0, 0, sz, sz), new Vector2(0.5f, 0.5f));

            // 64x64 hollow highlight border with subtle translucent fill for active station box
            const int bsz = 64;
            boxOutlineTex = new Texture2D(bsz, bsz, TextureFormat.RGBA32, false);
            boxOutlineTex.filterMode = FilterMode.Point;
            Color[] bpx = new Color[bsz * bsz];
            for (int y = 0; y < bsz; y++)
            {
                for (int x = 0; x < bsz; x++)
                {
                    bool border = x < 3 || x >= bsz - 3 || y < 3 || y >= bsz - 3;
                    bpx[y * bsz + x] = border ? Color.white : new Color(1f, 1f, 1f, 0.22f);
                }
            }
            boxOutlineTex.SetPixels(bpx);
            boxOutlineTex.Apply();
            boxOutlineSprite = Sprite.Create(boxOutlineTex, new Rect(0, 0, bsz, bsz), new Vector2(0.5f, 0.5f));
        }

        private void BuildMiniSmsUi()
        {
            // Root container sits across the entire lower CPD strip (y = -50.0 .. -81.25 in DisplayObject space)
            smsRootGo = new GameObject("Block70MiniSmsRoot", typeof(RectTransform));
            smsRootGo.transform.SetParent(displayObjTf, false);
            RectTransform rootRt = smsRootGo.GetComponent<RectTransform>();
            rootRt.anchorMin = new Vector2(0.5f, 0.5f);
            rootRt.anchorMax = new Vector2(0.5f, 0.5f);
            rootRt.pivot = new Vector2(0.5f, 0.5f);
            rootRt.anchoredPosition = new Vector2(0f, -65.625f);
            rootRt.sizeDelta = new Vector2(101f, 31.25f);

            // Solid black lower-strip backdrop so nothing behind leaks through
            Image bg = CreateRectImage(smsRootGo.transform, "Bg", Vector2.zero, new Vector2(101f, 31.4f), BgBlack);
            bg.raycastTarget = false;

            // Coordinates below are relative to smsRootGo center (y = -65.625):
            //   top seam (-50.0)   -> localY = +15.625
            //   chin row (-54.0)   -> localY = +11.6
            //   wing spar (-60.5)  -> localY = +5.1
            //   code row (-66.6)   -> localY = -1.0
            //   count row (-70.8)  -> localY = -5.2
            //   bottom bar (-77.6) -> localY = -12.0
            //   bottom edge (-81.25) -> localY = -15.625

            // Top horizontal divider rule
            CreateRectImage(smsRootGo.transform, "TopRule", new Vector2(0f, 15.1f), new Vector2(98f, 0.45f), DividerColor);

            // Chin & centerline stations row (5L, CL, 5R)
            chinLeftText = CreateLabel(smsRootGo.transform, "ChinLeft", new Vector2(-22f, 11.8f), 20, TextAnchor.MiddleCenter, TextDim, 0.14f);
            centerLineText = CreateLabel(smsRootGo.transform, "CenterLine", new Vector2(0f, 11.8f), 20, TextAnchor.MiddleCenter, TextDim, 0.14f);
            chinRightText = CreateLabel(smsRootGo.transform, "ChinRight", new Vector2(22f, 11.8f), 20, TextAnchor.MiddleCenter, TextDim, 0.14f);

            // F-16 wing planform spar terminating at the wingtip rails (±33.5)
            CreateRectImage(smsRootGo.transform, "WingSparLeft", new Vector2(-19.15f, 5.1f), new Vector2(28.7f, 0.55f), SparGreen);
            CreateRectImage(smsRootGo.transform, "WingSparRight", new Vector2(19.15f, 5.1f), new Vector2(28.7f, 0.55f), SparGreen);

            // Center fuselage ring + Master Arm / RDY badge
            GameObject ringGo = new GameObject("CenterArmRing", typeof(RectTransform), typeof(Image));
            ringGo.transform.SetParent(smsRootGo.transform, false);
            RectTransform ringRt = ringGo.GetComponent<RectTransform>();
            ringRt.anchoredPosition = new Vector2(0f, 5.1f);
            ringRt.sizeDelta = new Vector2(9.6f, 9.6f);
            centerRingImg = ringGo.GetComponent<Image>();
            centerRingImg.sprite = ringSprite;
            centerRingImg.color = SparGreen;
            centerRingImg.raycastTarget = false;

            armBadgeText = CreateLabel(smsRootGo.transform, "ArmBadge", new Vector2(0f, 5.1f), 19, TextAnchor.MiddleCenter, TextAmber, 0.14f);
            armBadgeText.text = "SAFE";

            // 8 wing stations:
            // - HP 1 & HP 11 sit outboard directly beside the wingtip launcher rails (±33.5 tip bar, ±39.2 box @ y=+5.1)
            // - HP 2..4 & HP 8..10 hang beneath the wing spar from the 6 underwing pylons
            wingSlots.Clear();
            for (int i = 0; i < ViperCpdSmsLogic.WingHardpointOrder.Length; i++)
            {
                int hpIdx = ViperCpdSmsLogic.WingHardpointOrder[i];
                float sx = ViperCpdSmsLogic.WingStationX[i];
                bool isTip = ViperCpdSmsLogic.IsWingtipStation(hpIdx);
                float tipRailX = hpIdx == 1 ? -33.5f : 33.5f;

                GameObject boxGo = new GameObject("StationBox_" + hpIdx, typeof(RectTransform), typeof(Image));
                boxGo.transform.SetParent(smsRootGo.transform, false);
                RectTransform boxRt = boxGo.GetComponent<RectTransform>();
                boxRt.anchoredPosition = isTip ? new Vector2(sx, 5.1f) : new Vector2(sx, -3.1f);
                boxRt.sizeDelta = isTip ? new Vector2(8.4f, 8.6f) : new Vector2(8.6f, 9.0f);
                Image boxImg = boxGo.GetComponent<Image>();
                boxImg.sprite = boxOutlineSprite;
                boxImg.color = ActiveBoxFill;
                boxImg.raycastTarget = false;
                boxImg.enabled = false;

                Image tickImg = CreateRectImage(smsRootGo.transform,
                    isTip ? ("WingtipRail_" + hpIdx) : ("PylonTick_" + hpIdx),
                    isTip ? new Vector2(tipRailX, 5.1f) : new Vector2(sx, 3.7f),
                    isTip ? new Vector2(0.85f, 3.8f) : new Vector2(0.55f, 2.6f),
                    SparGreen);

                Text codeTxt = CreateLabel(smsRootGo.transform, "Code_" + hpIdx,
                    isTip ? new Vector2(sx, 6.8f) : new Vector2(sx, -1.0f), 19, TextAnchor.MiddleCenter, TextGreen, 0.14f);
                Text cntTxt = CreateLabel(smsRootGo.transform, "Count_" + hpIdx,
                    isTip ? new Vector2(sx, 3.1f) : new Vector2(sx, -5.2f), 18, TextAnchor.MiddleCenter, TextGreen, 0.135f);

                wingSlots.Add(new WingStationSlot
                {
                    HardpointIdx = hpIdx,
                    BoxBg = boxImg,
                    TickImg = tickImg,
                    CodeText = codeTxt,
                    CountText = cntTxt
                });
            }

            // Subtle lower separator above bottom status bar (inset clear of curved bezel corners)
            CreateRectImage(smsRootGo.transform, "BottomRule", new Vector2(0f, -9.2f), new Vector2(82f, 0.3f),
                new Color(0.12f, 0.36f, 0.24f, 0.65f));

            // Bottom status bar inset clear of Tall_MFD's curved lower-left / lower-right bezel corners
            float cornerX = ViperCpdSmsLogic.BottomCornerSafeX;
            gunText = CreateLabel(smsRootGo.transform, "GunRounds", new Vector2(-cornerX, -11.9f), 18, TextAnchor.MiddleLeft, TextGreen, 0.132f, 200f);
            activeWpnText = CreateLabel(smsRootGo.transform, "ActiveWeapon", new Vector2(0f, -11.9f), 19, TextAnchor.MiddleCenter, TextActive, 0.135f, 320f);
            configText = CreateLabel(smsRootGo.transform, "ConfigTag", new Vector2(cornerX, -11.9f), 18, TextAnchor.MiddleRight, TextCyan, 0.132f, 200f);

            // Always-visible L7 mode softkey tag on DisplayObject (top-left of lower strip so it clears left wingtip 120D)
            toggleTagGo = new GameObject("Block70CpdLowerModeTag", typeof(RectTransform));
            toggleTagGo.transform.SetParent(displayObjTf, false);
            RectTransform tagRt = toggleTagGo.GetComponent<RectTransform>();
            tagRt.anchorMin = new Vector2(0.5f, 0.5f);
            tagRt.anchorMax = new Vector2(0.5f, 0.5f);
            tagRt.pivot = new Vector2(0.5f, 0.5f);
            tagRt.anchoredPosition = new Vector2(-44.8f, -53.8f);
            tagRt.sizeDelta = new Vector2(6.4f, 3.6f);

            Image tagBg = CreateRectImage(toggleTagGo.transform, "TagBg", Vector2.zero, new Vector2(6.4f, 3.8f),
                new Color(0.02f, 0.03f, 0.03f, 0.88f));
            tagBg.raycastTarget = false;
            toggleTagText = CreateLabel(toggleTagGo.transform, "TagTxt", Vector2.zero, 17, TextAnchor.MiddleCenter, SoftkeyColor, 0.135f, 80f);
            toggleTagText.text = "ADI";
        }

        private void InstallL7ToggleButton()
        {
            Transform leftButtons = displayObjTf.Find("LeftButtons");
            Transform rightButtons = displayObjTf.Find("RightButtons");
            if (leftButtons == null || rightButtons == null) return;

            Transform templateTf = rightButtons.Find("CourseAdjustLeftButton");
            if (templateTf == null) templateTf = leftButtons.Find("MFD2-Button-L5");
            if (templateTf == null) return;

            clonedL7ButtonGo = UnityEngine.Object.Instantiate(templateTf.gameObject, leftButtons, false);
            clonedL7ButtonGo.name = "F16CpdSmsToggle_L7";
            // Remove any cloned child text labels if cloned from L5
            for (int i = clonedL7ButtonGo.transform.childCount - 1; i >= 0; i--)
                UnityEngine.Object.Destroy(clonedL7ButtonGo.transform.GetChild(i).gameObject);

            // Exact mirrored position on LeftButtons aligned with physical 3D bezel cap MFDC-Button-L7
            clonedL7ButtonGo.transform.localPosition = new Vector3(-2.631f, 0.052f, 0f);
            clonedL7ButtonGo.transform.localRotation = Quaternion.identity;
            clonedL7ButtonGo.transform.localScale = templateTf.localScale;
            clonedL7ButtonGo.SetActive(true);

            VRInteractable inter = clonedL7ButtonGo.GetComponent<VRInteractable>();
            if (inter != null)
            {
                inter.interactableName = "CPD Lower: SMS / ADI";
                inter.controlReferenceName = "CPD_LOWER_SMS_ADI";
                inter.OnInteract = new UnityEvent();
                inter.OnStopInteract = new UnityEvent();
                inter.OnInteracting = new UnityEvent();
                inter.OnInteractingLate = new UnityEvent();
                inter.OnInteract.AddListener(ToggleLowerMode);
            }

            VRButton vrBtn = clonedL7ButtonGo.GetComponent<VRButton>();
            if (vrBtn != null)
            {
                Transform capTf = tallMfdTf.Find("ButtonModels/MFDC-Button-L7");
                if (capTf != null) vrBtn.buttonTransform = capTf;
            }
        }

        private void RefreshDisplay()
        {
            if (wm == null) return;

            HPEquippable curEq = wm.currentEquip;
            int curHp = curEq != null ? curEq.hardpointIdx : -1;

            combinedHpSet.Clear();
            List<HPEquippable> combined = wm.GetCombinedEquips();
            if (combined != null)
            {
                for (int i = 0; i < combined.Count; i++)
                {
                    if (combined[i] != null)
                        combinedHpSet.Add(combined[i].hardpointIdx);
                }
            }

            // 1. Center fuselage Master Arm / RDY ring
            bool armed = wm.isMasterArmed;
            bool launchAuth = false;
            try { launchAuth = armed && curEq != null && wm.IsLaunchAuthorized(); } catch { }
            string armStr = ViperCpdSmsLogic.FormatArmBadge(armed, launchAuth);
            armBadgeText.text = armStr;
            if (!armed)
            {
                armBadgeText.color = TextAmber;
                centerRingImg.color = TextAmber;
            }
            else if (launchAuth)
            {
                armBadgeText.color = TextActive;
                centerRingImg.color = TextGreen;
            }
            else
            {
                armBadgeText.color = TextGreen;
                centerRingImg.color = SparGreen;
            }

            // 2. Wing pylon stations (HP 1..4 left, HP 8..11 right)
            float externalStoreMass = 0f;
            int eqCount = wm.equipCount;
            for (int i = 1; i < eqCount; i++)
            {
                HPEquippable eq = wm.GetEquip(i);
                if (eq != null)
                    externalStoreMass += Mathf.Max(0f, eq.GetEstimatedMass());
            }

            for (int i = 0; i < wingSlots.Count; i++)
            {
                WingStationSlot slot = wingSlots[i];
                HPEquippable eq = slot.HardpointIdx < eqCount ? wm.GetEquip(slot.HardpointIdx) : null;
                UpdateWingSlot(slot, eq, curHp);
            }

            // 3. Chin & Centerline stations (HP 5, 6, 7)
            UpdateAuxStationLabel(chinLeftText, "5L", 5 < eqCount ? wm.GetEquip(5) : null, curHp);
            UpdateAuxStationLabel(centerLineText, "CL", 6 < eqCount ? wm.GetEquip(6) : null, curHp);
            UpdateAuxStationLabel(chinRightText, "5R", 7 < eqCount ? wm.GetEquip(7) : null, curHp);

            // 4. Bottom status row: M61A1 gun rounds, active weapon + mode, CFT + CAT
            HPEquippable gunEq = eqCount > 0 ? wm.GetEquip(0) : null;
            int gunRounds = gunEq != null ? Mathf.Max(0, gunEq.GetCount()) : 0;
            gunText.text = "GUN " + gunRounds;
            bool gunSelected = curEq is HPEquipGun;
            gunText.color = gunSelected ? TextActive : (gunRounds > 0 ? TextGreen : TextDim);

            if (curEq == null)
            {
                activeWpnText.text = "NO WPN";
                activeWpnText.color = TextDim;
            }
            else
            {
                string wpnName = !string.IsNullOrWhiteSpace(curEq.shortName) ? curEq.shortName : curEq.fullName;
                int totalRounds = Mathf.Max(0, wm.combinedCount);
                if (totalRounds == 0) totalRounds = Mathf.Max(0, curEq.GetCount());
                string modeTag = ResolveWeaponModeTag(curEq);
                activeWpnText.text = ViperCpdSmsLogic.FormatActiveWeaponStatus(wpnName, totalRounds, modeTag);
                activeWpnText.color = armed ? (launchAuth ? TextActive : TextGreen) : TextAmber;
            }

            bool hasCft = F16LoadoutPatch.CftHardpointIndex < eqCount
                && wm.GetEquip(F16LoadoutPatch.CftHardpointIndex) is F16CftEquip;
            configText.text = ViperCpdSmsLogic.FormatConfigTag(hasCft, externalStoreMass);
            configText.color = hasCft ? TextCyan : TextGreen;
        }

        private void UpdateWingSlot(WingStationSlot slot, HPEquippable eq, int curHp)
        {
            if (eq == null)
            {
                slot.BoxBg.enabled = false;
                slot.TickImg.color = TextDim;
                slot.CodeText.text = "---";
                slot.CodeText.color = TextDim;
                slot.CountText.text = string.Empty;
                return;
            }

            bool isPrimary = slot.HardpointIdx == curHp;
            bool isGroup = !isPrimary && combinedHpSet.Contains(slot.HardpointIdx);
            bool jett = eq.markedForJettison;

            string code = ViperCpdSmsLogic.AbbreviateStoreName(eq.shortName, eq.fullName, eq.gameObject.name);
            int maxCnt = eq.GetMaxCount();
            int cnt = eq.GetCount();

            slot.CodeText.text = code;
            if (jett)
            {
                slot.CountText.text = "JETT";
                slot.CodeText.color = TextJett;
                slot.CountText.color = TextJett;
                slot.TickImg.color = TextJett;
                slot.BoxBg.enabled = true;
                slot.BoxBg.color = new Color(0.85f, 0.25f, 0.14f, 0.55f);
                return;
            }

            if (eq is HPEquipFuelTank)
            {
                slot.CountText.text = "EXT";
                slot.CodeText.color = TextCyan;
                slot.CountText.color = TextDim;
                slot.TickImg.color = SparGreen;
                slot.BoxBg.enabled = false;
                return;
            }

            if (eq is F16LegionPodEquip || maxCnt <= 0)
            {
                slot.CountText.text = "POD";
                slot.CodeText.color = TextCyan;
                slot.CountText.color = TextDim;
                slot.TickImg.color = SparGreen;
                slot.BoxBg.enabled = false;
                return;
            }

            slot.CountText.text = cnt.ToString();
            if (cnt <= 0)
            {
                slot.BoxBg.enabled = false;
                slot.TickImg.color = TextDim;
                slot.CodeText.color = TextDim;
                slot.CountText.color = TextDim;
            }
            else if (isPrimary)
            {
                slot.BoxBg.enabled = true;
                slot.BoxBg.color = ActiveBoxFill;
                slot.TickImg.color = TextActive;
                slot.CodeText.color = TextActive;
                slot.CountText.color = TextActive;
            }
            else if (isGroup)
            {
                slot.BoxBg.enabled = true;
                slot.BoxBg.color = GroupBoxFill;
                slot.TickImg.color = TextGreen;
                slot.CodeText.color = TextGreen;
                slot.CountText.color = TextGreen;
            }
            else
            {
                slot.BoxBg.enabled = false;
                slot.TickImg.color = SparGreen;
                slot.CodeText.color = TextGreen;
                slot.CountText.color = TextGreen;
            }
        }

        private void UpdateAuxStationLabel(Text label, string prefix, HPEquippable eq, int curHp)
        {
            if (label == null) return;
            if (eq == null)
            {
                label.text = prefix + ":---";
                label.color = TextDim;
                return;
            }

            string code = ViperCpdSmsLogic.AbbreviateStoreName(eq.shortName, eq.fullName, eq.gameObject.name);
            if (eq.markedForJettison)
            {
                label.text = prefix + ":" + code + "*";
                label.color = TextJett;
                return;
            }

            if (eq is F16LegionPodEquip)
            {
                if (irstController == null) irstController = wm.GetComponent<F16IrstController>();
                bool irOn = irstController != null && irstController.IrstEnabled;
                label.text = prefix + ":" + (irOn ? "IRST+" : "IRST-");
                label.color = irOn ? TextCyan : TextDim;
                return;
            }

            if (eq is HPEquipFuelTank)
            {
                label.text = prefix + ":" + code;
                label.color = TextCyan;
                return;
            }

            bool active = eq.hardpointIdx == curHp;
            label.text = prefix + ":" + code;
            label.color = active ? TextActive : TextCyan;
        }

        private static string ResolveWeaponModeTag(HPEquippable eq)
        {
            if (eq is HPEquipGun) return "EEGS";

            HPEquipRadarML rml = eq as HPEquipRadarML;
            if (rml != null)
            {
                if (rml.maddogEnabled) return "MADDOG";
                if (rml.currentTargetMode == HPEquipRadarML.TargetModes.TSD) return "L16";
                if (rml.currentTargetMode == HPEquipRadarML.TargetModes.RadarLock) return "STT";
                if (rml.currentTargetMode == HPEquipRadarML.TargetModes.RadarPDT) return "TWS";
                return rml.allowDatalink ? "DL" : "RDR";
            }

            HPEquipIRML irml = eq as HPEquipIRML;
            if (irml != null)
            {
                switch (irml.seekerMode)
                {
                    case HeatSeeker.SeekerModes.HeadTrack: return "HMD";
                    case HeatSeeker.SeekerModes.Uncaged: return "SLAV";
                    case HeatSeeker.SeekerModes.VerticalScan: return "VERT";
                    case HeatSeeker.SeekerModes.HardLock: return "LOCK";
                    default: return "BORE";
                }
            }

            HPEquipLaserBombRack laserBomb = eq as HPEquipLaserBombRack;
            if (laserBomb != null)
            {
                if (F16WeaponGuidancePatch.IsStormBreakerRack(laserBomb))
                    return F16WeaponGuidanceLogic.GetStormBreakerSmsTag(F16WeaponGuidancePatch.GetStormBreakerMode(laserBomb));
                return laserBomb.IsDumbMode() ? "DUMB" : "LASR";
            }

            HPEquipGPSBombRack gpsBomb = eq as HPEquipGPSBombRack;
            if (gpsBomb != null)
            {
                if (gpsBomb.targetMode == HPEquipGPSBombRack.TargetModes.AUTO) return "AUTO";
                return gpsBomb.IsDumbMode() ? "DUMB" : "GPS";
            }

            HPEquipBombRack bomb = eq as HPEquipBombRack;
            if (bomb != null)
                return bomb.isAutoReleaseCCRP ? "CCRP" : "CCIP";

            HPEquipOpticalML opt = eq as HPEquipOpticalML;
            if (opt != null)
                return opt.allowBuddyLaser ? "LASR" : "OPT";

            return string.Empty;
        }

        private Image CreateRectImage(Transform parent, string name, Vector2 pos, Vector2 size, Color color)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            Image img = go.GetComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
            return img;
        }

        private Text CreateLabel(Transform parent, string name, Vector2 pos, int fontSize, TextAnchor align, Color color,
            float scale, float width = 120f)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent, false);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            if (align == TextAnchor.MiddleLeft) rt.pivot = new Vector2(0f, 0.5f);
            else if (align == TextAnchor.MiddleRight) rt.pivot = new Vector2(1f, 0.5f);
            else rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = new Vector2(width, 32f);
            rt.localScale = new Vector3(scale, scale, 1f);

            Text txt = go.GetComponent<Text>();
            if (uiFont != null) txt.font = uiFont;
            txt.fontSize = fontSize;
            txt.alignment = align;
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.color = color;
            txt.raycastTarget = false;
            return txt;
        }

        private static Font ResolveMfdFont(Transform localTf)
        {
            Text[] texts = localTf.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                if (texts[i] != null && texts[i].font != null)
                    return texts[i].font;
            }
            return Resources.GetBuiltinResource<Font>("Arial.ttf");
        }

        private static Transform FindChildByName(Transform root, string targetName)
        {
            if (root == null) return null;
            if (string.Equals(root.name, targetName, StringComparison.Ordinal)) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildByName(root.GetChild(i), targetName);
                if (found != null) return found;
            }
            return null;
        }

        internal void Shutdown()
        {
            if (shutdown) return;
            shutdown = true;
            initialized = false;
            enabled = false;
            StopAllCoroutines();
            ViperCpdSmsPatch.Unregister(this);

            if (wm != null)
            {
                wm.OnWeaponChanged.RemoveListener(ForceRefresh);
                wm.OnUserCycledWeapon.RemoveListener(ForceRefresh);
            }

            if (adiCanvasGo != null) adiCanvasGo.SetActive(origAdiActive);
            if (hsiGo != null) hsiGo.SetActive(origHsiActive);
            if (mfdHomeTextGo != null) mfdHomeTextGo.SetActive(origMfdHomeTextActive);

            if (smsRootGo != null) UnityEngine.Object.Destroy(smsRootGo);
            if (toggleTagGo != null) UnityEngine.Object.Destroy(toggleTagGo);
            if (clonedL7ButtonGo != null) UnityEngine.Object.Destroy(clonedL7ButtonGo);
            smsRootGo = null;
            toggleTagGo = null;
            clonedL7ButtonGo = null;

            if (ringSprite != null) UnityEngine.Object.Destroy(ringSprite);
            if (ringTex != null) UnityEngine.Object.Destroy(ringTex);
            if (boxOutlineSprite != null) UnityEngine.Object.Destroy(boxOutlineSprite);
            if (boxOutlineTex != null) UnityEngine.Object.Destroy(boxOutlineTex);
            ringSprite = null;
            ringTex = null;
            boxOutlineSprite = null;
            boxOutlineTex = null;
        }

        private void OnDestroy()
        {
            Shutdown();
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlight")]
    internal static class PlayerVehicleSetup_SetupForFlight_CpdSms_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { ViperCpdSmsPatch.AttachToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing F-16 CPD Mini-SMS: " + ex); }
        }
    }

    [HarmonyPatch(typeof(PlayerVehicleSetup), "SetupForFlightMP")]
    internal static class PlayerVehicleSetup_SetupForFlightMP_CpdSms_Patch
    {
        private static void Postfix(PlayerVehicleSetup __instance)
        {
            try { ViperCpdSmsPatch.AttachToSpawnedF16(__instance); }
            catch (Exception ex) { Main.LogError("Error initializing F-16 MP CPD Mini-SMS: " + ex); }
        }
    }
}
