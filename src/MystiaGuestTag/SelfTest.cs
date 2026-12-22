/// <summary>
/// 白盒自检（用户 m11900）：进入营业后自动跑一次，不需要人看面板、不需要截图。
///
/// 做三件事：
///   1) 把游戏运行时的「已解锁菜谱 / 背包食材 / 背包酒水 / 台上厨具」导成
///      BepInEx/config/RuntimeSnapshot.json（可离线复算，不用再进游戏）；
///   2) 遍历 PerfectCombo.json 里每一组配方，用与正式推荐完全相同的门槛逐条判定，
///      统计「未解锁 / 游戏无此菜 / 库存未知 / 缺料或厨具 / 缺酒」各多少条；
///   3) 把结论写进 BepInEx/config/GuestTagSelfTest.json 并打一行 LogInfo。
///
/// 触发条件：RunTimeStorage.Recipes 非空（即已读档、能拿到运行时数据），
/// 每个进程只跑一次；失败的组合会列出前 20 条，方便直接定位。
/// </summary>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using GameData.Core.Collections;
using GameData.RunTime.Common;

namespace MystiaGuestTag
{
    internal static class SelfTest
    {
        private const string Tag = "[自检]";                                   // 日志前缀
        private static bool _done;                                             // 本进程是否已跑过
        private static float _nextCheck;                                       // 下次检查时间

        /// <summary>每帧轻量调用：数据没准备好就等，准备好了跑一次。</summary>
        internal static void Tick()
        {
            if (_done) return;                                                 // 只跑一次
            if (UnityEngine.Time.unscaledTime < _nextCheck) return;            // 2 秒一次，别每帧摸 IL2CPP
            _nextCheck = UnityEngine.Time.unscaledTime + 2f;

            try
            {
                var ids = RunTimeStorage.Recipes;                              // 读档后才有
                if (ids == null || ids.Count == 0) return;
            }
            catch { return; }                                                  // 没读档：下次再说

            // 新版推荐已改为实时评分，不再有 PerfectCombo.json；旧表自检跳过。
            if (!PerfectTable.Ready) { _done = true; return; }

            _done = true;
            try { Run(); }
            catch (Exception e) { Plugin.Logger.LogWarning($"{Tag} 自检异常：{e.GetType().Name}: {e.Message}"); }
        }

        /// <summary>真正的自检本体。</summary>
        internal static void Run()
        {
            // ── 1) 采运行时数据 ────────────────────────────────────────────────
            var unlocked = new Dictionary<int, string>();
            foreach (var id in RunTimeStorage.Recipes)
            {
                var name = RecipeName(id);
                if (!string.IsNullOrEmpty(name)) unlocked[id] = name!;
            }

            var stock = CollectStock(RunTimeStorage.Ingredients, IngredientName);
            var drinks = CollectStock(RunTimeStorage.Beverages, BeverageName);
            var cookers = CookwareFilter.Describe();

            var byName = new Dictionary<string, (int Id, Cooker.CookerType Cooker, int[] Ingredients)>(StringComparer.Ordinal);
            foreach (var pair in DataBaseCore.Recipes)
            {
                try
                {
                    var recipe = pair.Value;
                    var name = recipe?.Food?.Text?.Name;
                    if (string.IsNullOrEmpty(name)) continue;
                    var mains = new List<int>();
                    if (recipe!.Ingredients != null) foreach (var id in recipe.Ingredients) mains.Add(id);
                    byName[name!] = (pair.Key, recipe.CookerType, mains.ToArray());
                }
                catch { }
            }

            // ── 2) 逐条校验 PerfectCombo.json ──────────────────────────────────
            var reason = new int[5];                                           // 0 未解锁 1 无此菜 2 库存未知 3 缺料/厨具 4 缺酒
            var samples = new List<string>();
            var total = 0;

            foreach (var guest in PerfectTable.All())
            {
                foreach (var combo in guest.Combos)
                {
                    total++;
                    string? why = CheckOne(combo, unlocked, byName, stock, drinks, reason);
                    if (why != null && samples.Count < 20) samples.Add($"{guest.Name} · {combo.Food} · {why}");
                }
            }

            var bad = reason[0] + reason[1] + reason[2] + reason[3] + reason[4];
            var summary = $"{Tag} 稀客 {PerfectTable.GuestCount} 位 / 组合 {total} 条：可疑 {bad} 条" +
                          $"（未解锁 {reason[0]}，游戏无此菜 {reason[1]}，库存未知 {reason[2]}，缺料/缺厨具 {reason[3]}，缺酒 {reason[4]}）；" +
                          $"运行时：已解锁菜谱 {unlocked.Count}，背包食材 {stock.Count}，背包酒水 {drinks.Count}，厨具 [{cookers}]";

            Plugin.Logger.LogInfo(summary);
            foreach (var line in samples) Plugin.Logger.LogInfo($"{Tag} 可疑样本：{line}");

            // ── 3) 落盘：快照 + 报告 ──────────────────────────────────────────
            try
            {
                var dir = Paths.ConfigPath;
                File.WriteAllText(Path.Combine(dir, "RuntimeSnapshot.json"), BuildSnapshotJson(unlocked, stock, drinks, cookers, byName), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(dir, "GuestTagSelfTest.json"), BuildReportJson(total, reason, samples, summary), new UTF8Encoding(false));
                Plugin.Logger.LogInfo($"{Tag} 报告已写入 {dir}");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"{Tag} 写文件失败：{e.GetType().Name}: {e.Message}");
            }
        }

        /// <summary>与推荐器完全一致的判定：返回 null 表示这一条能推。</summary>
        private static string? CheckOne(PerfectTable.Combo combo,
            Dictionary<int, string> unlocked,
            Dictionary<string, (int Id, Cooker.CookerType Cooker, int[] Ingredients)> byName,
            Dictionary<string, int> stock,
            Dictionary<string, int> drinks,
            int[] reason)
        {
            if (!byName.TryGetValue(combo.Food, out var game)) { reason[1]++; return "游戏里没有这道菜"; }
            if (!unlocked.ContainsKey(game.Id)) { reason[0]++; return "未解锁"; }
            if (stock.Count == 0 || drinks.Count == 0) { reason[2]++; return "库存读不到"; }

            if (game.Cooker != Cooker.CookerType.Empty && !CookwareFilter.IsAnyAvailable(new[] { (int)game.Cooker }))
            { reason[3]++; return $"缺厨具 {CookwareFilter.DisplayName(game.Cooker)}"; }

            foreach (var mainId in game.Ingredients)
            {
                var name = IngredientName(mainId);
                if (string.IsNullOrEmpty(name) || !stock.ContainsKey(name!)) { reason[3]++; return $"缺主料 {name ?? mainId.ToString()}"; }
            }
            foreach (var extra in combo.Extra)
            {
                if (!stock.ContainsKey(extra)) { reason[3]++; return $"缺加料 {extra}"; }
            }
            if (!drinks.ContainsKey(combo.Drink)) { reason[4]++; return $"缺酒 {combo.Drink}"; }

            return null;
        }

        // ── 数据小工具 ────────────────────────────────────────────────────────
        private static Dictionary<string, int> CollectStock(Il2CppSystem.Collections.Generic.Dictionary<int, int>? src,
            Func<int, string?> nameOf)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            if (src == null) return result;
            foreach (var pair in src)
            {
                if (pair.Value <= 0) continue;
                var name = nameOf(pair.Key);
                if (string.IsNullOrEmpty(name)) continue;
                result[name!] = result.TryGetValue(name!, out var have) ? have + pair.Value : pair.Value;
            }
            return result;
        }

        private static string? RecipeName(int id)
        {
            try
            {
                var all = DataBaseCore.Recipes;
                if (all != null && all.ContainsKey(id)) return all[id]?.Food?.Text?.Name;
            }
            catch { }
            return null;
        }

        private static string? IngredientName(int id)
        {
            try
            {
                var all = DataBaseCore.Ingredients;
                if (all != null && all.ContainsKey(id)) return all[id]?.Text?.Name;
            }
            catch { }
            return null;
        }

        private static string? BeverageName(int id)
        {
            try
            {
                var all = DataBaseCore.Beverages;
                if (all != null && all.ContainsKey(id)) return all[id]?.Text?.Name;
            }
            catch { }
            return null;
        }

        // ── JSON 拼装（不引第三方库，字段少，手写足够）────────────────────────
        private static string BuildSnapshotJson(Dictionary<int, string> unlocked,
            Dictionary<string, int> stock, Dictionary<string, int> drinks, string cookers,
            Dictionary<string, (int Id, Cooker.CookerType Cooker, int[] Ingredients)> byName)
        {
            var sb = new StringBuilder();
            sb.Append("{\"generated\":\"").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("\",");
            sb.Append("\"cookers\":").Append(JsonString(cookers)).Append(",");
            sb.Append("\"unlocked\":").Append(JsonDictString(unlocked)).Append(",");
            sb.Append("\"ingredients\":").Append(JsonDictInt(stock)).Append(",");
            sb.Append("\"beverages\":").Append(JsonDictInt(drinks));
            sb.Append("}");
            return sb.ToString();
        }

        private static string BuildReportJson(int total, int[] reason, List<string> samples, string summary)
        {
            var sb = new StringBuilder();
            sb.Append("{\"generated\":\"").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("\",");
            sb.Append("\"combos\":").Append(total).Append(",");
            sb.Append("\"notUnlocked\":").Append(reason[0]).Append(",");
            sb.Append("\"noRecipe\":").Append(reason[1]).Append(",");
            sb.Append("\"stockUnknown\":").Append(reason[2]).Append(",");
            sb.Append("\"missingMaterialOrCooker\":").Append(reason[3]).Append(",");
            sb.Append("\"missingDrink\":").Append(reason[4]).Append(",");
            sb.Append("\"summary\":").Append(JsonString(summary)).Append(",");
            sb.Append("\"samples\":[");
            for (var i = 0; i < samples.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(JsonString(samples[i]));
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string JsonString(string? value)
        {
            var s = value ?? string.Empty;
            var sb = new StringBuilder("\"");
            foreach (var ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(ch); break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static string JsonDictString(Dictionary<int, string> map)
        {
            var sb = new StringBuilder("{");
            var first = true;
            foreach (var pair in map)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(pair.Key).Append("\":").Append(JsonString(pair.Value));
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static string JsonDictInt(Dictionary<string, int> map)
        {
            var sb = new StringBuilder("{");
            var first = true;
            foreach (var pair in map)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(JsonString(pair.Key)).Append(':').Append(pair.Value);
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static string JsonDict<TKey>(Dictionary<TKey, string> map) where TKey : notnull
        {
            var sb = new StringBuilder("{");
            var first = true;
            foreach (var pair in map)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(JsonString(pair.Key.ToString())).Append(':').Append(JsonString(pair.Value));
            }
            sb.Append('}');
            return sb.ToString();
        }
    }
}
