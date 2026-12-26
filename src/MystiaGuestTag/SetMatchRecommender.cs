// SetMatchRecommender.cs —— 官方评分的实时推荐入口
//
// 不再读 PerfectCombo.json，不再有“配方表”。每次按游戏运行时数据实时枚举：
//   已解锁菜谱 + 背包主料/加料 + 背包酒水 + 当前厨具 + 稀客喜好标签，
//   用 SuggestMealsEngine 按游戏反汇编口径算分（见 docs/reverse/Evaluate-disassembly.md），
//   只把确定性口径下 4 分（完美）的套餐按总价降序取前 5；不预测带副作用的 GetFinalEval。

using System;
using System.Collections.Generic;
using GameData.Core.Collections;
using GameData.Core.Collections.NightSceneUtility;
using GameData.CoreLanguage.Collections;
using GameData.RunTime.Common;
using NightScene.GuestManagementUtility;

namespace MystiaGuestTag
{
    internal static class SetMatchRecommender
    {
        internal readonly struct RecommendationResult
        {
            internal readonly string[] Items;
            internal readonly bool HasPreference;
            internal readonly string Label;

            private RecommendationResult(string[] items, bool hasPreference, string label)
            {
                Items = items ?? Array.Empty<string>();
                HasPreference = hasPreference;
                Label = label ?? string.Empty;
            }

            internal static readonly RecommendationResult NoPreference = new(Array.Empty<string>(), false, "无喜好数据");
            internal static readonly RecommendationResult NoMatch = new(Array.Empty<string>(), true, "无匹配");

            internal static RecommendationResult With(string[] items, string label)
                => new(items ?? Array.Empty<string>(), true, label ?? string.Empty);
        }

        internal const string InsufficientText = "[无可用完美套餐]";
        internal const string WaitingText = "[等待客人点单...]";
        private const string DataNotReadyText = "[数据未就绪] 运行时菜谱/库存/酒水尚未加载";

        private const int MaxTake = 5;
        private const float CacheSeconds = 2f;

        private sealed class Cached
        {
            internal float Time;
            internal string[] Foods = Array.Empty<string>();
            internal string FoodLabel = string.Empty;
            internal string[] Drinks = Array.Empty<string>();
            internal string[] HighlightDrinks = Array.Empty<string>();
            internal string Label = string.Empty;
            internal bool SpecialModified;
        }

        /// <summary>
        /// 点单状态锁：同一位客人、同一份气泡（菜/酒标签、预算、ControllType、
        /// 专属任务）只会算一次。之后 UI 永远返回这份结果，
        /// 直到气泡消失/换新单，才允许重算。
        /// </summary>
        private sealed class OrderLock
        {
            internal string Signature = string.Empty;
            internal RecommendationResult Food;
            internal RecommendationResult Beverage;
            internal string[] HighlightDrinks = Array.Empty<string>();
            internal bool SpecialModified;
        }

        private static readonly Dictionary<string, Cached> Cache = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, OrderLock> Locks = new(StringComparer.Ordinal);
        private static readonly HashSet<string> DiagLogged = new(StringComparer.Ordinal);

        internal static void Reset() => ClearCache();

        internal static void ClearCache()
        {
            Cache.Clear();
            Locks.Clear();
            DiagLogged.Clear();
            DrinkShelfHighlighter.Clear();
        }

        /// <summary>只清某位客人的状态锁；订单消失时调用。</summary>
        private static void ForgetLock(string guestKey)
        {
            if (!string.IsNullOrEmpty(guestKey)) Locks.Remove(guestKey);
        }

        /// <summary>
        /// 换单/上菜：把这位客人的状态锁与所有缓存一起作废。
        /// 第二单必须重新读气泡、重新算；任何旧结果都不允许复活。
        /// </summary>
        internal static void ClearGuest(string guestKey)
        {
            if (string.IsNullOrEmpty(guestKey)) return;

            Locks.Remove(guestKey);
            DrinkShelfHighlighter.RemoveGuest(guestKey);

            var prefix = guestKey + "|";
            var stale = new List<string>();
            foreach (var key in Cache.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal)) stale.Add(key);
            }
            for (var i = 0; i < stale.Count; i++) Cache.Remove(stale[i]);
        }

        private static string BuildLockSignature(
            int requestFoodTag, int requestBeverageTag, int budget,
            bool special, string? taskDish, int taskPrice, long orderToken,
            int taskFoodId, int taskBeverageId, bool workMission, bool orderKnown)
        {
            // 只放“这份气泡的固有输入”。Sparrow / 库存变化
            // 都不参与签名：只要气泡还在，就不允许因为后台状态变化而跳变。
            // orderToken = 当前订单对象指针：第二单即使标签相同，也绝不会复用第一单的锁。
            return string.Join("|",
                requestFoodTag,
                requestBeverageTag,
                budget,
                special ? 1 : 0,
                taskDish ?? string.Empty,
                taskPrice,
                taskFoodId,
                taskBeverageId,
                orderToken,
                workMission ? 1 : 0,
                orderKnown ? 1 : 0,
                Math.Clamp(GuestTagConfig.GetCombos(), 1, MaxTake));
        }

        private static bool TryGetLock(string guestKey, string signature, out OrderLock? locked)
        {
            if (Locks.TryGetValue(guestKey, out var existing) && existing.Signature == signature)
            {
                locked = existing;
                return true;
            }

            if (existing != null) Locks.Remove(guestKey);
            locked = null;
            return false;
        }

        private static void StoreLock(
            string guestKey, string signature,
            RecommendationResult food, RecommendationResult beverage,
            string[] highlightDrinks, bool specialModified)
        {
            if (string.IsNullOrEmpty(guestKey)) return;
            Locks[guestKey] = new OrderLock
            {
                Signature = signature,
                Food = food,
                Beverage = beverage,
                HighlightDrinks = highlightDrinks ?? Array.Empty<string>(),
                SpecialModified = specialModified,
            };
        }

        internal static void Recommend(
            SpecialGuest? guest,
            string stringId,
            string displayName,
            int budget,
            int requestFoodTag,
            bool orderKnown,
            int requestBeverageTag,
            out RecommendationResult food,
            out RecommendationResult beverage)
            => Recommend(guest, stringId, displayName, budget, requestFoodTag, orderKnown,
                requestBeverageTag, null, null, 0, 0L, 0, 0, null, 0, false, out food, out beverage);

        internal static void Recommend(
            SpecialGuest? guest,
            string stringId,
            string displayName,
            int budget,
            int requestFoodTag,
            bool orderKnown,
            int requestBeverageTag,
            GuestGroupController? controller,
            string? taskDish,
            int taskPrice,
            long orderToken,
            int taskFoodId,
            int taskBeverageId,
            string? taskBeverageName,
            int taskBeveragePrice,
            bool workMission,
            out RecommendationResult food,
            out RecommendationResult beverage)
        {
            food = RecommendationResult.NoMatch;
            beverage = RecommendationResult.NoMatch;
            var guestKey = stringId ?? displayName ?? string.Empty;

            // 任务书专属委托可能先于酒吧点单出现：此时也必须优先展示任务菜。
            // 评分只在拿到真实点单标签后计算命中/加分（未点单不按 -1 标签伪装命中）。
            var hasWorkMissionTask = workMission && !string.IsNullOrWhiteSpace(taskDish);
            if (!orderKnown && !hasWorkMissionTask)
            {
                ForgetLock(guestKey);
                DrinkShelfHighlighter.RemoveGuest(guestKey);
                food = RecommendationResult.With(new[] { WaitingText }, "等待点单");
                beverage = RecommendationResult.With(new[] { WaitingText }, "等待点单");
                return;
            }

            // [系统级死规则，不可修改] 只服务稀客：普通路人连运行时表/标签数组都不碰。
            if (controller != null &&
                controller.ControllType != GuestsManager.GuestType.Special)
            {
                ForgetLock(guestKey);
                DrinkShelfHighlighter.RemoveGuest(guestKey);
                food = RecommendationResult.With(Array.Empty<string>(), "普通客人跳过");
                beverage = RecommendationResult.With(Array.Empty<string>(), "普通客人跳过");
                return;
            }

            // 先看状态锁：同一份气泡只认第一次算出的结果。
            // 气泡还在时，库存/活动/雀歌/缓存过期都不允许让套餐 A→B 跳变。
            var take = Math.Clamp(GuestTagConfig.GetCombos(), 1, MaxTake);
            var specialFlag = controller == null ||
                              controller.ControllType == GuestsManager.GuestType.Special;
            var lockSignature = BuildLockSignature(requestFoodTag, requestBeverageTag, budget,
                specialFlag, taskDish, taskPrice, orderToken, taskFoodId, taskBeverageId, workMission, orderKnown);
            if (TryGetLock(guestKey, lockSignature, out var locked) && locked != null)
            {
                if (locked.SpecialModified) SpellCardJudge.TouchModified();
                DrinkShelfHighlighter.SetHighlights(guestKey, locked.HighlightDrinks);
                food = locked.Food;
                beverage = locked.Beverage;
                return;
            }

            // ═══════════════════════════════════════════════════════════════════
            // 气泡专属任务：NormalOrder 指定一道具体菜 + 具体酒。
            // 优先按游戏真实 NormalOrder 分支评分：菜/酒精确命中 2 分，
            // 加料新增标签命中喜好 +1（基础上限 3；4 分只来自彩蛋等结算机制）。
            // 不再显示无来源的“必点/完美”；只有在能精确评出时才算配酒与加料。
            // ═══════════════════════════════════════════════════════════════════
            if (!string.IsNullOrWhiteSpace(taskDish))
            {
                var taskReason = string.Empty;
                var hasTaskSnapshot = SpellCardJudge.TryGet(guest, controller, out var taskSnapshot);
                List<SuggestMealsEngine.Meal>? taskMeals = null;
                var taskOk = false;
                if (hasTaskSnapshot)
                {
                    taskOk = workMission
                        ? SuggestMealsEngine.TryRecommendWorkMission(
                            guest, controller, taskSnapshot!, budget, requestFoodTag, requestBeverageTag,
                            orderKnown, taskDish!, taskPrice, taskFoodId,
                            out taskMeals, out taskReason, out _, out _)
                        : SuggestMealsEngine.TryRecommendTask(
                            guest, controller, taskSnapshot!, budget, taskDish!, taskPrice, taskFoodId,
                            taskBeverageId, taskBeverageName ?? string.Empty, taskBeveragePrice,
                            out taskMeals, out taskReason, out _, out _);
                }
                try
                {
                    Plugin.Logger.LogInfo(
                        $"[GuestTag] {(workMission ? "任务书" : "气泡")}专属任务推荐：客人#{taskSnapshot?.GuestId ?? guest.Id} " +
                        $"菜={taskDish}#{taskFoodId}(¥{taskPrice}) 酒={taskBeverageName}#{taskBeverageId}(¥{taskBeveragePrice}) " +
                        $"预算={budget} 快照={hasTaskSnapshot} " +
                        $"成功={taskOk && taskMeals != null && taskMeals.Count > 0} 原因={taskReason}");
                }
                catch { }
                // 任务菜之后继续列普通 4 分完美套餐：任务菜必须第一条，
                // 但不应把面板变成只有一条。普通列表仍走引擎真实评分，
                // 只取预算内、评分 >=4 且与任务菜同名的条目去重。
                List<SuggestMealsEngine.Meal>? extraMeals = null;
                if (hasTaskSnapshot && orderKnown)
                {
                    try
                    {
                        if (SuggestMealsEngine.TryRecommend(guest, controller, taskSnapshot!, budget,
                                requestFoodTag, requestBeverageTag, true,
                                out var normalMeals, out _, out _, out _) && normalMeals != null)
                        {
                            extraMeals = normalMeals;
                        }
                    }
                    catch (Exception e)
                    {
                        Diag.DbgSb(() => "[GuestTag] 专属任务附带完美套餐失败：" + e.GetType().Name + ": " + e.Message);
                    }
                }
                if (taskOk && taskMeals != null && taskMeals.Count > 0)
                {
                    var meal = taskMeals[0];
                    var taskResultFoods = new List<string> { FormatFood(meal) + " [⭐ 专属任务必点]" };
                    var taskResultDrinks = new List<string> { FormatDrink(meal) };
                    var taskResultHighlightSet = new HashSet<string>(StringComparer.Ordinal);
                    if (meal.Perfect && !string.IsNullOrWhiteSpace(meal.DrinkName))
                        taskResultHighlightSet.Add(meal.DrinkName.Trim());
                    if (extraMeals != null)
                    {
                        foreach (var extra in extraMeals)
                        {
                            if (taskResultFoods.Count >= take) break;
                            if (extra == null || extra.Rating < 4) continue;
                            if (budget > 0 && extra.Total > budget) continue;
                            if (string.Equals(extra.FoodName, meal.FoodName, StringComparison.OrdinalIgnoreCase)) continue;
                            taskResultFoods.Add(FormatFood(extra));
                            taskResultDrinks.Add(FormatDrink(extra));
                            if (extra.Perfect && !string.IsNullOrWhiteSpace(extra.DrinkName))
                                taskResultHighlightSet.Add(extra.DrinkName.Trim());
                        }
                    }
                    var taskResultHighlights = new string[taskResultHighlightSet.Count];
                    taskResultHighlightSet.CopyTo(taskResultHighlights);
                    food = RecommendationResult.With(taskResultFoods.ToArray(), "⭐ 专属任务");
                    beverage = RecommendationResult.With(taskResultDrinks.ToArray(), "专属任务配酒");
                    if (taskResultHighlights.Length > 0)
                        DrinkShelfHighlighter.SetHighlights(guestKey, taskResultHighlights);
                    else
                        DrinkShelfHighlighter.RemoveGuest(guestKey);
                    LogOnce(displayName, taskResultFoods.Count, "专属任务",
                        taskReason + (taskResultFoods.Count > 1 ? $"；附 {taskResultFoods.Count - 1} 条 4 分完美套餐" : string.Empty));
                    StoreLock(guestKey, lockSignature, food, beverage, taskResultHighlights, false);
                    return;
                }

                var taskFood = taskPrice > 0
                    ? $"{taskDish} (¥{taskPrice}) [⭐ 专属任务必点]"
                    : $"{taskDish} [⭐ 专属任务必点]";
                var taskFoodsLegacy = new List<string> { taskFood };
                var legacyHighlightSet = new HashSet<string>(StringComparer.Ordinal);

                var remaining = budget > 0
                    ? Math.Max(0, budget - Math.Max(0, taskPrice))
                    : int.MaxValue;
                var taskDrinks = new List<string>();
                if (TryPickAffordableDrink(remaining, out var drinkName, out var drinkPrice))
                {
                    taskDrinks.Add($"{drinkName} (¥{drinkPrice})");
                }
                else
                {
                    taskDrinks.Add("不配酒（剩余预算不足）");
                }

                if (extraMeals != null)
                {
                    foreach (var extra in extraMeals)
                    {
                        if (taskFoodsLegacy.Count >= take) break;
                        if (extra == null || extra.Rating < 4) continue;
                        if (budget > 0 && extra.Total > budget) continue;
                        if (string.Equals(extra.FoodName, taskDish, StringComparison.OrdinalIgnoreCase)) continue;
                        taskFoodsLegacy.Add(FormatFood(extra));
                        taskDrinks.Add(FormatDrink(extra));
                        if (extra.Perfect && !string.IsNullOrWhiteSpace(extra.DrinkName))
                            legacyHighlightSet.Add(extra.DrinkName.Trim());
                    }
                }
                var legacyHighlights = new string[legacyHighlightSet.Count];
                legacyHighlightSet.CopyTo(legacyHighlights);

                food = RecommendationResult.With(taskFoodsLegacy.ToArray(), "⭐ 专属任务");
                beverage = RecommendationResult.With(taskDrinks.ToArray(), "专属任务配酒");
                if (legacyHighlights.Length > 0)
                    DrinkShelfHighlighter.SetHighlights(guestKey, legacyHighlights);
                else
                    DrinkShelfHighlighter.RemoveGuest(guestKey);
                LogOnce(displayName, taskFoodsLegacy.Count, "专属任务",
                    $"任务菜={taskDish}；剩余预算 ¥{(budget > 0 ? remaining : -1)}；配酒={taskDrinks[0]}" +
                    (taskFoodsLegacy.Count > 1 ? $"；附 {taskFoodsLegacy.Count - 1} 条 4 分完美套餐" : string.Empty));
                StoreLock(guestKey, lockSignature, food, beverage, legacyHighlights, false);
                return;
            }

            // UI/枚举只读坐下快照；没有快照说明还没 Capture，绝不在渲染时补读数组。
            // 注意：专属任务分支必须在这之前，否则“无快照/无 4 分”会把任务菜一起吞掉。
            if (!SpellCardJudge.TryGet(guest, controller, out var snapshot))
            {
                DrinkShelfHighlighter.RemoveGuest(guestKey);
                food = RecommendationResult.With(new[] { DataNotReadyText }, "数据未就绪");
                beverage = RecommendationResult.With(new[] { DataNotReadyText }, "数据未就绪");
                return;
            }

            var key = guestKey + "|" + (displayName ?? string.Empty) + "|" +
                      requestFoodTag + "|" + requestBeverageTag + "|" + take + "|" +
                      (workMission ? "W" : "N") + "|" +
                      "O" + orderToken + "|" +
                      "B" + budget + "|" +
                      (specialFlag ? 1 : 0) + "|" +
                      (snapshot.Sparrow ? 1 : 0) + "|" +
                      (taskDish ?? string.Empty) + "#" + taskPrice;

            if (Cache.TryGetValue(key, out var cached) &&
                UnityEngine.Time.unscaledTime - cached.Time < CacheSeconds)
            {
                if (cached.SpecialModified) SpellCardJudge.TouchModified();
                DrinkShelfHighlighter.SetHighlights(guestKey, cached.HighlightDrinks);
                food = RecommendationResult.With(cached.Foods, cached.FoodLabel);
                beverage = RecommendationResult.With(cached.Drinks, cached.Label);
                return;
            }

            List<SuggestMealsEngine.Meal> meals;
            string reason;
            int highestScore;
            int highestCap;
            bool ready;
            try
            {
                ready = SuggestMealsEngine.TryRecommend(guest, controller, snapshot, budget, requestFoodTag, requestBeverageTag, orderKnown,
                    out meals, out reason, out highestScore, out highestCap, allowDishOnly: true);
            }
            catch (Exception e)
            {
                Diag.DbgSb(() => "[GuestTag] 实时评分失败：" + e.GetType().Name + ": " + e.Message);
                food = RecommendationResult.With(new[] { DataNotReadyText }, "数据未就绪");
                return;
            }

            if (!ready)
            {
                food = RecommendationResult.With(new[] { DataNotReadyText }, "数据未就绪");
                return;
            }

            // ═══════════════════════════════════════════════════════════════════
            // 不可修改的底线：
            // 1) 最终分 < 4 的组合一律不进入 UI（引擎已丢弃，这里再做防御）。
            // 2) 严禁为了凑数恢复 3/2 分兜底；无 4 分就显示 [无可用完美套餐]。
            // ═══════════════════════════════════════════════════════════════════
            meals.RemoveAll(m => !m.DishOnly && m.Rating < 4);

            // 预算硬门槛：喝不起的组合直接不显示，也不参与排序/推荐。
            // 用户 m06783：超预算 = 无法开符卡，不能靠“显示单价”糊弄过去。
            var overBudget = 0;
            if (budget > 0 && meals.Count > 0)
            {
                overBudget = meals.RemoveAll(m => m.Total > budget);
                if (overBudget > 0)
                {
                    reason = (string.IsNullOrWhiteSpace(reason) ? string.Empty : reason + "；") +
                             $"预算 ¥{budget} 内已剔除 {overBudget} 条超预算组合";
                }
            }

            // 专属任务已在评分前无条件 return；这里只处理普通完美套餐。

            if (meals.Count == 0)
            {
                // [系统级死规则，不可修改] 酒水强制兜底：
                // 食物凑不出完美符卡时，也要给一杯符合点单标签且在预算内的酒。
                if (requestBeverageTag > 0 &&
                    SuggestMealsEngine.TryPickFallbackDrink(requestBeverageTag, budget,
                        out var fallbackDrink, out var fallbackDrinkPrice))
                {
                    beverage = RecommendationResult.With(
                        new[] { $"{fallbackDrink} (¥{fallbackDrinkPrice})" },
                        "点单酒水兜底");
                }

                var budgetBlocked = budget > 0 && overBudget > 0;
                if (budgetBlocked)
                {
                    LogOnce(displayName, 0, "预算不足", reason);
                    food = RecommendationResult.With(new[]
                    {
                        "预算不足，无法开符卡",
                        $"钱包 ¥{budget}；所有可用组合合计均超预算"
                    }, "预算不足");
                    StoreLock(guestKey, lockSignature, food, beverage, Array.Empty<string>(), false);
                    return;
                }

                LogOnce(displayName, 0, "无完美符卡", reason);

                // 不再只甩一句“无法凑出”。把最高分和卡死原因直接摊在面板上，
                // 玩家能看出是游戏上限/点单没双满足/缺食材，而不是插件坏了。
                var headline = InsufficientText;
                var why = highestScore > 0
                    ? $"原因：本单确定性最高分仅为 {highestScore} 分；" + reason
                    : "原因：" + (string.IsNullOrWhiteSpace(reason) ? "没有可评估的组合" : reason);

                food = RecommendationResult.With(new[] { headline, why }, "无完美符卡");
                StoreLock(guestKey, lockSignature, food, beverage, Array.Empty<string>(), false);
                return;
            }

            // 剧情对决角色：把专属菜顶到显示第一位。只重排，不改评分/不过滤。
            ApplyStoryPriority(guest, meals);

            var dishOnly = meals[0].DishOnly;
            var fallback = !meals[0].Perfect;
            var label = dishOnly
                ? "无匹配酒·仅推荐菜"
                : fallback
                    ? (reason.Contains("单边点单") ? "非完美兜底·单边点单" : "非完美兜底")
                    : "完美套餐";
            var count = Math.Min(take, meals.Count);
            var highlightSet = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < meals.Count; i++)
            {
                var meal = meals[i];
                if (meal.Perfect && (budget <= 0 || meal.Total <= budget) &&
                    !string.IsNullOrWhiteSpace(meal.DrinkName))
                {
                    highlightSet.Add(meal.DrinkName.Trim());
                }
            }
            var highlightDrinks = new string[highlightSet.Count];
            highlightSet.CopyTo(highlightDrinks);
            DrinkShelfHighlighter.SetHighlights(guestKey, highlightDrinks);

            var foods = new string[count];
            var drinks = new string[count];
            for (var i = 0; i < count; i++)
            {
                foods[i] = FormatFood(meals[i]);
                drinks[i] = FormatDrink(meals[i]);
            }

            if (dishOnly)
            {
                // 酒水端不显示假匹配；保留一个红色提示行，说明为什么没有酒。
                drinks = new[] { "无符合点单的酒水（仅推荐菜）" };
            }

            food = RecommendationResult.With(foods, label);
            var beverageLabel = dishOnly ? "无匹配酒" : label;
            beverage = RecommendationResult.With(drinks, beverageLabel);

            var specialModified = false;
            foreach (var meal in meals)
            {
                if (meal.SpecialModified) { specialModified = true; break; }
            }

            StoreLock(guestKey, lockSignature, food, beverage, highlightDrinks, specialModified);

            Cache[key] = new Cached
            {
                Time = UnityEngine.Time.unscaledTime,
                Foods = foods,
                FoodLabel = label,
                Drinks = drinks,
                HighlightDrinks = highlightDrinks,
                Label = beverageLabel,
                SpecialModified = specialModified,
            };

            LogOnce(displayName, meals.Count, dishOnly ? "无配酒·仅推荐菜" : fallback ? "非完美兜底" : "完美套餐", reason);
        }

        // 6 参兼容旧调用：没有点单标签时只能等点单，不能凭空算分。
        internal static void Recommend(
            SpecialGuest? guest,
            string stringId,
            string displayName,
            int budget,
            out RecommendationResult food,
            out RecommendationResult beverage)
            => Recommend(guest, stringId, displayName, budget, 0, false, 0, out food, out beverage);

        // 8 参兼容调用。
        internal static void Recommend(
            SpecialGuest? guest,
            string stringId,
            string displayName,
            int budget,
            int requestFoodTag,
            int requestBeverageTag,
            out RecommendationResult food,
            out RecommendationResult beverage)
            => Recommend(guest, stringId, displayName, budget, requestFoodTag, true, requestBeverageTag, out food, out beverage);

        /// <summary>
        /// 辉夜/妹红的剧情专属菜置顶。只调整显示顺序，不改变评级、不新增候选、
        /// 不绕过库存/气泡/上限；找不到就保持原顺序。
        /// </summary>
        private static void ApplyStoryPriority(SpecialGuest? guest, List<SuggestMealsEngine.Meal> meals)
        {
            if (guest == null || meals == null || meals.Count < 2) return;
            if (!StoryBattleHint.TryGetPriorityDish(guest.Id, out var dish)) return;

            var index = meals.FindIndex(m => string.Equals(m.FoodName, dish, StringComparison.Ordinal));
            if (index <= 0) return;

            var item = meals[index];
            meals.RemoveAt(index);
            meals.Insert(0, item);
            Diag.DbgSb(() => $"[GuestTag] 剧情菜置顶：{guest.Id} → {dish}");
        }

        private static string FormatFood(SuggestMealsEngine.Meal meal)
        {
            var text = $"{meal.FoodName} (¥{meal.FoodPrice})";

            // 预算已硬过滤，能走到这里的套餐合计一定 <= 预算；只显示合计，不显示警告。
            text += meal.DishOnly ? $" [菜价: ¥{meal.FoodPrice}]" : $" [合计: ¥{meal.Total}]";

            if (!string.IsNullOrWhiteSpace(meal.Cooker))
            {
                text += " " + ColorCooker(meal.Cooker);
            }

            if (meal.Main != null && meal.Main.Length > 0)
            {
                text += " [主料: " + string.Join("+", meal.Main) + "]";
            }

            if (meal.Extra != null && meal.Extra.Length > 0)
            {
                text += " [加料: " + string.Join("、", meal.Extra) + "]";
            }

            text += meal.DishOnly
                ? " ▶仅推荐菜（无合适配酒）"
                : meal.Perfect
                    ? " ▶完美·符卡"
                    : $" ▶满意(上限{meal.Cap}分)";
            if (meal.NoExtra)
            {
                text += " [无需加料]";
            }

            return text;
        }

        private static string FormatDrink(SuggestMealsEngine.Meal meal)
            => string.IsNullOrEmpty(meal.DrinkName) ? string.Empty : $"{meal.DrinkName} (¥{meal.DrinkPrice})";

        /// <summary>
        /// 专属任务配酒：只卡预算，不卡评分。
        /// 预算 - 任务菜价 >= 酒价；优先选价高但仍在剩余预算内的酒。
        /// 读不到酒表返回 false，由调用方显示“不配酒”。
        /// </summary>
        private static bool TryPickAffordableDrink(int maxPrice, out string name, out int price)
        {
            name = string.Empty;
            price = 0;

            try
            {
                var stock = RunTimeStorage.Beverages;
                var all = DataBaseCore.Beverages;
                if (stock == null || all == null) return false;

                var bestPrice = -1;
                foreach (var pair in stock)
                {
                    if (pair.Value <= 0 || !all.ContainsKey(pair.Key)) continue;

                    var drink = all[pair.Key];
                    if (drink == null) continue;

                    var p = drink.TrueValue > 0 ? drink.TrueValue : drink.BaseValue;
                    if (p < 0) continue;
                    if (maxPrice >= 0 && p > maxPrice) continue;
                    if (p <= bestPrice) continue;

                    var n = drink.Text?.Name;
                    if (string.IsNullOrWhiteSpace(n)) continue;

                    bestPrice = p;
                    name = n!;
                    price = p;
                }

                return bestPrice >= 0 && !string.IsNullOrWhiteSpace(name);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 厨具用不同高亮色区分：煮锅=琥珀、烧烤架=橙红、油锅=亮黄、蒸锅=青、料理台=绿。
        /// 只影响 IMGUI rich text 显示，不参与任何评分/过滤。
        /// </summary>
        private static string ColorCooker(string cooker)
        {
            // 只产生纯文本标记；颜色由 GuestTagOverlay 在 Escape 之后上色。
            // 若这里直接返回 <color>，会被 Escape 转义成可见的富文本代码。
            return $"[厨具: {cooker}]";
        }

        private static void LogOnce(string? name, int count, string kind, string reason)
        {
            var key = name ?? string.Empty;
            if (!DiagLogged.Add(key)) return;

            Plugin.Logger.LogInfo(
                $"[GuestTag] 实时评分 [{name}]：{kind} {count} 条" +
                (string.IsNullOrEmpty(reason) ? string.Empty : "；" + reason));
        }

        /// <summary>实时酒水喜好（沿用旧实现：LikeBevTag → GetBeverageTag 短名）。</summary>
        internal static string[] ReadBeverageLikes(SpecialGuest? guest)
        {
            if (guest == null) return Array.Empty<string>();

            try
            {
                var tags = guest.LikeBevTag;
                if (tags == null || tags.Length == 0) return Array.Empty<string>();

                var list = new List<string>();
                foreach (var id in tags)
                {
                    var name = DataBaseLanguage.GetBeverageTag(id);
                    if (!string.IsNullOrEmpty(name) && !list.Contains(name!)) list.Add(name!);
                    if (list.Count >= 16) break;
                }

                return list.ToArray();
            }
            catch
            {
                return Array.Empty<string>();
            }
        }
    }
}
