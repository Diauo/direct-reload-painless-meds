using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.EventSystems;

namespace RZDirectReload.Client.Inputs;

/// <summary>
/// 轮盘期间的光标 / UI 管理（塔科夫战术准星 + 每帧重断言）：
///  · 光标解锁 + 可见 + 塔科夫风格沙金准星软件光标；
///  · 临时禁用游戏 EventSystem，防止点选被游戏 UI 抢走；
///  · 关闭时逐项恢复原状。
/// </summary>
internal static class CursorGate
{
    private static bool _active;
    private static CursorLockMode _prevLock;
    private static bool _prevVisible;
    private static EventSystem? _blockedEventSystem;
    private static bool _blockedWasEnabled;
    private static Texture2D? _cursorTexture;
    private static bool _cursorApplied;

    internal static void Enter()
    {
        if (_active)
        {
            return;
        }

        _active = true;

        try
        {
            _prevLock = Cursor.lockState;
            _prevVisible = Cursor.visible;
        }
        catch
        {
            // ignore
        }

        Maintain();
    }

    /// <summary>每帧调用（Update + LateUpdate 双压回自由态，对抗 EFT 锁鼠标）。</summary>
    internal static void Maintain()
    {
        if (!_active)
        {
            return;
        }

        try
        {
            if (Cursor.lockState != CursorLockMode.None)
            {
                Cursor.lockState = CursorLockMode.None;
            }

            if (!Cursor.visible)
            {
                Cursor.visible = true;
            }

            if (_cursorTexture == null)
            {
                _cursorTexture = BuildCursorTexture();
            }

            if (_cursorTexture != null && !_cursorApplied)
            {
                Cursor.SetCursor(_cursorTexture, new Vector2(10f, 10f), CursorMode.ForceSoftware);
                _cursorApplied = true;
            }

            var es = EventSystem.current;
            if (es != null && es.enabled)
            {
                if (_blockedEventSystem == null)
                {
                    _blockedEventSystem = es;
                    _blockedWasEnabled = true;
                }

                es.enabled = false;
            }
        }
        catch
        {
            // fail-open
        }
    }

    internal static void Exit()
    {
        if (!_active)
        {
            return;
        }

        _active = false;

        try
        {
            if (_blockedEventSystem != null)
            {
                _blockedEventSystem.enabled = _blockedWasEnabled;
            }

            _blockedEventSystem = null;

            if (_cursorApplied)
            {
                Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
                _cursorApplied = false;
            }

            Cursor.lockState = _prevLock;
            Cursor.visible = _prevVisible;
        }
        catch (Exception ex)
        {
            Plugin.Log.LogWarning($"[DirectReload] cursor exit failed: {ex.Message}");
        }
    }

    /// <summary>程序生成塔科夫战术风准星光标（沙金色环 + 细十字 + 暖骨白中心点）。</summary>
    private static Texture2D? BuildCursorTexture()
    {
        try
        {
            const int size = 21;
            const float center = (size - 1) * 0.5f;
            var pixels = new Color32[size * size];
            var clear = new Color32(0, 0, 0, 0);
            var ink = new Color32(214, 211, 197, 255);
            var accent = new Color32(189, 180, 147, 240);
            var outline = new Color32(14, 17, 15, 210);

            for (int i = 0; i < pixels.Length; i++)
            {
                pixels[i] = clear;
            }

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - center;
                    float dy = y - center;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);

                    bool ring = d >= 6.2f && d <= 7.8f;
                    bool ringEdge = (d >= 5.3f && d < 6.2f) || (d > 7.8f && d <= 8.7f);
                    bool tick = (Mathf.Abs(dx) <= 0.7f && Mathf.Abs(dy) >= 3.2f && Mathf.Abs(dy) <= 9.2f)
                                || (Mathf.Abs(dy) <= 0.7f && Mathf.Abs(dx) >= 3.2f && Mathf.Abs(dx) <= 9.2f);
                    bool dot = d <= 1.4f;

                    if (dot)
                    {
                        pixels[y * size + x] = ink;
                    }
                    else if (ring || tick)
                    {
                        pixels[y * size + x] = accent;
                    }
                    else if (ringEdge)
                    {
                        pixels[y * size + x] = outline;
                    }
                }
            }

            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                name = "RZDirectReload Cursor",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };
            texture.SetPixels32(new Il2CppStructArray<Color32>(pixels));
            texture.Apply(false, false);
            return texture;
        }
        catch
        {
            return null;
        }
    }
}
