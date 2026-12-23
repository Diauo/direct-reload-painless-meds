using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using RZDirectReload.Client.Inputs;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace RZDirectReload.Client.Visuals;

/// <summary>
/// 战局内塔科夫风格弹药选择轮盘覆盖层（SPT 5.0 / IL2CPP，纯 UGUI + TextMeshPro + 抗锯齿 SDF 精灵）：
///   · Canvas (ScreenSpaceOverlay, sortingOrder 32000) + CanvasScaler (1920x1080) + CanvasGroup 90ms 缓出展开；
///   · 动态支持 1..7 扇区：0 号扇区居中正上方 (90°)，顺时针等分排布，与 AmmoWheelController 鼠标命中严格对齐；
///   · 每扇区：抗锯齿环形底图 + 外侧沙金/青色高亮弧 + 游戏原生弹药图标（或 AUTO 战术图标）+ 伤穿/数量 TMP 标签；
///   · 中心轮毂圆盘：4 行塔科夫战术信息（焦点标题 / 伤穿与数量 / 操作提示 / 分页与当前选择）；
///   · 轮盘下方：多页圆点指示器（当前页沙金高亮，其余暗灰）。
/// 显示门控：仅【战局内 + 活着 + 轮盘打开】时显示。
/// </summary>
internal sealed class AmmoWheelOverlay : IDisposable
{
    private const int MaxSectorSlots = 7;
    private const float WheelDiameter = 392f;
    private const float ContentOrbitRadius = WheelDiameter * 0.355f; // ~139px，居中于 [0.48..0.92] 环带
    private const float HubDiameter = WheelDiameter * 0.44f;         // ~172px
    private const float IconSize = 36f;

    private TarkovWheelAssets? _assets;
    private Canvas? _canvas;
    private RectTransform? _canvasRect;
    private GameObject? _wheelRootObj;
    private RectTransform? _wheelRoot;
    private CanvasGroup? _wheelGroup;

    private readonly WheelSectorView[] _sectorViews = new WheelSectorView[MaxSectorSlots];
    private TextMeshProUGUI? _hubTitle;
    private TextMeshProUGUI? _hubStats;
    private TextMeshProUGUI? _hubHint;
    private TextMeshProUGUI? _hubFooter;

    private RectTransform? _dotsRoot;
    private readonly List<Image> _pageDots = new();
    private readonly List<TextMeshProUGUI> _allLabels = new();
    private TMP_FontAsset? _appliedFont;

    private int _lastSectorLayoutCount = -1;
    private bool? _shown;
    private bool _createFailed;
    private bool _updateErrorLogged;

    private sealed class WheelSectorView
    {
        public GameObject RootObj = null!;
        public RectTransform SectorRect = null!;
        public Image SectorBg = null!;
        public RectTransform ArcRect = null!;
        public Image OuterArc = null!;
        public RectTransform ContentRect = null!;
        public Image Icon = null!;
        public Image PlaceholderBg = null!;
        public Image PlaceholderBorder = null!;
        public TextMeshProUGUI PrimaryLabel = null!;
        public TextMeshProUGUI SecondaryLabel = null!;
    }

    internal void Update()
    {
        if (!Ensure())
        {
            return;
        }

        bool show = AmmoWheelController.IsOpen && IsInRaidOperable();
        if (_shown != show)
        {
            _shown = show;
            Plugin.Log.LogInfo($"[DirectReload] wheel overlay {(show ? "shown" : "hidden")}");
            _canvas!.gameObject.SetActive(show);
            if (_wheelRootObj != null)
            {
                _wheelRootObj.SetActive(show);
            }
        }

        if (!show)
        {
            return;
        }

        CursorGate.Maintain();

        try
        {
            _assets!.EnsureLanguageFont();
            SyncLabelFontsIfNeeded();
            UpdateWheel();
        }
        catch (Exception ex)
        {
            if (!_updateErrorLogged)
            {
                _updateErrorLogged = true;
                Plugin.Log.LogError($"[DirectReload] wheel overlay update failed: {ex}");
            }
        }
    }

    private static bool IsInRaidOperable()
    {
        try
        {
            var owner = GamePlayerOwner.MyPlayer;
            var main = Singleton<GameWorld>.Instance?.MainPlayer;
            if (owner == null || main == null || !Il2CppCompat.Same(owner, main))
            {
                return false;
            }

            return owner.HealthController != null && owner.HealthController.IsAlive;
        }
        catch
        {
            return false;
        }
    }

    // ── 每帧状态刷新 ────────────────────────────────────────

    private void UpdateWheel()
    {
        if (_wheelRoot == null || _wheelGroup == null || _assets == null)
        {
            return;
        }

        // 平滑 90ms 二次缓出展开动效
        float openT = Mathf.Clamp01(AmmoWheelController.OpenElapsed / 0.09f);
        float ease = 1f - (1f - openT) * (1f - openT);
        _wheelGroup.alpha = ease;
        _wheelRoot.localScale = Vector3.one * Mathf.Lerp(0.90f, 1f, ease);

        var slots = AmmoWheelController.Slots;
        int count = Mathf.Min(slots.Count, MaxSectorSlots);
        if (count == 0)
        {
            for (int i = 0; i < MaxSectorSlots; i++)
            {
                if (_sectorViews[i].RootObj.activeSelf)
                {
                    _sectorViews[i].RootObj.SetActive(false);
                }
            }

            return;
        }

        // 条目数变化时重排扇区旋转与精灵（0 号居中朝正上方 90°，顺时针排列）
        if (count != _lastSectorLayoutCount)
        {
            ApplySectorGeometry(count);
            _lastSectorLayoutCount = count;
        }

        int highlighted = AmmoWheelController.HighlightedIndex;

        for (int i = 0; i < MaxSectorSlots; i++)
        {
            var view = _sectorViews[i];
            bool active = i < count;
            if (view.RootObj.activeSelf != active)
            {
                view.RootObj.SetActive(active);
            }

            if (!active)
            {
                continue;
            }

            var slot = slots[i];
            bool hot = highlighted == i;

            // 底色
            if (slot.Unavailable)
            {
                view.SectorBg.color = TarkovWheelAssets.PanelBgDisabled;
            }
            else if (hot)
            {
                view.SectorBg.color = TarkovWheelAssets.PanelBgHover;
            }
            else if (slot.Selected)
            {
                view.SectorBg.color = TarkovWheelAssets.PanelBgActive;
            }
            else
            {
                view.SectorBg.color = TarkovWheelAssets.PanelBgDeep;
            }

            // 外侧高亮弧条
            if (hot && !slot.Unavailable)
            {
                view.OuterArc.enabled = true;
                view.OuterArc.color = TarkovWheelAssets.BorderTan;
            }
            else if (slot.Selected)
            {
                view.OuterArc.enabled = true;
                view.OuterArc.color = TarkovWheelAssets.ActiveTeal;
            }
            else
            {
                view.OuterArc.enabled = false;
            }

            // 图标与文字
            if (slot.IsAuto)
            {
                view.PlaceholderBg.enabled = false;
                view.PlaceholderBorder.enabled = false;
                view.Icon.enabled = true;
                if (!Il2CppCompat.Same(view.Icon.sprite, _assets.IconAuto))
                {
                    view.Icon.sprite = _assets.IconAuto;
                }

                view.Icon.color = hot
                    ? TarkovWheelAssets.BorderTan
                    : slot.Selected ? TarkovWheelAssets.ActiveTeal : TarkovWheelAssets.Ink;

                SetText(view.PrimaryLabel, Localize("自动", "AUTO"));
                view.PrimaryLabel.color = hot || slot.Selected ? TarkovWheelAssets.Ink : TarkovWheelAssets.Muted;

                SetText(view.SecondaryLabel, Localize("最高穿深", "MAX PEN"));
                view.SecondaryLabel.color = hot ? TarkovWheelAssets.BorderTan : TarkovWheelAssets.Muted;
            }
            else if (slot.Ammo != null)
            {
                var sprite = slot.Ammo.Icon?.Sprite;
                if (sprite != null)
                {
                    view.PlaceholderBg.enabled = false;
                    view.PlaceholderBorder.enabled = false;
                    view.Icon.enabled = true;
                    if (!Il2CppCompat.Same(view.Icon.sprite, sprite))
                    {
                        view.Icon.sprite = sprite;
                    }

                    view.Icon.color = slot.Unavailable
                        ? new Color(1f, 1f, 1f, 0.32f)
                        : Color.white;
                }
                else
                {
                    view.Icon.enabled = false;
                    view.PlaceholderBg.enabled = true;
                    view.PlaceholderBorder.enabled = true;
                    view.PlaceholderBg.color = slot.Unavailable
                        ? new Color32(20, 22, 21, 90)
                        : new Color32(28, 32, 30, 150);
                    view.PlaceholderBorder.color = slot.Unavailable
                        ? new Color32(60, 62, 58, 110)
                        : TarkovWheelAssets.BorderSubtle;
                }

                SetText(
                    view.PrimaryLabel,
                    Localize($"伤{slot.Ammo.Damage}·穿{slot.Ammo.Pen}", $"D{slot.Ammo.Damage}·P{slot.Ammo.Pen}"));
                view.PrimaryLabel.color = slot.Unavailable
                    ? TarkovWheelAssets.DisabledText
                    : hot ? TarkovWheelAssets.Ink : TarkovWheelAssets.Muted;

                SetText(view.SecondaryLabel, $"×{slot.Ammo.Count}");
                view.SecondaryLabel.color = slot.Unavailable
                    ? TarkovWheelAssets.AlertRed
                    : hot
                        ? TarkovWheelAssets.BorderTan
                        : slot.Selected ? TarkovWheelAssets.ActiveTeal : TarkovWheelAssets.ReadyGreen;
            }
            else
            {
                view.Icon.enabled = false;
                view.PlaceholderBg.enabled = false;
                view.PlaceholderBorder.enabled = false;
                SetText(view.PrimaryLabel, "—");
                SetText(view.SecondaryLabel, string.Empty);
            }
        }

        UpdateHub(slots, count, highlighted);
        UpdatePageDots();
    }

    private void ApplySectorGeometry(int count)
    {
        var (sectorSprite, arcSprite) = _assets!.GetSectorSprites(count);
        float sectorDeg = 360f / count;

        for (int i = 0; i < count && i < MaxSectorSlots; i++)
        {
            var view = _sectorViews[i];
            float zRotation = -i * sectorDeg;
            float labelDeg = 90f - i * sectorDeg;
            float rad = labelDeg * Mathf.Deg2Rad;

            view.SectorBg.sprite = sectorSprite;
            view.OuterArc.sprite = arcSprite;
            view.SectorRect.localEulerAngles = new Vector3(0f, 0f, zRotation);
            view.ArcRect.localEulerAngles = new Vector3(0f, 0f, zRotation);
            view.ContentRect.anchoredPosition = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad)) * ContentOrbitRadius;
        }
    }

    private void UpdateHub(IReadOnlyList<WheelSlot> slots, int count, int highlighted)
    {
        if (_hubTitle == null || _hubStats == null || _hubHint == null || _hubFooter == null)
        {
            return;
        }

        if (highlighted >= 0 && highlighted < count)
        {
            var slot = slots[highlighted];
            if (slot.IsAuto)
            {
                SetText(_hubTitle, Localize("AUTO // 自动", "AUTO // MAX PEN"));
                _hubTitle.color = TarkovWheelAssets.BorderTan;
                SetText(_hubStats, Localize("穿深最高弹药优先", "Highest penetration first"));
                _hubStats.color = TarkovWheelAssets.Ink;
                SetText(_hubHint, Localize("松开或左键确认选择", "RELEASE / LMB TO SELECT"));
            }
            else if (slot.Ammo != null)
            {
                SetText(_hubTitle, slot.Ammo.Name);
                _hubTitle.color = slot.Unavailable ? TarkovWheelAssets.AlertRed : TarkovWheelAssets.BorderTan;

                if (slot.Unavailable)
                {
                    SetText(_hubStats, Localize("无可用散装弹药", "NO AMMO AVAILABLE"));
                    _hubStats.color = TarkovWheelAssets.AlertRed;
                    SetText(_hubHint, Localize("不可选", "UNAVAILABLE"));
                }
                else
                {
                    SetText(
                        _hubStats,
                        Localize(
                            $"伤害 {slot.Ammo.Damage}  |  穿深 {slot.Ammo.Pen}  |  ×{slot.Ammo.Count}",
                            $"DMG {slot.Ammo.Damage}  |  PEN {slot.Ammo.Pen}  |  ×{slot.Ammo.Count}"));
                    _hubStats.color = TarkovWheelAssets.Ink;
                    SetText(_hubHint, Localize("松开或左键确认选择", "RELEASE / LMB TO SELECT"));
                }
            }
        }
        else
        {
            var selection = AmmoSelectionState.Current;
            string current = selection.Mode == AmmoSelectionMode.Auto
                ? Localize("自动 (穿深优先)", "AUTO (MAX PEN)")
                : (CurrentSelectionName() ?? Localize("指定弹药", "CUSTOM AMMO"));

            SetText(_hubTitle, Localize("弹药选择", "AMMO SELECT"));
            _hubTitle.color = TarkovWheelAssets.BorderTan;
            SetText(_hubStats, Localize($"当前：{current}", $"ACTIVE: {current}"));
            _hubStats.color = selection.Mode == AmmoSelectionMode.Auto
                ? TarkovWheelAssets.Ink
                : TarkovWheelAssets.ActiveTeal;
            SetText(_hubHint, Localize("移动准星选择弹药", "MOVE TO SELECT AMMO"));
        }

        int pageCount = AmmoWheelController.PageCount;
        if (pageCount > 1)
        {
            int page = AmmoWheelController.Page + 1;
            SetText(_hubFooter, Localize($"第 {page}/{pageCount} 页 · 滚轮翻页", $"PAGE {page}/{pageCount} · SCROLL"));
        }
        else
        {
            SetText(_hubFooter, Localize("直装优先弹药", "DIRECT RELOAD PRIORITY"));
        }
    }

    private void UpdatePageDots()
    {
        if (_dotsRoot == null || _assets?.DotSprite == null)
        {
            return;
        }

        int pageCount = AmmoWheelController.PageCount;
        bool showDots = pageCount > 1;
        if (_dotsRoot.gameObject.activeSelf != showDots)
        {
            _dotsRoot.gameObject.SetActive(showDots);
        }

        if (!showDots)
        {
            return;
        }

        while (_pageDots.Count < pageCount)
        {
            var rt = CreateRect($"PageDot_{_pageDots.Count}", _dotsRoot);
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            var img = AddImage(rt, TarkovWheelAssets.Muted, _assets.DotSprite);
            _pageDots.Add(img);
        }

        int currentPage = AmmoWheelController.Page;
        for (int i = 0; i < _pageDots.Count; i++)
        {
            var dot = _pageDots[i];
            bool used = i < pageCount;
            if (dot.gameObject.activeSelf != used)
            {
                dot.gameObject.SetActive(used);
            }

            if (!used)
            {
                continue;
            }

            bool active = i == currentPage;
            float x = (i - (pageCount - 1) * 0.5f) * 18f;
            float sz = active ? 10f : 6f;
            dot.rectTransform.anchoredPosition = new Vector2(x, 0f);
            dot.rectTransform.sizeDelta = new Vector2(sz, sz);
            dot.color = active ? TarkovWheelAssets.BorderTan : TarkovWheelAssets.Muted;
        }
    }

    private static string? CurrentSelectionName()
    {
        try
        {
            var info = AmmoWheelController.CurrentSelectionInfo;
            if (info != null)
            {
                return info.Name;
            }

            var last = AmmoSelectionState.Current.LastUsed;
            var selection = AmmoSelectionState.Current;
            if (last != null && selection.TemplateId == last.TemplateId)
            {
                return last.Name;
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private static string Localize(string zh, string en)
        => TarkovWheelAssets.IsChineseLanguage() ? zh : en;

    // ── UGUI 树构建 ─────────────────────────────────────────

    private bool Ensure()
    {
        if (_createFailed)
        {
            return false;
        }

        if (_canvas != null && _wheelRoot != null && _assets != null)
        {
            return true;
        }

        // 上一场战局遗留或首次构建：清理旧引用并重建完整 UGUI 树
        _pageDots.Clear();
        _allLabels.Clear();
        _appliedFont = null;
        _lastSectorLayoutCount = -1;
        _shown = null;

        try
        {
            _assets?.Dispose();
            _assets = new TarkovWheelAssets();

            var canvasGo = new GameObject("RZDirectReload TacticalWheel");
            _canvas = canvasGo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 32000;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            _canvasRect = canvasGo.GetComponent<RectTransform>();
            BuildWheelUi(_canvasRect);

            Plugin.Log.LogInfo("[DirectReload] Tarkov-style ammo wheel overlay created");
            return true;
        }
        catch (Exception ex)
        {
            _createFailed = true;
            Plugin.Log.LogError($"[DirectReload] wheel overlay init failed: {ex}");
            return false;
        }
    }

    private void BuildWheelUi(RectTransform parent)
    {
        _wheelRoot = CreateRect("AmmoWheelRoot", parent);
        _wheelRootObj = _wheelRoot.gameObject;
        _wheelRoot.anchorMin = _wheelRoot.anchorMax = new Vector2(0.5f, 0.5f);
        _wheelRoot.pivot = new Vector2(0.5f, 0.5f);
        _wheelRoot.anchoredPosition = Vector2.zero;
        _wheelRoot.sizeDelta = new Vector2(WheelDiameter + 64f, WheelDiameter + 64f);

        _wheelGroup = _wheelRootObj.AddComponent<CanvasGroup>();
        _wheelGroup.blocksRaycasts = false;
        _wheelGroup.interactable = false;

        for (int i = 0; i < MaxSectorSlots; i++)
        {
            var slotRoot = CreateRect($"SectorSlot_{i}", _wheelRoot);
            slotRoot.anchorMin = slotRoot.anchorMax = new Vector2(0.5f, 0.5f);
            slotRoot.sizeDelta = new Vector2(WheelDiameter, WheelDiameter);

            var secRect = CreateRect("SectorBg", slotRoot);
            secRect.anchorMin = secRect.anchorMax = new Vector2(0.5f, 0.5f);
            secRect.sizeDelta = new Vector2(WheelDiameter, WheelDiameter);
            var secImg = AddImage(secRect, TarkovWheelAssets.PanelBgDeep, null);

            var arcRect = CreateRect("OuterArc", slotRoot);
            arcRect.anchorMin = arcRect.anchorMax = new Vector2(0.5f, 0.5f);
            arcRect.sizeDelta = new Vector2(WheelDiameter, WheelDiameter);
            var arcImg = AddImage(arcRect, TarkovWheelAssets.BorderTan, null);
            arcImg.enabled = false;

            var contentRect = CreateRect("Content", slotRoot);
            contentRect.anchorMin = contentRect.anchorMax = new Vector2(0.5f, 0.5f);
            contentRect.sizeDelta = new Vector2(104f, 74f);

            // 图标占位框（当游戏图标异步加载尚未就绪时显示）
            var phRect = CreateRect("IconPlaceholder", contentRect);
            phRect.anchorMin = phRect.anchorMax = new Vector2(0.5f, 1f);
            phRect.pivot = new Vector2(0.5f, 1f);
            phRect.anchoredPosition = new Vector2(0f, -2f);
            phRect.sizeDelta = new Vector2(IconSize, IconSize);
            var phBg = AddImage(phRect, new Color32(28, 32, 30, 150), null);
            phBg.enabled = false;

            var phBorderRect = CreateRect("Border", phRect);
            FillRect(phBorderRect);
            var phBorder = AddImage(phBorderRect, TarkovWheelAssets.BorderSubtle, _assets!.FrameSprite, sliced: true);
            phBorder.enabled = false;

            // 弹药 / AUTO 图标
            var iconRect = CreateRect("Icon", contentRect);
            iconRect.anchorMin = iconRect.anchorMax = new Vector2(0.5f, 1f);
            iconRect.pivot = new Vector2(0.5f, 1f);
            iconRect.anchoredPosition = new Vector2(0f, -2f);
            iconRect.sizeDelta = new Vector2(IconSize, IconSize);
            var iconImg = AddImage(iconRect, Color.white, null);
            iconImg.preserveAspect = true;

            // 伤穿 / AUTO 主行
            var primaryLbl = CreateText(contentRect, string.Empty, 11.5f, TarkovWheelAssets.Ink, TextAlignmentOptions.Center);
            primaryLbl.fontStyle = FontStyles.Bold;
            primaryLbl.rectTransform.anchorMin = new Vector2(0f, 0f);
            primaryLbl.rectTransform.anchorMax = new Vector2(1f, 0f);
            primaryLbl.rectTransform.pivot = new Vector2(0.5f, 0f);
            primaryLbl.rectTransform.anchoredPosition = new Vector2(0f, 18f);
            primaryLbl.rectTransform.sizeDelta = new Vector2(0f, 16f);

            // 数量 / 副行
            var secondaryLbl = CreateText(contentRect, string.Empty, 11f, TarkovWheelAssets.ReadyGreen, TextAlignmentOptions.Center);
            secondaryLbl.fontStyle = FontStyles.Bold;
            secondaryLbl.rectTransform.anchorMin = new Vector2(0f, 0f);
            secondaryLbl.rectTransform.anchorMax = new Vector2(1f, 0f);
            secondaryLbl.rectTransform.pivot = new Vector2(0.5f, 0f);
            secondaryLbl.rectTransform.anchoredPosition = new Vector2(0f, 2f);
            secondaryLbl.rectTransform.sizeDelta = new Vector2(0f, 16f);

            slotRoot.gameObject.SetActive(false);

            _sectorViews[i] = new WheelSectorView
            {
                RootObj = slotRoot.gameObject,
                SectorRect = secRect,
                SectorBg = secImg,
                ArcRect = arcRect,
                OuterArc = arcImg,
                ContentRect = contentRect,
                Icon = iconImg,
                PlaceholderBg = phBg,
                PlaceholderBorder = phBorder,
                PrimaryLabel = primaryLbl,
                SecondaryLabel = secondaryLbl,
            };
        }

        // 中心轮毂圆盘
        var hubRect = CreateRect("WheelHub", _wheelRoot);
        hubRect.anchorMin = hubRect.anchorMax = new Vector2(0.5f, 0.5f);
        hubRect.sizeDelta = new Vector2(HubDiameter, HubDiameter);
        AddImage(hubRect, new Color32(195, 190, 175, 240), _assets!.CircleHubSprite);

        _hubTitle = CreateText(hubRect, string.Empty, 12.5f, TarkovWheelAssets.BorderTan, TextAlignmentOptions.Center);
        _hubTitle.fontStyle = FontStyles.Bold;
        _hubTitle.textWrappingMode = TextWrappingModes.Normal;
        _hubTitle.overflowMode = TextOverflowModes.Ellipsis;
        _hubTitle.rectTransform.anchorMin = new Vector2(0.09f, 0.63f);
        _hubTitle.rectTransform.anchorMax = new Vector2(0.91f, 0.86f);
        _hubTitle.rectTransform.offsetMin = _hubTitle.rectTransform.offsetMax = Vector2.zero;

        _hubStats = CreateText(hubRect, string.Empty, 11f, TarkovWheelAssets.Ink, TextAlignmentOptions.Center);
        _hubStats.textWrappingMode = TextWrappingModes.Normal;
        _hubStats.rectTransform.anchorMin = new Vector2(0.08f, 0.40f);
        _hubStats.rectTransform.anchorMax = new Vector2(0.92f, 0.62f);
        _hubStats.rectTransform.offsetMin = _hubStats.rectTransform.offsetMax = Vector2.zero;

        _hubHint = CreateText(hubRect, string.Empty, 10f, TarkovWheelAssets.Muted, TextAlignmentOptions.Center);
        _hubHint.rectTransform.anchorMin = new Vector2(0.08f, 0.24f);
        _hubHint.rectTransform.anchorMax = new Vector2(0.92f, 0.39f);
        _hubHint.rectTransform.offsetMin = _hubHint.rectTransform.offsetMax = Vector2.zero;

        _hubFooter = CreateText(hubRect, string.Empty, 10f, TarkovWheelAssets.Muted, TextAlignmentOptions.Center);
        _hubFooter.rectTransform.anchorMin = new Vector2(0.08f, 0.09f);
        _hubFooter.rectTransform.anchorMax = new Vector2(0.92f, 0.24f);
        _hubFooter.rectTransform.offsetMin = _hubFooter.rectTransform.offsetMax = Vector2.zero;

        // 轮盘下方分页圆点容器
        _dotsRoot = CreateRect("PageDots", _wheelRoot);
        _dotsRoot.anchorMin = _dotsRoot.anchorMax = new Vector2(0.5f, 0.5f);
        _dotsRoot.anchoredPosition = new Vector2(0f, -(WheelDiameter * 0.5f + 22f));
        _dotsRoot.sizeDelta = new Vector2(200f, 16f);
        _dotsRoot.gameObject.SetActive(false);

        _wheelRootObj.SetActive(false);
    }

    // ── UGUI 辅助构造 ────────────────────────────────────────

    private static RectTransform CreateRect(string name, Transform parent)
    {
        var go = new GameObject(name);
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(parent, false);
        return rt;
    }

    private static void FillRect(RectTransform rt)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
    }

    private static Image AddImage(RectTransform rt, Color color, Sprite? sprite, bool sliced = false)
    {
        var img = rt.gameObject.AddComponent<Image>();
        img.sprite = sprite;
        img.color = color;
        img.type = sliced && sprite != null ? Image.Type.Sliced : Image.Type.Simple;
        img.raycastTarget = false;
        return img;
    }

    private TextMeshProUGUI CreateText(Transform parent, string text, float size, Color color, TextAlignmentOptions align)
    {
        var rt = CreateRect("TMP", parent);
        var tmp = rt.gameObject.AddComponent<TextMeshProUGUI>();
        if (_assets?.FontAsset != null)
        {
            tmp.font = _assets.FontAsset;
        }

        tmp.fontSize = size;
        tmp.color = color;
        tmp.text = text;
        tmp.alignment = align;
        tmp.richText = false;
        tmp.textWrappingMode = TextWrappingModes.NoWrap;
        tmp.overflowMode = TextOverflowModes.Overflow;
        tmp.raycastTarget = false;

        // 细描边保证亮/暗场景下均清晰易读（小号中文 <= 0.10 避免糊字）
        try
        {
            tmp.outlineWidth = 0.09f;
            tmp.outlineColor = new Color32(8, 10, 9, 230);
        }
        catch
        {
            // ignore
        }

        _allLabels.Add(tmp);
        return tmp;
    }

    private void SyncLabelFontsIfNeeded()
    {
        var desired = _assets?.FontAsset;
        if (desired == null || Il2CppCompat.Same(desired, _appliedFont))
        {
            return;
        }

        _appliedFont = desired;
        for (int i = 0; i < _allLabels.Count; i++)
        {
            var lbl = _allLabels[i];
            if (lbl != null)
            {
                lbl.font = desired;
            }
        }
    }

    private static void SetText(TextMeshProUGUI label, string text)
    {
        if (label != null && label.text != text)
        {
            label.text = text;
        }
    }

    public void Dispose()
    {
        try
        {
            if (_canvas != null)
            {
                UnityEngine.Object.Destroy(_canvas.gameObject);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[DirectReload] wheel overlay dispose failed: {ex.Message}");
        }

        _assets?.Dispose();
        _assets = null;
        _canvas = null;
        _canvasRect = null;
        _wheelRoot = null;
        _wheelRootObj = null;
        _wheelGroup = null;
        _hubTitle = null;
        _hubStats = null;
        _hubHint = null;
        _hubFooter = null;
        _dotsRoot = null;
        _pageDots.Clear();
        _allLabels.Clear();
        _appliedFont = null;
        _lastSectorLayoutCount = -1;
        _shown = null;
    }
}
