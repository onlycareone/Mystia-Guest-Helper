// SuggestMealsEngine.cs —— 按游戏反汇编口径的稀客完美套餐枚举
//
// 口径：
//   E:\DSH_Project\MystiaGuestTag\docs\reverse\Evaluate-disassembly.md
//   E:\DSH_Project\_fetch\asm\Evaluate.asm
//   E:\DSH_Project\_fetch\asm\EvaluateUnderSparrowTune.asm
//   E:\DSH_Project\_fetch\asm\EvaluateOrder.asm
//
// 这里只读游戏运行时真数据：稀客坐下快照、已解锁菜谱、背包食材、背包酒水、当前厨具。
// 不读 PerfectCombo.json，不读任何本地生成的完美配方表。
//
// 只输出确定性口径下 4 分的组合（宁缺毋滥）；EventManager.GetFinalEval 有计数 Buff
// 消耗等副作用且含随机改判，不在枚举里投机调用，由游戏在真正上菜时结算。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using GameData.Core.Collections;
using GameData.Core.Collections.NightSceneUtility;
using GameData.RunTime.Common;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using NightScene.GuestManagementUtility;

namespace MystiaGuestTag
{
    internal static class SuggestMealsEngine
    {
        private static int _tagPriorityErrorLogged;

        internal sealed class Meal
        {
            internal string FoodName = string.Empty;
            internal int FoodPrice;
            internal string Cooker = string.Empty;
            internal string[] Main = Array.Empty<string>();
            internal string[] Extra = Array.Empty<string>();
            internal string DrinkName = string.Empty;
            internal int DrinkPrice;

            /// <summary>实际得分（0..4）；只有 4 分才进入推荐。</summary>
            internal int Rating;

            /// <summary>稀客上限 4 分。</summary>
            internal int Cap;

            internal bool Perfect;

            /// <summary>没有符合点单的酒水时，只给出菜+加料建议；不冒充完美套餐。</summary>
            internal bool DishOnly;

            /// <summary>保留字段；枚举不预测 GetFinalEval，恒为 false。</summary>
            internal bool SpecialModified;

            /// <summary>这道菜不加任何额外配料（省料优先）。</summary>
            internal bool NoExtra;

            /// <summary>诊断用：菜侧/酒侧确定性原始分（含点单命中），不参与排序。</summary>
            internal int FoodRaw;
            internal int DrinkRaw;

            // [系统级死规则，不可修改] 客人预算只认“菜谱基础价 + 酒价”，
            // 加料是厨师的免费动作，不计入付款预算。
            internal int Total => FoodPrice + DrinkPrice;
        }

        private sealed class IngredientInfo
        {
            internal int Id;
            internal string Name = string.Empty;
            internal int Price;
            internal int Count;
            internal HashSet<int> Tags = new();
        }

        // 同一“新增有效标签集合”的食材在评分上完全等价，合并成一个组；
        // 组内每个食材仍最多选一次，组最多选 Items.Count 份。
        private sealed class ExtraGroup
        {
            internal string Key = string.Empty;
            internal int[] Tags = Array.Empty<int>();
            internal int[] TagWeights = Array.Empty<int>();
            internal int Gain;
            internal List<IngredientInfo> Items = new();
        }

        private sealed class BeverageInfo
        {
            internal int Id;
            internal string Name = string.Empty;
            internal int Price;
            internal HashSet<int> Tags = new();
            internal int Raw;
            internal bool Match;
        }

        private const int MaxExtraSlots = 3;
        private const int TagLargePartition = -1;
        private const int MaxMealsKept = 8;

        // 只用于区分冷启动/热路径，不参与评分。
        private static bool _perfWarmed;

        /// <summary>
        /// 按反汇编确定性口径实时枚举。返回 false 表示基础数据没读全；返回 true 时 meals 可能为空。
        /// </summary>
        internal static bool TryRecommend(
            SpecialGuest? guest,
            GuestGroupController? controller,
            SpellCardJudge.Snapshot? snapshot,
            int budget,
            int orderFoodTag,
            int orderBeverageTag,
            bool orderKnown,
            out List<Meal> meals,
            out string reason,
            out int highestScore,
            out int highestCap,
            bool allowDishOnly = false)
        {
            // 白天大地图硬休眠：不读运行时表、不建集合、不枚举任何菜谱。
            if (SceneGate.IsDayScene())
            {
                meals = new List<Meal>();
                reason = "白天休眠";
                highestScore = 0;
                highestCap = 0;
                return false;
            }

            var perfStart = Stopwatch.GetTimestamp();
            var perfFirst = !_perfWarmed;
            long perfStatic = 0, perfPrep = 0, perfRecipe = 0, perfSearch = 0;

            meals = new List<Meal>();
            reason = string.Empty;
            highestScore = 0;
            highestCap = 0;

            if (guest == null || snapshot == null)
            {
                reason = "客人快照未就绪";
                return false;
            }

            if (!snapshot.IsSpecial)
            {
                reason = "普通客人跳过";
                return false;
            }

            // ── 1) 运行时基础表 ─────────────────────────────────────────────
            var unlockedTable = RunTimeStorage.Recipes;
            var recipeTable = DataBaseCore.Recipes;
            var stockTable = RunTimeStorage.Ingredients;
            var drinkTable = RunTimeStorage.Beverages;
            if (unlockedTable == null || unlockedTable.Count == 0 ||
                recipeTable == null || recipeTable.Count == 0 ||
                stockTable == null || stockTable.Count == 0 ||
                drinkTable == null)
            {
                reason = "运行时菜谱/库存/酒水尚未加载";
                return false;
            }

            var perfT = Stopwatch.GetTimestamp();
            StaticScoreTable.EnsureBuilt();
            perfStatic = Stopwatch.GetTimestamp() - perfT;
            if (!StaticScoreTable.Ready)
            {
                reason = "静态评分表尚未生成";
                return false;
            }

            // orderKnown 时点单标签可能是负数且是真实要求（-3 昂贵、-2 实惠、-1 大份/无酒精）；
            // 只有未知点单才用 -1 作为无单哨兵，不能把负数要求替换成 -1。
            var foodOrder = orderKnown ? orderFoodTag : -1;
            var beverageOrder = orderKnown ? orderBeverageTag : -1;

            // ── 2) 背包与酒水 ───────────────────────────────────────────────
            var unlocked = new HashSet<int>();
            foreach (var id in unlockedTable) unlocked.Add(id);

            perfT = Stopwatch.GetTimestamp();
            var ingredients = BuildIngredients(stockTable);
            var drinks = BuildBeverages(drinkTable);

            if (ingredients.Count == 0 || (drinks.Count == 0 && !allowDishOnly))
            {
                perfPrep = Stopwatch.GetTimestamp() - perfT;
                reason = "背包食材或酒水为空";
                return false;
            }

            // 酒水预计算：按当前计分路径算每杯酒的确定性侧分。
            // 基础分路径下，两端点单必须都命中才可能到 4 分（单边封顶 3），
            // 所以基础路径只保留命中酒点单的杯子；雀歌路径不要求命中点单。
            var allDrinks = new List<BeverageInfo>(drinks);
            allDrinks.Sort((a, b) =>
            {
                var byPrice = b.Price.CompareTo(a.Price);
                return byPrice != 0 ? byPrice : string.CompareOrdinal(a.Name, b.Name);
            });

            var eligibleDrinks = new List<BeverageInfo>(drinks.Count);
            var maxDrinkRaw = int.MinValue;
            foreach (var drink in drinks)
            {
                if (snapshot.Sparrow)
                {
                    drink.Raw = SpellCardJudge.ScoreSparrowBeverage(snapshot, drink.Tags);
                    drink.Match = drink.Tags.Contains(beverageOrder);
                }
                else
                {
                    drink.Raw = SpellCardJudge.ScoreBaseBeverage(
                        snapshot, drink.Tags, beverageOrder, out var match);
                    drink.Match = match;
                    if (!match) continue;
                }

                eligibleDrinks.Add(drink);
                if (drink.Raw > maxDrinkRaw) maxDrinkRaw = drink.Raw;
            }

            eligibleDrinks.Sort((a, b) =>
            {
                var byPrice = b.Price.CompareTo(a.Price);
                return byPrice != 0 ? byPrice : string.CompareOrdinal(a.Name, b.Name);
            });
            perfPrep = Stopwatch.GetTimestamp() - perfT;

            var dishOnly = allowDishOnly && allDrinks.Count == 0;
            if (eligibleDrinks.Count == 0 && snapshot.EggRule != SpellCardJudge.EasterEggRule.Force4)
            {
                if (!allowDishOnly)
                {
                    reason = snapshot.Sparrow
                        ? "背包没有可用的酒水"
                        : "背包没有命中酒水点单的酒水（基础分双命中才可能 4 分）";
                    return false;
                }
                dishOnly = true;
            }
            if (maxDrinkRaw == int.MinValue) maxDrinkRaw = 0;

            // 诊断计数：告诉玩家卡在解锁、厨具、主料还是预算。
            var droppedBubble = 0;
            var droppedCap = 0;
            var droppedNonPerfect = 0;
            var droppedBudget = 0;
            var skippedUnlocked = 0;
            var skippedCooker = 0;
            var skippedMain = 0;
            var skippedNoCandidate = 0;
            var skippedByPrice = 0;
            var evaluatedFoods = 0;
            var evaluatedPairs = 0;

            // ── 3) 逐道已解锁菜谱枚举 ───────────────────────────────────────
            var topMeals = new List<Meal>();
            var bestScore = 0;
            var bestCap = 0;
            var perfRecipeStart = Stopwatch.GetTimestamp();
            foreach (var meta in StaticScoreTable.Recipes)
            {
                try
                {
                    if (!unlocked.Contains(meta.Id))
                    {
                        skippedUnlocked++;
                        continue;
                    }

                    var food = meta.Food;
                    if (food == null) continue;

                    var foodName = meta.Name;
                    if (string.IsNullOrEmpty(foodName)) continue;

                    // 厨具：没写厨具的菜放行；写了就必须今晚台上有。
                    var cooker = meta.Cooker;
                    if (cooker != Cooker.CookerType.Empty &&
                        !CookwareFilter.IsAnyAvailable(cooker))
                    {
                        skippedCooker++;
                        continue;
                    }

                    var mains = meta.Mains;
                    if (!HasStock(stockTable, mains))
                    {
                        skippedMain++;
                        continue;
                    }

                    var mainNames = new List<string>(mains.Length);
                    foreach (var id in mains)
                    {
                        mainNames.Add(IngredientName(id) ?? ("#" + id));
                    }

                    var foodPrice = meta.Price;
                    // Marisa/Remilia 的彩蛋菜品由 CheckEasterEgg 在最终结算时直接改成 4 分，
                    // 与菜/酒是否命中点单无关；因此这道菜不受基础双命中/酒点单预筛限制。
                    var isForce4Dish = snapshot.EggRule == SpellCardJudge.EasterEggRule.Force4 &&
                                       meta.FoodId == snapshot.EggFoodId;
                    var drinkChoices = isForce4Dish ? allDrinks : eligibleDrinks;
                    if (drinkChoices.Count == 0 && !dishOnly)
                    {
                        skippedByPrice++;
                        continue;
                    }

                    // 价格剪枝：drinkChoices 已按售价降序；所有入库套餐都是 4 分，
                    // topMeals 满 8 道不同菜后，总价严格低于当前最差的一条不可能再进榜。
                    if (!dishOnly)
                    {
                        var maxDrinkPrice = drinkChoices[0].Price;
                        if (budget > 0)
                        {
                            var affordable = budget - foodPrice;
                            if (affordable < 0 ||
                                foodPrice + drinkChoices[drinkChoices.Count - 1].Price > budget)
                            {
                                skippedByPrice++;
                                continue;
                            }
                            if (affordable < maxDrinkPrice) maxDrinkPrice = affordable;
                        }
                        if (topMeals.Count >= MaxMealsKept &&
                            foodPrice + maxDrinkPrice < topMeals[topMeals.Count - 1].Total)
                        {
                            skippedByPrice++;
                            continue;
                        }
                    }

                    var baseTags = new HashSet<int>(meta.Tags);
                    var negativeFoodTags = new HashSet<int>(meta.BanTags);
                    var slots = Math.Min(MaxExtraSlots, Math.Max(0, 5 - mains.Length));
                    var perfSearchStart = Stopwatch.GetTimestamp();

                    // 强制 4 分彩蛋菜（Marisa/Remilia）：不需要枚举任何加料，
                    // 直接取预算内最高价酒即可；加料只影响标签，不影响最终 4 分。
                    if (isForce4Dish && !dishOnly)
                    {
                        evaluatedFoods++;
                        bestCap = SpellCardJudge.SpecialMax;
                        var diagRating = snapshot.Sparrow
                            ? Clamp(maxDrinkRaw, 0, 4)
                            : Math.Min(4, Math.Max(2, maxDrinkRaw));
                        diagRating = SpellCardJudge.ApplyEasterEgg(snapshot, diagRating, meta.FoodId);
                        if (diagRating > bestScore) bestScore = diagRating;

                        var forceActiveTags = new HashSet<int>(baseTags);
                        if (mains.Length == 5) forceActiveTags.Add(TagLargePartition);
                        var forceOverBudget = false;
                        foreach (var drink in allDrinks)
                        {
                            if (budget > 0 && foodPrice + drink.Price > budget)
                            {
                                forceOverBudget = true;
                                continue;
                            }

                            var judged = SpellCardJudge.Judge(
                                snapshot, forceActiveTags, drink.Tags, foodOrder, beverageOrder, meta.FoodId);
                            if (judged.Rating < 4)
                            {
                                droppedNonPerfect++;
                                continue;
                            }

                            evaluatedPairs++;
                            var meal = new Meal
                            {
                                FoodName = foodName!,
                                FoodPrice = foodPrice,
                                Cooker = cooker == Cooker.CookerType.Empty
                                    ? string.Empty
                                    : CookwareFilter.DisplayName(cooker),
                                Main = mainNames.ToArray(),
                                Extra = Array.Empty<string>(),
                                DrinkName = drink.Name,
                                DrinkPrice = drink.Price,
                                Rating = judged.Rating,
                                Cap = judged.Cap,
                                Perfect = true,
                                SpecialModified = false,
                                NoExtra = true,
                                FoodRaw = 0,
                                DrinkRaw = drink.Raw,
                            };
                            KeepTop(topMeals, meal, MaxMealsKept, ComparePerfect);
                            break;
                        }
                        if (forceOverBudget) droppedBudget++;
                        perfSearch += Stopwatch.GetTimestamp() - perfSearchStart;
                        continue;
                    }

                    var candidates = BuildCandidates(
                        ingredients, mains, baseTags, negativeFoodTags, snapshot, foodOrder, slots);
                    if (candidates.Count == 0 && slots > 0)
                    {
                        skippedNoCandidate++;
                    }

                    // 基础分路径：菜侧必须有点单标签才可能 4 分；整道菜+全部候选都凑不出就可以跳过。
                    if (!snapshot.Sparrow)
                    {
                        var canMatch = baseTags.Contains(foodOrder);
                        if (!canMatch)
                        {
                            foreach (var item in candidates)
                            {
                                if (item.Tags.Contains(foodOrder)) { canMatch = true; break; }
                            }
                        }
                        // 加满 5 件时游戏会给成品补上「大份」标签 -1；若点单菜标签正是 -1，
                        // 这也是一种命中方式，不能只看现有食材标签就提前淘汰。
                        if (!canMatch && slots > 0 && foodOrder == TagLargePartition &&
                            mains.Length + slots == 5 && candidates.Count >= slots)
                        {
                            canMatch = true;
                        }
                        if (!canMatch)
                        {
                            droppedBubble++;
                            perfSearch += Stopwatch.GetTimestamp() - perfSearchStart;
                            continue;
                        }
                    }

                    int baseRaw;
                    bool baseMatch;
                    if (snapshot.Sparrow)
                    {
                        baseRaw = SpellCardJudge.ScoreSparrowFood(snapshot, baseTags);
                        baseMatch = false;
                    }
                    else
                    {
                        baseRaw = SpellCardJudge.ScoreBaseFood(snapshot, baseTags, foodOrder, out baseMatch);
                    }

                    // 某标签加入成品后带来的确定性分值增量（+1/-1/0）。
                    int WeightOf(int tag)
                    {
                        if (baseTags.Contains(tag)) return 0;
                        if (!snapshot.Sparrow)
                        {
                            if (tag == foodOrder) return baseMatch ? 0 : 1;
                            if (snapshot.LikeFoodTags.Contains(tag)) return 1;
                            if (snapshot.HateFoodTags.Contains(tag)) return -1;
                            return 0;
                        }
                        if (snapshot.LikeFoodTags.Contains(tag)) return 1;
                        if (snapshot.HateFoodTags.Contains(tag)) return -1;
                        return 0;
                    }

                    // 候选按“新增有效标签集合”分组：同一组内食材对分数完全等价，
                    // 只需枚举组的选择数量，组合数从最多 C(候选数,3) 降到按标签组的组合数。
                    var groupMap = new Dictionary<string, ExtraGroup>(StringComparer.Ordinal);
                    foreach (var item in candidates)
                    {
                        var tagList = new List<int>();
                        var gain = 0;
                        foreach (var tag in item.Tags)
                        {
                            var w = WeightOf(tag);
                            tagList.Add(tag);
                            gain += w;
                        }
                        tagList.Sort();
                        var key = string.Join(",", tagList);
                        if (!groupMap.TryGetValue(key, out var group))
                        {
                            var arr = tagList.ToArray();
                            var tw = new int[arr.Length];
                            for (var k = 0; k < arr.Length; k++) tw[k] = WeightOf(arr[k]);
                            group = new ExtraGroup
                            {
                                Key = key,
                                Tags = arr,
                                TagWeights = tw,
                                Gain = gain,
                                Items = new List<IngredientInfo>(),
                            };
                            groupMap[key] = group;
                        }
                        group.Items.Add(item);
                    }

                    var groups = new List<ExtraGroup>(groupMap.Values);
                    foreach (var group in groups)
                    {
                        group.Items.Sort((a, b) =>
                        {
                            var byPrice = a.Price.CompareTo(b.Price);
                            if (byPrice != 0) return byPrice;
                            var byCount = b.Count.CompareTo(a.Count);
                            if (byCount != 0) return byCount;
                            return string.CompareOrdinal(a.Name, b.Name);
                        });
                    }
                    groups.Sort((a, b) =>
                    {
                        var byGain = b.Gain.CompareTo(a.Gain);
                        if (byGain != 0) return byGain;
                        var byLen = a.Tags.Length.CompareTo(b.Tags.Length);
                        if (byLen != 0) return byLen;
                        return string.CompareOrdinal(a.Key, b.Key);
                    });

                    SearchBestExtras(
                        snapshot, baseTags, foodOrder, mains.Length, slots, groups,
                        baseRaw, baseMatch, snapshot.Sparrow, !snapshot.Sparrow,
                        WeightOf(TagLargePartition), baseTags.Contains(TagLargePartition),
                        out var bestChosen, out _, out var states);
                    evaluatedFoods += states;
                    if (bestChosen == null)
                    {
                        perfSearch += Stopwatch.GetTimestamp() - perfSearchStart;
                        continue;
                    }

                    bestCap = SpellCardJudge.SpecialMax;
                    var activeTags = new HashSet<int>(baseTags);
                    foreach (var item in bestChosen) activeTags.UnionWith(item.Tags);
                    if (mains.Length + bestChosen.Count == 5) activeTags.Add(TagLargePartition);
                    if (bestChosen.Count > 0 || mains.Length + bestChosen.Count == 5)
                        activeTags = ResolveFoodTags(activeTags);

                    int foodRaw;
                    if (snapshot.Sparrow)
                    {
                        foodRaw = SpellCardJudge.ScoreSparrowFood(snapshot, activeTags);
                    }
                    else
                    {
                        foodRaw = SpellCardJudge.ScoreBaseFood(
                            snapshot, activeTags, foodOrder, out var foodMatch);
                        if (!foodMatch)
                        {
                            droppedBubble++;
                            perfSearch += Stopwatch.GetTimestamp() - perfSearchStart;
                            continue;
                        }
                    }

                    if (dishOnly)
                    {
                        // 酒水端无法命中时，菜+加料仍按真实成品标签给建议；只计菜价，
                        // 不把没有合适配酒的组合标成完美/4分/符卡。
                        var foodSide = Clamp(foodRaw, 0, 3);
                        if (foodSide > bestScore) bestScore = foodSide;
                        bestCap = 3;
                        evaluatedPairs++;
                        var dishOnlyMeal = new Meal
                        {
                            FoodName = foodName!,
                            FoodPrice = foodPrice,
                            Cooker = cooker == Cooker.CookerType.Empty
                                ? string.Empty
                                : CookwareFilter.DisplayName(cooker),
                            Main = mainNames.ToArray(),
                            Extra = NamesOf(bestChosen),
                            DrinkName = string.Empty,
                            DrinkPrice = 0,
                            Rating = foodSide,
                            Cap = 3,
                            Perfect = false,
                            DishOnly = true,
                            SpecialModified = false,
                            NoExtra = bestChosen.Count == 0,
                            FoodRaw = foodRaw,
                            DrinkRaw = 0,
                        };
                        KeepTop(topMeals, dishOnlyMeal, MaxMealsKept, ComparePerfect);
                        perfSearch += Stopwatch.GetTimestamp() - perfSearchStart;
                        continue;
                    }

                    // 诊断用：用本菜组合 + 最高酒侧分估算理论上限（不预测 Buff，但套彩蛋）。
                    var bestRating = snapshot.Sparrow
                        ? Clamp(foodRaw + maxDrinkRaw, 0, 4)
                        : Math.Min(4, Math.Max(2, foodRaw + maxDrinkRaw));
                    bestRating = SpellCardJudge.ApplyEasterEgg(snapshot, bestRating, meta.FoodId);
                    if (bestRating > bestScore) bestScore = bestRating;

                    var need = 4 - foodRaw;
                    if (need > maxDrinkRaw)
                    {
                        droppedCap++;
                        perfSearch += Stopwatch.GetTimestamp() - perfSearchStart;
                        continue;
                    }

                    // drinkChoices 已按价格降序：找到第一杯“预算内且酒侧分足够”的酒，
                    // 它对这道菜就是总价最高的 4 分组合；同一道菜的其余加料变体留给去重淘汰。
                    var overBudget = false;
                    foreach (var drink in drinkChoices)
                    {
                        if (drink.Raw < need) continue;

                        if (budget > 0 && foodPrice + drink.Price > budget)
                        {
                            overBudget = true;
                            continue;
                        }

                        // 最终统一走 Judge，保证基础/雀歌、封顶与食物彩蛋只有一处实现。
                        var judged = SpellCardJudge.Judge(
                            snapshot, activeTags, drink.Tags, foodOrder, beverageOrder, meta.FoodId);
                        if (judged.Rating < 4)
                        {
                            droppedNonPerfect++;
                            continue;
                        }

                        evaluatedPairs++;
                        var meal = new Meal
                        {
                            FoodName = foodName!,
                            FoodPrice = foodPrice,
                            Cooker = cooker == Cooker.CookerType.Empty
                                ? string.Empty
                                : CookwareFilter.DisplayName(cooker),
                            Main = mainNames.ToArray(),
                            Extra = NamesOf(bestChosen),
                            DrinkName = drink.Name,
                            DrinkPrice = drink.Price,
                            Rating = judged.Rating,
                            Cap = judged.Cap,
                            Perfect = true,
                            SpecialModified = false,
                            NoExtra = bestChosen.Count == 0,
                            FoodRaw = foodRaw,
                            DrinkRaw = drink.Raw,
                        };

                        KeepTop(topMeals, meal, MaxMealsKept, ComparePerfect);
                        break;
                    }
                    if (overBudget) droppedBudget++;
                    perfSearch += Stopwatch.GetTimestamp() - perfSearchStart;
                }
                catch (Exception e)
                {
                    Diag.DbgSb(() => "[GuestTag] 评分枚举失败：" + e.GetType().Name + ": " + e.Message);
                }
            }

            perfRecipe = Stopwatch.GetTimestamp() - perfRecipeStart;
            meals = topMeals;
            highestScore = bestScore;
            highestCap = bestCap;

            // ── 4) 只返回 4 分符卡；没有就空列表，宁缺毋滥 ───────────────
            if (meals.Count > 0)
            {
                meals.Sort(ComparePerfect);
                if (meals.Count > 5) meals.RemoveRange(5, meals.Count - 5);
            }

            var why = new List<string>(7);
            var hasFoodOrder = orderKnown;
            var hasBeverageOrder = orderKnown;
            if (droppedBubble > 0) why.Add($"点单/气泡条件不满足 {droppedBubble} 组");
            if (droppedBudget > 0) why.Add($"超预算 {droppedBudget} 组");
            if (droppedCap > 0) why.Add($"确定性上限不足 4 分 {droppedCap} 组");
            if (skippedByPrice > 0) why.Add($"价格/预算不占优 {skippedByPrice} 道");
            if (skippedMain > 0) why.Add($"缺食材 {skippedMain} 道");
            if (skippedCooker > 0) why.Add($"缺厨具 {skippedCooker} 道");
            if (skippedNoCandidate > 0) why.Add($"无可枚举加料 {skippedNoCandidate} 道");
            if (skippedUnlocked > 0) why.Add($"未解锁 {skippedUnlocked} 道");
            if (dishOnly) why.Insert(0, "没有符合点单的酒水，仅推荐菜（不保证完美符卡）");
            if (why.Count == 0)
                why.Add(evaluatedPairs == 0 ? "没有满足 4 分的组合" : "已枚举全部确定性组合");

            var orderText = "点单=菜[" + (hasFoodOrder ? foodOrder.ToString() : "无") +
                            "]/酒[" + (hasBeverageOrder ? beverageOrder.ToString() : "无") + "]；";
            reason = orderText + $"确定性最高分 {highestScore}（上限 4）；" + string.Join("；", why);

            if (meals.Count > 0)
                ServeDataLogger.RecordRecommendation(
                    "normal", guest, snapshot, budget, orderFoodTag, orderBeverageTag, orderKnown,
                    string.Empty, -1, reason, meals);

            if (meals.Count > 0)
            {
                try
                {
                    var lines = new List<string>(meals.Count);
                    foreach (var m in meals)
                    {
                        var extra = m.Extra.Length == 0 ? "无加料" : string.Join("+", m.Extra);
                        var drinkPart = m.DishOnly
                            ? "无合适配酒"
                            : $"{m.DrinkName} 酒分{m.DrinkRaw}";
                        lines.Add($"{m.FoodName}[{extra}] 菜分{m.FoodRaw} × {drinkPart} = {m.Rating}");
                    }
                    Plugin.Logger.LogInfo(
                        $"[GuestTag] 推荐评分明细：客人#{snapshot.GuestId} 菜点={foodOrder} 酒点={beverageOrder} " +
                        $"雀歌={snapshot.Sparrow} 上限={snapshot.Cap} 彩蛋={snapshot.EggRule}/{snapshot.EggFoodId} | " +
                        string.Join(" || ", lines));
                }
                catch (Exception ex)
                {
                    Diag.DbgSb(() => "[GuestTag] 推荐明细日志失败：" + ex.GetType().Name);
                }
            }

            var perfTotal = Stopwatch.GetTimestamp() - perfStart;
            Diag.Perf(() =>
                $"first={perfFirst} total={Ms(perfTotal):F3}ms " +
                $"static={Ms(perfStatic):F3}ms prep={Ms(perfPrep):F3}ms " +
                $"recipe={Ms(perfRecipe):F3}ms search={Ms(perfSearch):F3}ms " +
                $"foods={evaluatedFoods} pairs={evaluatedPairs} meals={topMeals.Count}");
            _perfWarmed = true;
            return true;
        }

        /// <summary>
        /// 任务书专属委托（营业中请某位稀客品尝某道菜）。
        /// 与酒吧 NormalOrder 不同：任务菜必须优先展示，但评分仍严格按真实口径：
        /// 对当前点单菜/酒标签、任务菜标签、加料、酒水与 EasterEgg 逐项调用 Judge；
        /// 允许真实最高分低于 4（不伪造四分），只评估这一道任务菜。
        /// </summary>
        internal static bool TryRecommendWorkMission(
            SpecialGuest? guest,
            GuestGroupController? controller,
            SpellCardJudge.Snapshot? snapshot,
            int budget,
            int orderFoodTag,
            int orderBeverageTag,
            bool orderKnown,
            string taskDish,
            int taskPrice,
            int taskFoodId,
            out List<Meal> meals,
            out string reason,
            out int highestScore,
            out int highestCap)
        {
            meals = new List<Meal>();
            reason = string.Empty;
            highestScore = 0;
            highestCap = 0;
            _ = guest;
            _ = controller;
            if (SceneGate.IsDayScene()) { reason = "白天休眠"; return false; }
            if (snapshot == null) { reason = "客人快照未就绪"; return false; }
            if (!snapshot.IsSpecial) { reason = "普通客人跳过"; return false; }
            if (string.IsNullOrWhiteSpace(taskDish) || taskPrice <= 0)
            {
                reason = "任务书任务菜未就绪";
                return false;
            }

            var unlockedTable = RunTimeStorage.Recipes;
            var stockTable = RunTimeStorage.Ingredients;
            var drinkTable = RunTimeStorage.Beverages;
            if (unlockedTable == null || unlockedTable.Count == 0 ||
                stockTable == null || stockTable.Count == 0 ||
                drinkTable == null || drinkTable.Count == 0)
            {
                reason = "运行时菜谱/库存/酒水尚未加载";
                return false;
            }

            StaticScoreTable.EnsureBuilt();
            if (!StaticScoreTable.Ready) { reason = "静态评分表尚未生成"; return false; }

            StaticScoreTable.RecipeMeta? meta = null;
            foreach (var candidate in StaticScoreTable.Recipes)
            {
                if (taskFoodId > 0 && candidate.FoodId != taskFoodId) continue;
                if (string.Equals(candidate.Name, taskDish, StringComparison.Ordinal))
                {
                    meta = candidate;
                    break;
                }
                if (meta == null && taskFoodId > 0 && candidate.FoodId == taskFoodId) meta = candidate;
                if (meta == null && taskFoodId <= 0) meta = candidate;
            }
            if (meta == null)
            {
                reason = $"未找到任务书菜谱：{taskDish}#{taskFoodId}";
                return false;
            }

            var unlocked = false;
            foreach (var id in unlockedTable)
            {
                if (id == meta.Id) { unlocked = true; break; }
            }
            if (!unlocked)
            {
                reason = $"任务书菜未解锁：{meta.Name}";
                return false;
            }
            if (meta.Cooker != Cooker.CookerType.Empty &&
                !CookwareFilter.IsAnyAvailable(meta.Cooker))
            {
                reason = $"任务书菜缺厨具：{meta.Name}";
                return false;
            }
            if (!HasStock(stockTable, meta.Mains))
            {
                reason = $"任务书菜缺主料：{meta.Name}";
                return false;
            }

            // 未点单时不能把 -1 当作真实点单标签（-1 同时是“大份/无酒精”有效标签），
            // 用哨兵值让点单命中恒为 false，评分按无点单口径如实计算。
            const int NoOrderTag = -100000;
            var foodOrder = orderKnown && orderFoodTag >= -1 ? orderFoodTag : NoOrderTag;
            var beverageOrder = orderKnown && orderBeverageTag >= -1 ? orderBeverageTag : NoOrderTag;
            var ingredients = BuildIngredients(stockTable);
            var drinks = BuildBeverages(drinkTable);
            if (drinks.Count == 0)
            {
                reason = "背包没有可用酒水";
                return false;
            }

            var mainNames = new List<string>(meta.Mains.Length);
            foreach (var id in meta.Mains) mainNames.Add(IngredientName(id) ?? ("#" + id));

            var baseTags = new HashSet<int>(meta.Tags);
            var slots = Math.Min(MaxExtraSlots, Math.Max(0, 5 - meta.Mains.Length));
            var candidates = BuildCandidates(
                ingredients, meta.Mains, baseTags, meta.BanTags, snapshot, foodOrder, slots);

            int WeightOf(int tag)
            {
                if (baseTags.Contains(tag)) return 0;
                if (!snapshot.Sparrow)
                {
                    if (tag == foodOrder) return 1;
                    if (snapshot.LikeFoodTags.Contains(tag)) return 1;
                    if (snapshot.HateFoodTags.Contains(tag)) return -1;
                    return 0;
                }
                if (snapshot.LikeFoodTags.Contains(tag)) return 1;
                if (snapshot.HateFoodTags.Contains(tag)) return -1;
                return 0;
            }

            int baseRaw;
            bool baseMatch;
            if (snapshot.Sparrow)
            {
                baseRaw = SpellCardJudge.ScoreSparrowFood(snapshot, baseTags);
                baseMatch = false;
            }
            else
            {
                baseRaw = SpellCardJudge.ScoreBaseFood(snapshot, baseTags, foodOrder, out baseMatch);
            }

            var groupMap = new Dictionary<string, ExtraGroup>(StringComparer.Ordinal);
            foreach (var item in candidates)
            {
                var tagList = new List<int>();
                var gain = 0;
                foreach (var tag in item.Tags)
                {
                    var w = WeightOf(tag);
                    tagList.Add(tag);
                    gain += w;
                }
                tagList.Sort();
                var key = string.Join(",", tagList);
                if (!groupMap.TryGetValue(key, out var group))
                {
                    var arr = tagList.ToArray();
                    var tw = new int[arr.Length];
                    for (var k = 0; k < arr.Length; k++) tw[k] = WeightOf(arr[k]);
                    group = new ExtraGroup
                    {
                        Key = key,
                        Tags = arr,
                        TagWeights = tw,
                        Gain = gain,
                        Items = new List<IngredientInfo>(),
                    };
                    groupMap[key] = group;
                }
                group.Items.Add(item);
            }
            var groups = new List<ExtraGroup>(groupMap.Values);
            foreach (var group in groups)
            {
                group.Items.Sort((a, b) =>
                {
                    var byPrice = a.Price.CompareTo(b.Price);
                    if (byPrice != 0) return byPrice;
                    var byCount = b.Count.CompareTo(a.Count);
                    if (byCount != 0) return byCount;
                    return string.CompareOrdinal(a.Name, b.Name);
                });
            }
            groups.Sort((a, b) =>
            {
                var byGain = b.Gain.CompareTo(a.Gain);
                if (byGain != 0) return byGain;
                var byLen = a.Tags.Length.CompareTo(b.Tags.Length);
                if (byLen != 0) return byLen;
                return string.CompareOrdinal(a.Key, b.Key);
            });

            SearchBestExtras(
                snapshot, baseTags, foodOrder, meta.Mains.Length, slots, groups,
                baseRaw, baseMatch, snapshot.Sparrow, false,
                WeightOf(TagLargePartition), baseTags.Contains(TagLargePartition),
                out var bestChosen, out _, out _);
            if (bestChosen == null) bestChosen = new List<IngredientInfo>();

            var activeTags = new HashSet<int>(baseTags);
            foreach (var item in bestChosen) activeTags.UnionWith(item.Tags);
            if (meta.Mains.Length + bestChosen.Count == 5) activeTags.Add(TagLargePartition);
            if (bestChosen.Count > 0 || meta.Mains.Length + bestChosen.Count == 5)
                activeTags = ResolveFoodTags(activeTags);

            var extraNames = NamesOf(bestChosen);
            foreach (var drink in drinks)
            {
                if (snapshot.Sparrow) drink.Raw = SpellCardJudge.ScoreSparrowBeverage(snapshot, drink.Tags);
                else drink.Raw = SpellCardJudge.ScoreBaseBeverage(snapshot, drink.Tags, beverageOrder, out _);
            }
            drinks.Sort((a, b) =>
            {
                var byPrice = b.Price.CompareTo(a.Price);
                return byPrice != 0 ? byPrice : string.CompareOrdinal(a.Name, b.Name);
            });

            Meal? best = null;
            int bestRawFood = 0;
            foreach (var drink in drinks)
            {
                if (budget > 0 && meta.Price + drink.Price > budget) continue;
                var judged = SpellCardJudge.Judge(
                    snapshot, activeTags, drink.Tags, foodOrder, beverageOrder, meta.FoodId);
                var total = meta.Price + drink.Price;
                if (best != null &&
                    (judged.Rating < best.Rating ||
                     (judged.Rating == best.Rating && total <= best.Total)))
                {
                    continue;
                }
                int foodRaw;
                if (snapshot.Sparrow) foodRaw = SpellCardJudge.ScoreSparrowFood(snapshot, activeTags);
                else foodRaw = SpellCardJudge.ScoreBaseFood(snapshot, activeTags, foodOrder, out _);
                bestRawFood = foodRaw;
                best = new Meal
                {
                    FoodName = meta.Name,
                    FoodPrice = meta.Price,
                    Cooker = meta.Cooker == Cooker.CookerType.Empty
                        ? string.Empty
                        : CookwareFilter.DisplayName(meta.Cooker),
                    Main = mainNames.ToArray(),
                    Extra = extraNames,
                    DrinkName = drink.Name,
                    DrinkPrice = drink.Price,
                    Rating = judged.Rating,
                    // 任务书菜真实可低分：显示真实可达分，绝不把上限写成 4 来伪装四分。
                    Cap = judged.Rating >= 4 ? 4 : Math.Min(judged.Cap, judged.Rating),
                    Perfect = judged.Rating >= 4,
                    SpecialModified = false,
                    NoExtra = bestChosen.Count == 0,
                    FoodRaw = foodRaw,
                    DrinkRaw = drink.Raw,
                };
            }

            if (best == null)
            {
                reason = $"任务书菜/配酒超出预算或没有可用酒水：{meta.Name} ¥{meta.Price}，预算 ¥{budget}";
                return false;
            }

            meals.Add(best);
            highestScore = best.Rating;
            highestCap = SpellCardJudge.SpecialMax;
            var extrasText = extraNames.Length == 0 ? "无加料" : string.Join("+", extraNames);
            reason = $"任务书菜={meta.Name}；点单=菜[{foodOrder}]/酒[{beverageOrder}]；加料={extrasText}；" +
                     $"配酒={best.DrinkName}；真实确定性评分 {best.Rating} 分（菜分 {bestRawFood} × 酒分 {best.DrinkRaw}）";
            var logReason = reason;
            Diag.DbgSb(() => $"[GuestTag] 任务书专属推荐：{logReason}；预算=¥{budget}");
            ServeDataLogger.RecordRecommendation(
                "workmission", guest, snapshot, budget, orderFoodTag, orderBeverageTag, orderKnown,
                taskDish, taskFoodId, reason, meals);
            return true;
        }

        /// <summary>
        /// 气泡专属任务（NormalOrder）：游戏指定具体菜与具体酒。
        /// 按 Evaluate 的 NormalOrder 分支精确计算：菜/酒都命中 Id 得 2 分；
        /// 有加料且新增标签命中菜侧喜好再 +1，基础上限 3；最后应用 EasterEgg。
        /// 加料只在确实能多拿这 1 分时加（优先 1 个，其次凑满 5 件触发 -1 喜好）。
        /// </summary>
        internal static bool TryRecommendTask(
            SpecialGuest? guest,
            GuestGroupController? controller,
            SpellCardJudge.Snapshot? snapshot,
            int budget,
            string taskDish,
            int taskPrice,
            int taskFoodId,
            int taskBeverageId,
            string taskBeverageName,
            int taskBeveragePrice,
            out List<Meal> meals,
            out string reason,
            out int highestScore,
            out int highestCap)
        {
            meals = new List<Meal>();
            reason = string.Empty;
            highestScore = 0;
            highestCap = 0;
            _ = guest;
            _ = controller;
            if (SceneGate.IsDayScene()) { reason = "白天休眠"; return false; }
            if (snapshot == null) { reason = "客人快照未就绪"; return false; }
            if (!snapshot.IsSpecial) { reason = "普通客人跳过"; return false; }
            if (string.IsNullOrWhiteSpace(taskDish) || taskPrice <= 0)
            {
                reason = "专属任务菜未就绪";
                return false;
            }

            var unlockedTable = RunTimeStorage.Recipes;
            var stockTable = RunTimeStorage.Ingredients;
            var drinkTable = RunTimeStorage.Beverages;
            if (unlockedTable == null || unlockedTable.Count == 0 ||
                stockTable == null || stockTable.Count == 0 ||
                drinkTable == null || drinkTable.Count == 0)
            {
                reason = "运行时菜谱/库存/酒水尚未加载";
                return false;
            }

            StaticScoreTable.EnsureBuilt();
            if (!StaticScoreTable.Ready) { reason = "静态评分表尚未生成"; return false; }

            StaticScoreTable.RecipeMeta? meta = null;
            foreach (var candidate in StaticScoreTable.Recipes)
            {
                if (candidate.FoodId != taskFoodId) continue;
                if (string.Equals(candidate.Name, taskDish, StringComparison.Ordinal))
                {
                    meta = candidate;
                    break;
                }
                if (meta == null) meta = candidate;
            }
            if (meta == null)
            {
                reason = $"未找到专属任务菜谱：{taskDish}";
                return false;
            }

            var unlocked = false;
            foreach (var id in unlockedTable)
            {
                if (id == meta.Id) { unlocked = true; break; }
            }
            if (!unlocked)
            {
                reason = $"专属任务菜未解锁：{meta.Name}";
                return false;
            }

            if (meta.Cooker != Cooker.CookerType.Empty &&
                !CookwareFilter.IsAnyAvailable(meta.Cooker))
            {
                reason = $"专属任务菜缺厨具：{meta.Name}";
                return false;
            }

            if (!HasStock(stockTable, meta.Mains))
            {
                reason = $"专属任务菜缺主料：{meta.Name}";
                return false;
            }

            var taskBeverageId2 = taskBeverageId;
            if (taskBeverageId2 < 0)
            {
                reason = "专属任务缺少指定酒水";
                return false;
            }

            var drinks = BuildBeverages(drinkTable);
            BeverageInfo? taskDrink = null;
            foreach (var drink in drinks)
            {
                if (drink.Id == taskBeverageId2)
                {
                    taskDrink = drink;
                    break;
                }
            }
            if (taskDrink == null)
            {
                reason = $"专属任务指定酒水不在库存：{taskBeverageName}#{taskBeverageId2}";
                return false;
            }

            var ingredients = BuildIngredients(stockTable);
            var mainNames = new List<string>(meta.Mains.Length);
            foreach (var id in meta.Mains) mainNames.Add(IngredientName(id) ?? ("#" + id));

            var baseTags = new HashSet<int>(meta.Tags);
            var rawTags = meta.RawTags;
            var extraSlots = Math.Min(MaxExtraSlots, Math.Max(0, 5 - meta.Mains.Length));
            var candidates = BuildCandidates(
                ingredients, meta.Mains, baseTags, meta.BanTags, snapshot, -1, extraSlots);

            int HarmOf(IngredientInfo item)
            {
                var harm = 0;
                foreach (var tag in item.Tags)
                {
                    if (baseTags.Contains(tag)) continue;
                    if (snapshot.HateFoodTags.Contains(tag)) harm++;
                }
                return harm;
            }

            int CompareCandidate(IngredientInfo a, IngredientInfo b)
            {
                var byHarm = HarmOf(a).CompareTo(HarmOf(b));
                if (byHarm != 0) return byHarm;
                var byPrice = a.Price.CompareTo(b.Price);
                if (byPrice != 0) return byPrice;
                return string.CompareOrdinal(a.Name, b.Name);
            }

            var baseAddedLiked = false;
            foreach (var tag in baseTags)
            {
                if (!rawTags.Contains(tag) && snapshot.LikeFoodTags.Contains(tag))
                {
                    baseAddedLiked = true;
                    break;
                }
            }

            var largeLiked = snapshot.LikeFoodTags.Contains(TagLargePartition) &&
                             !baseTags.Contains(TagLargePartition);
            var largeNeed = 5 - meta.Mains.Length;
            var chosen = new List<IngredientInfo>();
            if (extraSlots > 0 && candidates.Count > 0)
            {
                if (baseAddedLiked)
                {
                    candidates.Sort(CompareCandidate);
                    chosen.Add(candidates[0]);
                }
                else
                {
                    IngredientInfo? likedPick = null;
                    foreach (var item in candidates)
                    {
                        var givesLiked = false;
                        foreach (var tag in item.Tags)
                        {
                            if (baseTags.Contains(tag)) continue;
                            if (snapshot.LikeFoodTags.Contains(tag))
                            {
                                givesLiked = true;
                                break;
                            }
                        }
                        if (!givesLiked) continue;
                        if (likedPick == null || CompareCandidate(item, likedPick) < 0) likedPick = item;
                    }

                    if (likedPick != null)
                    {
                        chosen.Add(likedPick);
                    }
                    else if (largeLiked && largeNeed >= 1 && largeNeed <= extraSlots &&
                             candidates.Count >= largeNeed)
                    {
                        candidates.Sort(CompareCandidate);
                        for (var i = 0; i < largeNeed; i++) chosen.Add(candidates[i]);
                    }
                }
            }

            var activeTags = new HashSet<int>(baseTags);
            foreach (var item in chosen)
            {
                foreach (var tag in item.Tags) activeTags.Add(tag);
            }
            var totalItems = meta.Mains.Length + chosen.Count;
            if (totalItems == 5) activeTags.Add(TagLargePartition);
            if (chosen.Count > 0 || totalItems == 5)
                activeTags = ResolveFoodTags(activeTags);

            var addedLiked = false;
            foreach (var tag in activeTags)
            {
                if (!rawTags.Contains(tag) && snapshot.LikeFoodTags.Contains(tag))
                {
                    addedLiked = true;
                    break;
                }
            }

            // NormalOrder 的真实上限：菜/酒精确命中 2 分；有 modifier（加了料）且
            // GetTagDiff 的新增标签命中喜好再 +1；之后只有 EasterEgg 能抬到 4。
            var rating = 2;
            if (chosen.Count > 0 && addedLiked) rating = 3;
            rating = SpellCardJudge.ApplyEasterEgg(snapshot, rating, meta.FoodId);
            rating = Clamp(rating, 0, 4);

            var extraNames = new List<string>(chosen.Count);
            foreach (var item in chosen) extraNames.Add(item.Name);

            var meal = new Meal
            {
                FoodName = meta.Name,
                FoodPrice = taskPrice,
                Cooker = meta.Cooker == Cooker.CookerType.Empty
                    ? string.Empty
                    : CookwareFilter.DisplayName(meta.Cooker),
                Main = mainNames.ToArray(),
                Extra = extraNames.ToArray(),
                DrinkName = taskDrink.Name,
                DrinkPrice = taskDrink.Price,
                Rating = rating,
                // NormalOrder 的确定性基础上限是 3；只有 Force4 彩蛋能到 4。
                Cap = rating >= 4 ? 4 : 3,
                Perfect = rating >= 4,
                SpecialModified = false,
                NoExtra = chosen.Count == 0,
            };
            meals.Add(meal);
            highestScore = rating;
            highestCap = SpellCardJudge.SpecialMax;
            reason = $"专属任务菜={meta.Name}；指定酒={taskDrink.Name}；基础 2 分 + 加料喜好 {(rating >= 3 ? 1 : 0)}" +
                     $"；最终确定性 {rating} 分（NormalOrder 基础上限 3，4 分只来自彩蛋/其他结算机制）";
            var taskReasonForLog = reason;
            Diag.DbgSb(() => $"[GuestTag] 专属任务评分：{taskReasonForLog}；加料={(extraNames.Count == 0 ? "无" : string.Join("+", extraNames))}；预算=¥{budget}");
            ServeDataLogger.RecordRecommendation(
                "task", guest, snapshot, budget, 0, -1, false,
                taskDish, taskFoodId, reason, meals);
            return true;
        }

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        private static int ComparePerfect(Meal a, Meal b)
        {
            if (b.Rating != a.Rating) return b.Rating.CompareTo(a.Rating);
            if (b.Total != a.Total) return b.Total.CompareTo(a.Total);
            if (b.FoodPrice != a.FoodPrice) return b.FoodPrice.CompareTo(a.FoodPrice);
            var byName = string.CompareOrdinal(a.FoodName, b.FoodName);
            if (byName != 0) return byName;
            // 同一道菜（不同加料）优先少加料，其次按加料名称稳定排序。
            if (a.Extra.Length != b.Extra.Length) return a.Extra.Length.CompareTo(b.Extra.Length);
            return string.CompareOrdinal(string.Join("+", a.Extra), string.Join("+", b.Extra));
        }

        private static void KeepTop(List<Meal> top, Meal meal, int limit, Comparison<Meal> compare)
        {
            // 同一道菜只保留最优加料变体，避免面板连续三条都是“海胆刺身”。
            for (var i = 0; i < top.Count; i++)
            {
                if (!string.Equals(top[i].FoodName, meal.FoodName, StringComparison.Ordinal)) continue;
                if (compare(meal, top[i]) >= 0) return;
                top.RemoveAt(i);
                break;
            }

            top.Add(meal);
            top.Sort(compare);
            if (top.Count > limit) top.RemoveRange(limit, top.Count - limit);
        }

        private static int Clamp(int value, int min, int max)
            => value < min ? min : value > max ? max : value;

        /// <summary>
        /// 游戏的 Sellable.get_Tags 在合并菜谱/加料标签后会调用
        /// DataBaseCore.SolveTagPriority，被压制的标签不会出现在成品上。
        /// 推荐评分必须走同一套标签优先级，否则会把已被压制的喜好标签也算分。
        /// </summary>
        private static HashSet<int> ResolveFoodTags(HashSet<int> rawTags)
        {
            if (rawTags.Count == 0) return new HashSet<int>();
            try
            {
                var input = new Il2CppSystem.Collections.Generic.List<int>();
                foreach (var tag in rawTags) input.Add(tag);
                var enumerable = input.Cast<Il2CppSystem.Collections.Generic.IEnumerable<int>>();
                var resolved = DataBaseCore.SolveTagPriority(enumerable, out _);
                if (resolved == null) return new HashSet<int>(rawTags);
                var result = new HashSet<int>();
                foreach (var tag in resolved) result.Add(tag);
                return result;
            }
            catch (Exception ex)
            {
                // API 不可用时保持原有集合，不因一次读取失败清空菜品标签。
                if (_tagPriorityErrorLogged < 3)
                {
                    _tagPriorityErrorLogged++;
                    Diag.DbgSb(() => "[GuestTag] SolveTagPriority 调用失败：" + ex.GetType().Name + ": " + ex.Message);
                }
                return new HashSet<int>(rawTags);
            }
        }

        /// <summary>
        /// 在“标签集合等价组”上做最多 3 个加料的精确搜索。
        /// 目标与原逐组合枚举一致：在满足点单命中/预算前置条件的前提下，
        /// 取菜侧原始分最高；同分优先少加料。
        /// </summary>
        private static void SearchBestExtras(
            SpellCardJudge.Snapshot snapshot,
            HashSet<int> baseTags,
            int foodOrder,
            int mainsCount,
            int slots,
            List<ExtraGroup> groups,
            int baseRaw,
            bool baseMatch,
            bool sparrow,
            bool requireMatch,
            int largeWeight,
            bool largeInBase,
            out List<IngredientInfo>? bestChosen,
            out int bestRaw,
            out int states)
        {
            List<IngredientInfo>? foundChosen = null;
            var foundRaw = int.MinValue;
            var stateCount = 0;

            var count = groups.Count;
            // top[i][r]：从第 i 组起，最多再选 r 个不同正收益组能带来的最大增益和（上界）。
            var top = new int[count + 1][];
            for (var i = 0; i <= count; i++) top[i] = new int[slots + 1];
            for (var i = count - 1; i >= 0; i--)
            {
                // 优先级可能压制掉厌恶标签，因此用“正权标签之和”而非净增益做上界，
                // 否则净增益为负的组实际可能因为压制厌恶标签而提高得分。
                var gain = 0;
                foreach (var weight in groups[i].TagWeights)
                {
                    if (weight > 0) gain += weight;
                }
                for (var r = 0; r <= slots; r++) top[i][r] = top[i + 1][r];
                if (gain > 0)
                {
                    for (var r = 1; r <= slots; r++)
                    {
                        var candidate = gain + top[i + 1][r - 1];
                        if (candidate > top[i][r]) top[i][r] = candidate;
                    }
                }
            }

            var tagCounts = new Dictionary<int, int>();
            var chosen = new List<IngredientInfo>(Math.Max(0, slots));
            var currentRaw = int.MinValue;
            var currentHateCount = 0;

            void Evaluate(int selected)
            {
                stateCount++;
                var total = mainsCount + selected;
                var activeTags = new HashSet<int>(baseTags);
                foreach (var tag in tagCounts.Keys) activeTags.Add(tag);
                if (total == 5) activeTags.Add(TagLargePartition);

                int raw;
                bool matched;
                if (activeTags.SetEquals(baseTags))
                {
                    raw = baseRaw;
                    matched = baseMatch;
                }
                else
                {
                    var resolvedTags = ResolveFoodTags(activeTags);
                    if (sparrow)
                    {
                        raw = SpellCardJudge.ScoreSparrowFood(snapshot, resolvedTags);
                        matched = false;
                    }
                    else
                    {
                        raw = SpellCardJudge.ScoreBaseFood(snapshot, resolvedTags, foodOrder, out matched);
                    }
                }
                currentRaw = raw;
                var activeHates = 0;
                foreach (var tag in activeTags)
                {
                    if (!sparrow && tag == foodOrder) continue;
                    if (!snapshot.LikeFoodTags.Contains(tag) && snapshot.HateFoodTags.Contains(tag))
                        activeHates++;
                }
                currentHateCount = activeHates;

                if (!sparrow && requireMatch && !matched) return;
                if (raw > foundRaw ||
                    (raw == foundRaw && (foundChosen == null || chosen.Count < foundChosen.Count)))
                {
                    foundRaw = raw;
                    foundChosen = new List<IngredientInfo>(chosen);
                }
            }

            void AddGroupTags(ExtraGroup group)
            {
                for (var k = 0; k < group.Tags.Length; k++)
                {
                    var tag = group.Tags[k];
                    if (tagCounts.TryGetValue(tag, out var n))
                    {
                        tagCounts[tag] = n + 1;
                    }
                    else
                    {
                        tagCounts[tag] = 1;
                    }
                }
            }

            void RemoveGroupTags(ExtraGroup group)
            {
                for (var k = 0; k < group.Tags.Length; k++)
                {
                    var tag = group.Tags[k];
                    var n = tagCounts[tag] - 1;
                    if (n <= 0)
                    {
                        tagCounts.Remove(tag);
                    }
                    else
                    {
                        tagCounts[tag] = n;
                    }
                }
            }

            void Dfs(int start, int selected)
            {
                Evaluate(selected);

                var remaining = slots - selected;
                if (remaining <= 0) return;

                // 加料只可能增加标签；SolveTagPriority 的压制只会让标签变少。
                // 除了剩余组可能带来的正权，当前成品上已有、且将来可能被压制的厌恶标签
                // 也最多能各追回 1 分，同样必须计入上界。
                var upper = currentRaw + currentHateCount + top[start][remaining];
                var totalNow = mainsCount + selected;
                if (totalNow < 5 && totalNow + remaining >= 5 &&
                    !baseTags.Contains(TagLargePartition) &&
                    !tagCounts.ContainsKey(TagLargePartition) && largeWeight > 0)
                {
                    upper += largeWeight;
                }
                _ = largeInBase;

                if (foundRaw != int.MinValue)
                {
                    // 同分且未来只可能用不少于现有最佳方案的加料数时，才可安全剪掉。
                    if (upper < foundRaw ||
                        (upper == foundRaw && (foundChosen == null || selected + 1 >= foundChosen.Count)))
                    {
                        return;
                    }
                }

                for (var i = start; i < count; i++)
                {
                    var group = groups[i];
                    var maxCopies = Math.Min(remaining, group.Items.Count);
                    if (maxCopies <= 0) continue;

                    AddGroupTags(group);
                    for (var c = 1; c <= maxCopies; c++)
                    {
                        chosen.Add(group.Items[c - 1]);
                        Dfs(i + 1, selected + c);
                    }
                    for (var c = 0; c < maxCopies; c++) chosen.RemoveAt(chosen.Count - 1);
                    RemoveGroupTags(group);
                }
            }

            Dfs(0, 0);
            bestChosen = foundChosen;
            bestRaw = foundRaw;
            states = stateCount;
        }

        // ── 菜谱侧枚举 ──────────────────────────────────────────────────────

        /// <summary>
        /// 加料候选集：
        /// - 命中菜侧喜好、点单菜标签或「大份」标签的食材全部保留（无论是否带厌恶标签，
        ///   因为厌恶只按最终标签集合扣分，不能提前淘汰）；
        /// - 其余食材只作为“凑满 5 件触发大份”的填充料，按厌恶标签数量升序取最多 slots 个。
        /// 不再用“只留命中喜好 + 最多 18 种”的剪枝，避免漏掉中性/填充料组合。
        /// </summary>
        private static List<IngredientInfo> BuildCandidates(
            List<IngredientInfo> ingredients,
            int[] mains,
            HashSet<int> baseTags,
            HashSet<int> dishBanTags,
            SpellCardJudge.Snapshot snapshot,
            int foodOrderTag,
            int slots)
        {
            var mainSet = new HashSet<int>(mains);
            var useful = new List<IngredientInfo>();
            var fillers = new List<IngredientInfo>();

            foreach (var item in ingredients)
            {
                if (mainSet.Contains(item.Id)) continue;

                // [系统级死规则，不可修改] 只按菜自身 BanTags 禁用；
                // 客人厌恶标签绝不淘汰食材，只在最终得分里扣 1 分。
                var bad = false;
                foreach (var tag in item.Tags)
                {
                    if (dishBanTags.Contains(tag))
                    {
                        bad = true;
                        break;
                    }
                }
                if (bad) continue;

                var usefulTag = false;
                foreach (var tag in item.Tags)
                {
                    // 成品标签是菜谱标签与加料标签的并集；食材带的是成品已有的标签时，
                    // 选它不会改变标签集合，只能当填充料，不能算“有效加料”。
                    if (baseTags.Contains(tag)) continue;
                    if (tag == foodOrderTag ||
                        tag == TagLargePartition ||
                        snapshot.LikeFoodTags.Contains(tag))
                    {
                        usefulTag = true;
                        break;
                    }
                }

                if (usefulTag) useful.Add(item);
                else fillers.Add(item);
            }

            useful.Sort((a, b) =>
            {
                var byPrice = a.Price.CompareTo(b.Price);
                if (byPrice != 0) return byPrice;
                var byCount = b.Count.CompareTo(a.Count);
                if (byCount != 0) return byCount;
                return string.CompareOrdinal(a.Name, b.Name);
            });

            fillers.Sort((a, b) =>
            {
                var byHarm = HarmCount(a, snapshot, baseTags).CompareTo(HarmCount(b, snapshot, baseTags));
                if (byHarm != 0) return byHarm;
                var byPrice = a.Price.CompareTo(b.Price);
                if (byPrice != 0) return byPrice;
                var byCount = b.Count.CompareTo(a.Count);
                if (byCount != 0) return byCount;
                return string.CompareOrdinal(a.Name, b.Name);
            });

            var result = new List<IngredientInfo>(useful.Count + Math.Min(slots, fillers.Count));
            result.AddRange(useful);
            for (var i = 0; i < fillers.Count && i < slots; i++) result.Add(fillers[i]);
            return result;
        }

        private static int HarmCount(
            IngredientInfo item, SpellCardJudge.Snapshot snapshot, HashSet<int> baseTags)
        {
            var harm = 0;
            foreach (var tag in item.Tags)
            {
                if (baseTags.Contains(tag)) continue;
                if (snapshot.LikeFoodTags.Contains(tag)) continue;
                if (snapshot.HateFoodTags.Contains(tag)) harm++;
            }
            return harm;
        }

        private static string ItemsKey(IngredientInfo[] items)
        {
            if (items.Length == 0) return string.Empty;
            var names = new string[items.Length];
            for (var i = 0; i < names.Length; i++) names[i] = items[i].Name;
            Array.Sort(names, StringComparer.Ordinal);
            return string.Join("|", names);
        }

        /// <summary>
        /// 酒水强制兜底：食物凑不出 4 分时，至少给一杯符合点单标签且在预算内的酒。
        /// 只选库存 > 0 的酒；同条件取售价最高的一杯。
        /// </summary>
        internal static bool TryPickFallbackDrink(int orderTag, int budget, out string name, out int price)
        {
            name = string.Empty;
            price = 0;
            if (orderTag < 0) return false;

            try
            {
                var stock = RunTimeStorage.Beverages;
                if (stock == null || stock.Count == 0) return false;

                foreach (var pair in stock)
                {
                    if (pair.Value <= 0) continue;
                    if (!DataBaseCore.Beverages.ContainsKey(pair.Key)) continue;
                    var drink = DataBaseCore.Beverages[pair.Key];
                    if (drink == null) continue;
                    if (!ToSet(drink.Tags).Contains(orderTag)) continue;

                    var p = PriceOf(drink.TrueValue, drink.BaseValue);
                    if (budget > 0 && p > budget) continue;
                    if (p > price || string.IsNullOrEmpty(name))
                    {
                        var n = drink.Text?.Name;
                        if (string.IsNullOrWhiteSpace(n)) continue;
                        name = n!;
                        price = p;
                    }
                }
            }
            catch
            {
                return false;
            }

            return !string.IsNullOrEmpty(name);
        }

        private static List<BeverageInfo> BuildBeverages(
            Il2CppSystem.Collections.Generic.Dictionary<int, int> table)
        {
            var list = new List<BeverageInfo>();
            foreach (var pair in table)
            {
                if (pair.Value <= 0) continue;
                if (!StaticScoreTable.TryGetDrink(pair.Key, out var meta)) continue;

                try
                {
                    list.Add(new BeverageInfo
                    {
                        Id = pair.Key,
                        Name = meta.Name,
                        Price = meta.Price,
                        Tags = new HashSet<int>(meta.Tags),
                    });
                }
                catch
                {
                    // 单杯读不到只跳过这一杯。
                }
            }

            return list;
        }

        // ── 数据读取 ────────────────────────────────────────────────────────

        private static List<IngredientInfo> BuildIngredients(
            Il2CppSystem.Collections.Generic.Dictionary<int, int> table)
        {
            var list = new List<IngredientInfo>();
            foreach (var pair in table)
            {
                if (pair.Value <= 0) continue;

                try
                {
                    var all = DataBaseCore.Ingredients;
                    if (all == null || !all.ContainsKey(pair.Key)) continue;
                    var ingredient = all[pair.Key];
                    if (ingredient == null) continue;

                    var name = ingredient.Text?.Name;
                    if (string.IsNullOrEmpty(name)) continue;

                    var tags = new HashSet<int>();
                    AddTags(tags, ingredient.Tags);
                    // 无标签食材仍可作为凑满 5 件的无害填充料，不能提前丢弃。

                    list.Add(new IngredientInfo
                    {
                        Id = pair.Key,
                        Name = name!,
                        Price = PriceOf(ingredient.TrueValue, ingredient.BaseValue),
                        Count = pair.Value,
                        Tags = tags,
                    });
                }
                catch
                {
                    // 单种读不到只跳过。
                }
            }

            return list;
        }

        private static bool HasStock(
            Il2CppSystem.Collections.Generic.Dictionary<int, int> table,
            int[] ids)
        {
            if (ids == null || ids.Length == 0) return true;

            var need = new Dictionary<int, int>();
            foreach (var id in ids)
            {
                need[id] = need.TryGetValue(id, out var count) ? count + 1 : 1;
            }

            foreach (var pair in need)
            {
                if (!table.ContainsKey(pair.Key) || table[pair.Key] < pair.Value) return false;
            }

            return true;
        }

        private static string[] NamesOf(List<IngredientInfo> items)
        {
            var names = new string[items.Count];
            for (var i = 0; i < items.Count; i++) names[i] = items[i].Name;
            return names;
        }

        private static void AddTags(HashSet<int> target, Il2CppStructArray<int>? ids)
        {
            if (ids == null) return;
            foreach (var id in ids) target.Add(id);
        }

        private static HashSet<int> ToSet(Il2CppStructArray<int>? ids)
        {
            var set = new HashSet<int>();
            if (ids == null) return set;
            foreach (var id in ids) set.Add(id);
            return set;
        }

        private static int PriceOf(int trueValue, int baseValue)
            => trueValue > 0 ? trueValue : baseValue;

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
    }
}
