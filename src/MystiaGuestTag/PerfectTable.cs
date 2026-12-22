using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BepInEx;

namespace MystiaGuestTag
{
    /// <summary>
    /// 完美符卡查表（PerfectCombo.json）：由 tools/build_perfect_table.py 从本地扒下来的小助手数据生成。
    /// 用户 m11645 要求：能查表就直接查表，不要每次都做动态评分；查不到 / 做不出来才退回动态逻辑。
    /// 文件结构：{ "guests": { "<名字>": { "combos": [ { Food, FoodPrice, Cooker, Main[], Extra[], Drink, DrinkPrice, Total, Hits } ] } } }
    /// Main 是主料（豆腐+辣椒），Extra 是加料；两者绝不混用。
    /// </summary>
    internal static class PerfectTable
    {
        internal readonly struct Combo
        {
            internal readonly string Food;
            internal readonly int FoodPrice;
            internal readonly string Cooker;
            internal readonly string[] Main;
            internal readonly string[] Extra;
            internal readonly string Drink;
            internal readonly int DrinkPrice;

            internal Combo(string food, int foodPrice, string cooker, string[] main, string[] extra, string drink, int drinkPrice)
            {
                Food = food;
                FoodPrice = foodPrice;
                Cooker = cooker;
                Main = main;
                Extra = extra;
                Drink = drink;
                DrinkPrice = drinkPrice;
            }
        }

        private static readonly Dictionary<string, List<Combo>> Table = new(StringComparer.Ordinal);
        private static bool _loaded;

        internal static bool Ready => _loaded && Table.Count > 0;
        internal static int GuestCount => Table.Count;

        /// <summary>读 PerfectCombo.json：先 config 目录，再插件目录。</summary>
        internal static void Load()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var candidates = new[]
                {
                    Path.Combine(Paths.ConfigPath, "PerfectCombo.json"),
                    Path.Combine(Paths.PluginPath, "MystiaGuestTag", "PerfectCombo.json"),
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PerfectCombo.json"),
                };
                string? path = null;
                foreach (var c in candidates)
                {
                    if (File.Exists(c)) { path = c; break; }
                }
                if (path == null)
                {
                    Plugin.Logger.LogInfo("[GuestTag] 未找到 PerfectCombo.json（查表关闭，全部走动态评分）");
                    return;
                }

                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("guests", out var guests)) return;
                foreach (var guest in guests.EnumerateObject())
                {
                    if (!guest.Value.TryGetProperty("combos", out var combos)) continue;
                    var list = new List<Combo>();
                    foreach (var c in combos.EnumerateArray())
                    {
                        var food = c.TryGetProperty("Food", out var f) ? f.GetString() : null;
                        var drink = c.TryGetProperty("Drink", out var d) ? d.GetString() : null;
                        if (string.IsNullOrEmpty(food) || string.IsNullOrEmpty(drink)) continue;
                        var price = c.TryGetProperty("FoodPrice", out var fp) ? fp.GetInt32() : 0;
                        var dprice = c.TryGetProperty("DrinkPrice", out var dp) ? dp.GetInt32() : 0;
                        var cooker = c.TryGetProperty("Cooker", out var ck) ? (ck.GetString() ?? string.Empty) : string.Empty;
                        var main = new List<string>();
                        if (c.TryGetProperty("Main", out var mn) && mn.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var m in mn.EnumerateArray())
                            {
                                var name = m.GetString();
                                if (!string.IsNullOrEmpty(name)) main.Add(name!);
                            }
                        }
                        var extra = new List<string>();
                        if (c.TryGetProperty("Extra", out var ex) && ex.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var e in ex.EnumerateArray())
                            {
                                var name = e.GetString();
                                if (!string.IsNullOrEmpty(name)) extra.Add(name!);
                            }
                        }
                        list.Add(new Combo(food!, price, cooker, main.ToArray(), extra.ToArray(), drink!, dprice));
                    }
                    if (list.Count > 0) Table[guest.Name] = list;
                }
                Plugin.Logger.LogInfo($"[GuestTag] 完美查表已加载：{Table.Count} 位稀客（{path}）");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"[GuestTag] 完美查表读取失败：{e.Message}");
            }
        }

        /// <summary>按名字（stringId / 显示名 / 中文名）取该稀客的完美组合。</summary>
        /// <summary>遍历字典里所有稀客（自检用）：(stringId 键, 显示名, 配方列表)。</summary>
        internal static IEnumerable<(string Key, string Name, List<Combo> Combos)> All()
        {
            foreach (var pair in Table)
            {
                var name = pair.Key;
                var slash = name.IndexOf('/');
                if (slash >= 0 && slash + 1 < name.Length) name = name.Substring(slash + 1);
                yield return (pair.Key, name, pair.Value);
            }
        }

        internal static List<Combo>? Get(string stringId, string displayName)
        {
            if (!Ready) return null;
            if (!string.IsNullOrEmpty(stringId) && Table.TryGetValue(stringId, out var byId)) return byId;
            if (!string.IsNullOrEmpty(displayName))
            {
                if (Table.TryGetValue(displayName, out var byName)) return byName;
                foreach (var kv in Table)                       // 显示名可能带拼音/后缀，做一次包含匹配
                {
                    if (displayName.StartsWith(kv.Key, StringComparison.Ordinal) ||
                        displayName.Contains(kv.Key, StringComparison.Ordinal)) return kv.Value;
                }
            }
            return null;
        }
    }
}
