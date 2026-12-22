// DrinkShelfHighlighter.cs —— 酒水架绿色高亮
//
// 只做显示层：不写游戏内存、不拦截鼠标、不改评分。
// 数据来源：SetMatchRecommender 每次算完后写入的 HighlightDrinks。
// 坐标只在酒水架打开时计算，0.4 秒刷新一次；关闭后立刻清空。

using System;
using System.Collections.Generic;
using Common.UI.StorageUtility;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace MystiaGuestTag
{
    internal static class DrinkShelfHighlighter
    {
        private static readonly HashSet<string> HighlightDrinks = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, string[]> ByGuest = new(StringComparer.Ordinal);
        private static readonly List<(string Name, Rect Rect)> Rects = new();

        private static StorageMainPannel? _panel;
        private static GridLayoutGroup? _field;
        private static int _lastChildCount = -1;
        private static int _lastScreenW;
        private static int _lastScreenH;
        private static float _nextScan;
        private static bool _dirty = true;

        internal static void SetHighlights(string guestKey, IEnumerable<string>? drinks)
        {
            var arr = new List<string>();
            if (drinks != null)
            {
                foreach (var d in drinks)
                {
                    if (!string.IsNullOrWhiteSpace(d))
                        arr.Add(d.Trim());
                }
            }
            ByGuest[guestKey ?? string.Empty] = arr.ToArray();
            RebuildUnion();
        }

        internal static void RemoveGuest(string guestKey)
        {
            if (ByGuest.Remove(guestKey ?? string.Empty)) RebuildUnion();
        }

        private static void RebuildUnion()
        {
            HighlightDrinks.Clear();
            foreach (var pair in ByGuest)
            {
                foreach (var d in pair.Value) HighlightDrinks.Add(d);
            }

            _dirty = true;
            Rects.Clear();
            if (HighlightDrinks.Count == 0)
                _field = null;
        }

        internal static void Clear()
        {
            ByGuest.Clear();
            HighlightDrinks.Clear();
            Rects.Clear();
            _panel = null;
            _field = null;
            _lastChildCount = -1;
            _dirty = true;
        }

        /// <summary>
        /// 只在 OnGUI 的 Repaint 阶段画；不注册任何按钮，不消费鼠标事件。
        /// </summary>
        internal static void DrawIfOpen()
        {
            if (HighlightDrinks.Count == 0)
            {
                if (Rects.Count > 0) Rects.Clear();
                return;
            }

            var e = Event.current;
            if (e != null && e.type != EventType.Repaint) return;

            if (Time.unscaledTime < _nextScan)
            {
                DrawRects();
                return;
            }

            _nextScan = Time.unscaledTime + 0.4f;
            Refresh();
            DrawRects();
        }

        private static void Refresh()
        {
            if (_panel == null || !_panel.gameObject.activeInHierarchy)
            {
                _panel = UnityEngine.Object.FindObjectOfType<StorageMainPannel>();
                _field = null;
            }

            if (_panel == null)
            {
                Rects.Clear();
                return;
            }

            var other = _panel.OtherPannel;
            var field = other != null ? other.BeverageObjectField : null;
            if (field == null || !field.gameObject.activeInHierarchy)
            {
                Rects.Clear();
                _field = null;
                return;
            }

            var childCount = field.transform.childCount;
            var w = Screen.width;
            var h = Screen.height;
            if (!_dirty && field == _field && childCount == _lastChildCount &&
                w == _lastScreenW && h == _lastScreenH)
            {
                return;
            }

            _field = field;
            _lastChildCount = childCount;
            _lastScreenW = w;
            _lastScreenH = h;
            _dirty = false;

            Rects.Clear();
            for (var i = 0; i < childCount; i++)
            {
                var child = field.transform.GetChild(i);
                if (child == null || !child.gameObject.activeInHierarchy) continue;

                var rt = child as RectTransform;
                if (rt == null) continue;

                var name = ResolveDrinkName(child.gameObject);
                if (string.IsNullOrEmpty(name)) continue;

                if (!TryGetScreenRect(rt, out var rect)) continue;
                Rects.Add((name, rect));
            }
        }

        private static string ResolveDrinkName(GameObject cell)
        {
            // 优先用格子里的 TMP 文本；文本里可能带价格/等级，所以用包含匹配。
            var texts = cell.GetComponentsInChildren<TMP_Text>(true);
            for (var i = 0; i < texts.Length; i++)
            {
                var t = texts[i];
                if (t == null || string.IsNullOrWhiteSpace(t.text)) continue;
                var text = t.text.Trim();
                foreach (var drink in HighlightDrinks)
                {
                    if (drink.Length >= 2 && text.Contains(drink, StringComparison.Ordinal))
                        return drink;
                }
            }

            // 部分格子只有图标，没有文字：退回 GameObject 名。
            var goName = cell.name ?? string.Empty;
            foreach (var drink in HighlightDrinks)
            {
                if (drink.Length >= 2 && goName.Contains(drink, StringComparison.Ordinal))
                    return drink;
            }

            return string.Empty;
        }

        private static bool TryGetScreenRect(RectTransform rt, out Rect guiRect)
        {
            guiRect = default;
            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);

            var minX = float.MaxValue;
            var minY = float.MaxValue;
            var maxX = float.MinValue;
            var maxY = float.MinValue;

            for (var i = 0; i < 4; i++)
            {
                var p = RectTransformUtility.WorldToScreenPoint(null, corners[i]);
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.y < minY) minY = p.y;
                if (p.y > maxY) maxY = p.y;
            }

            var x = Mathf.Max(0f, minX);
            var yTop = Mathf.Min(Screen.height, maxY);
            var x2 = Mathf.Min(Screen.width, maxX);
            var yBottom = Mathf.Max(0f, minY);
            if (x2 - x < 4f || yTop - yBottom < 4f) return false;

            // IMGUI 的 y 轴向下：屏幕底边 = Screen.height - minY。
            guiRect = new Rect(x, Screen.height - yTop, x2 - x, yTop - yBottom);
            return true;
        }

        private static void DrawRects()
        {
            if (Rects.Count == 0) return;

            var old = GUI.color;
            GUI.color = new Color(0f, 1f, 0f, 0.3f);
            for (var i = 0; i < Rects.Count; i++)
            {
                var r = Rects[i].Rect;
                GUI.DrawTexture(r, Texture2D.whiteTexture);
            }
            GUI.color = old;
        }
    }
}
