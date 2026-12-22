using System;
using System.Collections.Generic;
using System.Reflection;
using GameData.Core.Collections;
using GameData.Core.Collections.CharacterUtility;
using GameData.Core.Collections.NightSceneUtility;
using GameData.RunTime.Common;
using HarmonyLib;
using NightScene.GuestManagementUtility;
using Night.UI.HUD.Ordering;

namespace MystiaGuestTag;

/// <summary>
/// 稀客识别与点单数据采集（重写版）。
///
/// 只做三件事：
///   1. 从 GuestsManager.AllPresentedGuestGroupController 里认出「正在等单」的稀客；
///   2. 读取这一单的 requestFoodTag / requestBeverageTag / orderKnown；
///   3. 严格按 9 参接口交给 SetMatchRecommender.Recommend，绝不在这里做任何推荐/评分。
///
/// 面板成员 = 游戏左下角「待上菜订单列表」成员：controller.IsOrdering == false 时立即剔除。
/// </summary>
internal static class SpecialGuestTracking
{
    private const string HarmonyTag = "[GuestTag]";

    /// <summary>喜好标签最多取几个，防止面板被超长标签撑爆。</summary>
    private const int MaxLikeTags = 12;

    /// <summary>厌恶标签最多取几个。</summary>
    private const int MaxHateTags = 8;

    /// <summary>在场名单刷新节流：上完菜/离店要立刻反映到面板，50ms 足够。</summary>
    private const float RefreshIntervalSeconds = 0.05f;

    /// <summary>快照缓存：0.15 秒内复用，避免 OnGUI 每帧排序产生垃圾；状态变化会主动失效。</summary>
    private const float SnapshotCacheSeconds = 0.15f;

    /// <summary>刚离店的防闪窗口：50ms 内回来就当没走；离店只由 PruneAbsent 按真实在场名单剔除。</summary>
    private static readonly TimeSpan PresentGrace = TimeSpan.FromMilliseconds(50);

    /// <summary>一条已识别稀客的展示数据。只读快照，UI 不直接访问游戏对象。</summary>
    internal sealed class SeenGuest
    {
        /// <summary>是否「已确认入座并进入订单列表」；只有 RefreshPresent 看到 IsOrdering 才置真。</summary>
        public bool Seated { get; set; }

        public SeenGuest(
            string stringId,
            int id,
            string displayName,
            string[]? tags,
            string[] hateTags,
            string[] beverageLikes,
            SetMatchRecommender.RecommendationResult food,
            SetMatchRecommender.RecommendationResult beverage,
            int budget,
            int requestFoodTag,
            int requestBeverageTag,
            bool orderKnown,
            long orderToken,
            DateTime? firstSeenUtc = null,
            bool hasOrdered = false,
            bool dining = false,
            string workTaskDish = "",
            int workTaskFoodId = -1)
        {
            StringId = stringId ?? string.Empty;
            Id = id;
            DisplayName = displayName ?? string.Empty;
            Tags = tags;
            HateTags = hateTags ?? Array.Empty<string>();
            BeverageLikes = beverageLikes ?? Array.Empty<string>();
            Recommendations = food.Items;
            FoodLabel = food.Label;
            HasFoodPreference = food.HasPreference;
            BeverageRecommendations = beverage.Items;
            BeverageLabel = beverage.Label;
            HasBeveragePreference = beverage.HasPreference;
            Budget = budget;
            RequestFoodTag = requestFoodTag;
            RequestBeverageTag = requestBeverageTag;
            OrderToken = orderToken;
            OrderKnown = orderKnown;
            HasOrdered = hasOrdered;
            Dining = dining;
            FirstSeenUtc = firstSeenUtc ?? DateTime.UtcNow;
            LastSeenUtc = DateTime.UtcNow;
            WorkTaskDish = workTaskDish ?? string.Empty;
            WorkTaskFoodId = workTaskFoodId;
        }

        /// <summary>上完菜/开始进食后置真；面板必须立刻不再显示这位客人的推荐。</summary>
        public bool Served { get; private set; }

        public string StringId { get; }
        public int Id { get; }
        public string DisplayName { get; }

        /// <summary>喜好标签；null 表示未收录且运行时也读不到。</summary>
        public string[]? Tags { get; }

        /// <summary>厌恶标签；空数组 = 这位稀客没有厌恶标签。</summary>
        public string[] HateTags { get; }

        /// <summary>酒水喜好标签。</summary>
        public string[] BeverageLikes { get; }

        /// <summary>推荐菜品文本（已带售价）。上完菜后会被清空。</summary>
        public string[] Recommendations { get; private set; }

        /// <summary>菜品行前缀：完美套餐 / 无匹配 / 等待点单 / 未收录 / 数据未就绪。</summary>
        public string FoodLabel { get; private set; }

        public bool HasFoodPreference { get; }

        /// <summary>推荐酒水文本（已带售价）。上完菜后会被清空。</summary>
        public string[] BeverageRecommendations { get; private set; }

        /// <summary>酒水行前缀。</summary>
        public string BeverageLabel { get; private set; }

        public bool HasBeveragePreference { get; }

        /// <summary>这一顿最多能掏多少钱；0 = 没读到，按不限预算处理。</summary>
        public int Budget { get; }

        /// <summary>点单气泡里的菜品要求标签 id；-1 = 这一项没要求。</summary>
        public int RequestFoodTag { get; }

        /// <summary>点单气泡是否已经弹出且还在。</summary>
        public bool OrderKnown { get; private set; }

        /// <summary>这一顿是否已经点过单（点过就一直为真，气泡消失不回退）。</summary>
        public bool HasOrdered { get; }

        /// <summary>点过单且气泡已消失 = 正在用餐。</summary>
        public bool Dining { get; private set; }

        /// <summary>点单气泡里的酒水要求标签 id；-1 = 这一项没要求。</summary>
        public int RequestBeverageTag { get; }

        /// <summary>这一单的唯一令牌（OrderBase 指针）；同一客人换单后必须不同。</summary>
        public long OrderToken { get; }

        public DateTime FirstSeenUtc { get; }

        /// <summary>营业中任务书指定的任务菜（空=当前没有任务书委托）。</summary>
        public string WorkTaskDish { get; }

        public int WorkTaskFoodId { get; }

        public DateTime LastSeenUtc { get; set; }

        /// <summary>
        /// 菜已经端上去 / 客人开始进食：立刻清空推荐数据并标记 Served。
        /// UI 看到 Served 会马上把这行剔除，不再画旧推荐；防闪缓存也会同步剔除。
        /// </summary>
        internal void MarkServed()
        {
            Served = true;
            Dining = true;
            OrderKnown = false;
            Recommendations = Array.Empty<string>();
            BeverageRecommendations = Array.Empty<string>();
            FoodLabel = string.Empty;
            BeverageLabel = string.Empty;
            LastSeenUtc = DateTime.UtcNow;
            lock (Gate) { TaskByGuest.Remove(Id); }       // 上一单的任务菜也一并作废
            InvalidateSnapshotCache();                     // 快照立即改成“用餐中”，不等 150ms TTL
            SetMatchRecommender.ClearGuest(StringId);     // 换单/上菜：旧单缓存立即作废
            GuestTagOverlay.InvalidateRenderCache();     // 防闪缓存也必须丢，旧套餐不能复活
        }
    }

    private static readonly Dictionary<string, SeenGuest> Seen = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> UnknownReported = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> HateLogged = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string[]?> LiveTagCache = new(StringComparer.OrdinalIgnoreCase);

    // ★ 气泡专属任务缓存：OrderController.AddOrder 时直接抓 NormalOrder 的具体菜名。
    // 不能只靠 AllOrdersData.Peek()，因为 Record() 触发时订单栈可能还没压入 NormalOrder。
    private static readonly Dictionary<int, (string Dish, int Price, long Token, int FoodId, int BeverageId, string BeverageName, int BeveragePrice)> TaskByGuest = new();

    private static readonly object Gate = new();

    private static List<SeenGuest>? _snapshotCache;
    private static float _snapshotCacheTime = -999f;
    private static float _lastRefreshTime = -999f;

    // 新气泡动画/入栈有约 0.5 秒延迟：这之前只显示 [等待点单...]。
    // AddOrder 后 0.55 秒由 OrderController.Update 的 postfix 补一次刷新；
    // 仍然在 Unity 主线程，但不在 OnGUI 绘制里算分。
    private static float _lastAddOrderTime = -999f;
    private static bool _pendingOrderRefresh;
    // 同一个订单对象可能被 AddOrder 重复回调；重复回调绝不能反复重置 0.5 秒窗口。
    private static long _lastAddOrderPointer;
    // 最近一次被采纳的专属任务令牌，仅用于去重日志。
    private static long _lastTaskAcceptedToken;
    // 订单轮询：气泡的“菜/酒需求”不一定伴随 AddOrder/RemoveOrder 事件。
    // 这里只做轻量轮询触发；重活由 SetMatchRecommender 的订单锁/缓存挡住。
    private static float _lastOrderPollTime = -999f;
    private const float OrderPollInterval = 0.25f;
    private static string _lastPresentLog = string.Empty;
    private static bool _refreshFailureLogged;
    private static bool _probeFailureLogged;
    private static bool _orderRawLogged;
    private static readonly Dictionary<int, long> _lastOrderRawTokenByGuest = new();
    private static bool _workMissionProbeFailed;
    private static readonly Dictionary<int, string> _lastWorkMissionLog = new();
    private static int _nonSpecialSkipped;
    private static int _manualHookMissLogged;

    /// <summary>只挂一个观察用 postfix；真正的采集在 RefreshPresent 里按订单列表做。</summary>
    internal static void Install(Harmony harmony)
    {
        try
        {
            MethodInfo? target = null;
            foreach (var method in typeof(GuestsManager).GetMethods(
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (method.Name != nameof(GuestsManager.SpawnSpecialGuestGroup)) continue;
                target = method;
                break;
            }

            if (target == null)
            {
                Plugin.Logger.LogError($"{HarmonyTag} 找不到 GuestsManager.SpawnSpecialGuestGroup，生成观察钩子未挂载");
                return;
            }

            harmony.Patch(
                target,
                postfix: new HarmonyMethod(typeof(SpecialGuestTracking), nameof(SpawnSpecialGuestGroup_Postfix)));

            // m08515：算分从 OnGUI 剥离。订单新增/移除是稀客坐下与离店的真实事件，
            // 在这里刷新名单并触发一次推荐，OnGUI 只负责读取 Seen 缓存。
            PatchOrderEvent(harmony, "AddOrder", nameof(AddOrder_Postfix));
            PatchOrderEvent(harmony, "RemoveOrder", nameof(OrderChanged_Postfix));
            // 上菜/评价是“立刻切成用餐中”的真实事件；不能等 IsOrdering 翻面或下一次轮询。
            PatchServeEvaluation(harmony, "EvaluateOrder");
            PatchServeEvaluation(harmony, "EvaulateManualOrder");
            // 专属任务由时间线走 SetNormalManualControlledOrder（NormalOrder），
            // 入口直接带 controller + foodId + bevId，比 OrderController.AddOrder 更可靠。
            PatchNormalManualOrder(harmony);
            // 新单/上菜/离店的即时刷新交给 OnGUI 里的 50ms 轻量轮询；
            // 游戏没有 OrderController.Update，不再尝试挂不存在的延迟刷新钩子。

            Plugin.Logger.LogInfo($"{HarmonyTag} 稀客生成观察钩子已挂载：{target.Name}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"{HarmonyTag} 挂载稀客生成观察钩子失败：{ex}");
        }
    }

    /// <summary>挂 GuestsManager.SetNormalManualControlledOrder：时间线专属任务单的真实入口。</summary>
    private static void PatchNormalManualOrder(Harmony harmony)
    {
        try
        {
            MethodInfo? target = null;
            foreach (var method in typeof(GuestsManager).GetMethods(
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (method.Name != "SetNormalManualControlledOrder") continue;
                if (method.GetParameters().Length != 5) continue;
                target = method;
                break;
            }

            if (target == null)
            {
                Plugin.Logger.LogWarning($"{HarmonyTag} 找不到 GuestsManager.SetNormalManualControlledOrder，专属任务入口钩子未挂载");
                return;
            }

            harmony.Patch(
                target,
                postfix: new HarmonyMethod(typeof(SpecialGuestTracking), nameof(SetNormalManualControlledOrder_Postfix)));
            Plugin.Logger.LogInfo($"{HarmonyTag} 专属任务入口钩子已挂载：GuestsManager.SetNormalManualControlledOrder");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"{HarmonyTag} 挂载 GuestsManager.SetNormalManualControlledOrder 失败：{ex.Message}");
        }
    }

    /// <summary>
    /// SetNormalManualControlledOrder 之后：入口已经拿到稀客 controller 与菜/酒 ID，
    /// 不依赖 NormalOrder.Guest 的运行时类型（专属任务单可能不是 SpecialGuest 实例），
    /// 直接按 controller 类型与菜品 ID 记录任务，并在订单栈里取真实 token。
    /// </summary>
    private static void SetNormalManualControlledOrder_Postfix(
        GuestGroupController manualControlled, int foodId, int bevId)
    {
        if (SceneGate.IsDayScene() || !PhaseGate.IsNightWorkPhaseFast()) return;
        try
        {
            if (manualControlled == null || manualControlled.Pointer == IntPtr.Zero) return;
            var special = manualControlled.TryCast<SpecialGuestsController>();
            if (special == null)
            {
                if (System.Threading.Interlocked.Increment(ref _manualHookMissLogged) <= 3)
                {
                    try
                    {
                        Plugin.Logger.LogInfo(
                            $"{HarmonyTag} 入口钩子跳过非稀客手动单：controllerType={manualControlled.GetType().Name} 菜#{foodId}");
                    }
                    catch { }
                }
                return;
            }
            var specialGuest = special.SpecialGuest;
            if (specialGuest == null || specialGuest.Pointer == IntPtr.Zero) return;

            var food = DataBaseCore.RefFood(foodId);
            if (food == null || food.Pointer == IntPtr.Zero) return;
            var dish = food.Text?.Name;
            if (string.IsNullOrWhiteSpace(dish)) return;
            var price = food.TrueValue > 0 ? food.TrueValue : food.BaseValue;

            var bev = bevId >= 0 ? DataBaseCore.RefBeverage(bevId) : null;
            var bevIdValue = -1;
            var bevName = string.Empty;
            var bevPrice = 0;
            if (bev != null && bev.Pointer != IntPtr.Zero)
            {
                bevIdValue = bev.Id;
                bevName = bev.Text?.Name ?? string.Empty;
                bevPrice = bev.TrueValue > 0 ? bev.TrueValue : bev.BaseValue;
            }

            long token = 0;
            try
            {
                var stack = manualControlled.AllOrdersData;
                if (stack != null)
                {
                    foreach (var entry in stack)
                    {
                        if (entry == null || entry.Pointer == IntPtr.Zero) continue;
                        var normal = entry.TryCast<GuestsManager.NormalOrder>();
                        if (normal == null) continue;
                        var req = normal.RequestFood;
                        if (req == null || req.Pointer == IntPtr.Zero || req.Id != foodId) continue;
                        token = entry.Pointer.ToInt64();
                        break;
                    }
                    if (token == 0 && stack.Count > 0)
                    {
                        var top = stack.Peek();
                        if (top != null && top.Pointer != IntPtr.Zero) token = top.Pointer.ToInt64();
                    }
                }
            }
            catch
            {
                // token 读不到时仍先记录菜品；下一轮 ReadPendingRequestTags 会补读栈顶。
            }

            var guestId = specialGuest.Id;
            lock (Gate)
            {
                TaskByGuest[guestId] = (dish!, price, token, food.Id, bevIdValue, bevName, bevPrice);
                _snapshotCache = null;
                _snapshotCacheTime = -999f;
            }
            Diag.DbgSb(() => $"{HarmonyTag} 捕获入口专属任务：guestId={guestId} 菜={dish} 价=¥{price} 酒={bevName}#{bevIdValue} ¥{bevPrice} token={token}");
            try { RefreshPresent(); } catch { }
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{HarmonyTag} 捕获入口专属任务失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>订单事件 Hook：AddOrder 抓专属任务菜，RemoveOrder 刷新名单。</summary>
    private static void PatchOrderEvent(Harmony harmony, string methodName, string postfixName)
    {
        try
        {
            MethodInfo? target = null;
            foreach (var method in typeof(OrderController).GetMethods(
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            {
                if (method.Name != methodName) continue;
                target = method;
                break;
            }

            if (target == null)
            {
                Plugin.Logger.LogWarning($"{HarmonyTag} 找不到 OrderController.{methodName}，订单事件钩子未挂载");
                return;
            }

            harmony.Patch(
                target,
                postfix: new HarmonyMethod(typeof(SpecialGuestTracking), postfixName));

            Plugin.Logger.LogInfo($"{HarmonyTag} 订单事件钩子已挂载：OrderController.{methodName}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"{HarmonyTag} 挂载 OrderController.{methodName} 失败：{ex.Message}");
        }
    }

    /// <summary>OrderController.Update：只负责在 0.55 秒后补一次新单刷新，不做评分时直接返回。</summary>
    private static void PatchOrderUpdate(Harmony harmony)
    {
        try
        {
            MethodInfo? target = null;
            foreach (var method in typeof(OrderController).GetMethods(
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (method.Name != "Update") continue;
                if (method.GetParameters().Length != 0) continue;
                target = method;
                break;
            }

            if (target == null)
            {
                Plugin.Logger.LogWarning($"{HarmonyTag} 找不到 OrderController.Update，新单延迟刷新未挂载");
                return;
            }

            harmony.Patch(
                target,
                postfix: new HarmonyMethod(typeof(SpecialGuestTracking), nameof(OrderController_Update_Postfix)));

            Plugin.Logger.LogInfo($"{HarmonyTag} 订单更新钩子已挂载：OrderController.Update");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"{HarmonyTag} 挂载 OrderController.Update 失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 订单状态轮询：气泡的“菜需求/酒需求”可能分两次出现，且不一定伴随
    /// AddOrder/RemoveOrder 事件。这里每 0.25 秒轻量触发一次 RefreshPresent；
    /// 真正的算分由 SetMatchRecommender 的订单锁/缓存按签名挡住，不会每帧重算。
    /// </summary>
    private static void OrderController_Update_Postfix()
    {
        // 第一行必须是白天/非营业秒退：连轮询计时器都不读。
        if (SceneGate.IsDayScene() || !PhaseGate.IsNightWorkPhaseFast()) return;

        var now = UnityEngine.Time.unscaledTime;
        if (now - _lastOrderPollTime < OrderPollInterval) return;
        _lastOrderPollTime = now;

        // 新单 0.55 秒动画窗口内不扫，避免把隐藏中的气泡当作“无点单”。
        if (_pendingOrderRefresh && now - _lastAddOrderTime < 0.55f) return;
        _pendingOrderRefresh = false;

        try
        {
            RefreshPresent();
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{HarmonyTag} 订单轮询刷新失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>上菜评价入口：评价开始即代表这单已经端上去，立刻刷新为用餐中。</summary>
    private static void PatchServeEvaluation(Harmony harmony, string methodName)
    {
        try
        {
            MethodInfo? target = null;
            foreach (var method in typeof(GuestsManager).GetMethods(
                         BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (method.Name != methodName) continue;
                if (method.GetParameters().Length == 0) continue;
                target = method;
                break;
            }

            if (target == null) return;

            harmony.Patch(
                target,
                postfix: new HarmonyMethod(typeof(SpecialGuestTracking), nameof(EvaluateOrder_Postfix)));

            Plugin.Logger.LogInfo($"{HarmonyTag} 上菜评价钩子已挂载：GuestsManager.{methodName}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"{HarmonyTag} 挂载 GuestsManager.{methodName} 失败：{ex.Message}");
        }
    }

    private static void EvaluateOrder_Postfix()
    {
        if (SceneGate.IsDayScene() || !PhaseGate.IsNightWorkPhaseFast()) return;
        try
        {
            // EvaluateOrder 已在入口把 HasEvaluated 置 true；RefreshPresent 现在
            // 把 HasEvaluated 直接当“已经上菜”，不再依赖 IsOrdering 是否已翻面。
            RefreshPresent();
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{HarmonyTag} 上菜即时刷新失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>AddOrder 之后：立刻抓 NormalOrder 的具体菜名，存档到 TaskByGuest。</summary>
    private static void AddOrder_Postfix(GuestsManager.OrderBase orderBase)
    {
        // 白天/非营业：补丁即使被游戏触发，也一行不读。
        if (SceneGate.IsDayScene() || !PhaseGate.IsNightWorkPhaseFast()) return;
        try
        {
            if (orderBase == null || orderBase.Pointer == IntPtr.Zero) return;

            // 同一订单可能被 AddOrder 重复回调；重复回调只认第一次。
            var orderPointer = orderBase.Pointer.ToInt64();
            if (orderPointer == _lastAddOrderPointer) return;
            _lastAddOrderPointer = orderPointer;

            // 不再使用全局 0.5 秒静默窗口：它会让任何客人的订单把场上所有稀客
            // 面板先清成“等待”，再恢复菜单（上菜/换单时一闪一闪的直接原因）。
            // 这里只负责把 NormalOrder 的任务菜与指定酒水抓下来。
            var normal = orderBase.TryCast<GuestsManager.NormalOrder>();
            if (normal == null || normal.Pointer == IntPtr.Zero) return;

            var guest = normal.Guest;
            if (guest == null || guest.Pointer == IntPtr.Zero) return;

            // 只记录稀客的专属任务单。普通客人也有 NormalOrder，且运行时 ID
            // 可能与某位稀客相同（日志中普通客 3000/3001 与稀客撞 ID），
            // 若不过滤会把稀客真正的任务覆盖掉。
            var specialGuest = guest.TryCast<SpecialGuest>();
            if (specialGuest == null || specialGuest.Pointer == IntPtr.Zero) return;

            var food = normal.RequestFood;
            if (food == null || food.Pointer == IntPtr.Zero) return;

            var dish = food.Text?.Name;
            if (string.IsNullOrWhiteSpace(dish)) return;

            var price = food.TrueValue > 0 ? food.TrueValue : food.BaseValue;
            var guestId = specialGuest.Id;

            var bev = normal.RequestBeverage;
            var bevId = -1;
            var bevName = string.Empty;
            var bevPrice = 0;
            if (bev != null && bev.Pointer != IntPtr.Zero)
            {
                bevId = bev.Id;
                bevName = bev.Text?.Name ?? string.Empty;
                bevPrice = bev.TrueValue > 0 ? bev.TrueValue : bev.BaseValue;
            }

            lock (Gate)
            {
                TaskByGuest[guestId] = (dish!, price, orderBase.Pointer.ToInt64(), food.Id, bevId, bevName, bevPrice);
            }

            Diag.DbgSb(() => $"{HarmonyTag} 捕获气泡专属任务：guestId={guestId} 菜={dish} 价=¥{price} 酒={bevName}#{bevId} ¥{bevPrice}");
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{HarmonyTag} 捕获专属任务失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>AddOrder/RemoveOrder 之后调用；只在这里扫描一次名单，绝不在 OnGUI 里扫。</summary>
    private static void OrderChanged_Postfix()
    {
        // 第一行秒退：白天/非营业连 try 块都不进。
        if (SceneGate.IsDayScene() || !PhaseGate.IsNightWorkPhaseFast()) return;
        try
        {
            RefreshPresent();
        }
        catch (Exception ex)
        {
            if (_refreshFailureLogged) return;
            _refreshFailureLogged = true;
            Plugin.Logger.LogWarning($"{HarmonyTag} 订单事件刷新失败（后续静默）：{ex.Message}");
        }
    }

    /// <summary>生成阶段只观察，不登记；防止准备阶段刷出的稀客在面板上变成幽灵。</summary>
    private static void SpawnSpecialGuestGroup_Postfix(SpecialGuestsController __result)
    {
        // 白天/非营业：不观察、不读 IL2CPP。
        if (SceneGate.IsDayScene() || !PhaseGate.IsNightWorkPhaseFast()) return;
        try
        {
            if (__result == null || __result.Pointer == IntPtr.Zero) return;
            Diag.DbgSb(() => $"{HarmonyTag} 稀客生成（仅观察）：{SafeString(() => __result.SpecialGuest.stringId)}");
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{HarmonyTag} 读取稀客生成结果失败：{ex.GetType().Name}");
        }
    }

    /// <summary>节流刷新：OnGUI 每帧调用，实际最多 50ms 扫一次。</summary>
    internal static void RefreshPresentIfDue()
    {
        if (SceneGate.IsDayScene()) return;               // 白天大地图：一帧都不刷新，连计时器都不碰
        if (!PhaseGate.IsNightWorkPhase()) return;        // 非营业：同样不摸计时器
        var now = UnityEngine.Time.unscaledTime;
        if (now - _lastRefreshTime < RefreshIntervalSeconds) return;
        _lastRefreshTime = now;
        RefreshPresent();
    }

    /// <summary>
    /// 刷新在场稀客：只认 GuestsManager.AllPresentedGuestGroupController 里、
    /// 且 controller.IsOrdering == true 的稀客；上完菜 IsOrdering 翻 false 后 0.5 秒内剔除。
    /// </summary>
    internal static void RefreshPresent()
    {
        try
        {
            if (SceneGate.IsDayScene()) return;      // 双保险：任何调用路径进白天都立刻退出
            if (!PhaseGate.IsNightWorkPhase()) return;

            var manager = GuestsManager.Instance;
            if (manager == null || manager.Pointer == IntPtr.Zero) return;

            var presented = manager.AllPresentedGuestGroupController;
            if (presented == null) return;

            var alive = new HashSet<string>(StringComparer.Ordinal);

            foreach (var controller in presented)
            {
                if (controller == null || controller.Pointer == IntPtr.Zero) continue;

                var special = controller.TryCast<SpecialGuestsController>();
                if (special == null || special.Pointer == IntPtr.Zero) continue;

                var guest = special.SpecialGuest;
                if (guest == null || guest.Pointer == IntPtr.Zero) continue;

                if (!IsSpecialGuestId(SafeInt(() => guest.Id), guest))
                {
                    CountNonSpecialSkip();
                    continue;
                }

                // 游戏在 EvaluateOrder 入口就会把 HasEvaluated 置 true：
                // 这代表这单已经端上去开始结算，不再等 IsOrdering 翻面，
                // 也不再等订单栈清空（否则旧菜单会多停几十/几百毫秒）。
                var isOrderingNow = SafeBool(() => controller.IsOrdering);
                var hasEvaluatedNow = SafeBool(() => controller.HasEvaluated);
                if (hasEvaluatedNow || !isOrderingNow)
                {
                    var noOrders = SafeInt(() =>
                    {
                        var stack = controller.AllOrdersData;
                        return stack == null ? 0 : stack.Count;
                    }) == 0;

                    var servedKey = GuestKey(guest, SafeInt(() => guest.Id));
                    var alreadyOrdered = false;
                    lock (Gate)
                    {
                        if (Seen.TryGetValue(servedKey, out var previousSeen))
                            alreadyOrdered = previousSeen.HasOrdered;
                    }

                    // 关键：只有“已经点过单”且订单栈清零，才可能是上完菜。
                    // 刚坐下还没点单的客人订单栈同样是 0，绝不能当成 Served，
                    // 否则挂机时整行会被 HasRenderableGuest 过滤掉，面板看起来消失。
                    var servedNow = false;
                    if (hasEvaluatedNow || (noOrders && alreadyOrdered))
                    {
                        var newlyServed = false;
                        lock (Gate)
                        {
                            if (Seen.TryGetValue(servedKey, out var served))
                            {
                                if (!served.Served)
                                {
                                    served.MarkServed();
                                    newlyServed = true;
                                }
                                else
                                {
                                    // 用餐中每次轮询只续期，不再重复清缓存/清锁。
                                    served.LastSeenUtc = DateTime.UtcNow;
                                }
                            }
                        }
                        if (newlyServed)
                        {
                            SpellCardJudge.Forget(servedKey);
                            DrinkShelfHighlighter.RemoveGuest(servedKey);
                        }
                        // 仍坐在店里：保留 SeenGuest，面板显示 [用餐中...]；
                        // 只有真正从 AllPresentedGuestGroupController 消失，PruneAbsent 才剔除。
                        alive.Add(servedKey);
                        servedNow = true;
                    }

                    if (servedNow) continue;

                    // ★ 刚坐下、还没点单：也立刻 Record 成 [等待客人点单...]，
                    // 不能等到 IsOrdering 变 true 才出现面板，否则玩家会看到
                    // “客人已经坐下但插件过了几秒才弹出来”。
                    // 这里最坏只是多一次轻量读单，真正的算分仍由 Recommend 的
                    // OrderKnown=false 分支直接短路。
                }

                var id = Record(special);
                if (string.IsNullOrEmpty(id)) continue;

                MarkSeated(id);
                alive.Add(id);
            }

            PruneAbsent(alive);
            LogPresentOnce();
        }
        catch (Exception ex)
        {
            if (_refreshFailureLogged) return;
            _refreshFailureLogged = true;
            Plugin.Logger.LogWarning($"{HarmonyTag} 刷新在场稀客失败（后续静默）：{ex.Message}");
        }
    }

    private static string GuestKey(SpecialGuest guest, int id)
    {
        var stringId = SanitizeName(SafeString(() => guest.stringId));
        return stringId.Length == 0 ? "#" + id : stringId;
    }

    /// <summary>
    /// 采集一位稀客：读取气泡三项数据，然后严格按 9 参调用推荐器。
    /// 这里不做任何评分、不挑菜、不补位。
    /// </summary>
    internal static string? Record(SpecialGuestsController controller)
    {
        try
        {
            GameCompatibility.ProbeOnce();
            var guest = controller.SpecialGuest;
            if (guest == null || guest.Pointer == IntPtr.Zero) return null;

            var id = SafeInt(() => guest.Id);
            if (!IsSpecialGuestId(id, guest)) return null;

            var stringId = SanitizeName(SafeString(() => guest.stringId));
            if (stringId.Length == 0) stringId = "#" + id;

            var runtimeName = SafeString(() => controller.OnGetGuestName());
            var displayName = SanitizeName(string.IsNullOrWhiteSpace(runtimeName) ? stringId : runtimeName);
            if (displayName.Length == 0) displayName = stringId;

            // 任务书委托（“营业中请某位稀客品尝某道菜”）与酒吧点单是两套系统。
            // 真源是 RunTimeScheduler；不能只依赖 NormalOrder/气泡缓存。
            var hasWorkMission = ReadWorkMission(guest, out var workDish, out var workPrice, out var workFoodId);

            // 点单气泡先读：这是最便宜的“换单指纹”。
            var request = ReadPendingRequestTags(controller, guest);
            var hasTaskDish = hasWorkMission ||
                              (request.OrderKnown && !string.IsNullOrWhiteSpace(request.TaskDish));

            // ★ 订单没变时直接复用 SeenGuest，绝不重读喜好/预算/标签，也绝不重算推荐。
            // 0.25 秒轮询只负责发现“气泡标签/订单令牌变化”，不是每次都重算。
            // 但专属任务菜必须单独放行：它可能和普通标签单共享同一个订单令牌，
            // 如果只看 token/tags，会把“任务菜刚捕获”的那次更新吞掉。
            if (!hasTaskDish)
            {
                lock (Gate)
                {
                    if (Seen.TryGetValue(stringId, out var unchanged) &&
                        !unchanged.Dining &&
                        unchanged.OrderToken == request.OrderToken &&
                        unchanged.OrderKnown == request.OrderKnown &&
                        unchanged.RequestFoodTag == request.Food &&
                        unchanged.RequestBeverageTag == request.Beverage &&
                        unchanged.WorkTaskDish == workDish &&
                        unchanged.WorkTaskFoodId == (hasWorkMission ? workFoodId : -1))
                    {
                        return unchanged.StringId;
                    }
                }
            }

            var tags = GetOrReadLiveTags(stringId, guest) ?? Array.Empty<string>();
            var hateTags = ReadHateTags(guest);
            LogHateOnce(stringId, hateTags);

            var beverageLikes = SetMatchRecommender.ReadBeverageLikes(guest);

            // 钱包上限：MaxFundCarry 是这一顿最多能掏的钱；读不到再试 GetFund。
            var budget = SafeInt(() => controller.MaxFundCarry);
            if (budget <= 0) budget = SafeInt(() => controller.GetFund);
            if (budget < 0) budget = 0;

            // 点单气泡：菜品要求 / 酒水要求 / 气泡是否已弹出。

            // ★ 任务书委托优先于酒吧 NormalOrder 任务；两者都要求有效菜名 + 正价格。
            var taskDish = string.Empty;
            var taskPrice = 0;
            var taskFoodId = 0;
            var taskBeverageId = -1;
            var taskBeverageName = string.Empty;
            var taskBeveragePrice = 0;
            var workMission = false;
            if (hasWorkMission && workPrice > 0)
            {
                taskDish = workDish;
                taskPrice = workPrice;
                taskFoodId = workFoodId;
                workMission = true;
            }
            else
            {
                // ★ 无气泡即无任务：OrderKnown 为 false 时，即使缓存里有旧菜名也绝不承认。
                taskDish = request.OrderKnown ? request.TaskDish : string.Empty;
                taskPrice = request.TaskPrice;
                taskFoodId = request.TaskFoodId;
                taskBeverageId = request.TaskBeverageId;
                taskBeverageName = request.TaskBeverageName;
                taskBeveragePrice = request.TaskBeveragePrice;
                if (string.IsNullOrWhiteSpace(taskDish) || taskPrice <= 0)
                {
                    taskDish = string.Empty;
                }
            }

            // ★ 换单/上菜：上一单的锁、缓存、酒水高亮必须在这位客人再次坐下时全部作废。
            var orderChanged = false;
            lock (Gate)
            {
                if (Seen.TryGetValue(stringId, out var previous) &&
                    (previous.OrderToken != request.OrderToken ||
                     previous.OrderKnown != request.OrderKnown ||
                     previous.Dining))
                {
                    SetMatchRecommender.ClearGuest(stringId);
                    orderChanged = true;
                }
            }
            if (orderChanged)
            {
                // 同时清 UI 的 1.5 秒防闪缓存，绝不让旧单套餐在空窗期借尸还魂。
                GuestTagOverlay.InvalidateRenderCache();
            }

            // ★ 坐下瞬间：把真实 WeightedTag[] / 活动状态一次读进快照，之后 UI 与枚举只读缓存。
            if (controller.ControllType == GuestsManager.GuestType.Special)
            {
                SpellCardJudge.Capture(guest, controller);
            }

            // ★ 唯一入口：带上 controller 与当前订单令牌。
            SetMatchRecommender.Recommend(
                guest,
                stringId,
                displayName,
                budget,
                request.Food,
                request.OrderKnown,
                request.Beverage,
                controller,
                taskDish,
                taskPrice,
                request.OrderToken,
                taskFoodId,
                taskBeverageId,
                taskBeverageName,
                taskBeveragePrice,
                workMission,
                out var food,
                out var beverage);

            DateTime? firstSeen = null;
            var alreadyOrdered = false;
            lock (Gate)
            {
                if (Seen.TryGetValue(stringId, out var previous))
                {
                    firstSeen = previous.FirstSeenUtc;
                    alreadyOrdered = previous.HasOrdered;
                }
            }

            var hasOrdered = request.OrderKnown || alreadyOrdered;
            // 已下过单、当前订单栈没有任何可读要求 → 用餐中；不再用全局静默窗口。
            var dining = hasOrdered && !request.OrderKnown;

            var seen = new SeenGuest(
                stringId,
                id,
                displayName,
                tags,
                hateTags,
                beverageLikes,
                food,
                beverage,
                budget,
                request.Food,
                request.Beverage,
                request.OrderKnown,
                request.OrderToken,
                firstSeen,
                hasOrdered,
                dining,
                hasWorkMission ? workDish : string.Empty,
                hasWorkMission ? workFoodId : -1);

            lock (Gate)
            {
                Seen[seen.StringId] = seen;
                _snapshotCache = null;
                _snapshotCacheTime = -999f;
            }

            if (tags.Length == 0) ReportUnknown(stringId, id, runtimeName);
            return seen.StringId;
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"{HarmonyTag} 登记稀客失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 读栈顶订单：
    /// - SpecialOrder：带气泡标签（菜品/酒水要求标签）。
    /// - NormalOrder：带一道具体的菜（专属任务气泡），读取菜名与价格；这类单子无视预算/评分，直接置顶。
    /// 读不到就返回空任务，不影响普通推荐。
    /// </summary>
    internal static bool HasActiveTask(int guestId)
    {
        lock (Gate)
        {
            return TaskByGuest.TryGetValue(guestId, out var task) &&
                   !string.IsNullOrWhiteSpace(task.Dish) &&
                   task.Price > 0;
        }
    }

    /// <summary>
    /// 任务书委托真源：营业中是否有“请这位稀客品尝某道菜”的任务。
    /// 只读运行时调度器，不依赖酒吧订单类型；读不到就当作没有任务（不兜底编造）。
    /// </summary>
    private static bool ReadWorkMission(SpecialGuest guest, out string dish, out int price, out int foodId)
    {
        dish = string.Empty;
        price = 0;
        foodId = -1;
        if (guest == null || guest.Pointer == IntPtr.Zero) return false;
        try
        {
            var id = guest.Id;
            var found = RunTimeScheduler.ContainsSpecialNPCServeInWorkMission(id, out var taskFoodId);
            if (!found || taskFoodId < 0) return false;
            var food = DataBaseCore.RefFood(taskFoodId);
            if (food == null || food.Pointer == IntPtr.Zero) return false;
            var name = food.Text?.Name ?? string.Empty;
            var p = food.TrueValue > 0 ? food.TrueValue : food.BaseValue;
            if (string.IsNullOrWhiteSpace(name) || p <= 0) return false;
            dish = name!;
            price = p;
            foodId = taskFoodId;

            string last;
            if (!_lastWorkMissionLog.TryGetValue(id, out last) || last != dish)
            {
                _lastWorkMissionLog[id] = dish;
                var loggedId = id;
                var loggedDish = dish;
                var loggedFoodId = foodId;
                var loggedPrice = price;
                Diag.DbgSb(() => $"{HarmonyTag} 任务书专属任务生效：guestId={loggedId} 菜={loggedDish}#{loggedFoodId} 价=¥{loggedPrice}");
            }
            return true;
        }
        catch (Exception ex)
        {
            if (!_workMissionProbeFailed)
            {
                _workMissionProbeFailed = true;
                Diag.DbgSb(() => $"{HarmonyTag} 读取任务书委托失败（后续静默）：{ex.GetType().Name}: {ex.Message}");
            }
            return false;
        }
    }

    private static (int Food, int Beverage, bool OrderKnown, string TaskDish, int TaskPrice, long OrderToken,
        int TaskFoodId, int TaskBeverageId, string TaskBeverageName, int TaskBeveragePrice) ReadPendingRequestTags(
        GuestGroupController? controller, SpecialGuest? guest)
    {
        if (controller == null || controller.Pointer == IntPtr.Zero)
            return (-1, -1, false, string.Empty, 0, 0, 0, 0, string.Empty, 0);

        // 不再按全局 AddOrder 时间做 0.5 秒静默：订单栈是运行时真状态，
        // 读到什么就立刻反映什么；这同时消除了无关客人下单造成的面板闪烁。

        try
        {
            var stack = controller.AllOrdersData;
            var order = stack != null && stack.Count > 0 ? stack.Peek() : null;
            var orderToken = order != null && order.Pointer != IntPtr.Zero
                ? order.Pointer.ToInt64()
                : 0L;

            // 专属任务单可能是栈里的一层 NormalOrder，而栈顶是同一稀客的
            // SpecialOrder（气泡标签单）。所以必须在整栈里找捕获令牌，
            // 只看 Peek() 会把真正的任务误删，面板只剩普通标签单。
            try
            {
                if (guest != null && guest.Pointer != IntPtr.Zero)
                {
                    lock (Gate)
                    {
                        if (TaskByGuest.TryGetValue(guest.Id, out var captured))
                        {
                            var taskInStack = false;
                            if (stack != null && captured.Token != 0)
                            {
                                foreach (var entry in stack)
                                {
                                    if (entry == null || entry.Pointer == IntPtr.Zero) continue;
                                    if (entry.Pointer.ToInt64() != captured.Token) continue;
                                    taskInStack = true;
                                    break;
                                }
                            }

                            if (taskInStack &&
                                !string.IsNullOrWhiteSpace(captured.Dish) &&
                                captured.Price > 0)
                            {
                                if (captured.Token != _lastTaskAcceptedToken)
                                {
                                    _lastTaskAcceptedToken = captured.Token;
                                    Diag.DbgSb(() => $"{HarmonyTag} 专属任务生效：guestId={guest.Id} 菜={captured.Dish} " +
                                                     $"酒={captured.BeverageName}#{captured.BeverageId}");
                                }

                                return (-1, -1, true, captured.Dish, captured.Price, captured.Token,
                                    captured.FoodId, captured.BeverageId, captured.BeverageName, captured.BeveragePrice);
                            }

                            // 令牌已完全不在栈里（订单结束/上菜）才作废；
                            // 位于栈中但暂时读不到内容时保留，等下一轮。
                            if (!taskInStack && captured.Token != 0)
                                TaskByGuest.Remove(guest.Id);
                        }
                    }
                }
            }
            catch
            {
                // 读不到缓存继续走订单栈。
            }

            if (order == null || order.Pointer == IntPtr.Zero)
                return (-1, -1, false, string.Empty, 0, 0, 0, 0, string.Empty, 0);

            // 专属任务：NormalOrder.RequestFood 是具体的 Sellable，不是标签。
            var normal = order.TryCast<GuestsManager.NormalOrder>();
            if (normal != null)
            {
                var taskDish = string.Empty;
                var taskPrice = 0;
                var taskFoodId = 0;
                var taskBeverageId = -1;
                var taskBeverageName = string.Empty;
                var taskBeveragePrice = 0;
                try
                {
                    var requested = normal.RequestFood;
                    if (requested != null)
                    {
                        taskDish = requested.Text?.Name ?? string.Empty;
                        taskPrice = requested.TrueValue > 0 ? requested.TrueValue : requested.BaseValue;
                        taskFoodId = requested.Id;
                    }

                    var requestedBev = normal.RequestBeverage;
                    if (requestedBev != null)
                    {
                        taskBeverageId = requestedBev.Id;
                        taskBeverageName = requestedBev.Text?.Name ?? string.Empty;
                        taskBeveragePrice = requestedBev.TrueValue > 0 ? requestedBev.TrueValue : requestedBev.BaseValue;
                    }
                }
                catch (Exception ex)
                {
                    Diag.DbgSb(() => $"{HarmonyTag} 读专属任务菜失败：{ex.GetType().Name}: {ex.Message}");
                }

                // 严格“无气泡即无任务”：NormalOrder 读不到有效菜名/正价格时，
                // 绝不当成“已点单的普通单”去算分，直接回等待点单。
                if (string.IsNullOrWhiteSpace(taskDish) || taskPrice <= 0)
                {
                    return (-1, -1, false, string.Empty, 0, 0, 0, 0, string.Empty, 0);
                }

                return (-1, -1, true, taskDish!, taskPrice, orderToken,
                    taskFoodId, taskBeverageId, taskBeverageName, taskBeveragePrice);
            }

            // SpecialOrder 是单层对象，菜/酒标签都存在同一对象上（+0x14/+0x10）；
            // -1 是真实标签（菜=大份、酒=无酒精），不能当“未读到”跳过。
            // 只读栈顶，避免整栈扫描把旧订单的菜和新订单的酒拼在一起。
            var specialEntry = order.TryCast<GuestsManager.SpecialOrder>();
            if (specialEntry == null)
                return (-1, -1, false, string.Empty, 0, 0, 0, -1, string.Empty, 0);

            var foodTag = specialEntry.RequestFoodTag;
            var beverageTag = specialEntry.RequestBeverageTag;
            if (foodTag == 0 && beverageTag == 0 && orderToken == 0)
                return (-1, -1, false, string.Empty, 0, 0, 0, -1, string.Empty, 0);

            var rawGuestId = guest != null && guest.Pointer != IntPtr.Zero ? guest.Id : 0;
            long lastRawToken;
            if (!_lastOrderRawTokenByGuest.TryGetValue(rawGuestId, out lastRawToken) ||
                lastRawToken != orderToken)
            {
                _lastOrderRawTokenByGuest[rawGuestId] = orderToken;
                try
                {
                    Plugin.Logger.LogInfo(
                        $"{HarmonyTag} 点单原始值：token={orderToken} RequestFoodTag={foodTag}，RequestBeverageTag={beverageTag}，" +
                        $"foodRequest={order.foodRequest}，beverageRequest={order.beverageRequest}");
                }
                catch (Exception ex)
                {
                    Diag.DbgSb(() => $"{HarmonyTag} 读点单原始值失败：{ex.GetType().Name}");
                }
            }

            return (foodTag, beverageTag, true, string.Empty, 0, orderToken, 0, -1, string.Empty, 0);
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{HarmonyTag} 读点单要求失败：{ex.GetType().Name}: {ex.Message}");
            return (-1, -1, false, string.Empty, 0, 0, 0, 0, string.Empty, 0);
        }
    }

    /// <summary>三条证据判断是不是稀客：游戏映射表、本地 69 人表、运行时喜好标签。</summary>
    private static bool IsSpecialGuestId(int id, SpecialGuest? guest)
    {
        // 莉格露(Wriggle)在游戏数据里 Id=0，是合法稀客；负数才视为无效。
        if (id < 0) return false;

        try
        {
            if (DataBaseCharacter.IsSpecialGuestMapped(id)) return true;
        }
        catch (Exception ex)
        {
            if (!_probeFailureLogged)
            {
                _probeFailureLogged = true;
                Diag.DbgSb(() => $"{HarmonyTag} 稀客映射表读取失败：{ex.Message}");
            }
        }

        if (JsonDataStore.HasGuestId(id)) return true;

        try
        {
            if (guest != null && guest.Pointer != IntPtr.Zero && guest.LikeFoodTag is { Length: > 0 }) return true;
        }
        catch
        {
            // 读不到就当普通客人，下一帧再看
        }

        return false;
    }

    private static string[]? GetOrReadLiveTags(string stringId, SpecialGuest guest)
    {
        lock (Gate)
        {
            if (LiveTagCache.TryGetValue(stringId, out var cached)) return cached;
        }

        var tags = ReadLiveTags(guest);

        lock (Gate)
        {
            LiveTagCache[stringId] = tags;
        }

        if (tags is { Length: > 0 })
        {
            Diag.DbgSb(() => $"{HarmonyTag} 稀客 [{stringId}] 喜好标签：{string.Join(" / ", tags)}");
        }

        return tags;
    }

    /// <summary>LikeFoodTag（标签 id）→ DataBaseLanguage.GetFoodTag 短名；读不到返回 null。</summary>
    private static string[]? ReadLiveTags(SpecialGuest guest)
    {
        try
        {
            var raw = guest.LikeFoodTag;
            if (raw == null) return null;

            var texts = new List<string>(Math.Min(raw.Length, MaxLikeTags));
            foreach (var tagId in raw)
            {
                if (texts.Count >= MaxLikeTags) break;
                try
                {
                    var text = GameData.CoreLanguage.Collections.DataBaseLanguage.GetFoodTag(tagId);
                    if (!string.IsNullOrWhiteSpace(text) && !texts.Contains(text)) texts.Add(text);
                }
                catch
                {
                    // 单个标签失败不影响其它标签
                }
            }

            return texts.Count > 0 ? texts.ToArray() : null;
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"{HarmonyTag} 读取喜好标签失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>HateFoodTagOriginal（标签 id）→ GetFoodTag 短名；读不到返回空数组。</summary>
    private static string[] ReadHateTags(SpecialGuest guest)
    {
        try
        {
            var raw = guest.HateFoodTagOriginal;
            if (raw == null) return Array.Empty<string>();

            var texts = new List<string>(Math.Min(raw.Length, MaxHateTags));
            foreach (var tagId in raw)
            {
                if (texts.Count >= MaxHateTags) break;
                try
                {
                    var text = GameData.CoreLanguage.Collections.DataBaseLanguage.GetFoodTag(tagId);
                    if (!string.IsNullOrWhiteSpace(text) && !texts.Contains(text)) texts.Add(text);
                }
                catch
                {
                    // 单个标签失败不影响其它标签
                }
            }

            return texts.Count > 0 ? texts.ToArray() : Array.Empty<string>();
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"{HarmonyTag} 读取厌恶标签失败：{ex.Message}");
            return Array.Empty<string>();
        }
    }

    private static void LogHateOnce(string stringId, string[] hateTags)
    {
        if (hateTags.Length == 0) return;

        lock (Gate)
        {
            if (!HateLogged.Add(stringId)) return;
        }

        Diag.DbgSb(() => $"{HarmonyTag} 稀客 [{stringId}] 厌恶标签：{string.Join(" / ", hateTags)}");
    }

    private static void ReportUnknown(string stringId, int id, string? fallbackName)
    {
        lock (Gate)
        {
            if (!UnknownReported.Add(stringId)) return;
        }

        Plugin.Logger.LogWarning(
            $"{HarmonyTag} 发现未收录稀客：stringId=\"{stringId}\" Id={id} 本地化名=\"{fallbackName ?? "?"}\" " +
            "（运行时没读到喜好标签，面板会显示「数据未收录」）");
    }

    private static void CountNonSpecialSkip()
    {
        _nonSpecialSkipped++;
        if (_nonSpecialSkipped == 1)
        {
            Diag.DbgSb(() => $"{HarmonyTag} 已开始过滤普通妖怪：不进入面板，也不参与推荐");
        }
    }

    internal static void MarkSeated(string stringId)
    {
        if (string.IsNullOrEmpty(stringId)) return;
        lock (Gate)
        {
            if (Seen.TryGetValue(stringId, out var seen))
            {
                seen.Seated = true;
                seen.LastSeenUtc = DateTime.UtcNow;   // 仍在场就续期：久坐待机不能被误判成离店重算
            }
        }
    }

    private static void InvalidateSnapshotCache()
    {
        lock (Gate)
        {
            _snapshotCache = null;
            _snapshotCacheTime = -999f;
        }
    }

    internal static List<SeenGuest> SnapshotVisibleCached()
    {
        var now = UnityEngine.Time.unscaledTime;
        if (_snapshotCache != null && now - _snapshotCacheTime < SnapshotCacheSeconds) return _snapshotCache;

        _snapshotCache = SnapshotVisible();
        _snapshotCacheTime = now;
        return _snapshotCache;
    }

    internal static List<SeenGuest> SnapshotVisible()
    {
        lock (Gate)
        {
            // 不在快照阶段按时间淘汰：在场名单只由 RefreshPresent/PruneAbsent 维护。
            // 否则客人坐在店里久等时会被误删，之后重新识别并重算推荐。
            var result = new List<SeenGuest>(Seen.Count);
            foreach (var seen in Seen.Values)
            {
                // 仍然坐在店里就保留快照；推荐文本由 HasRenderableGuest 过滤。
                // 这样上菜/用餐中的客人不会让整个面板误判为“无稀客”。
                if (seen.Seated) result.Add(seen);
            }

            result.Sort((a, b) =>
            {
                // ★ 有专属任务气泡的稀客永远排第一屏；没有任务的才按到场时间。
                var aTask = HasActiveTask(a.Id) ? 0 : 1;
                var bTask = HasActiveTask(b.Id) ? 0 : 1;
                if (aTask != bTask) return aTask.CompareTo(bTask);

                var byTime = a.FirstSeenUtc.CompareTo(b.FirstSeenUtc);
                return byTime != 0 ? byTime : string.CompareOrdinal(a.DisplayName, b.DisplayName);
            });

            return result;
        }
    }

    private static void PruneAbsent(HashSet<string> alive)
    {
        var now = DateTime.UtcNow;
        List<string>? gone = null;

        lock (Gate)
        {
            foreach (var pair in Seen)
            {
                if (alive.Contains(pair.Key)) continue;
                if (now - pair.Value.LastSeenUtc <= PresentGrace) continue;
                (gone ??= new List<string>()).Add(pair.Key);
            }

            if (gone != null)
            {
                foreach (var key in gone)
                {
                    if (Seen.TryGetValue(key, out var goneGuest))
                    {
                        TaskByGuest.Remove(goneGuest.Id);   // 离店后旧任务立即作废，避免下一批客人误顶
                    }
                    Seen.Remove(key);
                    LiveTagCache.Remove(key);
                    SpellCardJudge.Forget(key);
                }
                _snapshotCache = null;
                _snapshotCacheTime = -999f;
            }
        }

        if (gone == null) return;
        GuestTagOverlay.InvalidateRenderCache();
        foreach (var key in gone)
        {
            Diag.DbgSb(() => $"{HarmonyTag} 稀客已离店，移出面板：{key}");
        }
    }

    private static void LogPresentOnce()
    {
        try
        {
            string line;
            int count;
            lock (Gate)
            {
                count = Seen.Count;
                var list = new List<SeenGuest>(Seen.Values);
                list.Sort((a, b) => a.FirstSeenUtc.CompareTo(b.FirstSeenUtc));
                var names = new string[list.Count];
                for (var i = 0; i < list.Count; i++)
                {
                    names[i] = list[i].DisplayName + "(" + list[i].StringId + ")";
                }
                line = string.Join(", ", names);
            }

            var text = "场上 " + count + " 位：" + line;
            if (string.Equals(text, _lastPresentLog, StringComparison.Ordinal)) return;

            _lastPresentLog = text;
            Diag.DbgSb(() => $"{HarmonyTag} {text}");
        }
        catch
        {
            // 日志失败不影响面板
        }
    }

    /// <summary>营业结束 / 回白天：清空名单与快照，避免第二天先画一帧旧数据。</summary>
    internal static void ClearAll()
    {
        lock (Gate)
        {
            Seen.Clear();
            _snapshotCache = null;
            _snapshotCacheTime = -999f;
            _lastPresentLog = string.Empty;
            _lastRefreshTime = -999f;
            UnknownReported.Clear();
            HateLogged.Clear();
            LiveTagCache.Clear();                    // 白天休眠：运行时标签缓存也一并释放，避免跨天残留
            TaskByGuest.Clear();                     // 专属任务缓存只属于这一晚，白天必须清掉
            _lastOrderRawTokenByGuest.Clear();
            _lastWorkMissionLog.Clear();
            _lastAddOrderPointer = 0;                // 新一晚的订单对象可能复用旧地址
            _refreshFailureLogged = false;
            _probeFailureLogged = false;
            _orderRawLogged = false;
            _nonSpecialSkipped = 0;
            SpellCardJudge.ClearSnapshots();
        }
    }

    /// <summary>抹掉本地化文本里的控制字符、零宽字符和首尾脏标点。</summary>
    internal static string SanitizeName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        var sb = new System.Text.StringBuilder(raw!.Length);
        foreach (var ch in raw)
        {
            if (char.IsControl(ch)) continue;
            if (ch == (char)0x200B || ch == (char)0x200C || ch == (char)0x200D || ch == (char)0xFEFF) continue;
            sb.Append(ch);
        }

        var cleaned = sb.ToString().Trim();
        var junk = new[]
        {
            (char)0x27, '"', '`', (char)0x00B4, (char)0x2018, (char)0x2019, (char)0x201C, (char)0x201D, '*',
        };
        cleaned = cleaned.Trim(junk).Trim();

        var punctuation = new[]
        {
            (char)0x3002, (char)0xFF0C, (char)0x3001, (char)0xFF1A, (char)0xFF1B, (char)0xFF1F, (char)0xFF01,
            '.', ',', ';', ':', '!', '?', '-', '_',
        };
        cleaned = cleaned.Trim(punctuation).Trim();

        while (cleaned.Contains("  ")) cleaned = cleaned.Replace("  ", " ");
        return cleaned;
    }

    private static string? SafeString(Func<string?> getter)
    {
        try
        {
            return getter();
        }
        catch
        {
            return null;
        }
    }

    private static int SafeInt(Func<int> getter)
    {
        try
        {
            return getter();
        }
        catch
        {
            return -1;
        }
    }

    private static bool SafeBool(Func<bool> getter)
    {
        try
        {
            return getter();
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{HarmonyTag} 读 bool 失败（按 false 处理）：{ex.GetType().Name}");
            return false;
        }
    }
}
