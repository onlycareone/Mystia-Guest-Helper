// ServeDataLogger.cs —— 实时记录实际上菜数据，用于对照插件预测与游戏结算。
//
// 记录点：
//   1. GuestsManager.EvaluateOrder / EvaulateManualOrder 入口：此时订单栈顶仍是
//      刚端上去的订单，能读到 ServFood / ServBeverage、加料 Modifier、菜/酒标签、
//      点单要求（SpecialOrder 标签 / NormalOrder 具体菜酒）。
//   2. SpecialGuestsController / NormalGuestsController.PostEvaluation：拿到游戏
//      实际的 EvaluationResult（0..4），对稀客还记录 finishedByPartner 与
//      obtainedExGoodRatingWithModifiers。
//   3. SpecialGuestsController.IfCanUseSpellCard：记录符卡可用性检查结果。
//
// 输出：BepInEx 日志中以 [上菜记录] 开头的行，并追加到
//       BepInEx/config/MystiaGuestTag/serve_data.jsonl（每条 JSON 一行）。
// 所有异常都在钩子内部吞掉，绝不抛进游戏主循环。

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using NightScene.GuestManagementUtility;
using GameData.Core.Collections;
using GameData.Core.Collections.NightSceneUtility;
using GameData.CoreLanguage.Collections;

namespace MystiaGuestTag;

internal static class ServeDataLogger
{
    private const string Tag = "[上菜记录]";

    private sealed class PendingServe
    {
        internal long ControllerPtr;
        internal long OrderPtr;
        internal string GuestName = string.Empty;
        internal string GuestStringId = string.Empty;
        internal int GuestId = -1;
        internal bool IsSpecial;
        internal string OrderType = string.Empty;
        internal string Request = string.Empty;
        internal string FoodName = string.Empty;
        internal string DrinkName = string.Empty;
        internal string FoodInfo = string.Empty;
        internal string DrinkInfo = string.Empty;
        internal string Modifiers = string.Empty;
        internal string FoodTags = string.Empty;
        internal string DrinkTags = string.Empty;
        internal string FoodRawTags = string.Empty;
        internal string DrinkRawTags = string.Empty;
        internal string Likes = string.Empty;
        internal string Hates = string.Empty;
        internal DateTime CapturedUtc = DateTime.UtcNow;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<long, PendingServe> Pending = new();
    private static readonly Dictionary<long, long> LastOrderByController = new();
    private static readonly Dictionary<long, DateTime> LastOrderTime = new();
    private static string _logPath = string.Empty;
    private static string _recommendPath = string.Empty;
    private static bool _recErrorLogged;
    private static readonly Dictionary<string, string> LastRecSig = new();
    private static readonly Dictionary<string, DateTime> LastRecTime = new();
    private static bool _installErrorLogged;
    private static bool _captureErrorLogged;
    private static bool _postErrorLogged;

    internal static void Install(Harmony harmony)
    {
        try
        {
            PatchManagerMethod(harmony, "EvaluateOrder", nameof(EvaluateOrder_Prefix));
            PatchManagerMethod(harmony, "EvaulateManualOrder", nameof(EvaluateOrder_Prefix));
            PatchPostEvaluation(harmony, typeof(SpecialGuestsController), nameof(SpecialPostEvaluation_Postfix));
            PatchPostEvaluation(harmony, typeof(NormalGuestsController), nameof(NormalPostEvaluation_Postfix));
            PatchIfCanUseSpellCard(harmony);
            Plugin.Logger.LogInfo($"{Tag} 上菜数据记录钩子已挂载：EvaluateOrder / EvaulateManualOrder / PostEvaluation / IfCanUseSpellCard");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"{Tag} 挂载上菜数据记录钩子失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PatchManagerMethod(Harmony harmony, string methodName, string prefixName)
    {
        try
        {
            MethodInfo? target = null;
            foreach (var method in typeof(GuestsManager).GetMethods(
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (method.Name != methodName) continue;
                var parameters = method.GetParameters();
                if (parameters.Length == 0) continue;
                if (parameters[0].ParameterType != typeof(GuestGroupController)) continue;
                target = method;
                break;
            }

            if (target == null)
            {
                Plugin.Logger.LogWarning($"{Tag} 找不到 GuestsManager.{methodName}，该入口未记录");
                return;
            }

            harmony.Patch(
                target,
                prefix: new HarmonyMethod(typeof(ServeDataLogger), prefixName));
            Plugin.Logger.LogInfo($"{Tag} 上菜入口钩子已挂载：GuestsManager.{methodName}");
        }
        catch (Exception ex)
        {
            if (!_installErrorLogged)
            {
                _installErrorLogged = true;
                Plugin.Logger.LogWarning($"{Tag} 挂载 GuestsManager.{methodName} 失败：{ex.Message}");
            }
        }
    }

    private static void PatchPostEvaluation(Harmony harmony, Type controllerType, string postfixName)
    {
        try
        {
            MethodInfo? method = null;
            foreach (var candidate in controllerType.GetMethods(
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (candidate.Name != "PostEvaluation") continue;
                if (candidate.GetParameters().Length != 4) continue;
                method = candidate;
                break;
            }
            if (method == null)
            {
                var names = new List<string>();
                foreach (var candidate in controllerType.GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (candidate.Name != "PostEvaluation") continue;
                    names.Add(candidate.ToString() ?? "?");
                }
                Plugin.Logger.LogWarning(
                    $"{Tag} 找不到 {controllerType.Name}.PostEvaluation（同名方法：{(names.Count == 0 ? "无" : string.Join(" / ", names))}）");
                return;
            }

            harmony.Patch(
                method,
                postfix: new HarmonyMethod(typeof(ServeDataLogger), postfixName));
            Plugin.Logger.LogInfo($"{Tag} 结算结果钩子已挂载：{controllerType.Name}.PostEvaluation");
        }
        catch (Exception ex)
        {
            if (!_installErrorLogged)
            {
                _installErrorLogged = true;
                Plugin.Logger.LogWarning($"{Tag} 挂载 {controllerType.Name}.PostEvaluation 失败：{ex.Message}");
            }
        }
    }

    private static void PatchIfCanUseSpellCard(Harmony harmony)
    {
        try
        {
            MethodInfo? target = null;
            foreach (var method in typeof(SpecialGuestsController).GetMethods(
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (method.Name != "IfCanUseSpellCard") continue;
                if (method.GetParameters().Length != 2) continue;
                target = method;
                break;
            }

            if (target == null) return;

            harmony.Patch(
                target,
                postfix: new HarmonyMethod(typeof(ServeDataLogger), nameof(IfCanUseSpellCard_Postfix)));
            Plugin.Logger.LogInfo($"{Tag} 符卡检查钩子已挂载：SpecialGuestsController.IfCanUseSpellCard");
        }
        catch (Exception ex)
        {
            if (!_installErrorLogged)
            {
                _installErrorLogged = true;
                Plugin.Logger.LogWarning($"{Tag} 挂载 IfCanUseSpellCard 失败：{ex.Message}");
            }
        }
    }

    /// <summary>EvaluateOrder / EvaulateManualOrder 入口：订单仍在栈顶时抓完整上菜快照。</summary>
    private static void EvaluateOrder_Prefix(GuestGroupController toEvaluate)
    {
        if (SceneGate.IsDayScene() || !PhaseGate.IsNightWorkPhaseFast()) return;
        try
        {
            if (toEvaluate == null || toEvaluate.Pointer == IntPtr.Zero) return;

            var stack = toEvaluate.AllOrdersData;
            if (stack == null || stack.Count == 0)
            {
                Plugin.Logger.LogInfo($"{Tag} 上菜入口：订单栈为空，跳过（{GuestNameOf(toEvaluate)}）");
                return;
            }

            var order = stack.Peek();
            if (order == null || order.Pointer == IntPtr.Zero) return;

            var controllerPtr = toEvaluate.Pointer.ToInt64();
            var orderPtr = order.Pointer.ToInt64();
            var now = DateTime.UtcNow;
            lock (Gate)
            {
                // 同一订单可能同时/重复进入两个评价入口，短时间内只记一次。
                if (LastOrderByController.TryGetValue(controllerPtr, out var lastPtr) &&
                    lastPtr == orderPtr &&
                    LastOrderTime.TryGetValue(controllerPtr, out var lastTime) &&
                    (now - lastTime).TotalSeconds < 5)
                {
                    return;
                }

                LastOrderByController[controllerPtr] = orderPtr;
                LastOrderTime[controllerPtr] = now;
            }

            var capture = BuildCapture(toEvaluate, order);
            if (capture == null) return;

            lock (Gate)
            {
                Pending[controllerPtr] = capture;
                // 防止长时间不结算时字典无限增长。
                if (Pending.Count > 64)
                {
                    var cutoff = DateTime.UtcNow.AddMinutes(-30);
                    var stale = new List<long>();
                    foreach (var pair in Pending)
                        if (pair.Value.CapturedUtc < cutoff) stale.Add(pair.Key);
                    foreach (var key in stale) Pending.Remove(key);
                }
            }

            var line = FormatCaptureLine(capture);
            Plugin.Logger.LogInfo($"{Tag} {line}");
            AppendJson(capture, null, false, false);
        }
        catch (Exception ex)
        {
            if (_captureErrorLogged) return;
            _captureErrorLogged = true;
            Plugin.Logger.LogWarning($"{Tag} 记录上菜数据失败（后续静默）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static PendingServe? BuildCapture(GuestGroupController controller, GuestsManager.OrderBase order)
    {
        var special = controller.TryCast<SpecialGuestsController>();
        var capture = new PendingServe
        {
            ControllerPtr = controller.Pointer.ToInt64(),
            OrderPtr = order.Pointer.ToInt64(),
            IsSpecial = special != null,
            GuestName = GuestNameOf(controller),
            OrderType = order.Type.ToString(),
        };

        if (special != null && special.SpecialGuest != null && special.SpecialGuest.Pointer != IntPtr.Zero)
        {
            capture.GuestId = special.SpecialGuest.Id;
            capture.GuestStringId = safeString(() => special.SpecialGuest.stringId);
            capture.Likes = FormatTags(special.EvaluateLikeFoodTags, true);
            capture.Hates = FormatTags(special.EvaluateHateFoodTags, true);
            try
            {
                var bevLikes = special.SpecialGuest.LikeBevTag;
                if (bevLikes != null) capture.Likes += " | 酒喜好=" + FormatTags(bevLikes, false);
            }
            catch { }
        }
        else
        {
            try
            {
                if (controller.OrderingGuest != null && controller.OrderingGuest.Pointer != IntPtr.Zero)
                    capture.GuestId = controller.OrderingGuest.Id;
            }
            catch { }
            capture.Likes = FormatTags(controller.EvaluateLikeFoodTags, true);
            capture.Hates = FormatTags(controller.EvaluateHateFoodTags, true);
        }

        if (order.TryCast<GuestsManager.SpecialOrder>() is { } specialOrder)
        {
            capture.Request = $"Special foodTag={specialOrder.RequestFoodTag} bevTag={specialOrder.RequestBeverageTag}";
        }
        else if (order.TryCast<GuestsManager.NormalOrder>() is { } normalOrder)
        {
            var requestFood = normalOrder.RequestFood;
            var requestBev = normalOrder.RequestBeverage;
            capture.Request =
                "Normal food=" + SellableBrief(requestFood) + " bev=" + SellableBrief(requestBev);
        }
        else
        {
            capture.Request = order.Type.ToString();
        }

        var food = order.ServFood;
        if (food == null || food.Pointer == IntPtr.Zero) food = order.ServedFoodInAir;
        var drink = order.ServBeverage;
        if (drink == null || drink.Pointer == IntPtr.Zero) drink = order.ServedBeverageInAir;

        if (food != null && food.Pointer != IntPtr.Zero)
        {
            capture.FoodName = SellableName(food);
            capture.FoodInfo = SellableBrief(food);
            capture.FoodRawTags = FormatTags(food.RawTags, true);
            capture.FoodTags = FormatTags(food.Tags, true);
            capture.Modifiers = FormatModifiers(food.Modifier);
        }
        else
        {
            capture.FoodName = "(空)";
            capture.FoodInfo = "(空)";
        }

        if (drink != null && drink.Pointer != IntPtr.Zero)
        {
            capture.DrinkName = SellableName(drink);
            capture.DrinkInfo = SellableBrief(drink);
            capture.DrinkRawTags = FormatTags(drink.RawTags, false);
            capture.DrinkTags = FormatTags(drink.Tags, false);
        }
        else
        {
            capture.DrinkName = "(空)";
            capture.DrinkInfo = "(空)";
        }

        return capture;
    }

    private static string FormatCaptureLine(PendingServe c)
    {
        var sb = new StringBuilder();
        sb.Append("时间=").Append(c.CapturedUtc.ToLocalTime().ToString("HH:mm:ss.fff"));
        sb.Append(" 客人=").Append(c.GuestName);
        sb.Append("(Id=").Append(c.GuestId);
        if (!string.IsNullOrEmpty(c.GuestStringId)) sb.Append(",stringId=").Append(c.GuestStringId);
        sb.Append(c.IsSpecial ? ",稀客" : ",普通");
        sb.Append(") 类型=").Append(c.OrderType);
        sb.Append(" 点单=").Append(c.Request);
        sb.Append(" 菜=").Append(c.FoodInfo);
        sb.Append(" 加料=").Append(string.IsNullOrEmpty(c.Modifiers) ? "无" : c.Modifiers);
        sb.Append(" 酒=").Append(c.DrinkInfo);
        sb.Append(" | 菜原生tags=").Append(c.FoodRawTags);
        sb.Append(" 菜当前tags=").Append(c.FoodTags);
        sb.Append(" 酒原生tags=").Append(c.DrinkRawTags);
        sb.Append(" 酒当前tags=").Append(c.DrinkTags);
        sb.Append(" | 喜好=").Append(c.Likes);
        sb.Append(" 厌恶=").Append(c.Hates);
        return sb.ToString();
    }

    /// <summary>SpecialGuestsController.PostEvaluation 结算后置：记录游戏真实评价。</summary>
    private static void SpecialPostEvaluation_Postfix(
        SpecialGuestsController __instance,
        GuestGroupController.EvaluationResult evaluationType,
        bool finishedByPartner,
        bool obtainedExGoodRatingWithModifiers)
        => LogEvaluation(__instance, evaluationType, finishedByPartner, obtainedExGoodRatingWithModifiers, true);

    private static void NormalPostEvaluation_Postfix(
        NormalGuestsController __instance,
        GuestGroupController.EvaluationResult evaluationType,
        bool finishedByPartner)
        => LogEvaluation(__instance, evaluationType, finishedByPartner, false, false);

    private static void LogEvaluation(
        GuestGroupController controller,
        GuestGroupController.EvaluationResult evaluationType,
        bool finishedByPartner,
        bool obtainedExGoodRatingWithModifiers,
        bool isSpecial)
    {
        try
        {
            if (controller == null || controller.Pointer == IntPtr.Zero) return;
            PendingServe? capture;
            lock (Gate)
            {
                Pending.TryGetValue(controller.Pointer.ToInt64(), out capture);
                if (capture != null) Pending.Remove(controller.Pointer.ToInt64());
            }

            var guestName = capture?.GuestName ?? GuestNameOf(controller);
            var result = evaluationType.ToString();
            var sb = new StringBuilder();
            sb.Append("结算 时间=").Append(DateTime.Now.ToString("HH:mm:ss.fff"));
            sb.Append(" 客人=").Append(guestName);
            sb.Append(" 结果=").Append(result).Append('(').Append((int)evaluationType).Append(')');
            sb.Append(" 合作上菜=").Append(finishedByPartner ? "是" : "否");
            if (isSpecial)
                sb.Append(" 加料ExGood=").Append(obtainedExGoodRatingWithModifiers ? "是" : "否");
            if (capture != null)
            {
                sb.Append(" | 菜=").Append(capture.FoodInfo);
                sb.Append(" 加料=").Append(string.IsNullOrEmpty(capture.Modifiers) ? "无" : capture.Modifiers);
                sb.Append(" 酒=").Append(capture.DrinkInfo);
                sb.Append(" 点单=").Append(capture.Request);
            }
            else
            {
                sb.Append(" | (未捕获到订单快照)");
            }

            Plugin.Logger.LogInfo($"{Tag} {sb}");
            AppendJson(capture, evaluationType, finishedByPartner, obtainedExGoodRatingWithModifiers);
        }
        catch (Exception ex)
        {
            if (_postErrorLogged) return;
            _postErrorLogged = true;
            Plugin.Logger.LogWarning($"{Tag} 记录结算结果失败（后续静默）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>SpecialGuestsController.IfCanUseSpellCard 后置：判断奖励符卡是否可用。</summary>
    private static void IfCanUseSpellCard_Postfix(SpecialGuestsController __instance, bool __result, object[] __args)
    {
        try
        {
            if (__instance == null || __instance.Pointer == IntPtr.Zero) return;
            var guest = __instance.SpecialGuest;
            var name = GuestNameOf(__instance);
            var spellType = 0;
            try
            {
                if (__args != null && __args.Length > 0 && __args[0] != null)
                    spellType = Convert.ToInt32(__args[0]);
            }
            catch { }
            var sid = guest != null && guest.Pointer != IntPtr.Zero ? guest.Id : -1;
            Plugin.Logger.LogInfo(
                $"{Tag} 符卡检查 时间={DateTime.Now:HH:mm:ss.fff} 客人={name}(Id={sid}) spellType={spellType} 可用={(__result ? "是" : "否")}");
        }
        catch
        {
            // 观察钩子绝不能影响游戏。
        }
    }

    private static void AppendJson(
        PendingServe? capture,
        GuestGroupController.EvaluationResult? evaluation,
        bool finishedByPartner,
        bool obtainedExGoodRatingWithModifiers)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"time\":\"").Append(JsonEscape(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))).Append("\",");
            sb.Append("\"stage\":\"").Append(evaluation.HasValue ? "evaluated" : "served").Append("\",");
            if (capture != null)
            {
                sb.Append("\"guestName\":\"").Append(JsonEscape(capture.GuestName)).Append("\",");
                sb.Append("\"guestId\":").Append(capture.GuestId).Append(',');
                sb.Append("\"guestStringId\":\"").Append(JsonEscape(capture.GuestStringId)).Append("\",");
                sb.Append("\"isSpecial\":").Append(capture.IsSpecial ? "true" : "false").Append(',');
                sb.Append("\"orderType\":\"").Append(JsonEscape(capture.OrderType)).Append("\",");
                sb.Append("\"request\":\"").Append(JsonEscape(capture.Request)).Append("\",");
                sb.Append("\"food\":\"").Append(JsonEscape(capture.FoodInfo)).Append("\",");
                sb.Append("\"foodName\":\"").Append(JsonEscape(capture.FoodName)).Append("\",");
                sb.Append("\"foodRawTags\":\"").Append(JsonEscape(capture.FoodRawTags)).Append("\",");
                sb.Append("\"foodTags\":\"").Append(JsonEscape(capture.FoodTags)).Append("\",");
                sb.Append("\"modifiers\":\"").Append(JsonEscape(capture.Modifiers)).Append("\",");
                sb.Append("\"drink\":\"").Append(JsonEscape(capture.DrinkInfo)).Append("\",");
                sb.Append("\"drinkName\":\"").Append(JsonEscape(capture.DrinkName)).Append("\",");
                sb.Append("\"drinkRawTags\":\"").Append(JsonEscape(capture.DrinkRawTags)).Append("\",");
                sb.Append("\"drinkTags\":\"").Append(JsonEscape(capture.DrinkTags)).Append("\",");
                sb.Append("\"likes\":\"").Append(JsonEscape(capture.Likes)).Append("\",");
                sb.Append("\"hates\":\"").Append(JsonEscape(capture.Hates)).Append("\",");
            }
            if (evaluation.HasValue)
            {
                sb.Append("\"result\":\"").Append(JsonEscape(evaluation.Value.ToString())).Append("\",");
                sb.Append("\"resultValue\":").Append((int)evaluation.Value).Append(',');
                sb.Append("\"finishedByPartner\":").Append(finishedByPartner ? "true" : "false").Append(',');
                sb.Append("\"obtainedExGoodRatingWithModifiers\":")
                    .Append(obtainedExGoodRatingWithModifiers ? "true" : "false").Append(',');
            }
            sb.Append("\"controllerPtr\":").Append(capture?.ControllerPtr ?? 0).Append(',');
            sb.Append("\"orderPtr\":").Append(capture?.OrderPtr ?? 0);
            sb.Append('}');

            var path = GetLogPath();
            File.AppendAllText(path, sb.ToString() + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
            // 文件写入失败不影响游戏；BepInEx 日志仍然保留。
        }
    }

    /// <summary>
    /// 持久化推荐计算结果（独立 JSONL 追加，不随 BepInEx/LogOutput.log 重启清空）。
    /// 供“上菜记录”与推荐记录按时间/客人对照。
    /// </summary>
    internal static void RecordRecommendation(
        string source,
        SpecialGuest? guest,
        SpellCardJudge.Snapshot? snapshot,
        int budget,
        int orderFoodTag,
        int orderBeverageTag,
        bool orderKnown,
        string taskDish,
        int taskFoodId,
        string reason,
        IReadOnlyList<SuggestMealsEngine.Meal>? meals)
    {
        try
        {
            if (meals == null || meals.Count == 0) return;
            var snapshotId = snapshot?.GuestId ?? -1;
            var stringId = snapshot?.StringId ?? string.Empty;
            if (string.IsNullOrEmpty(stringId) && guest != null)
                stringId = safeString(() => guest.stringId);
            var guestName = "(未知)";
            try
            {
                if (guest != null && guest.Text != null && !string.IsNullOrEmpty(guest.Text.Name))
                    guestName = guest.Text.Name;
            }
            catch { }
            if (guestName == "(未知)" && !string.IsNullOrEmpty(stringId)) guestName = stringId;

            var mealSig = new StringBuilder();
            foreach (var meal in meals)
            {
                if (meal == null) continue;
                mealSig.Append(meal.FoodName).Append('|').Append(meal.DrinkName).Append('|')
                    .Append(meal.Rating).Append('|').Append(meal.FoodRaw).Append('|')
                    .Append(meal.DrinkRaw).Append('|').Append(meal.FoodPrice + meal.DrinkPrice).Append('|');
                if (meal.Extra != null)
                    for (var i = 0; i < meal.Extra.Length; i++) mealSig.Append(meal.Extra[i]).Append('+');
                mealSig.Append(';');
            }
            var sig = source + "|" + snapshotId + "|" + orderKnown + "|" + orderFoodTag + "|" +
                      orderBeverageTag + "|" + taskFoodId + "|" + (taskDish ?? string.Empty) + "|" + mealSig;
            var dedupKey = snapshotId + "|" + (stringId ?? string.Empty) + "|" + source;
            var now = DateTime.UtcNow;
            lock (Gate)
            {
                if (LastRecSig.TryGetValue(dedupKey, out var oldSig) && oldSig == sig &&
                    LastRecTime.TryGetValue(dedupKey, out var oldTime) &&
                    (now - oldTime).TotalSeconds < 3)
                {
                    return;
                }
                LastRecSig[dedupKey] = sig;
                LastRecTime[dedupKey] = now;
                if (LastRecSig.Count > 128)
                {
                    var stale = new List<string>();
                    foreach (var pair in LastRecTime)
                        if ((now - pair.Value).TotalSeconds > 300) stale.Add(pair.Key);
                    foreach (var k in stale)
                    {
                        LastRecSig.Remove(k);
                        LastRecTime.Remove(k);
                    }
                    if (LastRecSig.Count > 128)
                    {
                        LastRecSig.Clear();
                        LastRecTime.Clear();
                    }
                }
            }

            var line = new StringBuilder(1024);
            line.Append('{');
            line.Append("\"time\":\"").Append(JsonEscape(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))).Append("\",");
            line.Append("\"stage\":\"recommended\",");
            line.Append("\"source\":\"").Append(JsonEscape(source)).Append("\",");
            line.Append("\"guestName\":\"").Append(JsonEscape(guestName)).Append("\",");
            line.Append("\"guestId\":").Append(snapshotId >= 0 ? snapshotId : (guest != null ? guest.Id : -1)).Append(',');
            line.Append("\"guestStringId\":\"").Append(JsonEscape(stringId)).Append("\",");
            line.Append("\"budget\":").Append(budget).Append(',');
            line.Append("\"orderFoodTag\":").Append(orderFoodTag).Append(',');
            line.Append("\"orderBeverageTag\":").Append(orderBeverageTag).Append(',');
            line.Append("\"orderKnown\":").Append(orderKnown ? "true" : "false").Append(',');
            line.Append("\"taskDish\":\"").Append(JsonEscape(taskDish ?? string.Empty)).Append("\",");
            line.Append("\"taskFoodId\":").Append(taskFoodId).Append(',');
            line.Append("\"reason\":\"").Append(JsonEscape(reason ?? string.Empty)).Append("\",");
            line.Append("\"meals\":[");
            var first = true;
            foreach (var meal in meals)
            {
                if (meal == null) continue;
                if (!first) line.Append(',');
                first = false;
                line.Append('{');
                line.Append("\"foodName\":\"").Append(JsonEscape(meal.FoodName ?? string.Empty)).Append("\",");
                line.Append("\"foodPrice\":").Append(meal.FoodPrice).Append(',');
                line.Append("\"cooker\":\"").Append(JsonEscape(meal.Cooker ?? string.Empty)).Append("\",");
                AppendStringArray(line, "main", meal.Main);
                line.Append(',');
                AppendStringArray(line, "extra", meal.Extra);
                line.Append(',');
                line.Append("\"drinkName\":\"").Append(JsonEscape(meal.DrinkName ?? string.Empty)).Append("\",");
                line.Append("\"drinkPrice\":").Append(meal.DrinkPrice).Append(',');
                line.Append("\"rating\":").Append(meal.Rating).Append(',');
                line.Append("\"cap\":").Append(meal.Cap).Append(',');
                line.Append("\"perfect\":").Append(meal.Perfect ? "true" : "false").Append(',');
                line.Append("\"dishOnly\":").Append(meal.DishOnly ? "true" : "false").Append(',');
                line.Append("\"foodRaw\":").Append(meal.FoodRaw).Append(',');
                line.Append("\"drinkRaw\":").Append(meal.DrinkRaw).Append(',');
                line.Append("\"total\":").Append(meal.Total);
                line.Append('}');
            }
            line.Append("]}");

            File.AppendAllText(GetRecommendPath(), line.ToString() + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            if (_recErrorLogged) return;
            _recErrorLogged = true;
            Plugin.Logger.LogWarning($"{Tag} 记录推荐数据失败（后续静默）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void AppendStringArray(StringBuilder sb, string name, string[]? values)
    {
        sb.Append('"').Append(name).Append("\":[");
        if (values != null)
        {
            for (var i = 0; i < values.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(JsonEscape(values[i] ?? string.Empty)).Append('"');
            }
        }
        sb.Append(']');
    }

    private static string GetRecommendPath()
    {
        if (!string.IsNullOrEmpty(_recommendPath)) return _recommendPath;
        var dir = Path.Combine(Paths.ConfigPath, "MystiaGuestTag");
        Directory.CreateDirectory(dir);
        _recommendPath = Path.Combine(dir, "recommend_data.jsonl");
        return _recommendPath;
    }

    private static string GetLogPath()
    {
        if (!string.IsNullOrEmpty(_logPath)) return _logPath;
        var dir = Path.Combine(Paths.ConfigPath, "MystiaGuestTag");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "serve_data.jsonl");
        return _logPath;
    }

    private static string GuestNameOf(GuestGroupController controller)
    {
        try
        {
            var name = controller.OnGetGuestName();
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        catch { }
        return "(未知)";
    }

    private static string safeString(Func<string?> read)
    {
        try { return read() ?? string.Empty; } catch { return string.Empty; }
    }

    private static string SellableName(Sellable? sellable)
    {
        try
        {
            if (sellable == null || sellable.Pointer == IntPtr.Zero) return "(空)";
            return sellable.Text?.Name ?? "(无名)";
        }
        catch { return "(读取失败)"; }
    }

    private static string SellableBrief(Sellable? sellable)
    {
        try
        {
            if (sellable == null || sellable.Pointer == IntPtr.Zero) return "(空)";
            var name = sellable.Text?.Name ?? "(无名)";
            var price = sellable.TrueValue > 0 ? sellable.TrueValue : sellable.BaseValue;
            return $"{name}#{sellable.Id}(¥{price})";
        }
        catch { return "(读取失败)"; }
    }

    private static string FormatModifiers(Il2CppStructArray<int>? modifiers)
    {
        if (modifiers == null || modifiers.Length == 0) return string.Empty;
        var parts = new List<string>(modifiers.Length);
        for (var i = 0; i < modifiers.Length; i++)
        {
            var id = modifiers[i];
            var name = "(未知)";
            try
            {
                var ingredient = DataBaseCore.RefIngredient(id);
                if (ingredient != null && ingredient.Pointer != IntPtr.Zero)
                    name = ingredient.Text?.Name ?? "(无名)";
            }
            catch { }
            parts.Add($"{name}#{id}");
        }
        return string.Join(",", parts);
    }

    private static string FormatTags(Il2CppStructArray<int>? tags, bool food)
    {
        if (tags == null || tags.Length == 0) return "[]";
        var parts = new List<string>(tags.Length);
        for (var i = 0; i < tags.Length; i++)
        {
            var id = tags[i];
            var name = string.Empty;
            try
            {
                name = food ? DataBaseLanguage.GetFoodTag(id) : DataBaseLanguage.GetBeverageTag(id);
            }
            catch { }
            parts.Add(string.IsNullOrEmpty(name) ? id.ToString() : $"{name}({id})");
        }
        return "[" + string.Join(",", parts) + "]";
    }

    private static string JsonEscape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var sb = new StringBuilder(value!.Length + 16);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < ' ') sb.Append("\\u").Append(((int)ch).ToString("x4"));
                    else sb.Append(ch);
                    break;
            }
        }
        return sb.ToString();
    }
}
