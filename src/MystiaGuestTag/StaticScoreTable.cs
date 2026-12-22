// StaticScoreTable.cs —— 营业前构建的静态评分表（菜谱 / 酒水）
//
// 目的：晚上营业时不再对每道菜、每杯酒反复读 IL2CPP 的 Tags / Ingredients / CookerType。
// 只缓存与库存、订单无关的静态数据；库存、解锁、气泡、预算仍在运行时判断。
//
// 表在第一次推荐时从 DataBaseCore 构建一次，之后整个进程复用；
// 菜谱/酒水数量变化（DLC/读档）时自动重建。

using System;
using System.Collections.Generic;
using GameData.Core.Collections;
using GameData.Core.Collections.NightSceneUtility;
using GameData.RunTime.Common;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace MystiaGuestTag
{
    internal static class StaticScoreTable
    {
        internal sealed class RecipeMeta
        {
            internal int Id;
            internal int FoodId;
            internal string Name = string.Empty;
            internal int Price;
            internal Cooker.CookerType Cooker;
            internal int[] Mains = Array.Empty<int>();
            internal HashSet<int> Tags = new();
            internal HashSet<int> RawTags = new();
            internal HashSet<int> BanTags = new();
            internal Sellable? Food;
        }

        internal sealed class DrinkMeta
        {
            internal int Id;
            internal string Name = string.Empty;
            internal int Price;
            internal HashSet<int> Tags = new();
            internal Sellable? Drink;
        }

        private static readonly object Gate = new();
        private static readonly List<RecipeMeta> _recipes = new();
        private static readonly List<DrinkMeta> _drinks = new();
        private static readonly Dictionary<int, DrinkMeta> _drinkById = new();
        private static int _builtRecipeCount = -1;
        private static int _builtDrinkCount = -1;
        private static string _builtPopSignature = string.Empty;

        internal static bool Ready { get; private set; }
        internal static IReadOnlyList<RecipeMeta> Recipes => _recipes;
        internal static IReadOnlyList<DrinkMeta> Drinks => _drinks;

        internal static bool TryGetDrink(int id, out DrinkMeta meta)
            => _drinkById.TryGetValue(id, out meta!);

        internal static void EnsureBuilt()
        {
            try
            {
                var recipes = DataBaseCore.Recipes;
                var beverages = DataBaseCore.Beverages;
                var rc = recipes?.Count ?? 0;
                var bc = beverages?.Count ?? 0;
                if (rc == 0 || bc == 0) return;

                lock (Gate)
                {
                    var popSignature = ReadPopSignature();
                    if (Ready && rc == _builtRecipeCount && bc == _builtDrinkCount &&
                        popSignature == _builtPopSignature) return;

                    _recipes.Clear();
                    _drinks.Clear();
                    _drinkById.Clear();

                    foreach (var pair in recipes!)
                    {
                        try
                        {
                            var recipe = pair.Value;
                            var food = recipe?.Food;
                            var name = food?.Text?.Name;
                            if (recipe == null || food == null || string.IsNullOrWhiteSpace(name)) continue;

                            var price = PriceOf(food.TrueValue, food.BaseValue);
                            var tags = new HashSet<int>();
                            // 原生 Sellable.get_Tags()：基础 tags + 价格标签(-2/-3)
                            // + additiveTags + GetPopTag()，全部由游戏自己算好。
                            AddTags(tags, food.Tags);

                            _recipes.Add(new RecipeMeta
                            {
                                Id = recipe.Id,
                                FoodId = food.Id,
                                Name = name!,
                                Price = price,
                                Cooker = recipe.CookerType,
                                Mains = ReadIds(recipe.Ingredients),
                                Tags = tags,
                                RawTags = ToSet(food.RawTags),
                                BanTags = ToSet(food.BanTags),
                                Food = food,
                            });
                        }
                        catch
                        {
                            // 单道菜读不到只跳过。
                        }
                    }

                    foreach (var pair in beverages!)
                    {
                        try
                        {
                            var drink = pair.Value;
                            var name = drink?.Text?.Name;
                            if (drink == null || string.IsNullOrWhiteSpace(name)) continue;

                            var tags = new HashSet<int>();
                            // 酒水同名属性；原生 get_Tags() 不含价格标签，但含 GetPopTag()。
                            AddTags(tags, drink.Tags);
                            var meta = new DrinkMeta
                            {
                                Id = pair.Key,
                                Name = name!,
                                Price = PriceOf(drink.TrueValue, drink.BaseValue),
                                Tags = tags,
                                Drink = drink,
                            };
                            _drinks.Add(meta);
                            _drinkById[meta.Id] = meta;
                        }
                        catch
                        {
                            // 单杯读不到只跳过。
                        }
                    }

                    _builtRecipeCount = rc;
                    _builtDrinkCount = bc;
                    _builtPopSignature = popSignature;
                    Ready = _recipes.Count > 0 && _drinks.Count > 0;
                    var rebuiltRecipes = _recipes.Count;
                    var rebuiltDrinks = _drinks.Count;
                    Diag.DbgSb(() => $"[GuestTag] 静态评分表重建：菜={rebuiltRecipes} 酒={rebuiltDrinks} 今日流行签名={popSignature}");
                }
            }
            catch
            {
                Ready = false;
            }
        }

        /// <summary>
        /// 每日流行会通过 Sellable.get_Tags() 注入 -20/-21 反应标签；
        /// 旧表只按菜谱/酒水数量判断缓存，跨天或流行刷新后仍用旧标签。
        /// 这里把今日流行数组作为建表签名，变化就重建，保证流行真正参与算分。
        /// </summary>
        private static string ReadPopSignature()
        {
            try
            {
                var foodLike = RunTimePlayerData.GetPopFoodTags(RunTimePlayerData.PopType.Like);
                var foodHate = RunTimePlayerData.GetPopFoodTags(RunTimePlayerData.PopType.Hate);
                var bevLike = RunTimePlayerData.GetPopBevTags(RunTimePlayerData.PopType.Like);
                var bevHate = RunTimePlayerData.GetPopBevTags(RunTimePlayerData.PopType.Hate);
                return JoinTags(foodLike) + "|" + JoinTags(foodHate) + "|" +
                       JoinTags(bevLike) + "|" + JoinTags(bevHate);
            }
            catch
            {
                return "unavailable";
            }
        }

        private static string JoinTags(Il2CppStructArray<int>? values)
        {
            if (values == null) return string.Empty;
            var parts = new string[values.Length];
            for (var i = 0; i < values.Length; i++) parts[i] = values[i].ToString();
            return string.Join(",", parts);
        }

        private static int PriceOf(int trueValue, int baseValue)
        {
            var v = trueValue > 0 ? trueValue : baseValue;
            return v < 0 ? 0 : v;
        }

        private static int[] ReadIds(Il2CppStructArray<int>? values)
        {
            if (values == null) return Array.Empty<int>();
            var result = new int[values.Length];
            for (var i = 0; i < values.Length; i++) result[i] = values[i];
            return result;
        }

        private static void AddTags(HashSet<int> target, Il2CppStructArray<int>? tags)
        {
            if (tags == null) return;
            for (var i = 0; i < tags.Length; i++) target.Add(tags[i]);
        }

        private static HashSet<int> ToSet(Il2CppStructArray<int>? tags)
        {
            var set = new HashSet<int>();
            if (tags == null) return set;
            for (var i = 0; i < tags.Length; i++) set.Add(tags[i]);
            return set;
        }

    }
}
