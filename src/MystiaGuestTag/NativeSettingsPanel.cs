// NativeSettingsPanel.cs —— 寄生在游戏原生 ESC 设置界面的插件设置
//
// 只读原生面板的“是否打开”，不修改任何原生组件、不替换按钮、不写游戏内存。
// 原生设置打开时，在日记本左下角画一块独立的 IMGUI 区域；关闭后自动消失。
// 滑条只改本插件自己的 cfg，背景/文字风格尽量贴近原生深棕 + 米黄。

using System;
using Common.UI;
using Common.UI.EscapeUtility;
using UnityEngine;

namespace MystiaGuestTag
{
    internal static class NativeSettingsPanel
    {
        private const float PanelWidth = 386f;
        private const float PanelHeight = 176f;
        private const float CheckInterval = 0.2f;

        private static bool _open;
        private static bool _wasOpen;
        private static float _nextCheck;
        private static float _opacity = 0.8f;
        private static int _guests = 3;
        private static int _combos = 3;
        private static bool _loaded;

        private static GUIStyle? _title;
        private static GUIStyle? _label;
        private static GUIStyle? _value;
        private static GUIStyle? _hint;
        private static Texture2D? _background;
        private static Texture2D? _border;
        private static bool _styleFailed;

        internal static bool IsOpen
        {
            get
            {
                var now = Time.unscaledTime;
                if (now < _nextCheck) return _open;
                _nextCheck = now + CheckInterval;
                _open = CheckOpen();

                // 每次重新打开都重新读一遍 cfg；面板开着时不要被磁盘值覆盖玩家拖动中的临时值。
                if (_open && !_wasOpen) _loaded = false;
                _wasOpen = _open;
                return _open;
            }
        }

        private static bool CheckOpen()
        {
            try
            {
                var esc = UniversalGameManager.GetEscapePanelParent();
                if (esc == null || !esc.IsPanelOpened) return false;

                var config = esc.ConfigPannel;
                return config != null && config.IsPanelOpened;
            }
            catch
            {
                return false;
            }
        }

        internal static void Draw()
        {
            if (!_open) return;

            if (!_loaded)
            {
                _loaded = true;
                _opacity = Mathf.Clamp01(GuestTagConfig.PanelOpacity.Value);
                _guests = GuestTagConfig.GetMaxGuests();
                _combos = GuestTagConfig.GetCombos();
            }

            if (!EnsureStyles()) return;

            var rect = new Rect(46f, Screen.height - PanelHeight - 38f, PanelWidth, PanelHeight);

            var previousColor = GUI.color;
            try
            {
                GUI.color = Color.white;
                GUI.DrawTexture(rect, _background!, ScaleMode.StretchToFill);
                GUI.DrawTexture(new Rect(rect.x, rect.y, rect.width, 2f), _border!, ScaleMode.StretchToFill);
                GUI.DrawTexture(new Rect(rect.x, rect.yMax - 2f, rect.width, 2f), _border!, ScaleMode.StretchToFill);
                GUI.DrawTexture(new Rect(rect.x, rect.y, 2f, rect.height), _border!, ScaleMode.StretchToFill);
                GUI.DrawTexture(new Rect(rect.xMax - 2f, rect.y, 2f, rect.height), _border!, ScaleMode.StretchToFill);

                GUILayout.BeginArea(new Rect(rect.x + 14f, rect.y + 10f, rect.width - 28f, rect.height - 20f));
                GUILayout.Label("稀客助手 · 游戏设置", _title!);
                GUILayout.Space(4f);

                var opacityBefore = _opacity;
                _opacity = FloatSlider("面板透明度（只影响背景/边框）", _opacity);
                if (!Mathf.Approximately(opacityBefore, _opacity))
                {
                    // 拖动时立刻改内存，松手才落盘，避免每帧写 cfg。
                    var saveNow = Event.current != null && Event.current.type == EventType.MouseUp;
                    GuestTagConfig.SetPanelOpacity(_opacity, saveNow);
                }

                var guestsBefore = _guests;
                _guests = IntSlider("最多显示稀客", _guests, 1, 10);
                var combosBefore = _combos;
                _combos = IntSlider("每人推荐套餐数", _combos, 1, 5);

                if ((guestsBefore != _guests || combosBefore != _combos) &&
                    Event.current != null && Event.current.type == EventType.MouseUp)
                {
                    GuestTagConfig.ApplyDisplaySettings(_guests, _combos, _opacity);
                    SetMatchRecommender.ClearCache();
                }

                GUILayout.Label("拖动即时生效；松手自动保存到 cfg。", _hint!);
                GUILayout.EndArea();
            }
            finally
            {
                GUI.color = previousColor;
            }
        }

        private static float FloatSlider(string label, float value)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _label!, GUILayout.Width(230f));
            var next = GUILayout.HorizontalSlider(value, 0f, 1f, GUILayout.Height(18f));
            GUILayout.Label(next.ToString("P0"), _value!, GUILayout.Width(46f));
            GUILayout.EndHorizontal();
            return Mathf.Clamp01(next);
        }

        private static int IntSlider(string label, int value, int min, int max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _label!, GUILayout.Width(230f));
            var next = Mathf.RoundToInt(GUILayout.HorizontalSlider(value, min, max, GUILayout.Height(18f)));
            GUILayout.Label(next.ToString(), _value!, GUILayout.Width(46f));
            GUILayout.EndHorizontal();
            return Mathf.Clamp(next, min, max);
        }

        private static bool EnsureStyles()
        {
            if (_styleFailed) return false;
            if (_title != null) return true;

            try
            {
                var font = GUI.skin != null ? GUI.skin.font : null;
                _background = MakeTexture(new Color(0.19f, 0.12f, 0.07f, 0.96f));
                _border = MakeTexture(new Color(0.78f, 0.65f, 0.40f, 0.95f));

                var cream = new Color(0.95f, 0.90f, 0.77f);
                var baseLabel = GUI.skin != null ? GUI.skin.label : GUIStyle.none;
                _title = new GUIStyle(baseLabel)
                {
                    font = font,
                    fontSize = 17,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleLeft,
                };
                _title.normal.textColor = cream;

                _label = new GUIStyle(baseLabel)
                {
                    font = font,
                    fontSize = 14,
                    alignment = TextAnchor.MiddleLeft,
                };
                _label.normal.textColor = cream;

                _value = new GUIStyle(_label)
                {
                    alignment = TextAnchor.MiddleRight,
                };

                _hint = new GUIStyle(_label)
                {
                    fontSize = 12,
                };
                _hint.normal.textColor = new Color(0.78f, 0.72f, 0.60f);
                return true;
            }
            catch (Exception ex)
            {
                _styleFailed = true;
                Plugin.Logger.LogError($"[GuestTag] 原生设置样式初始化失败（后续静默）: {ex}");
                return false;
            }
        }

        private static Texture2D MakeTexture(Color color)
        {
            var texture = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            texture.SetPixel(0, 0, color);
            texture.Apply(false, true);
            return texture;
        }
    }
}
