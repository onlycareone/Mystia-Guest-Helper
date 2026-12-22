// SpellCardJudge.cs —— 按底层反汇编还原的稀客评分判定（坐下快照版）
//
// 依据：
//   E:\DSH_Project\MystiaGuestTag\docs\reverse\Evaluate-disassembly.md
//   E:\DSH_Project\_fetch\asm\Evaluate.asm
//   E:\DSH_Project\_fetch\asm\EvaluateUnderSparrowTune.asm
//   E:\DSH_Project\_fetch\asm\EvaluateOrder.asm
//
// 口径（2026-12-19 按游戏反汇编对齐）：
//   1) 只服务稀客；普通客人不进入本类。
//   2) 基础分与雀歌都逐标签按游戏代码计数：
//      - 基础分类似 GuestGroupController.Evaluate：菜/酒点单命中各 +1；
//        菜 tags 去掉点单菜标签、酒 tags 去掉点单酒标签后，逐 tag 先判喜好 +1，否则判厌恶 -1；
//        双命中 max(score,2)，双不中 clamp 0..1，单边命中 clamp 0..3。
//      - 雀歌类似 EvaluateUnderSparrowTune：菜、酒两侧分别遍历自己的全部标签，
//        命中该侧喜好 +1，否则命中该侧厌恶 -1；不罚未命中，也不合并菜酒标签。
//   3) 菜侧喜好/厌恶取 GuestGroupController.EvaluateLikeFoodTags / EvaluateHateFoodTags
//      （含 Normal/Special 控制器的回调覆盖）；酒侧反射读控制器 LikeBevTags / HateBevTags
//      （游戏 Evaluate 直接读 [this+0x160]/[this+0x170]），失败才回退 guest 数据。
//   5) 额外复刻 6 个仅按 foodId 判定的菜品彩蛋（Marisa/Remilia/Medicine/Yuuma/LunarPerson/Koishi）；
//      Momizi/Nitori 需读配方食材，暂不模拟；Boss/DLC 回调、Buff/计数/厨具均不预测。
//   4) 这里只计算游戏内可离线复现的确定性部分。EventManager.GetFinalEval 带有计数 Buff 消耗等
//      副作用（TryAlterCountedBuffValue）并且含随机改判，不能在推荐枚举里投机调用；
//      最终 Buff/摆件/厨具技能由游戏在真正上菜时结算，MOD 不预测、也不改写游戏状态。
//
// 说明：所有计分都是整数标签计数；WeightedTag.weight 只用于建立标签集合，不参与计分。

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GameData.Core.Collections;
using GameData.Core.Collections.NightSceneUtility;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using NightScene.EventUtility;
using NightScene.GuestManagementUtility;
using UnityEngine;

namespace MystiaGuestTag
{
    internal static class SpellCardJudge
    {
        internal const int NormalMax = 3;
        internal const int SpecialMax = 4;

        /// <summary>食物彩蛋对评分的确定性改判（GuestFoodEasterEggData.CheckEasterEgg 子类）。</summary>
        internal enum EasterEggRule
        {
            None = 0,
            Force4 = 1,
            Force3IfNot4 = 2,
            Force3 = 3,
            Force0 = 4,
        }

        /// <summary>一位稀客坐下时读一次的全部评分素材；之后只读这个对象。</summary>
        internal sealed class Snapshot
        {
            internal string StringId = string.Empty;
            internal int GuestId;
            internal bool IsSpecial;
            internal int Cap;
            internal bool Sparrow;

            internal HashSet<int> LikeFoodTags = new();
            internal HashSet<int> LikeBeverageTags = new();
            internal HashSet<int> HateFoodTags = new();
            internal HashSet<int> HateBeverageTags = new();

            internal EasterEggRule EggRule = EasterEggRule.None;
            internal int EggFoodId = -1;
        }

        internal readonly struct Result
        {
            internal readonly int Rating;
            internal readonly int Cap;
            internal readonly string Reason;

            /// <summary>保留字段供旧调用方编译；不在枚举里预测 GetFinalEval，恒为 false。</summary>
            internal readonly bool SpecialModified;

            internal Result(int rating, int cap, string reason, bool specialModified)
            {
                Rating = rating;
                Cap = cap;
                Reason = reason ?? string.Empty;
                SpecialModified = specialModified;
            }
        }

        private static readonly object Gate = new();
        private static readonly Dictionary<string, Snapshot> Snapshots = new(StringComparer.Ordinal);

        internal static float LastModifiedAt = -999f;

        internal static bool WasModifiedRecently(float seconds = 2f)
            => Time.unscaledTime - LastModifiedAt <= seconds;

        internal static void TouchModified() => LastModifiedAt = Time.unscaledTime;

        // ── 坐下快照 ────────────────────────────────────────────────────────

        /// <summary>
        /// 稀客坐下时调用；同一 guest+controller 只读一次数组。
        /// 重复调用直接返回已有快照，不产生任何底层读取。
        /// </summary>
        internal static Snapshot Capture(SpecialGuest guest, GuestGroupController? controller)
        {
            var key = KeyOf(guest, controller);
            lock (Gate)
            {
                if (Snapshots.TryGetValue(key, out var existing)) return existing;
            }

            var snapshot = Build(guest, controller);
            lock (Gate)
            {
                Snapshots[key] = snapshot;
            }

            return snapshot;
        }

        /// <summary>UI/枚举只允许调用这个；没有快照说明还没坐下，返回 false，不补读。</summary>
        internal static bool TryGet(SpecialGuest? guest, GuestGroupController? controller, out Snapshot snapshot)
        {
            snapshot = null!;
            if (guest == null || guest.Pointer == IntPtr.Zero) return false;

            var key = KeyOf(guest, controller);
            lock (Gate)
            {
                return Snapshots.TryGetValue(key, out snapshot!);
            }
        }

        internal static void Forget(string stringId)
        {
            if (string.IsNullOrEmpty(stringId)) return;
            lock (Gate)
            {
                List<string>? remove = null;
                foreach (var pair in Snapshots)
                {
                    if (!string.Equals(pair.Value.StringId, stringId, StringComparison.Ordinal)) continue;
                    (remove ??= new List<string>()).Add(pair.Key);
                }

                if (remove == null) return;
                foreach (var key in remove) Snapshots.Remove(key);
            }
        }

        internal static void ClearSnapshots()
        {
            lock (Gate) Snapshots.Clear();
        }

        private static string KeyOf(SpecialGuest guest, GuestGroupController? controller)
            => guest.Pointer.ToInt64().ToString("X") + "|" +
               (controller == null ? "0" : controller.Pointer.ToInt64().ToString("X")) + "|" +
               SafeId(guest);

        private static Snapshot Build(SpecialGuest guest, GuestGroupController? controller)
        {
            var snapshot = new Snapshot
            {
                StringId = SafeString(() => guest.stringId),
                GuestId = SafeId(guest),
                IsSpecial = controller == null ||
                            SafeControllType(controller) == GuestsManager.GuestType.Special,
            };

            snapshot.Cap = snapshot.IsSpecial ? SpecialMax : NormalMax;

            // 游戏 Evaluate 的菜侧喜好/厌恶走控制器的虚属性，可能是回调覆盖后的集合；
            // 读不到才退回 SpecialGuest 原始数组，不能直接用原始数组冒充运行时集合。
            snapshot.LikeFoodTags = ReadFoodLikeTags(guest, controller);
            snapshot.HateFoodTags = ReadFoodHateTags(guest, controller);

            // 酒侧在游戏里直接读控制器字段 +0x160/+0x170：Special 构造时由
            // LikeBevTagUnfolded / HateBevTag(reaction) 生成，受控态还会交换菜侧数组；
            // Normal 则固定是 Array.Empty<int>()。不能再读 guest 原始权重数组冒充。
            snapshot.LikeBeverageTags = ReadControllerTags(controller, "LikeBevTags", "<LikeBevTags>k__BackingField")
                                        ?? ReadBeverageLikeFallback(guest);
            snapshot.HateBeverageTags = ReadControllerTags(controller, "HateBevTags", "<HateBevTags>k__BackingField")
                                        ?? ToSetEnumerable(() => guest.HateBevTag);

            snapshot.Sparrow = snapshot.IsSpecial && IsSparrowActive();
            ReadEasterEgg(guest, snapshot);

            Diag.DbgSb(() =>
                $"{HarmonyTag} 坐下快照 [{snapshot.StringId}]：Id={snapshot.GuestId} " +
                $"special={snapshot.IsSpecial} cap={snapshot.Cap} sparrow={snapshot.Sparrow} " +
                $"foodLike={snapshot.LikeFoodTags.Count}/foodHate={snapshot.HateFoodTags.Count} " +
                $"bevLike={snapshot.LikeBeverageTags.Count}/bevHate={snapshot.HateBeverageTags.Count} " +
                $"egg={snapshot.EggRule}/{snapshot.EggFoodId}");

            return snapshot;
        }

        private static void ReadEasterEgg(SpecialGuest guest, Snapshot snapshot)
        {
            try
            {
                var egg = guest.GuestFoodEasterEggData;
                if (egg == null || egg.Pointer == IntPtr.Zero) return;

                snapshot.EggFoodId = egg.foodId;
                snapshot.EggRule = egg.GetType().Name switch
                {
                    "MarisaFoodEasterEggData" => EasterEggRule.Force4,
                    "RemiliaFoodEasterEggData" => EasterEggRule.Force4,
                    "MedicineFoodEasterEggData" => EasterEggRule.Force3IfNot4,
                    "YuumaFoodEasterEggData" => EasterEggRule.Force3,
                    "LunarPersonFoodEasterEggData" => EasterEggRule.Force0,
                    "KoishiFoodEasterEggData" => EasterEggRule.Force0,
                    _ => EasterEggRule.None,
                };
            }
            catch
            {
                snapshot.EggRule = EasterEggRule.None;
                snapshot.EggFoodId = -1;
            }
        }

        private static HashSet<int>? ReadControllerTags(
            GuestGroupController? controller,
            string propertyName,
            string backingFieldName)
        {
            if (controller == null) return null;
            try
            {
                var type = typeof(GuestGroupController);
                var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                var property = type.GetProperty(propertyName, flags);
                if (property != null)
                {
                    var value = property.GetValue(controller);
                    var parsed = TryToIntSet(value);
                    if (parsed != null) return parsed;
                }

                var method = type.GetMethod("get_" + propertyName, flags, null, Type.EmptyTypes, null);
                if (method != null)
                {
                    var value = method.Invoke(controller, null);
                    var parsed = TryToIntSet(value);
                    if (parsed != null) return parsed;
                }

                var field = type.GetField(backingFieldName, flags);
                if (field != null)
                {
                    var value = field.GetValue(controller);
                    var parsed = TryToIntSet(value);
                    if (parsed != null) return parsed;
                }
            }
            catch
            {
                // 反射读不到走 guest 回退；普通客的空数组需要保留，不能误当失败。
            }

            return null;
        }

        private static HashSet<int>? TryToIntSet(object? value)
        {
            if (value == null) return null;
            if (value is IEnumerable seq && value is not string)
            {
                var set = new HashSet<int>();
                foreach (var item in seq)
                {
                    if (item is int intValue) set.Add(intValue);
                }

                return set;
            }

            return null;
        }

        private static HashSet<int> ReadBeverageLikeFallback(SpecialGuest guest)
        {
            try
            {
                var values = guest.LikeBevTagUnfolded;
                if (values != null) return ToSet(values);
            }
            catch
            {
            }

            return ReadWeights(() => guest.likeBevTag);
        }

        private static HashSet<int> ReadFoodLikeTags(SpecialGuest guest, GuestGroupController? controller)
        {
            if (controller != null)
            {
                try
                {
                    var values = controller.EvaluateLikeFoodTags;
                    if (values != null) return ToSet(values);
                }
                catch
                {
                    // 控制器回调读取失败：退回原始数组。
                }
            }

            return ReadWeights(() => guest.likeFoodTag);
        }

        private static HashSet<int> ReadFoodHateTags(SpecialGuest guest, GuestGroupController? controller)
        {
            if (controller != null)
            {
                try
                {
                    var values = controller.EvaluateHateFoodTags;
                    if (values != null) return ToSet(values);
                }
                catch
                {
                    // 控制器回调读取失败：退回原始数组。
                }
            }

            return ToSet(() => guest.HateFoodTagOriginal);
        }

        private static HashSet<int> ReadWeights(
            Func<Il2CppReferenceArray<SpecialGuest.WeightedTag>> get)
        {
            var result = new HashSet<int>();
            try
            {
                var tags = get();
                if (tags == null) return result;

                foreach (var tag in tags)
                {
                    if (tag == null) continue;
                    result.Add(tag.tagId);
                }
            }
            catch
            {
                // 读不到就空表；评分会自然降级，但不会伪造权重。
            }

            return result;
        }

        private static HashSet<int> ToSet(Func<Il2CppStructArray<int>> get)
        {
            var result = new HashSet<int>();
            try
            {
                var values = get();
                if (values == null) return result;
                foreach (var value in values) result.Add(value);
            }
            catch
            {
            }

            return result;
        }

        private static HashSet<int> ToSet(int[]? values)
        {
            var result = new HashSet<int>();
            if (values == null) return result;
            foreach (var value in values) result.Add(value);
            return result;
        }

        private static HashSet<int> ToSetEnumerable(Func<Il2CppSystem.Collections.Generic.IEnumerable<int>> get)
        {
            var result = new HashSet<int>();
            try
            {
                var values = get();
                if (values == null) return result;
                var array = Il2CppSystem.Linq.Enumerable.ToArray(values);
                foreach (var value in array) result.Add(value);
            }
            catch
            {
            }

            return result;
        }

        // ── 计分 ────────────────────────────────────────────────────────────

        /// <summary>
        /// 对应 GuestGroupController.Evaluate 的确定性基础分（已写入点单命中/单边封顶规则）。
        /// 返回的是 0..4 规范化之后的值；调用前需保证 foodOrderTag / beverageOrderTag 是原始点单标签
        /// （没有该侧点单时游戏传 -1，这里也按 -1 参与 Contains 判定，照搬反汇编）。
        /// </summary>
        internal static int ScoreBase(
            Snapshot snapshot,
            IReadOnlyCollection<int> foodTags,
            IReadOnlyCollection<int> beverageTags,
            int foodOrderTag,
            int beverageOrderTag)
        {
            if (snapshot == null) return 0;

            var score = ScoreBaseFood(snapshot, foodTags, foodOrderTag, out var foodMatch) +
                        ScoreBaseBeverage(snapshot, beverageTags, beverageOrderTag, out var beverageMatch);

            if (foodMatch && beverageMatch)
            {
                if (score < 2) score = 2;
            }
            else if (!foodMatch && !beverageMatch)
            {
                score = Clamp(score, 0, 1);
            }
            else
            {
                score = Clamp(score, 0, 3);
            }

            return Clamp(score, 0, 4);
        }

        /// <summary>基础分菜侧（含点单命中 +1、排除点单标签后的喜好/厌恶逐标签计数）。</summary>
        internal static int ScoreBaseFood(
            Snapshot snapshot,
            IReadOnlyCollection<int> foodTags,
            int foodOrderTag,
            out bool match)
        {
            match = Contains(foodTags, foodOrderTag);
            if (snapshot == null) return 0;

            var score = match ? 1 : 0;
            foreach (var tag in foodTags)
            {
                if (tag == foodOrderTag) continue;
                if (snapshot.LikeFoodTags.Contains(tag)) score += 1;
                else if (snapshot.HateFoodTags.Contains(tag)) score -= 1;
            }

            return score;
        }

        /// <summary>基础分酒侧（含点单命中 +1、排除点单标签后的喜好/厌恶逐标签计数）。</summary>
        internal static int ScoreBaseBeverage(
            Snapshot snapshot,
            IReadOnlyCollection<int> beverageTags,
            int beverageOrderTag,
            out bool match)
        {
            match = Contains(beverageTags, beverageOrderTag);
            if (snapshot == null) return 0;

            var score = match ? 1 : 0;
            foreach (var tag in beverageTags)
            {
                if (tag == beverageOrderTag) continue;
                if (snapshot.LikeBeverageTags.Contains(tag)) score += 1;
                else if (snapshot.HateBeverageTags.Contains(tag)) score -= 1;
            }

            return score;
        }

        /// <summary>雀歌菜侧：遍历菜的全部标签，喜好 +1，否则厌恶 -1；未命中不扣分。</summary>
        internal static int ScoreSparrowFood(Snapshot snapshot, IReadOnlyCollection<int> foodTags)
        {
            if (snapshot == null) return 0;

            var score = 0;
            foreach (var tag in foodTags)
            {
                if (snapshot.LikeFoodTags.Contains(tag)) score += 1;
                else if (snapshot.HateFoodTags.Contains(tag)) score -= 1;
            }

            return score;
        }

        /// <summary>雀歌酒侧：遍历酒的全部标签，喜好 +1，否则厌恶 -1；未命中不扣分。</summary>
        internal static int ScoreSparrowBeverage(Snapshot snapshot, IReadOnlyCollection<int> beverageTags)
        {
            if (snapshot == null) return 0;

            var score = 0;
            foreach (var tag in beverageTags)
            {
                if (snapshot.LikeBeverageTags.Contains(tag)) score += 1;
                else if (snapshot.HateBeverageTags.Contains(tag)) score -= 1;
            }

            return score;
        }

        /// <summary>
        /// 对应 EvaluateUnderSparrowTune：菜、酒分别遍历自己全部标签，
        /// 命中本侧喜好 +1，否则命中本侧厌恶 -1；不罚未命中，不合并菜酒标签。
        /// </summary>
        internal static int ScoreSparrow(
            Snapshot snapshot,
            IReadOnlyCollection<int> foodTags,
            IReadOnlyCollection<int> beverageTags)
        {
            if (snapshot == null) return 0;
            return Clamp(
                ScoreSparrowFood(snapshot, foodTags) + ScoreSparrowBeverage(snapshot, beverageTags),
                0, 4);
        }

        /// <summary>
        /// 最终判定：只算确定性部分（基础分或雀歌），规范化到 0..4，再套食物彩蛋。
        /// 不调用 EventManager.GetFinalEval，原因见文件头第 4 条。
        /// </summary>
        internal static Result Judge(
            Snapshot snapshot,
            IReadOnlyCollection<int> foodTags,
            IReadOnlyCollection<int> beverageTags,
            int foodOrderTag,
            int beverageOrderTag,
            int foodId = -1)
        {
            // [系统级死规则，不可修改] 普通路人彻底无视。
            if (snapshot == null || !snapshot.IsSpecial)
                return new Result(0, 0, "普通客人跳过", false);

            var cap = Math.Min(snapshot.Cap, SpecialMax);
            int rating;
            string reason;
            if (snapshot.Sparrow)
            {
                rating = Clamp(ScoreSparrow(snapshot, foodTags, beverageTags), 0, 4);
                reason = $"雀歌分 {rating}（游戏 EvaluateUnderSparrowTune 口径）";
            }
            else
            {
                rating = Clamp(ScoreBase(snapshot, foodTags, beverageTags, foodOrderTag, beverageOrderTag), 0, 4);
                reason = $"基础分 {rating}（游戏 Evaluate 口径）";
            }

            if (rating > cap) rating = cap;

            var eggRating = ApplyEasterEgg(snapshot, rating, foodId);
            if (eggRating != rating)
            {
                rating = eggRating;
                reason += $"→彩蛋改判 {rating}";
            }

            return new Result(rating, cap, reason, false);
        }

        /// <summary>
        /// 对应 EvaluateOrder 在 TryOverride 之后的 GuestFoodEasterEggData.CheckEasterEgg。
        /// 目前只复刻 6 个纯 foodId 判定的子类；Momizi/Nitori 的配方/Modifier 条件尚未复刻。
        /// </summary>
        internal static int ApplyEasterEgg(Snapshot snapshot, int rating, int foodId)
        {
            if (snapshot == null || foodId < 0) return rating;
            if (snapshot.EggRule == EasterEggRule.None) return rating;
            if (snapshot.EggFoodId != foodId) return rating;

            return snapshot.EggRule switch
            {
                EasterEggRule.Force4 => 4,
                EasterEggRule.Force3IfNot4 => rating >= 4 ? 4 : 3,
                EasterEggRule.Force3 => 3,
                EasterEggRule.Force0 => 0,
                _ => rating,
            };
        }

        private static bool Contains(IReadOnlyCollection<int>? tags, int tag)
        {
            if (tags == null) return false;
            if (tags is HashSet<int> set) return set.Contains(tag);
            foreach (var value in tags)
                if (value == tag) return true;
            return false;
        }

        private static bool IsSparrowActive()
        {
            try
            {
                var events = EventManager.Instance;
                return events != null && events.ShouldEvaluateUnderSparrowTune;
            }
            catch
            {
                return false;
            }
        }

        private static GuestsManager.GuestType SafeControllType(GuestGroupController controller)
        {
            try
            {
                return controller.ControllType;
            }
            catch
            {
                return GuestsManager.GuestType.Special;
            }
        }

        private static int SafeId(SpecialGuest guest)
        {
            try
            {
                return guest.Id;
            }
            catch
            {
                return -1;
            }
        }

        private static string SafeString(Func<string> get)
        {
            try
            {
                return get() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static int Clamp(int value, int min, int max)
            => value < min ? min : value > max ? max : value;

        private const string HarmonyTag = "[GuestTag]";
    }
}
