using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT.Settings;
using EFT.UI;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RZDirectReload.Client.Patches;
using TMPro;
using UnityEngine;

namespace RZDirectReload.Client.Visuals;

/// <summary>
/// 塔科夫原生配色体系 + 字体解析（复用游戏 Bender TMP 字体 + 自动 CJK 回退）
/// + 动态 N 扇区抗锯齿 SDF 轮盘精灵、中心轮毂、分页圆点与 AUTO 战术图标。
/// 全部程序生成，无需 AssetBundle，不依赖 IL2CPP 下已失效的 Graphic.OnPopulateMesh；
/// 销毁时彻底释放自有纹理、精灵与动态 CJK 字体图集，绝不销毁借用的游戏原生字体。
/// </summary>
internal sealed class TarkovWheelAssets : IDisposable
{
    // ── 塔科夫战术调色板（对齐 BattleUIScreen / tushonka-800 质感） ──
    internal static readonly Color PanelBgDeep = new Color32(10, 12, 11, 234);
    internal static readonly Color PanelBgHover = new Color32(48, 54, 46, 240);
    internal static readonly Color PanelBgActive = new Color32(20, 34, 36, 228);
    internal static readonly Color PanelBgDisabled = new Color32(14, 16, 15, 165);

    internal static readonly Color BorderSubtle = new Color32(74, 77, 72, 220);
    internal static readonly Color BorderTan = new Color32(189, 180, 147, 245);
    internal static readonly Color BorderTanSoft = new Color32(189, 180, 147, 145);

    internal static readonly Color Ink = new Color32(214, 211, 197, 255);
    internal static readonly Color Muted = new Color32(148, 145, 134, 235);
    internal static readonly Color DisabledText = new Color32(115, 113, 106, 215);
    internal static readonly Color ReadyGreen = new Color32(114, 172, 108, 255);
    internal static readonly Color ActiveTeal = new Color32(94, 194, 212, 255);
    internal static readonly Color CooldownAmber = new Color32(217, 155, 56, 255);
    internal static readonly Color AlertRed = new Color32(206, 62, 56, 255);

    internal TMP_FontAsset? FontAsset { get; private set; }
    internal Sprite? CircleHubSprite { get; private set; }
    internal Sprite? DotSprite { get; private set; }
    internal Sprite? IconAuto { get; private set; }
    internal Sprite? FrameSprite { get; private set; }

    private readonly Dictionary<int, (Sprite Sector, Sprite OuterArc)> _sectorCache = new();
    private readonly List<Texture2D> _ownedTextures = new();
    private readonly List<Sprite> _ownedSprites = new();
    private TMP_FontAsset? _ownedCjkFont;
    private Font? _ownedOsFont;
    private bool _builtForChinese;

    internal TarkovWheelAssets()
    {
        ResolveFonts();
        BuildStaticSprites();
    }

    internal static bool IsChineseLanguage()
    {
        try
        {
            var language = Singleton<SettingsManager>.Instance?.Game?.Settings?.Language?.Value;
            return string.Equals(language, "ch", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal void EnsureLanguageFont()
    {
        bool zh = IsChineseLanguage();
        if (zh == _builtForChinese && FontAsset != null)
        {
            return;
        }

        DisposeOwnedFont();
        ResolveFonts();
    }

    /// <summary>按当前页条目数 N（1..8）按需生成并缓存抗锯齿扇区底图与外高亮弧条。</summary>
    internal (Sprite Sector, Sprite OuterArc) GetSectorSprites(int count)
    {
        int n = Mathf.Clamp(count, 1, 8);
        if (_sectorCache.TryGetValue(n, out var cached))
        {
            return cached;
        }

        float halfSpanDeg;
        if (n == 1)
        {
            halfSpanDeg = 180f;
        }
        else
        {
            float sectorDeg = 360f / n;
            float gapDeg = n <= 4 ? 4.5f : 3.5f;
            halfSpanDeg = sectorDeg * 0.5f - gapDeg * 0.5f;
        }

        var sector = MakeSprite(
            $"RZDR_Sector_{n}",
            BuildAnnularSectorTexture(256, halfSpanDeg, innerR: 0.48f, outerR: 0.92f, borderOnly: false, fullRing: n == 1));
        var arc = MakeSprite(
            $"RZDR_OuterArc_{n}",
            BuildAnnularSectorTexture(256, halfSpanDeg, innerR: 0.945f, outerR: 0.992f, borderOnly: true, fullRing: n == 1));

        var pair = (sector, arc);
        _sectorCache[n] = pair;
        return pair;
    }

    // ── 字体解析（原生 Bender + 中文动态回退） ──────────────

    private void ResolveFonts()
    {
        _builtForChinese = IsChineseLanguage();
        TMP_FontAsset? nativeFont = FindNativeTarkovFont();

        if (_builtForChinese && (nativeFont == null || !HasCjkGlyph(nativeFont)))
        {
            try
            {
                _ownedOsFont = Font.CreateDynamicFontFromOSFont(
                    new Il2CppStringArray(new[] { "Microsoft YaHei", "Microsoft YaHei UI", "SimHei", "SimSun" }),
                    22);
                if (_ownedOsFont != null && _ownedOsFont.dynamic)
                {
                    _ownedCjkFont = TMP_FontAsset.CreateFontAsset(_ownedOsFont);
                    if (_ownedCjkFont != null)
                    {
                        if (nativeFont != null)
                        {
                            var fallbacks = new Il2CppSystem.Collections.Generic.List<TMP_FontAsset>();
                            fallbacks.Add(nativeFont);
                            _ownedCjkFont.fallbackFontAssetTable = fallbacks;
                        }

                        FontAsset = _ownedCjkFont;
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                SoftcoreReloadPatch.Dbg($"CJK TMP font creation failed, using native fallback: {ex.Message}");
                DisposeOwnedFont();
            }
        }

        FontAsset = nativeFont;
    }

    private static TMP_FontAsset? FindNativeTarkovFont()
    {
        try
        {
            var battle = CommonUI.Instance?.EftBattleUIScreen;
            if (battle != null)
            {
                var tmp = battle.GetComponentInChildren<TextMeshProUGUI>(true);
                if (tmp != null && tmp.font != null)
                {
                    return tmp.font;
                }
            }
        }
        catch
        {
            // ignore
        }

        try
        {
            var template = ItemUiContext.Instance?._gridWindowTemplate;
            if (template != null && template.Caption != null && template.Caption.font != null)
            {
                return template.Caption.font;
            }
        }
        catch
        {
            // ignore
        }

        try
        {
            var all = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
            if (all != null)
            {
                TMP_FontAsset? first = null;
                for (int i = 0; i < all.Length; i++)
                {
                    var f = all[i];
                    if (f == null)
                    {
                        continue;
                    }

                    first ??= f;
                    if (f.name != null && f.name.IndexOf("Bender", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return f;
                    }
                }

                return first;
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private static bool HasCjkGlyph(TMP_FontAsset font)
    {
        try
        {
            return font.HasCharacter('弹', true, false) && font.HasCharacter('穿', true, false);
        }
        catch
        {
            return false;
        }
    }

    // ── SDF 精灵构建 ────────────────────────────────────────

    private void BuildStaticSprites()
    {
        CircleHubSprite = MakeSprite("RZDR_Hub", BuildHubCircleTexture(160));
        DotSprite = MakeSprite("RZDR_Dot", BuildCircleTexture(32));
        IconAuto = MakeSprite("RZDR_IconAuto", BuildAutoIconTexture(64));
        FrameSprite = MakeSlicedSprite("RZDR_Frame", BuildFrameTexture(32, borderPx: 1), new Vector4(4, 4, 4, 4));
    }

    private Sprite MakeSprite(string name, Texture2D tex)
    {
        _ownedTextures.Add(tex);
        var sp = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f);
        sp.name = name;
        sp.hideFlags = HideFlags.HideAndDontSave;
        _ownedSprites.Add(sp);
        return sp;
    }

    private Sprite MakeSlicedSprite(string name, Texture2D tex, Vector4 border)
    {
        _ownedTextures.Add(tex);
        var sp = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f, 0u, SpriteMeshType.FullRect, border);
        sp.name = name;
        sp.hideFlags = HideFlags.HideAndDontSave;
        _ownedSprites.Add(sp);
        return sp;
    }

    private static Texture2D CreateTex(string name, int w, int h, Color32[] pixels)
    {
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
        {
            name = name,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
            hideFlags = HideFlags.HideAndDontSave,
        };
        tex.SetPixels32(new Il2CppStructArray<Color32>(pixels));
        tex.Apply(false, false);
        return tex;
    }

    private static Texture2D BuildFrameTexture(int size, int borderPx)
    {
        var pixels = new Color32[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int dx = Mathf.Min(x, size - 1 - x);
                int dy = Mathf.Min(y, size - 1 - y);
                bool isBorder = dx < borderPx || dy < borderPx;
                pixels[y * size + x] = isBorder
                    ? new Color32(255, 255, 255, 255)
                    : new Color32(255, 255, 255, 0);
            }
        }

        return CreateTex("RZDR_FrameTex", size, size, pixels);
    }

    private static Texture2D BuildCircleTexture(int size)
    {
        float half = (size - 1) * 0.5f;
        float aa = 1.6f / half;
        var pixels = new Color32[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - half) / half;
                float dy = (y - half) / half;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                float a = 1f - SmoothStep(0.88f - aa, 0.88f + aa, r);
                pixels[y * size + x] = new Color32(255, 255, 255, ToByte(a));
            }
        }

        return CreateTex("RZDR_DotTex", size, size, pixels);
    }

    private static Texture2D BuildHubCircleTexture(int size)
    {
        float half = (size - 1) * 0.5f;
        float aa = 1.6f / half;
        var pixels = new Color32[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - half) / half;
                float dy = (y - half) / half;
                float r = Mathf.Sqrt(dx * dx + dy * dy);

                float fill = 1f - SmoothStep(0.95f - aa, 0.95f + aa, r);
                float rim = SmoothStep(0.91f - aa, 0.91f + aa, r) * (1f - SmoothStep(0.96f - aa, 0.96f + aa, r));

                // 内部微弱四向准星刻度
                float tick = 0f;
                if (r > 0.78f && r < 0.88f)
                {
                    if (Mathf.Abs(dx) < 0.018f || Mathf.Abs(dy) < 0.018f)
                    {
                        tick = 0.25f;
                    }
                }

                float lum = Mathf.Clamp01(0.18f + rim * 0.82f + tick * 0.45f);
                float alpha = Mathf.Clamp01(fill * 0.92f + rim * 0.98f);
                byte rgb = ToByte(lum);
                pixels[y * size + x] = new Color32(rgb, rgb, rgb, ToByte(alpha));
            }
        }

        return CreateTex("RZDR_HubTex", size, size, pixels);
    }

    /// <summary>
    /// 居中朝上（90°）的抗锯齿环形战术扇区精灵（带细间隙与 1.5px 内轮廓微提亮）。
    /// fullRing=true 用于单条目（N=1）无缝整环。
    /// </summary>
    private static Texture2D BuildAnnularSectorTexture(
        int size,
        float halfSpanDeg,
        float innerR,
        float outerR,
        bool borderOnly,
        bool fullRing)
    {
        float half = (size - 1) * 0.5f;
        float aa = 1.6f / half;
        float halfSpanRad = halfSpanDeg * Mathf.Deg2Rad;
        var pixels = new Color32[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - half) / half;
                float dy = (y - half) / half;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                if (r < innerR - aa * 2f || r > outerR + aa * 2f)
                {
                    pixels[y * size + x] = new Color32(255, 255, 255, 0);
                    continue;
                }

                float maskR = SmoothStep(innerR - aa, innerR + aa, r) * (1f - SmoothStep(outerR - aa, outerR + aa, r));
                float arcDist = 1f;
                float maskA = 1f;
                if (!fullRing)
                {
                    float angFromTop = Mathf.Abs(Mathf.Atan2(dx, dy));
                    arcDist = (halfSpanRad - angFromTop) * r;
                    maskA = SmoothStep(-aa, aa, arcDist);
                }

                float mask = maskR * maskA;
                if (mask <= 0.001f)
                {
                    pixels[y * size + x] = new Color32(255, 255, 255, 0);
                    continue;
                }

                if (borderOnly)
                {
                    pixels[y * size + x] = new Color32(255, 255, 255, ToByte(mask));
                    continue;
                }

                float distToEdge = Mathf.Min(Mathf.Min(r - innerR, outerR - r), arcDist);
                float edgeLine = 1f - SmoothStep(0.010f, 0.024f, distToEdge);
                float grad = Mathf.Lerp(0.84f, 1.0f, (r - innerR) / Mathf.Max(0.01f, outerR - innerR));
                float lum = Mathf.Clamp01(grad * 0.78f + edgeLine * 0.35f);
                byte rgb = ToByte(lum);
                pixels[y * size + x] = new Color32(rgb, rgb, rgb, ToByte(mask));
            }
        }

        return CreateTex(borderOnly ? "RZDR_OuterArcTex" : "RZDR_SectorTex", size, size, pixels);
    }

    /// <summary>AUTO 槽位图标：双层向上穿甲箭标 + 战术瞄准环（寓意自动选取最高穿深弹药）。</summary>
    private static Texture2D BuildAutoIconTexture(int size)
    {
        float half = (size - 1) * 0.5f;
        var pixels = new Color32[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float px = (x - half) / half;
                float py = (y - half) / half;
                float ax = Mathf.Abs(px);
                float r = Mathf.Sqrt(px * px + py * py);

                // 外战术虚环（四角弧段）
                float ring = SmoothStep(0.68f, 0.73f, r) * (1f - SmoothStep(0.80f, 0.85f, r));
                bool gap = Mathf.Abs(px) < 0.16f || Mathf.Abs(py) < 0.16f;
                float outerRing = gap ? 0f : ring * 0.75f;

                // 双层向上穿甲箭标
                float chev1 = Mathf.Abs((py - 0.30f) + ax * 0.90f);
                float chev2 = Mathf.Abs((py + 0.12f) + ax * 0.90f);
                float span1 = ax <= 0.44f ? (1f - SmoothStep(0.065f, 0.12f, chev1)) : 0f;
                float span2 = ax <= 0.36f ? (1f - SmoothStep(0.065f, 0.12f, chev2)) * 0.85f : 0f;

                // 底部弹底横杠
                float bar = (ax <= 0.24f && py >= -0.44f && py <= -0.34f) ? 0.85f : 0f;

                float a = Mathf.Clamp01(Mathf.Max(Mathf.Max(outerRing, bar), Mathf.Max(span1, span2)));
                pixels[y * size + x] = new Color32(255, 255, 255, ToByte(a));
            }
        }

        return CreateTex("RZDR_IconAutoTex", size, size, pixels);
    }

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Mathf.Clamp01((x - e0) / Mathf.Max(0.0001f, e1 - e0));
        return t * t * (3f - 2f * t);
    }

    private static byte ToByte(float v) => (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);

    private void DisposeOwnedFont()
    {
        if (_ownedCjkFont != null)
        {
            try
            {
                var textures = _ownedCjkFont.atlasTextures;
                if (textures != null)
                {
                    for (int i = 0; i < textures.Length; i++)
                    {
                        if (textures[i] != null)
                        {
                            UnityEngine.Object.Destroy(textures[i]);
                        }
                    }
                }

                if (_ownedCjkFont.material != null)
                {
                    UnityEngine.Object.Destroy(_ownedCjkFont.material);
                }

                UnityEngine.Object.Destroy(_ownedCjkFont);
            }
            catch
            {
                // ignore
            }

            _ownedCjkFont = null;
        }

        if (_ownedOsFont != null)
        {
            try
            {
                UnityEngine.Object.Destroy(_ownedOsFont);
            }
            catch
            {
                // ignore
            }

            _ownedOsFont = null;
        }
    }

    public void Dispose()
    {
        DisposeOwnedFont();
        _sectorCache.Clear();

        for (int i = 0; i < _ownedSprites.Count; i++)
        {
            if (_ownedSprites[i] != null)
            {
                UnityEngine.Object.Destroy(_ownedSprites[i]);
            }
        }

        _ownedSprites.Clear();

        for (int i = 0; i < _ownedTextures.Count; i++)
        {
            if (_ownedTextures[i] != null)
            {
                UnityEngine.Object.Destroy(_ownedTextures[i]);
            }
        }

        _ownedTextures.Clear();
    }
}
