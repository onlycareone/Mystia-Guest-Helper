using System;
using System.Collections.Generic;
using GameData.Core.Collections;
using NightScene.CookingUtility;
using UnityEngine;

namespace MystiaGuestTag;

/// <summary>
/// 厨具闸门（m03688）：营业中扫描台上真正摆着的 CookController，拿到它们各自的 Cooker.Type，
/// 用来把「今晚根本没法做的菜」从推荐池里踢掉。
///
/// 为什么这样读：
/// - 游戏里一道菜只声明 `Recipe.CookerType`（Pot/Grill/Fryer/Steamer/CuttingBoard），
///   并没有「菜谱要求某个厨具等级」的字段，所以这里按「种类」判定能不能做；
/// - 玩家今晚带了哪些厨具，最可靠的运行时来源就是场景里活着的 CookController 上的 Cooker；
/// - 读不到（读档瞬间、厨具未加载）时不做过滤，绝不因为读失败把整张菜单清空。
/// </summary>
internal static class CookwareFilter
{
    private const string Tag = "[GuestTag]";

    /// <summary>
    /// 今晚是否已经扫过。厨具是常驻对象，一晚只扫一次；
    /// 白天进入时由 GuestTagOverlay.GoToSleep() 调 ResetForDay() 复位。
    /// </summary>
    private static bool _scannedThisNight;

    private static readonly HashSet<Cooker.CookerType> Present = new();

    /// <summary>
    /// 今晚台上摆着的厨具「系列」（Base/Sparrow/Nuclear/…）。
    /// 用途：记录当前场上的真实厨具系列（夜雀/核能等）；评分不读取本字段，厨具技能由游戏上菜时结算。
    /// </summary>
    private static readonly HashSet<Cooker.CookerSeries> PresentSeries = new();
    private static HashSet<Cooker.CookerType>? _overrideTypes;
    private static bool _overrideParsed;
    private static bool _logged;
    private static string _source = string.Empty; // 本次厨具来源（场景 / 营业配置 / cfg）
    private static int _emptyScanAttempts;        // 开局那一刻系统还没初始化完时的有限重试
    private static float _lastEmptyScanAt = -999f;

    /// <summary>台上至少有一种厨具时才启用过滤；否则视为「读不到」，一律放行。</summary>
    internal static bool HasAnyCooker
    {
        get
        {
            EnsureScanned();
            return Present.Count > 0;
        }
    }

    /// <summary>这道菜需要的厨具种类，台上有没有。</summary>
    /// <summary>
    /// 这道菜要求的厨具，今晚厨房里有没有（m08215）。
    /// 规则：
    ///   - 菜谱没写厨具（空列表）→ 放行；
    ///   - 台上一个厨具都没扫到（读不到）→ 放行，绝不因为读失败把整张菜单清空；
    ///   - 只要菜要求的任意一种厨具在场 → 放行；
    ///   - 一种都没有 → 拦截。
    /// </summary>

    /// <summary>[性能] 单厨具判断，不分配 int[]，语义与 IsAnyAvailable(new[]{...}) 一致。</summary>
    internal static bool IsAnyAvailable(Cooker.CookerType type)
    {
        if (type == Cooker.CookerType.Empty) return true;
        try
        {
            EnsureScanned();
            if (Present.Count == 0) return false;
            return Present.Contains(type);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsAnyAvailable(int[]? types)
    {
        try
        {
            if (types == null || types.Length == 0) return true; // 菜谱没写厨具：不拦
            EnsureScanned();                                     // 确保扫过厨具
            if (Present.Count == 0) return false;                // 读不到厨具：一律不推（宁可少推）

            foreach (var id in types)                            // 逐个需要的厨具
            {
                if (id <= 0) continue;                           // Empty / 非法 id：跳过
                if (Present.Contains((Cooker.CookerType)id)) return true; // 在场：这道菜能做
            }

            return false;                                        // 一种都不在场：拦
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{Tag} 厨具判定失败（不推）：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>台上是否至少有一种厨具（读得到厨具时过滤才生效）。</summary>
    internal static bool FilterActive
    {
        get
        {
            EnsureScanned();
            return Present.Count > 0;
        }
    }

    /// <summary>给 UI/日志用的可读描述，例如「煮锅、烧烤架」。绝不触发扫描。</summary>
    internal static string Describe()
    {
        if (!_scannedThisNight) return "尚未扫描（等真正推荐时再扫一次）";
        if (Present.Count == 0) return "读不到（本次不按厨具过滤）";

        var parts = new List<string>();
        foreach (var type in Present) parts.Add(DisplayName(type));
        parts.Sort(StringComparer.Ordinal);
        return string.Join("、", parts);
    }

    /// <summary>重新扫描（例如换厨具后想立刻生效）。只允许下一晚再扫一次。</summary>
    internal static void Invalidate()
    {
        _scannedThisNight = false;
        _logged = false;
        _emptyScanAttempts = 0;
        _lastEmptyScanAt = -999f;
    }

    /// <summary>
    /// 回到白天/新的一晚开始：清空厨具集合与本次扫描状态。
    /// 下一晚第一次真正需要推荐时才允许重新扫描一次。
    /// </summary>
    internal static void ResetForDay()
    {
        Present.Clear();
        PresentSeries.Clear();
        _scannedThisNight = false;
        _logged = false;
        _source = string.Empty;
        _emptyScanAttempts = 0;
        _lastEmptyScanAt = -999f;
    }

    /// <summary>
    /// 每晚营业开始调用：立刻重新探测一次厨具（不等到第一位稀客出现），
    /// 并保证本次探测结果写进日志。若开局瞬间系统尚未初始化完，后续允许有限重试。
    /// </summary>
    internal static void BeginNight()
    {
        ResetForDay();
        EnsureScanned();
        if (!_logged) FinishScan();
    }

    private static void EnsureScanned()
    {
        if (SceneGate.IsDayScene()) return;                    // 白天：连相位/计时器都不碰，绝不扫描
        if (_overrideParsed && _overrideTypes != null) return; // 玩家手填优先，不用再扫
        if (!PhaseGate.IsNightWorkPhaseFast()) return;         // 非营业（含读档）：绝不扫描（m07921：FindObjectsOfType 很贵）
        if (_scannedThisNight) return;                          // 今晚已经扫过：绝不再扫

        // 开局那一瞬间系统可能还没初始化完：空结果最多重试 3 次，间隔 0.5s，避免永久停留在“无厨具”。
        if (_emptyScanAttempts >= 3) return;
        if (_emptyScanAttempts > 0 &&
            UnityEngine.Time.unscaledTime - _lastEmptyScanAt < 0.5f) return;

        try
        {
            Present.Clear();
            PresentSeries.Clear();
            _source = string.Empty;                                            // 来源标记，写日志用

            // 第一优先：游戏自己的 CookSystemManager.AllCookerControllers。
            // 这就是 Initialize(CookerConfigure) 实际建出来的全部烹饪台（含被禁用/暂时不活跃的台子），
            // 比 Unity 场景里的“活着的”对象完整，也不会把未摆上台的已拥有厨具算进来。
            var rawConfig = ReadConfigRaw(out var configTypes, out var configError);
            var detail = new List<string>();                                   // 每台控制器的诊断详情
            var authoritative = TryCollectCookControllers(out var controllers, out var collectDiag);
            foreach (var controller in controllers)
            {
                try
                {
                    if (controller == null || controller.Pointer == IntPtr.Zero) continue;
                    var cooker = controller.Cooker;
                    if (cooker == null || cooker.Pointer == IntPtr.Zero)
                    {
                        detail.Add($"{controller.name}:无厨具");
                        continue;
                    }

                    var type = cooker.Type;
                    if (type == Cooker.CookerType.Empty)
                    {
                        detail.Add($"{controller.name}:空位");
                        continue;
                    }

                    Present.Add(type);
                    if (cooker.Series != Cooker.CookerSeries.Base) PresentSeries.Add(cooker.Series);
                    detail.Add($"{controller.name}:{DisplayName(type)}#{cooker.Id}/{cooker.Series}(act={controller.isActiveAndEnabled},hier={controller.gameObject.activeInHierarchy},empty={controller.IsEmptyDesk})");
                }
                catch (Exception ex)
                {
                    detail.Add($"{controller.name}:读取失败({ex.GetType().Name})");
                }
            }
            if (Present.Count > 0) _source = authoritative ? "CookSystemManager 全部厨具" : "场景台上的烹饪台";

            // 第二优先：实时控制器一台都没扫到（读档瞬间/还没初始化）才退回营业配置。
            if (Present.Count == 0 && TryScanFromConfigure())
            {
                _source = "营业配置（实时控制器没扫到）";
            }

            // 第三优先：玩家在 cfg 里手填 [Cookware] Override（前面都读不到时才用）。
            if (Present.Count == 0)
            {
                var overrideTypes = ParseOverride();                           // 解析手填
                if (overrideTypes != null)                                     // 有手填
                {
                    foreach (var type in overrideTypes) Present.Add(type);     // 逐项加进集合
                    _source = "cfg 手填";                                       // 记下来源
                }
            }

            // 无论用了哪条路径，都把原始证据完整写一次，方便对照实际做菜加的厨具标签排查。
            Plugin.Logger.LogInfo(
                $"{Tag} 厨具探测：{collectDiag}；控制器=[{(detail.Count == 0 ? "无" : string.Join("; ", detail))}]；" +
                $"营业配置原始值=[{(rawConfig == null ? "null" : string.Join(",", rawConfig))}]" +
                $"（映射=[{(configTypes.Count == 0 ? "无" : DescribeSet(new HashSet<Cooker.CookerType>(configTypes)))}]" +
                $"{(configError.Length == 0 ? string.Empty : "；" + configError)}）；" +
                $"本晚厨具=[{Describe()}]（来源：{(_source.Length == 0 ? "无" : _source)}）");

            if (Present.Count > 0)
            {
                _scannedThisNight = true;
                _emptyScanAttempts = 0;
            }
            else
            {
                _emptyScanAttempts++;
                _lastEmptyScanAt = UnityEngine.Time.unscaledTime;
                _logged = false;                                              // 允许重试成功后仍打印“今晚厨具”
                _scannedThisNight = _emptyScanAttempts >= 3;
            }

            FinishScan();
        }
        catch (Exception ex)
        {
            _scannedThisNight = true;
            Diag.DbgSb(() => $"{Tag} 扫描厨具失败（读取不到就放行）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 读取游戏实际建出来的所有烹饪台：优先 CookSystemManager.AllCookerControllers，
    /// 拿不到才退回旧版 FindObjectsOfType。返回 true 表示用了权威来源。
    /// </summary>
    private static bool TryCollectCookControllers(out List<CookController> controllers, out string diag)
    {
        controllers = new List<CookController>();
        diag = "CookSystemManager=未读取";
        try
        {
            var manager = CookSystemManager.Instance;
            if (manager != null && manager.Pointer != IntPtr.Zero)
            {
                var all = manager.AllCookerControllers;
                if (all != null)
                {
                    var array = Il2CppSystem.Linq.Enumerable.ToArray(all);
                    if (array != null)
                    {
                        foreach (var controller in array)
                        {
                            if (controller != null && controller.Pointer != IntPtr.Zero) controllers.Add(controller);
                        }
                        diag = $"CookSystemManager.AllCookerControllers({controllers.Count})";
                        if (controllers.Count > 0) return true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            diag = $"AllCookerControllers失败({ex.GetType().Name}: {ex.Message})";
        }

        try
        {
            var sceneControllers = UnityEngine.Object.FindObjectsOfType<CookController>();
            if (sceneControllers != null)
            {
                foreach (var controller in sceneControllers)
                {
                    if (controller == null || controller.Pointer == IntPtr.Zero) continue;
                    if (!controller.isActiveAndEnabled) continue;
                    if (!controller.gameObject.activeInHierarchy) continue;
                    controllers.Add(controller);
                }
            }
            diag += $"；FindObjectsOfType({controllers.Count})";
        }
        catch (Exception ex)
        {
            diag += $"；FindObjectsOfType失败({ex.GetType().Name}: {ex.Message})";
        }

        return controllers.Count > 0;
    }

    /// <summary>读取营业配置原始值，并把非 -1 的值统一按厨具数据库 ID 映射成 CookerType。</summary>
    private static int[]? ReadConfigRaw(out List<Cooker.CookerType> mapped, out string error)
    {
        mapped = new List<Cooker.CookerType>();
        error = string.Empty;
        try
        {
            var configure = GameData.RunTime.NightSceneUtility.IzakayaConfigure.Instance;
            if (configure == null || configure.Pointer == IntPtr.Zero)
            {
                error = "营业配置未就绪";
                return null;
            }

            var raw = configure.CookerConfigure;
            if (raw == null) return null;

            foreach (var value in raw)
            {
                if (value < 0) continue;                                      // -1 = 空位
                try
                {
                    var cookers = DataBaseCore.Cookers;
                    if (cookers != null && cookers.TryGetValue(value, out var cooker) && cooker != null)
                    {
                        var type = cooker.Type;
                        if (type != Cooker.CookerType.Empty) mapped.Add(type);
                    }
                }
                catch
                {
                    // 单个 ID 映射失败不影响其他厨具
                }
            }

            return raw;
        }
        catch (Exception ex)
        {
            error = $"读取失败({ex.GetType().Name}: {ex.Message})";
            return null;
        }
    }

    /// <summary>扫描收尾：只打一次「今晚有哪些厨具」的日志。</summary>
    private static void FinishScan()
    {
        if (_logged) return;                                              // 只打一次
        _logged = true;                                                    // 标记已打
        Plugin.Logger.LogInfo($"{Tag} 今晚厨具（来源：{(_source.Length == 0 ? "未知" : _source)}）：{Describe()}"); // 例如「今晚厨具（来源：场景台上的烹饪台）：煮锅、烧烤架」
    }

    /// <summary>
    /// 从营业配置读取今晚的厨具（仅作为实时控制器读不到时的兜底）。
    /// 配置值是厨具数据库 ID（-1 表示空位），全部统一走 DataBaseCore.Cookers 映射，
    /// 不再把 1..5 当成 CookerType（那是旧版的错误假设）。
    /// </summary>
    private static bool TryScanFromConfigure()
    {
        try
        {
            var raw = ReadConfigRaw(out var mapped, out _);
            if (raw == null || raw.Length == 0) return false;
            if (mapped.Count == 0) return false;

            foreach (var type in mapped) Present.Add(type);
            return Present.Count > 0;
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{Tag} 读营业配置厨具失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>解析 cfg 里的 `[Cookware] Override`，例如 `煮锅 = 2; 油锅 = 1`（数字仅作备注，按种类启用）。</summary>
    private static HashSet<Cooker.CookerType>? ParseOverride()
    {
        try
        {
            if (!GuestTagConfig.UseCookwareOverride.Value) return null;

            var raw = GuestTagConfig.CookwareOverride.Value;
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var result = new HashSet<Cooker.CookerType>();
            foreach (var chunk in raw!.Split(new[] { ';', '|', '\n', '；' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = chunk;
                var eq = token.IndexOf('=');
                if (eq < 0) eq = token.IndexOf('：');
                if (eq < 0) eq = token.IndexOf(':');
                if (eq >= 0) token = token.Substring(0, eq);

                var type = ParseType(token);
                if (type != Cooker.CookerType.Empty) result.Add(type);
            }

            _overrideParsed = true;
            _overrideTypes = result.Count > 0 ? result : null;
            if (result.Count > 0)
            {
                Plugin.Logger.LogInfo($"{Tag} 使用 cfg 手填厨具：{DescribeSet(result)}");
            }

            return _overrideTypes;
        }
        catch (Exception ex)
        {
            Diag.DbgSb(() => $"{Tag} 解析 [Cookware] Override 失败：{ex.Message}");
            return null;
        }
    }

    private static string DescribeSet(HashSet<Cooker.CookerType> set)
    {
        var parts = new List<string>();
        foreach (var type in set) parts.Add(DisplayName(type));
        parts.Sort(StringComparer.Ordinal);
        return string.Join("、", parts);
    }

    private static Cooker.CookerType ParseType(string token)
    {
        token = token.Trim();
        if (token.Length == 0) return Cooker.CookerType.Empty;

        if (token.IndexOfAny(new[] { '锅', '煮' }) >= 0 && token.IndexOf('油') < 0) return Cooker.CookerType.Pot;
        if (token.IndexOf('烤') >= 0) return Cooker.CookerType.Grill;
        if (token.IndexOf('油') >= 0 || token.IndexOf('炸') >= 0) return Cooker.CookerType.Fryer;
        if (token.IndexOf('蒸') >= 0) return Cooker.CookerType.Steamer;
        // 「砧板」「案板」「料理台」「切××」都算料理台（CuttingBoard）
        if (token.IndexOf('砧') >= 0 || token.IndexOf('板') >= 0 || token.IndexOf("料理") >= 0 || token.IndexOf('切') >= 0)
        {
            return Cooker.CookerType.CuttingBoard;
        }

        if (Enum.TryParse<Cooker.CookerType>(token, true, out var parsed)) return parsed;
        return Cooker.CookerType.Empty;
    }

    internal static string DisplayName(Cooker.CookerType type)
    {
        switch (type)
        {
            case Cooker.CookerType.Pot: return "煮锅";
            case Cooker.CookerType.Grill: return "烧烤架";
            case Cooker.CookerType.Fryer: return "油锅";
            case Cooker.CookerType.Steamer: return "蒸锅";
            case Cooker.CookerType.CuttingBoard: return "料理台";
            default: return "空";
        }
    }
}
