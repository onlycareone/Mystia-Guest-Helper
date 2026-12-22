using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace MystiaGuestTag;

/// <summary>
/// 半透明面板：显示当前在场稀客的名称、喜好标签、推荐菜品与推荐酒水。
///
/// 绘制点选 NightScene.SceneManager.OnGUI()（营业场景常驻的私有 OnGUI，interop 已核实）：
/// 不注入自定义 MonoBehaviour —— Il2CppInterop 注入类的 Update/OnGUI 不触发是已知问题，
/// 挂到游戏自己的 OnGUI 上更稳，也不会在白天/标题界面误画。
/// 本类没有 Update/FixedUpdate/LateUpdate；唯一的每帧入口就是 OnGUI_Postfix，第一行已物理拦截。
///
/// 排版（2026-11-01 第 3 次重做，按 5 稀客实测反馈）：
/// - 默认停靠屏幕中左侧、竖向居中：碰不到右边 COMBO 区，也压不到底部金钱栏/按键提示；
/// - 每位稀客最多 2 个推荐菜 + 1 杯推荐酒水（由 SetMatchRecommender 限制），块高因此可控；
/// - 人多了先缩字号（base → base-6），还放不下就把多余的淡客折叠成「…另有 N 位」；
/// - 也可以把 UI.Layout 改成 TwoColumns 走两列并排；
/// - 新的稀客排在上面（按最后出现时间倒序）。
/// 字号/宽度/位置/列数都在 BepInEx\\config\\cc.mystia.guesttag.cfg 里调（改完重开游戏生效）。
/// </summary>
internal static class GuestTagOverlay
{
    private const string HarmonyTag = "[GuestTag]";

    private const float Margin = 18f;
    private const float ColumnGap = 12f;

    /// <summary>本帧内容需要的宽度（由 MeasureDesiredWidth 算出），给 ResolveColumnWidth 自适应用。</summary>
    /// <summary>
    /// 行文本缓存（m03065）：IMGUI 一秒要 Repaint 几十次，每帧都 new 富文本字符串会被 GC 拖死。
    /// 键 = stringId + 行种类，值里存数组引用，SeenGuest 每 2 秒重建数组时才重算一次。
    /// </summary>
    private static readonly Dictionary<string, (string[] Arr, string Text)> LineCache =
        new(StringComparer.Ordinal);

    /// <summary>套餐行缓存：菜品数组 + 酒水数组任一换引用才重算（OnGUI 每帧只做字典查找）。</summary>
    private static readonly Dictionary<string, (string[] Food, string[] Drinks, string[] Lines)> ComboCache =
        new(StringComparer.Ordinal);

    private static string CachedLine(string id, string kind, string[]? arr, Func<string[], string> build)
    {
        var key = (id ?? string.Empty) + "|" + kind;
        var values = arr ?? Array.Empty<string>();
        if (LineCache.TryGetValue(key, out var hit) && ReferenceEquals(hit.Arr, values)) return hit.Text;

        string text;
        try
        {
            text = build(values);
        }
        catch
        {
            text = string.Empty;
        }

        LineCache[key] = (values, text);
        return text;
    }

    private static float _desiredWidth;

    /// <summary>名字色板：日式暖色食堂风的明黄，醒目又衬暖底。</summary>
    private static readonly string[] NameColors =
    {
        "#FFE066", // 明黄
    };

    /// <summary>Top* 停靠时的额外上边距：避开顶部的招财猫/金钱条。</summary>
    private const float TopInset = 96f;

    /// <summary>标题栏高度：这一条是拖拽把手，鼠标按在上面才能挪面板。</summary>
    private const float TitleBarHeight = 30f;

    /// <summary>标题栏文字。</summary>
    private const string TitleBarText = "稀客助手";

    /// <summary>本帧场上的稀客总数（不受「显示数量」截断影响，m03657）。</summary>
    private static int _totalGuests;

    /// <summary>面板高度最多容纳几个稀客，多的靠滚动条看。</summary>
    private const int MaxVisibleGuests = 4;

    /// <summary>滚动条宽度（IMGUI 默认竖直滚动条约 16px）。</summary>
    private const float ScrollbarWidth = 16f;

    /// <summary>「喜好」一行最多显示几个标签，多出来的用 … 省略。</summary>
    private const int MaxVisibleTags = 5;

    /// <summary>一套按字号生成的样式（缩字号时重建，按字号缓存）。</summary>
    private sealed class Styles
    {
        public GUIStyle Title = null!;
        public GUIStyle Name = null!;
        public GUIStyle Line = null!;
        public GUIStyle Story = null!;
        public GUIStyle Badge = null!;
    }

    /// <summary>行的种类：正文 / 稀客名字 / 稀客之间的分隔线。</summary>
    private enum RowKind
    {
        Text,
        Name,
        Separator,
        NameRule,
        Spacer,
    }

    /// <summary>一行要画的东西。</summary>
    private readonly struct Row
    {
        public Row(RowKind kind, string text, float height, bool spacerBefore,
                   ComboScroll scroll = default, bool hasScroll = false)
        {
            Kind = kind;
            Text = text;
            Height = height;
            SpacerBefore = spacerBefore;
            Scroll = scroll;
            HasScroll = hasScroll;
        }

        public RowKind Kind { get; }
        public string Text { get; }
        public float Height { get; }
        public bool SpacerBefore { get; }

        /// <summary>这条行右侧要不要画套餐滚动条（用户 m09504）。</summary>
        public ComboScroll Scroll { get; }
        public bool HasScroll { get; }
    }

    /// <summary>某个字号下的行高/间距。</summary>
    private readonly struct Metrics
    {
        public Metrics(int size)
        {
            Size = size;
            // 字号放大后行高一起放大，行与行之间别再贴死（m02908）
            NameHeight = size * 1.62f + 8f;
            LineHeight = size * 1.62f + 6f;
            // 稀客区块之间的留白：分割线上下各一半
            Spacing = Mathf.Max(18f, size * 1.15f);
            Padding = Mathf.Max(12f, size * 0.85f);
        }

        public int Size { get; }
        public float NameHeight { get; }
        public float LineHeight { get; }
        public float Spacing { get; }
        public float Padding { get; }
    }

    /// <summary>一个稀客的整块内容（名字 + 喜好 + 推荐菜 + 推荐酒水）。</summary>
    private sealed class Block
    {
        public List<Row> Rows { get; } = new();
        public float Height { get; set; }
    }

    /// <summary>套餐行的迷你滚动条：总条数 / 当前显示条数 / 当前起始下标（用户 m09504）。</summary>
    private readonly struct ComboScroll
    {
        public readonly string GuestId;      // 哪一位稀客
        public readonly int Total;           // 一共算出几条
        public readonly int Shown;           // 面板一次显示几条
        public readonly int Offset;          // 现在从第几条开始显示

        public ComboScroll(string guestId, int total, int shown, int offset)
        {
            GuestId = guestId;
            Total = total;
            Shown = shown;
            Offset = offset;
        }
    }

    /// <summary>算好的版面：列数、每行的内容、整体尺寸。</summary>
    private sealed class Layout
    {
        public Styles Styles = null!;
        public Metrics Metrics;
        public float Padding;
        public float Spacing;
        public float TitleHeight;
        public float StoryBannerHeight;
        public bool SpecialBadge;
        public float ColumnWidth;
        public float Width;
        public float Height;
        public float ContentHeight;
        public float ViewHeight;
        public bool NeedsScroll;
        public string Title = string.Empty;
        public List<List<Row>> ColumnRows { get; } = new();
        public List<float> ColumnHeights { get; } = new();
    }

    private static readonly Dictionary<int, Styles> StyleCache = new();

    // 拖拽状态：_panelPosition 为 null 时按配置/默认角落算位置
    private static Vector2 _scroll;
    private static string? _lastLayoutKey;

    /// <summary>上一次算出来的面板矩形：非 Repaint 事件用它做拖拽命中测试，不重复排版。</summary>


    private static Rect? _lastPanelRect;

    /// <summary>F10 隐藏整个面板（做菜时想清屏）。</summary>
    private static bool _hidden;

    /// <summary>标题栏齿轮按钮的位置（拖拽要避开它）。</summary>
    private const float StepperHeight = 26f;

    /// <summary>剧情对决/Boss 战提示条高度；没有提示时布局里不占位。</summary>
    private const float StoryBannerHeightPx = 26f;

    /// <summary>右侧「触发特殊改判」角标文字。</summary>
    private const string BadgeText = "[触发特殊改判]";

    /// <summary>步进条下面那条只读规则文字的高度。</summary>
    private const float StrategyHeight = 0f;    // 规则条已取消（用户 m09524：这一行太占空间）
    // 底部「夜雀厨具」假开关已移除（评分对齐游戏，不再有该分支）。
    private const float ComboScrollWidth = 12f; // 套餐迷你滚动条的宽度（用户 m09504）

    /// <summary>每位稀客的套餐滚动起点（stringId → 起始下标）。</summary>
    private static readonly Dictionary<string, int> _comboOffsets = new(StringComparer.Ordinal);

    /// <summary>每位稀客一共算出几条套餐（空格键翻页要用）。</summary>
    private static readonly Dictionary<string, int> _comboTotals = new(StringComparer.Ordinal);

    /// <summary>上一帧面板里实际显示的稀客（空格键要按它找当前这位）。</summary>
    private static List<SpecialGuestTracking.SeenGuest>? _lastVisibleGuests;

    /// <summary>这一帧画出来的滚动条命中区（点击判定用；只在 Repaint 里重建）。</summary>
    private static readonly List<(string GuestId, Rect Rect, int Total, int Shown)> _comboScrollRects = new();

    private static GUIStyle? _stepLabelStyle;

    /// <summary>上一次 Repaint 算出来的版面：非 Repaint 事件要拿它补画步进条、给 GUI.Button 派发点击。</summary>
    private static Layout _lastLayout = null!;
    private static bool _hasLayout;


    /// <summary>分页窗口的起始下标（只由玩家的 ↑/↓ 决定，绝不自动翻页）。</summary>
    private static int _windowOffset;

    // ===== m11474 面板视图锁死 =====
    // 玩家看到的「这几个人」用 id 固定下来，任何人进出店都不会换人、不会跳页；
    // 只有滚轮（StepPinnedPage）和进夜/回白天（清空）能改这份名单。
    private static readonly List<string> _pinnedGuests = new List<string>();
    // 已经因为“上完菜”自动让位过一次的客人：用户手动滚回来看她吃饭时绝不再弹走。
    private static readonly HashSet<string> _autoSwitchedServed = new HashSet<string>(StringComparer.Ordinal);
    private static List<SpecialGuestTracking.SeenGuest>? _sortedGuestsForPaging;

    /// <summary>
    /// 页码锚：当前这一页第一位客人的 stringId。
    /// 为什么要它（用户 m09269 投诉「没人操作也自己翻页」）：
    /// 前面的客人离店时，后面的客人会整体前移一位，页码没动但显示的客人换了 —— 看着就像自动翻页。
    /// 现在每帧按 stringId 找回这位客人所在的页，玩家看的人就不会被替换。
    /// </summary>

    private static int _maxWindowOffset;

    /// <summary>本帧实际显示的页码（只读派生值）：_windowOffset 夹取后的结果，绝不写回。</summary>
    private static int _displayPage;

    /// <summary>
    /// 「正在看的那位客人」的 stringId（用户 m09869）。
    /// 页码唯一要保证的不变量是：**画面最上面那位客人不许因为名单增删而变**。
    /// 名单前面有人离店时，下标会整体前移，光夹页码就会换成另一张脸——这才是用户感觉到的「自动翻页」。
    /// 所以每帧用 id 找回她的新下标；id 不在场了才让页码随列表收缩。
    /// </summary>

    /// <summary>
    /// 面板的稳定顺序（用户 m09897）：客人第一次出现时追加到末尾，只有真正离场才删。
    /// 以前每帧按 FirstSeenUtc 重排，做菜暂停时名单增删会让顺序抖动，看起来就像「自己在翻页」。
    /// </summary>
    private static readonly System.Collections.Generic.List<string> _guestOrder = new System.Collections.Generic.List<string>();

    /// <summary>上一帧真正画出来的名单（防闪用）：名单短暂变空时继续画它，避免面板一隐一现。</summary>
    // m10749：排版结果缓存。名单/点单/页码/屏幕/字号都没变时，直接复用上一帧的 Layout，
    // 省掉每帧的 MeasureDesiredWidth + 几十次 string.Join（夜间 GC 压力的主要来源）。
    private static Layout? _cachedLayout;                       // 上一帧的排版结果
    private static int _cachedLayoutHash;                       // 上一帧的输入指纹
    private static float _cachedDesiredWidth;                   // 上一帧量出来的理想宽度
    private static float _cachedLayoutAvailable;                // 上一帧的可用高度（窗口尺寸变了要重算）
    private static readonly System.Collections.Generic.List<SpecialGuestTracking.SeenGuest> _workGuests =
        new System.Collections.Generic.List<SpecialGuestTracking.SeenGuest>();   // 排序用的工作副本，复用不新建

    private static System.Collections.Generic.List<SpecialGuestTracking.SeenGuest> _lastRenderGuests = new System.Collections.Generic.List<SpecialGuestTracking.SeenGuest>();
    private const float EmptyGraceSeconds = 1.5f;

    /// <summary>上一帧有人的时刻（unscaledTime）。</summary>
    private static float _lastRenderTime = -999f;

    /// <summary>
    /// 白天唯一允许跑的输入：F10 显隐。只读 Input.GetKeyDown，不做排版/不碰稀客/不算推荐。
    /// </summary>
    private static void HandleDayF10()
    {
        try
        {
            var currentEvent = Event.current;
            if (currentEvent == null || currentEvent.type != EventType.Layout) return;

            // 白天路径绝不 new：不用 InputBlocker.Reading()（它会分配一个 Restore），
            // 直接保存/恢复静态开关，零托管分配。
            var previous = InputBlocker.AllowKeys;
            InputBlocker.AllowKeys = true;
            try
            {
                if (Input.GetKeyDown(KeyCode.F10)) ToggleHidden();
            }
            finally
            {
                InputBlocker.AllowKeys = previous;
            }
        }
        catch
        {
            // 白天按键读失败不影响任何东西
        }
    }

    /// <summary>F10：显示 / 隐藏面板。</summary>
    private static void ToggleHidden()
    {
        _hidden = !_hidden;
        _lastPanelRect = null;
        Plugin.Logger.LogInfo(_hidden
            ? $"{HarmonyTag} 面板已隐藏（再按 F10 显示）"
            : $"{HarmonyTag} 面板已显示");
    }

    private static float _lastSettingsToggle;
    private static float _lastF10Toggle;

    /// <summary>
    /// F10 最优先处理：不依赖营业相位、不依赖 F8 设置面板是否打开、
    /// 也不依赖鼠标是否压在面板上。F10 必须永远能切换主面板显隐。
    /// </summary>
    private static void HandleF10Hotkey()
    {
        var e = Event.current;

        // 1) 优先吃 IMGUI 的 KeyDown，事件链最可靠。
        var down = e != null && e.type == EventType.KeyDown && e.keyCode == KeyCode.F10;

        // 2) 某些 IL2CPP/输入环境下 KeyDown 事件不一定送到 OnGUI，
        //    再在 Layout 里直接轮询一次，并临时放行 InputBlocker。
        if (!down && (e == null || e.type == EventType.Layout))
        {
            var previous = InputBlocker.AllowKeys;
            InputBlocker.AllowKeys = true;
            try { down = Input.GetKeyDown(KeyCode.F10); }
            finally { InputBlocker.AllowKeys = previous; }
        }

        if (!down) return;
        if (Time.unscaledTime - _lastF10Toggle < 0.20f) return;
        _lastF10Toggle = Time.unscaledTime;

        ToggleHidden();
        if (e != null) e.Use();
    }

    /// <summary>F8 最优先处理：不依赖营业相位、不依赖鼠标是否在面板上。</summary>
    private static void HandleSettingsHotkey()
    {
        var e = Event.current;
        if (e == null) return;

        var down = e.type == EventType.KeyDown && e.keyCode == KeyCode.F8;
        if (!down)
        {
            if (e.type != EventType.Layout) return;
            var previous = InputBlocker.AllowKeys;
            InputBlocker.AllowKeys = true;
            try { down = Input.GetKeyDown(KeyCode.F8); }
            finally { InputBlocker.AllowKeys = previous; }
        }

        if (!down) return;
        if (Time.unscaledTime - _lastSettingsToggle < 0.25f) return;
        _lastSettingsToggle = Time.unscaledTime;
        SettingsPanel.Toggle();
        e.Use();
    }

    private static void HandleGlobalInput()
    {
        try                                                            // 读按键失败也不能让绘制挂掉
        {
            using var reading = InputBlocker.Reading();                // 插件自己读键：临时放行，别被自己的拦截吞掉
            var currentEvent = Event.current;                          // 当前 IMGUI 事件
            if (currentEvent == null || currentEvent.type != EventType.Layout) return; // 只在一帧一次的 Layout 里跑

            if (Input.GetKeyDown(KeyCode.Space))                        // 空格：把当前稀客的套餐翻到下一条（m09517）
            {
                AdvanceComboByKeyboard();
            }

            // m08067：键盘 ↑↓ 不再翻页（用户明确「上下键和点击按钮不用」）。
            // 翻页的唯一入口 = 鼠标滚轮（HandleScrollWheel），见 Draw() 的非 Repaint 分支。
        }                                                               // try 结束
        catch                                                           // 任何异常（按键层被游戏吞之类）
        {
            // 按键检测失败不影响绘制
        }                                                               // catch 结束
    }                                                                   // HandleGlobalInput 结束

    private static Vector2? _panelPosition;
    private static bool _dragging;
    private static int _dragControlId;
    private static bool _cursorStateCaptured;
    private static bool _cursorVisibleBefore;
    private static bool _cursorTextureCleared;
    private static bool _ownHotControl;
    private static Font? _font;
    private static bool _styleFailureLogged;
    private static bool _drawFailureLogged;
    private static bool _trimLogged;

    internal static void Install(Harmony harmony)
    {
        try
        {
            var targetType = typeof(NightScene.SceneManager);
            var target = AccessTools.Method(targetType, "OnGUI", Type.EmptyTypes);
            if (target == null)
            {
                Plugin.Logger.LogError($"{HarmonyTag} 找不到 {targetType.FullName}.OnGUI，面板不会显示！");
                return;
            }

            harmony.Patch(
                target,
                postfix: new HarmonyMethod(typeof(GuestTagOverlay), nameof(OnGUI_Postfix)));

            var info = Harmony.GetPatchInfo(target);
            if (info?.Postfixes == null || info.Postfixes.Count == 0)
            {
                Plugin.Logger.LogError($"{HarmonyTag} 注册 {targetType.Name}.OnGUI 的 postfix 后回读不到补丁！");
                return;
            }

            // 一行就够：启动日志只留「挂了哪里 + 面板参数」，细节走 Debug
            Plugin.Logger.LogInfo(
                $"{HarmonyTag} 已挂载 {targetType.Name}.OnGUI 绘制点");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"{HarmonyTag} 挂载面板绘制点失败: {ex}");
        }
    }

    /// <summary>上一帧是否处于「营业中」。用来识别「白天 ↔ 夜晚」的切换，只在切换那一次做清理。</summary>
    private static float _nightIdleSince;   // m11510：连续离开营业的起始时刻（秒）

    private static bool _wasNightActive;

    /// <summary>
    /// 这一晚是否已经做过「开局清场」（m08014）。
    /// 进入夜晚营业的第一帧强制清一次：把上一晚残留、准备阶段误登记的数据全部扔掉，
    /// 保证面板上出现的每一位稀客都来自「本晚订单列表」。
    /// </summary>
    private static bool _nightCleared;

    /// <summary>上次真正清场的 Work 场景版本；每次 sceneLoaded 都会变，用来兜底识别新的一晚。</summary>
    private static int _lastWorkSceneVersion = -1;

    /// <summary>本次白天是否已经做过深度休眠，避免每个 OnGUI 帧反复清缓存。</summary>
    private static bool _dayAsleep;

    /// <summary>白天休眠日志只保留一条常量，切白天时不再做字符串插值。</summary>
    private const string DaySleepLog = "[GuestTag] 已进入白天休眠：面板、厨具、推荐与全部缓存清空";

    /// <summary>
    /// 进入白天的清理：把推荐缓存、套餐缓存、页码、滚动位置全部复位。
    /// 只在「营业 → 白天」这**一次**切换时执行，所以可以放心做重活。
    /// </summary>
    /// <summary>
    /// 换单/上菜：把“上一帧有效名单”和所有行文本缓存一起丢掉。
    /// 否则空窗期的 1.5 秒防闪会把旧单的套餐重新顶上来。
    /// </summary>
    internal static void InvalidateRenderCache()
    {
        _lastRenderGuests.Clear();
        _lastRenderTime = -999f;
        LineCache.Clear();
        ComboCache.Clear();
    }

    private static void GoToSleep()
    {
        SpecialGuestTracking.ClearAll();                                      // 清在场名单、标签缓存与自动翻页信号
        SetMatchRecommender.ClearCache();                                     // 清推荐器 Cache 与日志去重
        CookwareFilter.ResetForDay();                                         // 清厨具 HashSet，下一晚只允许扫一次
        ComboCache.Clear();                                                   // 清套餐缓存
        LineCache.Clear();                                                    // 清行文本缓存（否则引用一直挂着）
        StyleCache.Clear();                                                   // 清 GUIStyle 缓存
        DrinkShelfHighlighter.Clear();                                        // 白天不保留酒水架高亮
        _windowOffset = 0;                                                    // 页码回到第一页
        _pinnedGuests.Clear();                                                // m11474：钉子也清掉
        _autoSwitchedServed.Clear();                                          // 自动让位记录每晚清空
        _maxWindowOffset = 0;                                                 // 页码上限复位
        _guestOrder.Clear();                                                   // 稳定顺序表也清空（一晚一套顺序）
        _scroll = Vector2.zero;                                               // 滚动条回到顶部
        _lastPanelRect = null;                                                // 忘掉面板矩形（白天不该再命中）
        _drawFailureLogged = false;                                          // 让下次真出异常时还能报一次
        _cachedLayout = null;                                       // 排版缓存作废（m10749）
        _cachedLayoutHash = 0;                                      // 指纹清零
        _cachedLayoutAvailable = 0f;                                // 可用高度清零
        _lastLayoutKey = null;                                      // 标题排版指纹清零
        _hasLayout = false;                                         // 下次重新排版
        InputBlocker.MouseOverPanel = false;                        // 白天不再拦键
        InputBlocker.AllowKeys = false;
        _wasNightActive = false;                                    // 白天：明确不在营业
        _nightIdleSince = 0f;                                       // 空闲计时清零
        _nightCleared = false;                                      // 下一晚重新清场
        Plugin.Logger.LogInfo(DaySleepLog);                         // 常量日志，零插值分配
    }

    private static void OnGUI_Postfix()
    {
        // ===== 第 -5 道：白天物理级硬闸 =====
        // 只按“白天/夜晚”拦；夜晚里做菜、看菜单、用餐导致相位暂时离开 Work 时，
        // 仍然要让空闲框留在屏幕上，不能整块面板消失。
        if (SceneGate.IsDayScene())
        {
            if (!_dayAsleep)                                                 // 进入白天的第一帧：深度休眠一次
            {
                _dayAsleep = true;
                GoToSleep();                                                 // 清推荐/UI/厨具/高亮/名单缓存
            }
            return;                                                          // 白天：一个像素都不画
        }
        _dayAsleep = false;

        // 强制置顶：IMGUI 的 depth 越小越后画；不设置时会被后续原生 UI 覆盖。
        GUI.depth = -1000;

        // ===== 第 -3 道：F10 显隐（最高优先级，F8 面板开着也必须能用）=====
        // 放在 F8/原生设置/营业相位/InputBlocker 所有闸门之前；
        // 只读一次按键，不排版、不碰稀客、不算推荐。
        HandleF10Hotkey();

        // ===== 第 -3.1 道：F8 设置（夜晚/营业场景内最优先）=====
        HandleSettingsHotkey();
        if (SettingsPanel.IsOpen)
        {
            SettingsPanel.Draw();
            return;
        }

        // ===== 第 -2 道：原生 ESC 设置界面 =====
        // 只在夜晚读取原生面板状态；白天已在第一行 return。
        if (GuestTagConfig.Enabled.Value && NativeSettingsPanel.IsOpen)
        {
            NativeSettingsPanel.Draw();
            return;
        }

        SelfTest.Tick();                                                     // 白盒自检：读档后自动跑一次（用户 m11900）

        // ===== 第 0 道：总开关（m07921）=====
        // 关掉后这里一行都不跑，用来做 A/B 排查到底是不是插件在吃 CPU。
        if (!GuestTagConfig.Enabled.Value) return;

        GuestTagConfig.CheckExternalOverride("运行中");                     // m10985：每 5 秒核对磁盘 cfg 是否被外部改过

        // 计时只取一次时间戳，零分配；日志由 Diag 自己做节流，不会刷屏。
        var started = System.Diagnostics.Stopwatch.GetTimestamp();            // 进入时刻（tick）
        try
        {
            // 酒水架高亮必须先于营业相位闸：打开酒水架/做菜时相位会短暂离开 Work，
            // 若放在 Draw() 后面，高亮会在最需要显示的时候被 return 掉。
            DrinkShelfHighlighter.DrawIfOpen();

            // ===== 第 1 道：营业相位硬闸 =====
            if (!PhaseGate.IsNightWorkPhaseFast())
            {
                // m11510：做菜/看菜单时相位会短暂离开 Work 几帧，以前一掉就 GoToSleep 清场，
                // 于是钉子被清、页码归零 —— 表现就是「手没动，面板自己换人 / 推荐自己变」。
                // 现在改成「连续不在营业 5 秒」才算真的下班，短暂抖动只 return，什么都不清。
                if (_nightIdleSince <= 0f) _nightIdleSince = UnityEngine.Time.unscaledTime;
                var idle = UnityEngine.Time.unscaledTime - _nightIdleSince;
                if (idle > 5f && _wasNightActive)
                {
                    _wasNightActive = false;                                 // 真的离开营业
                    _nightCleared = false;                                   // 下一晚重新清场
                    GoToSleep();                                             // 清缓存 + 复位面板状态
                }

                // m11167：相位暂时离开 Work（做菜/看菜单/挂机用餐）时，
                // 不清场、不消失；只画一个不读游戏的常驻空闲框。
                if (!_hidden &&
                    (Event.current == null || Event.current.type == EventType.Repaint))
                {
                    DrawIdlePanel(_lastRenderGuests.Count > 0 ? "[客人用餐中]" : "[当前无稀客]");
                }
                return;                                                      // 短暂抖动 / 非营业：画面保留空闲框
            }

            _nightIdleSince = 0f;                                            // 回到营业：计时清零
            _wasNightActive = true;                                          // 记录：现在是营业中

            // 新加载 Work 场景 = 新的一晚。不能只依赖目睹 Day/Result 场景：
            // sceneLoaded 可能发生在两次 OnGUI 之间（快进、读档、新开一局），
            // 那样 GoToSleep/_nightCleared 都会漏掉，面板与厨具会沿用上一晚的旧状态。
            if (_lastWorkSceneVersion != SceneGate.SceneVersion)
            {
                _lastWorkSceneVersion = SceneGate.SceneVersion;
                _nightCleared = false;
            }

            // ===== 第 1.5 道：本晚第一次进入营业 → 强制清场（m08014）=====
            if (!_nightCleared)                                              // 这一晚还没清过
            {
                _nightCleared = true;                                        // 标记已清
                SpecialGuestTracking.ClearAll();                             // 扔掉上一晚/准备阶段的脏数据
                SetMatchRecommender.ClearCache();                            // 推荐缓存一并清
                ComboCache.Clear();                                          // 套餐缓存一并清
                _windowOffset = 0;                                           // 页码归零
                _pinnedGuests.Clear();                                       // m11474：钉子清空，下一晚重新钉
                _autoSwitchedServed.Clear();                                 // 自动让位记录清空
                _guestOrder.Clear();                                         // 顺序表清空（本晚重新记录）
                _lastPanelRect = null;                                       // 忘掉上一次的面板矩形
                CookwareFilter.BeginNight();                                 // 每晚营业开始立刻重新探测厨具，绝不沿用上一晚
                Diag.Dbg($"{HarmonyTag} 进入营业：面板已清场（m08014）");      // 调试日志（默认不输出）
            }

            // 营业中周期性刷新在场名单：上菜/第二单/离店都必须在面板立刻反映，
            // 不能只赌 OrderController 事件（该事件不覆盖 IsOrdering/HasEvaluated 变化）。
            SpecialGuestTracking.RefreshPresentIfDue();

            HandleGlobalInput();                                             // 键盘（↑↓/F10）

            try
            {
                Draw();                                                      // 真正排版绘制
            }
            catch (Exception ex)
            {
                if (!_drawFailureLogged)                                     // 只在第一次报
                {
                    _drawFailureLogged = true;                               // 记标志
                    Plugin.Logger.LogError($"{HarmonyTag} 绘制面板异常（后续静默）: {ex}");
                }
            }

            SettingsPanel.Draw();                                            // 设置面板绘制
        }
        finally
        {
            Diag.NoteFrame(started);                                         // 只做几次减法，日志由 Diag 节流
        }
    }

    /// <summary>
    /// 面板绘制总入口。IMGUI 一帧会进多次 OnGUI（Layout / Repaint / 各种鼠标事件）：
    /// 只有 Repaint 才真正排版画字；其它事件只处理输入（滚轮、点击、拖拽），然后立刻返回。
    /// </summary>
    /// <summary>
    /// 防闪（m09015）：这一帧的客人是否有可画的文本。
    /// 列表瞬间清空、订单重建、Recommendations 被临时置空时，不能立刻把面板抹掉。
    /// </summary>
    private static bool HasRenderableGuest(SpecialGuestTracking.SeenGuest? guest)
    {
        if (guest == null) return false;
        // 只要还坐在店里就画：等待点单、用餐中、无完美套餐都要保留名字/喜好/状态行。
        // 旧实现会过滤掉 Served/Dining/空推荐，导致上菜后整行被隐藏、面板停在上一帧旧菜单。
        return guest.Seated;
    }

    private static bool HasAnyRenderable(IReadOnlyList<SpecialGuestTracking.SeenGuest> guests)
    {
        for (var i = 0; i < guests.Count; i++)
            if (HasRenderableGuest(guests[i])) return true;
        return false;
    }

    /// <summary>
    /// 空场/用餐中的常驻框：不隐藏画布，只留标题和一行状态。
    /// 这样挂机时玩家能确认插件仍在运行，而不是“面板自己消失了”。
    /// </summary>
    private static void DrawIdlePanel(string text)
    {
        const float width = 380f;
        const float height = 82f;
        var x = (float)GuestTagConfig.PositionX.Value;
        var y = (float)GuestTagConfig.PositionY.Value;
        if (x < 0f) x = Screen.width - width - 24f;
        if (y < 0f) y = 48f;
        x = Mathf.Clamp(x, 8f, Mathf.Max(8f, Screen.width - width - 8f));
        y = Mathf.Clamp(y, 8f, Mathf.Max(8f, Screen.height - height - 8f));

        var panel = new Rect(x, y, width, height);
        DrawPanelBackground(panel);

        var styles = EnsureStyles(GuestTagConfig.FontSize.Value);
        if (styles == null) return;
        DrawShadowedLabel(new Rect(panel.x + 12f, panel.y + 7f, panel.width - 24f, 24f),
            "稀客助手 · 空闲", styles.Title);
        DrawShadowedLabel(new Rect(panel.x + 12f, panel.y + 35f, panel.width - 24f, 32f),
            text, styles.Line);
    }

    private static void Draw()
    {
        // ===== 第二道：绘制入口也再确认一次（防御性，白天绝不排版）=====
        if (!PhaseGate.IsNightWorkPhaseFast()) return;                  // 非营业：直接走人

        var currentEvent = Event.current;                               // 当前 IMGUI 事件
        var isRepaint = currentEvent == null || currentEvent.type == EventType.Repaint; // 是不是绘制帧

        // 名单刷新已移到 OrderController.AddOrder/RemoveOrder 事件里（m08515）：
        // OnGUI 只读缓存，不再扫描 GuestsManager、不再触发算分。

        // ---------- 非 Repaint：只处理输入，不排版 ----------
        if (!isRepaint)
        {
            if (_lastPanelRect.HasValue)                                // 还没画过面板就没有矩形可命中
            {
                var rect = _lastPanelRect.Value;                        // 用上一次算好的面板矩形
                HandleScrollWheel(rect);                                // 鼠标在面板内滚轮 → 翻页并吃掉事件
                HandleStepperClick(rect, currentEvent);                 // 标题栏 ▲▼ 与步进条加点
                HandleComboScroll(rect, currentEvent);                   // 套餐迷你滚动条（点击翻）
                HandleDrag(rect, ResolveTitleBar(rect));                // 标题栏拖拽

                if (_hasLayout)                                         // 有布局才画按钮：GUI.Button 必须吃到 MouseDown/MouseUp 才返回 true
                {
                    _cursorHole = CursorHole(rect);                       // 用户 m10185：露出游戏原生光标
                    DrawStepperBar(                                     // 步进条：必须在这条路径上也画一遍
                        new Rect(rect.x + 2f, rect.y + TitleBarHeight, rect.width - 4f, StepperHeight), // 步进条矩形
                        _lastLayout);                                   // 用上次的布局数据
                }                                                       // 画按钮分支结束
            }                                                           // 命中测试分支结束

            return;                                                     // 非绘制帧到此为止
        }                                                               // 非 Repaint 分支结束

        if (_hidden)
        {
            _lastPanelRect = null;
            InputBlocker.MouseOverPanel = false;
            return;
        }

        // 相位检查由 OnGUI_Postfix 统一负责；这里不再二次 return，
        // 否则做菜/用餐的短暂相位抖动仍会把整块面板吃掉。

        // m10749：快照带 0.15 秒缓存（内部不再每帧 OrderBy/ToList），这里再拷进可排序的工作副本，
        // 避免把缓存列表原地排序搞乱别的调用方。
        var snapshot = SpecialGuestTracking.SnapshotVisibleCached();
        _workGuests.Clear();
        _workGuests.AddRange(snapshot);
        var guests = _workGuests;
        guests.RemoveAll(g => g == null);

        // 正在用餐的客人仍要显示在面板上（[用餐中...]），不能从缓存里剔除。
        _lastRenderGuests.RemoveAll(g => g == null);

        // 名单里已经没有客人 = 确实离店/清场：立即收起面板，不能再用 1.5 秒防闪把已离店客人复活。
        if (guests.Count == 0)
        {
            _lastRenderGuests.Clear();
            _lastPanelRect = null;
            InputBlocker.MouseOverPanel = false;
            DrawIdlePanel("[当前无稀客]");
            return;
        }

        // 防御：仍在场但数据暂时不可画时，沿用最近一帧；正常等待/用餐行已被 HasRenderableGuest 放行。
        if (!HasAnyRenderable(guests))
        {
            if (_lastRenderGuests.Count > 0 &&
                UnityEngine.Time.unscaledTime - _lastRenderTime < EmptyGraceSeconds)
            {
                guests = _lastRenderGuests;
            }
            else
            {
                _lastRenderGuests.Clear();
                _lastPanelRect = null;
                InputBlocker.MouseOverPanel = false;
                DrawIdlePanel("[当前无稀客]");
                return;
            }
        }
        else
        {
            _lastRenderGuests.Clear();                                   // 复制一份，别和工作副本共用引用
            _lastRenderGuests.AddRange(guests);                          // 防闪时沿用的就是这份

            _lastRenderTime = UnityEngine.Time.unscaledTime;             // 记住「刚有有效数据的时刻」
        }

        _lastVisibleGuests = guests;                                          // 空格键翻套餐要用这份快照

        // ── 稳定顺序（m09897）：顺序表为准，绝不每帧重排 ──
        // 1) 快照里已经没有的人，从顺序表里剔掉（真正离场）
        for (var oi = _guestOrder.Count - 1; oi >= 0; oi--)
        {
            var oid = _guestOrder[oi];
            var still = false;
            for (var gi = 0; gi < guests.Count; gi++)
            {
                if (!string.Equals(guests[gi].StringId, oid, StringComparison.Ordinal)) continue;
                still = true;
                break;
            }
            if (!still) _guestOrder.RemoveAt(oi);
        }

        // 2) 新出现的人追加到末尾（老面孔的位置绝不因为新人进店而挪动）
        for (var gi = 0; gi < guests.Count; gi++)
        {
            var gid = guests[gi].StringId ?? string.Empty;
            if (gid.Length == 0) continue;
            if (!_guestOrder.Contains(gid)) _guestOrder.Add(gid);
        }

        // 3) 按顺序表排序（只认顺序表下标，不再看时间/名字）
        guests.Sort((a, b) =>
        {
            var ia = _guestOrder.IndexOf(a.StringId ?? string.Empty);
            var ib = _guestOrder.IndexOf(b.StringId ?? string.Empty);
            return ia.CompareTo(ib);
        });

        var baseSize = Mathf.Clamp(GuestTagConfig.FontSize.Value, 10, 32);
        var limit = GuestTagConfig.GetMaxGuests(); // 玩家能在 cfg 里限死显示几位

        // 超出 limit 的稀客不丢弃，改成「分页窗口」：滚轮上下翻，标题显示当前窗口范围
        var total = guests.Count;
        _totalGuests = total; // m03657：标题要报「场上总共几位」，不是被截断后的位数
        var window = Mathf.Min(limit, total);
        _maxWindowOffset = Mathf.Max(0, total - window);

        // ── 页码只归玩家管（m08891，终极版）──
        // 这里**不再写回** _windowOffset：名单增减只影响「这一帧能看到哪几页」，
        // 绝不能把玩家正看着的那一页挪走。写回只发生在两处：滚轮（HandleScrollWheel）、进夜/回白天归零。
        // page 只是本次显示用的局部量：页码超出当前页数时临时显示最后一页，名单恢复后自动回到原页。
        // ── m09573：这里绝对不许写 _windowOffset ──
        // 之前有个「页码锚定」：玩家正看的那位还在场上就跟着她改页码。开厨具做菜时
        // 客人的 IsOrdering 会翻面、名单增删，锚点索引每帧都在变 → 页码被反复改写，
        // 于是「手没动，页面自己换」。这个机制整段删除。
        // 现在名单怎么变都不动页码：只在下面用局部 page 夹一下，保证这一帧画得出来。

        // m10886：整段「锚点找回」已删除。之前每帧按 id 找「正在看的那位」再把下标写回 _windowOffset，
        // 客人离店/上菜让名单顺序一变，锚点索引就跟着变，页码被反复改写 —— 表现就是「手没动，页面自己换」。
        // 现在名单怎么变都不许碰 _windowOffset：它只由滚轮与归零点写，越界只在下面用局部 page 夹一下。
        // m11474：视图锁死——把当前这一屏的客人 id 钉住，名单增删只在「钉子内的人离场」时收缩，
        // 新客人排在钉子之后，绝不挤走正在看的人；页码只由滚轮改。
        _sortedGuestsForPaging = guests;                                   // 供滚轮翻页时按完整列表定位
        SyncPinned(window);                                                // 同步钉子（剔除离场 / 补位新客）
        _displayPage = PinnedStartIndex();                                 // 标题页码 = 钉子第一个人在当前列表里的下标
        guests = BuildPinnedView();                                        // 只画钉子里的这几位

        var available = AvailableHeight();
        var columns = GuestTagConfig.UseTwoColumns() ? 2 : 1;

        // m10749：先算输入指纹；和上一帧完全一样就直接复用排版结果（跳过测量与拼串）。
        var layoutHash = ComputeLayoutHash(guests, _displayPage, baseSize, columns, available);

        Layout? layout = null;
        var minSize = Mathf.Max(10, baseSize - 6);

        if (layoutHash == _cachedLayoutHash && _cachedLayout != null && Mathf.Abs(_cachedLayoutAvailable - available) < 0.5f)
        {
            layout = _cachedLayout;                                      // 直接命中：下面两层循环会被 layout != null 跳过
            _desiredWidth = _cachedDesiredWidth;                         // 连宽度都不用重新量
        }

        // ① 原字号放得下就直接用；② 否则逐档缩字号；③ 最小字号仍放不下就裁掉末尾稀客
        for (var size = baseSize; size >= minSize && layout == null; size -= 2)
        {
            var styles = EnsureStyles(size);
            if (styles == null) return;

            _desiredWidth = MeasureDesiredWidth(guests, styles);
            layout = TryBuildLayout(guests, new Metrics(size), styles, columns, available, limit, _totalGuests);
        }

        if (layout == null)
        {
            var m = new Metrics(minSize);
            var styles = EnsureStyles(minSize);
            if (styles == null) return;

            _desiredWidth = MeasureDesiredWidth(guests, styles);
            for (var keep = Mathf.Min(limit, guests.Count) - 1; keep >= 1 && layout == null; keep--)
            {
                layout = TryBuildLayout(guests, m, styles, columns, available, keep, _totalGuests);
                if (layout != null && !_trimLogged)
                {
                    _trimLogged = true;
                    Diag.Dbg(
                        $"{HarmonyTag} 同时在场稀客较多（{guests.Count}），面板只显示最近 {keep} 位，其余折叠成一行");
                }
            }

            layout ??= TryBuildLayout(guests, m, styles, columns, available, 1, _totalGuests);
        }

        if (layout == null) return;

        _cachedLayout = layout;                                          // 记住这一帧的排版
        _cachedLayoutHash = layoutHash;                                  // 记住指纹
        _cachedDesiredWidth = _desiredWidth;                             // 记住宽度
        _cachedLayoutAvailable = available;                              // 记住可用高度

        LogLayoutOnce(layout, guests.Count);

        DrawLayout(layout);
    }

    /// <summary>
    /// 排版输入指纹（m10749）：名单、点单状态、预算、四行文本、页码、屏幕、字号、列数，任何一项变了就要重排。
    /// 只做整数混算，不产生字符串，比每帧重新排版便宜得多。
    /// </summary>
    private static int ComputeLayoutHash(IReadOnlyList<SpecialGuestTracking.SeenGuest> guests, int page, int baseSize, int columns, float available)
    {
        unchecked
        {
            var h = 17;
            h = h * 31 + page;
            h = h * 31 + baseSize;
            h = h * 31 + columns;
            h = h * 31 + (StoryBattleHint.IsActive(guests) ? 1 : 0);
            h = h * 31 + (SpellCardJudge.WasModifiedRecently() ? 1 : 0);
            h = h * 31 + Mathf.RoundToInt(available);
            h = h * 31 + Screen.width;
            h = h * 31 + Screen.height;

            for (var i = 0; i < guests.Count; i++)
            {
                var g = guests[i];
                if (g == null) continue;
                h = h * 31 + (g.StringId ?? string.Empty).GetHashCode();
                h = h * 31 + g.Id;
                h = h * 31 + g.Budget;
                h = h * 31 + (g.OrderKnown ? 1 : 0);
                h = h * 31 + (g.Dining ? 1 : 0);
                h = h * 31 + (g.FoodLabel ?? string.Empty).GetHashCode();
                h = h * 31 + (g.BeverageLabel ?? string.Empty).GetHashCode();
                h = HashStrings(h, g.Recommendations);
                h = h * 31 + HashStrings(h, g.BeverageRecommendations);
                h = h * 31 + HashStrings(h, g.Tags);
                h = h * 31 + HashStrings(h, g.HateTags);
                h = h * 31 + HashStrings(h, g.BeverageLikes);
            }

            return h;
        }
    }

    private static int HashStrings(int seed, string[]? items)
    {
        unchecked
        {
            var h = seed;
            if (items == null) return h * 31;
            for (var i = 0; i < items.Length; i++)
            {
                h = h * 31 + (items[i] ?? string.Empty).GetHashCode();
            }
            return h;
        }
    }

    /// <summary>
    /// 量一下「这一屏最好给多宽」：把每行富文本的标签剥掉，用当前字号的 Line 样式算像素宽度。
    /// 字号调大之后面板要跟着变宽，否则中文会折成两行把面板撑高（m02908）。
    /// </summary>
    private static float MeasureDesiredWidth(IReadOnlyList<SpecialGuestTracking.SeenGuest> guests, Styles styles)
    {
        var widest = 0f;

        foreach (var guest in guests)
        {
            if (guest == null) continue;
            var nameText = $"{guest.DisplayName}  {guest.StringId}" +
                           (guest.Budget > 0 ? $"　预算 ¥{guest.Budget}" : string.Empty);

            widest = Mathf.Max(widest, MeasureOne(styles.Name, nameText));

            widest = Mathf.Max(widest, MeasureOne(styles.Line, StripRichText(FormatTags(guest))));

            var hateText = FormatHateTags(guest);
            if (hateText.Length > 0)
            {
                widest = Mathf.Max(widest, MeasureOne(styles.Line, StripRichText(hateText)));
            }

            widest = Mathf.Max(widest, MeasureOne(styles.Line, StripRichText(FormatRecommendations(guest))));

            if (guest.BeverageRecommendations.Length > 0)
            {
                widest = Mathf.Max(widest, MeasureOne(styles.Line, StripRichText(FormatBeverages(guest))));
            }
        }

        if (StoryBattleHint.IsActive(guests))
        {
            widest = Mathf.Max(widest, MeasureOne(styles.Story, StoryBattleHint.BannerText));
        }

        if (SpellCardJudge.WasModifiedRecently())
        {
            widest = Mathf.Max(widest, MeasureOne(styles.Badge, BadgeText) + 24f);
        }

        return widest;

        float MeasureOne(GUIStyle style, string text)
        {
            if (string.IsNullOrEmpty(text)) return 0f;

            try
            {
                return style.CalcSize(new GUIContent(text)).x;
            }
            catch
            {
                return 0f;
            }
        }
    }

    /// <summary>把 &lt;color&gt; / &lt;b&gt; 这类富文本标签剥掉，只留可见字符（测量宽度用）。</summary>
    private static string StripRichText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var builder = new System.Text.StringBuilder(text.Length);
        var inTag = false;

        foreach (var ch in text)
        {
            if (ch == '<')
            {
                inTag = true;
                continue;
            }

            if (ch == '>')
            {
                inTag = false;
                continue;
            }

            if (!inTag) builder.Append(ch);
        }

        return builder.ToString();
    }

    /// <summary>版面尺寸只在变化时记一行，方便排查「面板高度和内容对不上」这类问题。</summary>
    private static void LogLayoutOnce(Layout layout, int total)
    {
        var key = $"{layout.Title}|{layout.Height:F0}|{layout.ContentHeight:F0}|{layout.ViewHeight:F0}|{layout.NeedsScroll}";
        if (string.Equals(key, _lastLayoutKey, StringComparison.Ordinal)) return;

        _lastLayoutKey = key;
        Diag.Dbg(
            $"{HarmonyTag} 版面：{layout.Title}｜面板高 {layout.Height:F0}｜内容高 {layout.ContentHeight:F0}｜" +
            $"可视高 {layout.ViewHeight:F0}｜滚动 {layout.NeedsScroll}｜字号 {layout.Styles.Line.fontSize}");
    }

    private static void DrawLayout(Layout layout)
    {
        var panel = ResolvePanelRect(layout.Width, layout.Height);
        _lastPanelRect = panel;
        _lastLayout = layout;
        _hasLayout = true;

        // m10749：把「鼠标是否压在面板上」告诉 InputBlocker —— 压在面板上时游戏键盘输入被吃掉，
        // 避免看菜谱时按一个 E/R 就弹到别的页面。滚轮不走这里（HandleScrollWheel 里 e.Use()）。
        try
        {
            InputBlocker.MouseOverPanel = Event.current != null && panel.Contains(Event.current.mousePosition);
        }
        catch
        {
            InputBlocker.MouseOverPanel = false;                        // 读事件失败：不拦，宁可放行
        }

        // 先用上一帧的矩形判命中，拖拽后本帧立刻按新位置重算
        HandleStepperClick(panel, Event.current);
        HandleDrag(panel, ResolveTitleBar(panel));
        panel = ResolvePanelRect(layout.Width, layout.Height);


        var inputEvent = Event.current;

        _cursorHole = CursorHole(panel);                      // 用户 m10185：面板内露出游戏自己的光标（cfg UI/CursorHole 可调大小）
        _comboScrollRects.Clear();                                        // 每帧重建滚动条命中区
        DrawPanelBackground(panel);
        DrawTitleBar(ResolveTitleBar(panel), layout);
        DrawStepperBar(
            new Rect(panel.x + 2f, panel.y + TitleBarHeight, panel.width - 4f, StepperHeight),
            layout);
        // 规则说明行与底部「夜雀厨具」假开关均已删除。

        var padding = layout.Padding;
        var top = panel.y + TitleBarHeight + StepperHeight + StrategyHeight;

        // 剧情对决/Boss 战：面板顶部一条醒目红字。只读提示，不参与评分。
        if (layout.StoryBannerHeight > 0f)
        {
            var banner = new Rect(panel.x + 2f, top, panel.width - 4f, layout.StoryBannerHeight);
            DrawLine(banner, new Color(0.28f, 0.02f, 0.01f, 0.94f));
            DrawLine(
                new Rect(banner.x, banner.yMax - 1f, banner.width, 1f),
                new Color(1f, 0.22f, 0.14f, 0.95f));
            DrawShadowedLabel(
                new Rect(banner.x + 8f, banner.y, Mathf.Max(20f, banner.width - 16f), banner.height),
                StoryBattleHint.BannerText,
                layout.Styles.Story);
            top += layout.StoryBannerHeight;
        }

        top += layout.Spacing;

        // 人多了就切滚动视图：面板高度只够 4 个稀客，其余靠滚轮/滚动条
        if (layout.NeedsScroll)
        {
            var viewRect = new Rect(panel.x + padding, top, layout.ColumnWidth + ScrollbarWidth, layout.ViewHeight);
            var contentRect = new Rect(0f, 0f, layout.ColumnWidth, layout.ContentHeight);

            _scroll = GUI.BeginScrollView(viewRect, _scroll, contentRect);
            try
            {
                DrawRows(layout.ColumnRows[0], layout, 0f, 0f, layout.ColumnWidth);
            }
            finally
            {
                GUI.EndScrollView();
            }

            return;
        }

        for (var c = 0; c < layout.ColumnRows.Count; c++)
        {
            var x = panel.x + padding + c * (layout.ColumnWidth + ColumnGap);
            DrawRows(layout.ColumnRows[c], layout, x, top, layout.ColumnWidth);
        }

    }

    private static void DrawRows(List<Row> rows, Layout layout, float x, float y, float width)
    {
        foreach (var row in rows)
        {
            if (row.SpacerBefore) y += layout.Spacing;

            if (row.Kind == RowKind.Spacer)
            {
                // 纯空隙行，只占高度
            }
            else if (row.Kind == RowKind.Separator)
            {
                // 稀客之间的暗棕分隔线，画在整行中线上
                var lineY = y + Mathf.Round(row.Height * 0.5f);
                DrawLine(new Rect(x, lineY, width, 1f), new Color(0.45f, 0.36f, 0.22f, 0.85f));
            }
            else if (row.Kind == RowKind.NameRule)
            {
                // 名字下方的暗金横线
                DrawLine(new Rect(x, y + row.Height - 1f, width, 1f), new Color(0.72f, 0.57f, 0.26f, 0.9f));
            }
            else
            {
                var style = row.Kind == RowKind.Name ? layout.Styles.Name : layout.Styles.Line;
                DrawShadowedLabel(new Rect(x, y, width, row.Height), row.Text, style);
            }

            // 套餐迷你滚动条：贴在最后一条套餐行的右边缘（用户 m09504，只认点击，不认滚轮）
            if (row.HasScroll)
            {
                DrawComboScrollbar(row.Scroll, new Rect(x + width - ComboScrollWidth, y, ComboScrollWidth, row.Height));
            }

            y += row.Height;
        }
    }

    /// <summary>画一条迷你滚动条：轨道 + 滑块 + 上下箭头；点上半上一条、下半下一条。</summary>
    private static void DrawComboScrollbar(ComboScroll info, Rect rect)
    {
        DrawLine(rect, new Color(0.22f, 0.15f, 0.10f, 0.95f));                 // 轨道底色

        var thumbH = Mathf.Max(10f, rect.height * info.Shown / Mathf.Max(1, info.Total));
        var maxOffset = Mathf.Max(1, info.Total - info.Shown);
        var thumbY = rect.y + (rect.height - thumbH) * Mathf.Clamp(info.Offset, 0, maxOffset) / maxOffset;

        DrawLine(new Rect(rect.x + 1f, thumbY, rect.width - 2f, thumbH),        // 滑块
            new Color(0.86f, 0.70f, 0.38f, 0.95f));

        if (_stepLabelStyle != null)                                            // 上下箭头提示可以点
        {
            DrawShadowedLabel(new Rect(rect.x - 1f, rect.y - 2f, rect.width + 2f, 10f), "▲", _stepLabelStyle);
            DrawShadowedLabel(new Rect(rect.x - 1f, rect.yMax - 9f, rect.width + 2f, 10f), "▼", _stepLabelStyle);
        }

        _comboScrollRects.Add((info.GuestId, rect, info.Total, info.Shown));    // 记下命中区
    }

    /// <summary>点击套餐滚动条：上半 → 上一条，下半 → 下一条（循环）。滚轮不参与。</summary>
    private static void HandleComboScroll(Rect panel, Event? e)
    {
        if (e == null || e.type != EventType.MouseDown || e.button != 0) return;
        if (!panel.Contains(e.mousePosition)) return;

        foreach (var entry in _comboScrollRects)
        {
            if (!entry.Rect.Contains(e.mousePosition)) continue;

            var page = Mathf.Max(1, entry.Shown);
            var maxOffset = Mathf.Max(0, entry.Total - page);
            var current = _comboOffsets.TryGetValue(entry.GuestId, out var saved) ? saved : 0;

            var step = e.mousePosition.y < entry.Rect.y + entry.Rect.height * 0.5f ? -1 : 1;
            var next = current + step;
            if (next < 0) next = maxOffset;
            if (next > maxOffset) next = 0;

            _comboOffsets[entry.GuestId] = next;
            ComboCache.Clear();
            Diag.DbgSb(() => $"{HarmonyTag} 套餐滚动：{entry.GuestId} → 第 {next + 1} 条起");
            e.Use();
            return;
        }
    }

    /// <summary>空格键：把当前显示的那位稀客的套餐翻到下一条（用户 m09517）。</summary>
    private static void AdvanceComboByKeyboard()
    {
        if (_hidden || !_hasLayout) return;

        // 当前面板显示的第一位稀客（只显示 1 位时就是她）
        var visible = _lastVisibleGuests;
        if (visible == null || visible.Count == 0) return;

        var index = Mathf.Clamp(_windowOffset, 0, visible.Count - 1);
        var guestId = visible[index].StringId;
        if (!_comboTotals.TryGetValue(guestId, out var total)) return;

        var shown = Mathf.Max(1, GuestTagConfig.GetCombos());
        var maxOffset = Mathf.Max(0, total - shown);
        if (maxOffset <= 0) return;                                            // 没有第二条可翻

        var current = _comboOffsets.TryGetValue(guestId, out var saved) ? saved : 0;
        var next = current + 1;
        if (next > maxOffset) next = 0;

        _comboOffsets[guestId] = next;
        ComboCache.Clear();
        Diag.DbgSb(() => $"{HarmonyTag} 空格翻套餐：{guestId} → 第 {next + 1} 条起（共 {total} 条）");
    }

    /// <summary>
    /// 按给定字号/列数排一次版面；放不下就改成滚动，别把内容截到屏幕外面。
    /// </summary>
    private static Layout? TryBuildLayout(
        IReadOnlyList<SpecialGuestTracking.SeenGuest> guests,
        in Metrics m,
        Styles styles,
        int maxColumns,
        float availableHeight,
        int limit,
        int totalGuests)
    {
        var shown = Mathf.Min(limit, guests.Count);
        if (shown <= 0) return null;

        // 先按「不滚动」排，排不下再切滚动（内容绝不截到屏幕外）。
        var total = Mathf.Max(totalGuests, guests.Count);
        var layout = BuildLayout(guests, m, styles, maxColumns, availableHeight, shown, total, false);
        if (layout == null) return null;

        if (layout.Height > availableHeight)
        {
            layout = BuildLayout(guests, m, styles, maxColumns, availableHeight, shown, total, true) ?? layout;
        }

        if (layout.Width > Screen.width - Margin * 2f) return null;

        return layout;
    }

    /// <summary>真正排版：按 <paramref name="scroll"/> 决定是否单列 + 滚动条。</summary>
    private static Layout? BuildLayout(
        IReadOnlyList<SpecialGuestTracking.SeenGuest> guests,
        in Metrics m,
        Styles styles,
        int maxColumns,
        float availableHeight,
        int shown,
        int total,
        bool scroll)
    {
        var columns = scroll ? 1 : Mathf.Max(1, Mathf.Min(maxColumns, shown));
        var perColumn = scroll ? shown : (shown + columns - 1) / columns;
        if (!scroll) columns = (shown + perColumn - 1) / perColumn;

        var columnWidth = ResolveColumnWidth(columns);
        if (scroll) columnWidth -= ScrollbarWidth; // 给滚动条留出位置
        if (columnWidth < 160f) return null;

        var innerWidth = columnWidth;
        var storyActive = StoryBattleHint.IsActive(guests);

        var layout = new Layout
        {
            Styles = styles,
            Metrics = m,
            Padding = m.Padding,
            Spacing = m.Spacing,
            ColumnWidth = columnWidth,
            TitleHeight = TitleBarHeight,
            StoryBannerHeight = storyActive ? StoryBannerHeightPx : 0f,
            SpecialBadge = SpellCardJudge.WasModifiedRecently(),
            // 分页时标题直接给出「当前窗口范围」，玩家滚轮翻页能立刻看到自己在第几页
            Title = shown < total
                ? $"{TitleBarText}　·　已显示 {_displayPage + 1}-{_displayPage + shown}/{total} 位 · 滚轮翻页"
                : $"{TitleBarText}　·　已显示 1-{total}/{total} 位",
        };

        var blocks = new List<Block>(shown);
        for (var i = 0; i < shown; i++)
        {
            blocks.Add(BuildBlock(guests[i], m, styles, innerWidth));
        }

        var more = guests.Count - shown;
        var moreText = more > 0 ? $"<color=#8B949E>…另有 {more} 位</color>" : null;
        var moreHeight = moreText != null ? Measure(styles.Line, moreText, m.LineHeight, innerWidth) : 0f;

        var maxColumnHeight = 0f;

        for (var c = 0; c < columns; c++)
        {
            var rows = new List<Row>();
            var start = c * perColumn;
            var end = Mathf.Min(shown, start + perColumn);

            for (var i = start; i < end; i++)
            {
                if (rows.Count > 0)
                {
                    // 稀客之间：上半个间距 + 分隔线 + 下半个间距，上下留白一致
                    var half = Mathf.Max(6f, m.Spacing * 0.5f);
                    rows.Add(new Row(RowKind.Spacer, string.Empty, half, false));
                    rows.Add(new Row(RowKind.Separator, string.Empty, 1f, false));
                    rows.Add(new Row(RowKind.Spacer, string.Empty, half, false));
                }

                rows.AddRange(blocks[i].Rows);
            }

            // 折叠提示只挂在最后一列末尾
            if (c == columns - 1 && moreText != null)
            {
                var half = Mathf.Max(6f, m.Spacing * 0.5f);
                rows.Add(new Row(RowKind.Spacer, string.Empty, half, false));
                rows.Add(new Row(RowKind.Text, moreText, moreHeight, false));
            }

            // 精确高度：逐行累加，SpacerBefore 的额外间距也要算进去
            var height = 0f;
            foreach (var row in rows)
            {
                height += row.Height + (row.SpacerBefore ? m.Spacing : 0f);
            }

            layout.ColumnRows.Add(rows);
            layout.ColumnHeights.Add(height);
            maxColumnHeight = Mathf.Max(maxColumnHeight, height);
        }

        // 标题栏 + 标题下间距 + 底部内边距，是固定的外框开销
        var chrome = TitleBarHeight + StepperHeight + StoryBannerHeightPx * (storyActive ? 1f : 0f) +
                     StrategyHeight + m.Spacing + Mathf.Max(15f, m.Padding);

        var viewHeight = maxColumnHeight;
        if (scroll)
        {
            // 可视区最多占满可用高度，剩下的交给滚动条
            viewHeight = Mathf.Min(maxColumnHeight, Mathf.Max(140f, availableHeight - chrome));
        }

        var needsScroll = maxColumnHeight > viewHeight + 0.5f;

        layout.Width = columns * columnWidth + (columns - 1) * ColumnGap + m.Padding * 2f
                       + (needsScroll ? ScrollbarWidth : 0f);
        // 底部至少留 15px，别让最后一行贴着边框
        layout.Height = chrome + viewHeight;
        layout.ContentHeight = maxColumnHeight;
        layout.ViewHeight = viewHeight;
        layout.NeedsScroll = needsScroll;

        return layout;
    }

    /// <summary>一列画多宽：单列吃满上限；两列时每列窄一点，避免铺满屏幕。</summary>
    private static float ResolveColumnWidth(int columns)
    {
        var configured = Mathf.Clamp(GuestTagConfig.PanelWidth.Value, 220f, 900f);
        var maxWidth = Mathf.Clamp(GuestTagConfig.MaxWidth.Value, 200f, 1200f);
        // 字号放大后按实际内容加宽（m02908），上限仍然是 MaxWidth
        var contentWidth = _desiredWidth > 0f ? _desiredWidth + 32f : 0f;
        var width = Mathf.Min(Mathf.Max(configured, contentWidth), maxWidth);
        width = Mathf.Min(width, Screen.width * 0.45f);

        if (columns > 1)
        {
            var twoColumnBudget = Screen.width * 0.62f - ColumnGap - Margin * 2f;
            width = Mathf.Min(width, Mathf.Max(220f, twoColumnBudget / columns));
        }

        return Mathf.Max(160f, width);
    }

    private static Block BuildBlock(
        SpecialGuestTracking.SeenGuest guest,
        in Metrics m,
        Styles styles,
        float innerWidth)
    {
        var block = new Block();
        var color = ColorFor(guest.StringId);

        // 名字后面挂上这一顿的预算：上错价位他会当场走人，让玩家一眼看到能卖多贵
        var budgetText = guest.Budget > 0
            ? $"<color=#BFAF8E>　预算</color> <color=#FFD98A>¥{guest.Budget}</color>"
            : string.Empty;

        var nameText =
            $"<b><color=#{color}>{Escape(guest.DisplayName)}</color></b>" +
            $"<color=#8B949E>  {Escape(guest.StringId)}</color>" +
            budgetText;

        AddRow(block, nameText, true, m.NameHeight, false, styles, innerWidth);

        // 名字下方的暗金横线（留 4px 高度的行，线画在行底）
        block.Rows.Add(new Row(RowKind.NameRule, string.Empty, 4f, false));
        block.Height += 4f;

        AddRow(block, FormatTags(guest), false, m.LineHeight, false, styles, innerWidth);

        // 酒水喜好紧跟菜单喜好（用户 m10018）：全部列出，不截断。
        var bevLikeAfterLikes = FormatBeverageLikes(guest);
        if (bevLikeAfterLikes.Length > 0)
        {
            AddRow(block, bevLikeAfterLikes, false, m.LineHeight, false, styles, innerWidth);
        }

        // 厌恶标签：没有就不占行（避免空白行把面板撑高）
        var hateText = FormatHateTags(guest);
        if (hateText.Length > 0)
        {
            AddRow(block, hateText, false, m.LineHeight, false, styles, innerWidth);
        }

        // 还没读到点单气泡：这一位此刻就是「刚坐下、还没点单」的稀客。
        // 名字 / 喜好 / 厌恶 / 预算 上面已经画完了，这里只补一行提示，绝不把整个人从面板里抹掉。
        if (!guest.OrderKnown)
        {
            // 同样是「没有点单气泡」，但含义不同：
            //   Dining = 已经点过、正在吃 → 提示用餐中，不再让他占着「等点单」的位置；
            //   否则 = 刚坐下还没点 → 提示等待点单，点单一到下一帧就补推荐。
            var waitingText = guest.Dining
                ? "<color=#BFAF8E>[用餐中...]</color>"
                : "<color=#BFAF8E>[等待稀客点单...]</color>";
            AddRow(block, waitingText, false, m.LineHeight, false, styles, innerWidth);
        return block;
        }

        // 推荐行完全由 SetMatchRecommender 的结果驱动：
        //   有菜品结果且点单已出 → 拼成「菜 + 酒」套餐行；
        //   其余情况（等待点单 / 无匹配 / 未收录 / 数据缺失）→ 直接照抄推荐器给的文本。
        var combos = FormatCombos(guest);
        if (combos.Length > 0)
        {
            // 用户 m09504：推荐器恒定算满 3 条，面板只显示 GetCombos() 条，其余靠迷你滚动条/空格翻。
            var shownLimit = Math.Min(GuestTagConfig.GetCombos(), combos.Length); // m11702：跟随配置（1..5）
            _comboTotals[guest.StringId] = combos.Length;                      // 空格键要用总条数

            var offset = 0;
            if (_comboOffsets.TryGetValue(guest.StringId, out var saved))
            {
                offset = Mathf.Clamp(saved, 0, Mathf.Max(0, combos.Length - shownLimit));
            }

            var end = Mathf.Min(combos.Length, offset + shownLimit);
            for (var i = offset; i < end; i++)
            {
                var isLastShown = i == end - 1;                                // 最后一条显示出来的套餐
                var needScroll = isLastShown && combos.Length > shownLimit;     // 还有没显示的才挂滚动条
                var scroll = needScroll
                    ? new ComboScroll(guest.StringId, combos.Length, shownLimit, offset)
                    : default;

                var height = Measure(styles.Line, combos[i], m.LineHeight, innerWidth);
                block.Rows.Add(new Row(RowKind.Text, combos[i], height, false, scroll, needScroll));
                block.Height += height;
            }

            return block;
        }

        AddRow(block, FormatRecommendations(guest), false, m.LineHeight, false, styles, innerWidth);

        var beverageText = FormatBeverages(guest);
        if (beverageText.Length > 0)
        {
            AddRow(block, beverageText, false, m.LineHeight, false, styles, innerWidth);
        }

        return block;
    }

    private static void AddRow(
        Block block,
        string text,
        bool isName,
        float minHeight,
        bool spacerBefore,
        Styles styles,
        float innerWidth)
    {
        var kind = isName ? RowKind.Name : RowKind.Text;
        var height = Measure(isName ? styles.Name : styles.Line, text, minHeight, innerWidth);
        block.Rows.Add(new Row(kind, text, height, spacerBefore));
        block.Height += height;
    }

    private static Rect ResolveTitleBar(Rect panel) =>
        new(panel.x + 2f, panel.y + 2f, panel.width - 4f, TitleBarHeight - 2f);

    /// <summary>标题栏：比底板略深的暖棕条 + 底部一条金线 + 标题文字。</summary>
    private static void DrawTitleBar(Rect bar, Layout layout)
    {
        DrawLine(bar, new Color(0.24f, 0.16f, 0.10f, 0.92f));
        DrawLine(
            new Rect(bar.x, bar.yMax - 1f, bar.width, 1f),
            new Color(0.78f, 0.62f, 0.30f, 0.85f));

        var badgeWidth = 0f;
        if (layout.SpecialBadge)
        {
            badgeWidth = Mathf.Min(
                bar.width * 0.46f,
                layout.Styles.Badge.CalcSize(new GUIContent(BadgeText)).x + 16f);

            var badge = new Rect(bar.xMax - badgeWidth - 4f, bar.y + 4f, badgeWidth, bar.height - 8f);
            DrawLine(badge, new Color(0.34f, 0.07f, 0.02f, 0.96f));
            DrawLine(
                new Rect(badge.x, badge.yMax - 1f, badge.width, 1f),
                new Color(1f, 0.62f, 0.18f, 0.95f));
            DrawShadowedLabel(badge, BadgeText, layout.Styles.Badge);
        }

        var titleWidth = Mathf.Max(
            60f,
            bar.width - layout.Padding * 2f - (badgeWidth > 0f ? badgeWidth + 8f : 0f));

        DrawShadowedLabel(
            new Rect(bar.x + layout.Padding, bar.y, titleWidth, bar.height),
            layout.Title,
            layout.Styles.Title);

        // 翻页只剩鼠标滚轮一条路（用户 m07656 要求）：标题栏不再放 ▲▼，
        // 步进条的「+ / −」只负责调「显示人数 / 菜品数 / 酒水数」，不再兼职翻页。
    }

    /// <summary>
    /// 标题栏下方那一条：`显示 3 [-] [+]` / `菜品 2 [-] [+]` / `酒水 2 [-] [+]`。
    /// 点一下立刻改 cfg 并清缓存，面板下一帧就按新数值重排，不用重启游戏。
    /// </summary>
    private static void DrawStepperBar(Rect bar, Layout layout)
    {
        DrawLine(bar, new Color(0.20f, 0.13f, 0.08f, 0.92f));
        DrawLine(
            new Rect(bar.x, bar.yMax - 1f, bar.width, 1f),
            new Color(0.66f, 0.51f, 0.26f, 0.8f));

        EnsureStepperStyles(layout);

        var groups = new (string Id, string Label, int Value)[]
        {
            ("guests", "显示", GuestTagConfig.GetMaxGuests()),
            ("combos", "套餐", GuestTagConfig.GetCombos()),
        };

        StepperGeometry(bar.width, groups.Length, out var labelWidth, out var btn, out var valueWidth, out var gap, out var cellWidth);

        for (var i = 0; i < groups.Length; i++)
        {
            var cellX = bar.x + 4f + cellWidth * i;
            var midY = bar.y + (bar.height - btn) * 0.5f;

            DrawShadowedLabel(
                new Rect(cellX, bar.y, labelWidth, bar.height),
                groups[i].Label,
                _stepLabelStyle);

            var minusRect = new Rect(cellX + labelWidth, midY, btn, btn);
            var valueRect = new Rect(minusRect.xMax + gap, bar.y, valueWidth, bar.height);
            var plusRect = new Rect(valueRect.xMax + gap, midY, btn, btn);

            // 自绘按钮 + 手写点击：GUI.Button 在 OnGUI 被多次派发时会重复返回 true（实测一下跳三格）
            DrawStepButton(minusRect, "\u2212");
            DrawShadowedLabel(valueRect, groups[i].Value.ToString(), _stepLabelStyle);
            DrawStepButton(plusRect, "+");
        }
    }

    private static void DrawStepButton(Rect rect, string text)
    {
        var hovered = rect.Contains(Event.current?.mousePosition ?? new Vector2(-1f, -1f));
        DrawLine(rect, hovered
            ? new Color(0.46f, 0.33f, 0.18f, 0.98f)
            : new Color(0.30f, 0.21f, 0.13f, 0.96f));
        DrawLine(
            new Rect(rect.x, rect.yMax - 1f, rect.width, 1f),
            new Color(0.80f, 0.64f, 0.32f, hovered ? 0.95f : 0.65f));

        if (_stepButtonStyle != null)
        {
            DrawShadowedLabel(rect, text, _stepButtonStyle);
        }
    }

    private static Texture2D? _stepButtonTexture;
    private static Texture2D? _stepButtonTextureHover;
    private static GUIStyle? _stepButtonStyle;

    private static Texture2D MakeSolidTexture(Color color)
    {
        var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
        tex.SetPixel(0, 0, color);
        tex.Apply();
        return tex;
    }

    private static void EnsureStepperStyles(Layout layout)
    {
        if (_stepLabelStyle != null && _stepButtonStyle != null) return;

        _stepLabelStyle = new GUIStyle(GUI.skin.label)
        {
            font = _font,
            fontSize = Mathf.Max(10, layout.Styles.Line.fontSize - 3),
            alignment = TextAnchor.MiddleLeft,
            richText = false,
        };
        _stepLabelStyle.normal.textColor = new Color(0.95f, 0.88f, 0.70f);
        _stepLabelStyle.padding.left = 0;
        _stepLabelStyle.padding.right = 0;

        _stepButtonTexture ??= MakeSolidTexture(new Color(0.30f, 0.21f, 0.13f, 0.96f));
        _stepButtonTextureHover ??= MakeSolidTexture(new Color(0.46f, 0.33f, 0.18f, 0.98f));

        _stepButtonStyle = new GUIStyle(GUI.skin.button)
        {
            font = _font,
            fontSize = Mathf.Max(10, layout.Styles.Line.fontSize - 1),
            alignment = TextAnchor.MiddleCenter,
            richText = false,
            wordWrap = false,
            border = new RectOffset(),
        };
        _stepButtonStyle.padding.left = 0;
        _stepButtonStyle.padding.right = 0;
        _stepButtonStyle.padding.top = 0;
        _stepButtonStyle.padding.bottom = 0;
        _stepButtonStyle.margin.left = 0;
        _stepButtonStyle.margin.right = 0;
        _stepButtonStyle.margin.top = 0;
        _stepButtonStyle.margin.bottom = 0;

        _stepButtonStyle.normal.background = _stepButtonTexture;
        _stepButtonStyle.hover.background = _stepButtonTextureHover;
        _stepButtonStyle.active.background = _stepButtonTextureHover;
        _stepButtonStyle.focused.background = _stepButtonTexture;
        _stepButtonStyle.onNormal.background = _stepButtonTexture;

        _stepButtonStyle.normal.textColor = new Color(0.96f, 0.86f, 0.60f);
        _stepButtonStyle.hover.textColor = new Color(1f, 0.94f, 0.62f);
        _stepButtonStyle.active.textColor = new Color(1f, 0.98f, 0.80f);
    }

    // SceneManager.OnGUI 一帧里会被派发多次（Layout/Repaint/各个鼠标事件），
    // 所以点击做成状态机：MouseDown 只记「想点哪个」，MouseUp 才落账，落账后立刻清掉。
    private static string? _pendingStepper;
    private static float _pendingStepperTime = -999f;
    private static float _lastAppliedTime = -999f;

    /// <summary>
    /// 鼠标滚轮翻页——严格按“取鼠标坐标 → 判断在不在面板里 → 判断是不是滚轮 → 改页码 → Use() 吃掉”写。
    /// 只在鼠标位于面板矩形内时生效；只要在面板内，无论能不能翻页都会 Use()，
    /// 防止滚轮事件穿透到游戏底层导致镜头缩放。
    /// </summary>
    // ================= m11474 视图锁死实现 =================

    /// <summary>把钉子与当前列表对齐：离场的人从钉子里删掉，空出的位置用「还没被看到的新客」补，末尾多余的人裁掉。</summary>
    private static void SyncPinned(int window)
    {
        var sorted = _sortedGuestsForPaging;
        if (sorted == null || window <= 0) { _pinnedGuests.Clear(); return; }

        // ① 剔除已经不在列表里的 id
        for (var i = _pinnedGuests.Count - 1; i >= 0; i--)
        {
            var id = _pinnedGuests[i];
            var found = false;
            for (var j = 0; j < sorted.Count; j++)
            {
                if (!string.Equals(sorted[j].StringId, id, StringComparison.Ordinal)) continue;
                found = true;
                break;
            }
            if (!found) _pinnedGuests.RemoveAt(i);
        }

        // ② 空位用新客补（m11548 回滚：不补位会让人凭空消失、面板数量对不上）。
        //    补位只往末尾加，绝不重排、绝不挤掉前面已经显示的人。

        for (var j = 0; j < sorted.Count && _pinnedGuests.Count < window; j++)
        {
            var id = sorted[j].StringId ?? string.Empty;
            if (id.Length == 0 || _pinnedGuests.Contains(id)) continue;
            _pinnedGuests.Add(id);                                       // 追加到末尾：位置稳定
        }

        // ③ 超过 window 的从末尾裁掉（玩家把显示人数调小时立即生效）
        while (_pinnedGuests.Count > window) _pinnedGuests.RemoveAt(_pinnedGuests.Count - 1);

        // ③.5 上完菜自动让位：当前钉子里的人刚刚变成“用餐中”，
        //        而场上还有别的稀客在等，就换成下一位还没上菜的。
        //        每人每次上菜只自动让位一次；用户手动滚回来时绝不再弹走（旧教训：页面乱跳）。
        //        只剩用餐中的客人时不换，保留 [用餐中...] 行。
        for (var k = _autoSwitchedServed.Count - 1; k >= 0; k--)
        {
            var doneId = _autoSwitchedServed.ElementAt(k);
            SpecialGuestTracking.SeenGuest? done = null;
            for (var j = 0; j < sorted.Count; j++)
            {
                if (!string.Equals(sorted[j].StringId, doneId, StringComparison.Ordinal)) continue;
                done = sorted[j];
                break;
            }
            if (done == null || !(done.Served || done.Dining)) _autoSwitchedServed.Remove(doneId);
        }

        var switched = false;
        for (var i = 0; i < _pinnedGuests.Count; i++)
        {
            var currentId = _pinnedGuests[i];
            if (_autoSwitchedServed.Contains(currentId)) continue;

            SpecialGuestTracking.SeenGuest? current = null;
            for (var j = 0; j < sorted.Count; j++)
            {
                if (!string.Equals(sorted[j].StringId, currentId, StringComparison.Ordinal)) continue;
                current = sorted[j];
                break;
            }
            if (current == null || !(current.Served || current.Dining)) continue;

            for (var j = 0; j < sorted.Count; j++)
            {
                var candidate = sorted[j];
                if (candidate == null || string.IsNullOrEmpty(candidate.StringId)) continue;
                if (!candidate.Seated || candidate.Served || candidate.Dining) continue;
                if (_pinnedGuests.Contains(candidate.StringId)) continue;

                Diag.DbgSb(() => $"[GuestTag] 上菜自动切换：{currentId} → {candidate.StringId}");
                _pinnedGuests[i] = candidate.StringId;
                _autoSwitchedServed.Add(currentId);
                switched = true;
                break;
            }
        }
        if (switched) ComboCache.Clear();                  // 换人：套餐缓存作废

        // ④ 一个都没有（列表刚空）→ 不留脏钉子
        if (_pinnedGuests.Count == 0)
        {
            for (var j = 0; j < sorted.Count && _pinnedGuests.Count < window; j++)
            {
                var id = sorted[j].StringId ?? string.Empty;
                if (id.Length > 0) _pinnedGuests.Add(id);
            }
        }
    }

    /// <summary>钉子第一个人在完整列表里的下标（标题页码用）；找不到返回 0。</summary>
    private static int PinnedStartIndex()
    {
        var sorted = _sortedGuestsForPaging;
        if (sorted == null || _pinnedGuests.Count == 0) return 0;
        var first = _pinnedGuests[0];
        for (var i = 0; i < sorted.Count; i++)
        {
            if (string.Equals(sorted[i].StringId, first, StringComparison.Ordinal)) return i;
        }
        return 0;
    }

    /// <summary>按钉子顺序返回这一屏要画的稀客（顺序稳定，不随列表增删变化）。</summary>
    private static List<SpecialGuestTracking.SeenGuest> BuildPinnedView()
    {
        var result = new List<SpecialGuestTracking.SeenGuest>(_pinnedGuests.Count);
        var sorted = _sortedGuestsForPaging;
        if (sorted == null) return result;

        foreach (var id in _pinnedGuests)
        {
            for (var i = 0; i < sorted.Count; i++)
            {
                if (!string.Equals(sorted[i].StringId, id, StringComparison.Ordinal)) continue;
                result.Add(sorted[i]);
                break;
            }
        }
        return result;
    }

    /// <summary>滚轮翻页：把钉子整体在完整列表上平移 ±1 个位置（到尾绕回），并裁剪到 window 个。</summary>
    private static void StepPinnedPage(int direction)
    {
        var sorted = _sortedGuestsForPaging;
        if (sorted == null || sorted.Count == 0) return;

        var window = Mathf.Clamp(GuestTagConfig.GetMaxGuests(), 1, Mathf.Max(1, sorted.Count));
        var start = PinnedStartIndex();
        var maxStart = Mathf.Max(0, sorted.Count - window);
        if (maxStart == 0) { SyncPinned(window); return; }

        var next = start + direction;
        if (next > maxStart) next = 0;                     // 到底绕回第一页
        if (next < 0) next = maxStart;                     // 到顶绕到最后一页

        _pinnedGuests.Clear();
        for (var i = next; i < sorted.Count && _pinnedGuests.Count < window; i++)
        {
            var id = sorted[i].StringId ?? string.Empty;
            if (id.Length > 0 && !_pinnedGuests.Contains(id)) _pinnedGuests.Add(id);
        }

        // 用户手动滚到某位正在用餐的客人时，把她们记为“已让位过”，
        // 绝不在下一帧又被自动切走。
        foreach (var pinnedId in _pinnedGuests)
        {
            for (var i = 0; i < sorted.Count; i++)
            {
                if (!string.Equals(sorted[i].StringId, pinnedId, StringComparison.Ordinal)) continue;
                if (sorted[i].Served || sorted[i].Dining) _autoSwitchedServed.Add(pinnedId);
                break;
            }
        }

        ComboCache.Clear();                               // 换人：套餐缓存作废
        Diag.DbgSb(() => $"[GuestTag] 滚轮翻页（锁死视图）：第 {next + 1} 位开始，显示 {_pinnedGuests.Count} 位");
    }

    private static void HandleScrollWheel(Rect panel)
    {
        var e = Event.current;                                          // 取当前 IMGUI 事件
        if (e == null || e.type != EventType.ScrollWheel) return;       // 不是滚轮事件：什么都不做

        var mousePos = e.mousePosition;                                 // 鼠标在屏幕上的 X/Y 坐标
        if (!panel.Contains(mousePos)) return;                          // 鼠标不在面板矩形内：不拦、不翻

        if (_hidden) return;                                            // 面板被 F10 隐藏：不处理

        // 冷却 0.5 秒：轨迹球/触控板一次滚动会连发多帧，没冷却就会连翻好几页。
        if (Time.unscaledTime - _lastWheelTime < 0.5f)                  // 距上次翻页不足 0.5 秒
        {
            e.Use();                                                    // 仍然吃掉，别透传给游戏
            return;                                                     // 但不翻页
        }

        _lastWheelTime = Time.unscaledTime;                             // 记下本次翻页时间

        if (_maxWindowOffset > 0)                                       // 只有存在第二页时才谈得上翻页
        {
            if (e.delta.y > 0f)                                         // 向下滚：下一页
            {
                StepPinnedPage(1);                                        // m11474：只挪钉子，不碰页码变量
            }                                                           // 向下滚分支结束
            else                                                        // 向上滚：上一页
            {
                StepPinnedPage(-1);                                       // m11474：只挪钉子，不碰页码变量
            }                                                           // 向上滚分支结束

            ComboCache.Clear();                                         // 页码变了：套餐缓存全部作废
            LogWheelOnce(e.delta.y);                                    // 打一行节流日志，便于核对
        }                                                               // 翻页分支结束

        e.Use();                                                        // 吃掉滚轮事件：绝不透传给游戏
    }                                                                   // HandleScrollWheel 结束

    private static float _lastWheelTime = -999f;                        // 上次真正翻页的时间（0.5 秒冷却）
    private static float _lastWheelLogTime = -999f;                     // 上次滚轮日志时间（只用于日志节流）

    /// <summary>滚轮日志节流：最多 1 秒一条，避免滚动时刷屏。</summary>
    private static void LogWheelOnce(float delta)                       // 入参是滚轮方向值
    {
        if (Time.unscaledTime - _lastWheelLogTime < 1f) return;         // 1 秒内重复：不记
        _lastWheelLogTime = Time.unscaledTime;                          // 记下本次时间
        Diag.DbgSb(() => $"[GuestTag] 滚轮翻页：delta.y={delta:F1} → 第 {_windowOffset + 1} 页（共 {_maxWindowOffset + 1} 页）"); // 记录方向与页码
    }                                                                   // LogWheelOnce 结束

    /// <summary>
    /// 面板上的鼠标交互：标题栏 ▲▼ 翻页 + 步进条（显示人数 / 每人套餐数）的加减。
    /// 这里没有计时器驱动的翻页；_pendingStepperTime 只用于判断“按下到松开是不是同一次点击”。
    /// </summary>
    private static void HandleStepperClick(Rect panel, Event e)
    {
        var bar = new Rect(panel.x + 2f, panel.y + TitleBarHeight, panel.width - 4f, StepperHeight); // 步进条矩形
        if (!bar.Contains(e.mousePosition) && _pendingStepper == null) return; // 鼠标不在步进条上且没有待落账的点击：不处理

        switch (e.type)                                                 // 按事件类型分派
        {
            case EventType.MouseDown when e.button == 0:                // 左键按下：只记录“想点哪个”
                _pendingStepper = HitStepper(bar, e.mousePosition, Rect.zero); // 命中测试得到 guests+ / combos- 之类
                _pendingStepperTime = UnityEngine.Time.unscaledTime;    // 记下按下时刻（用来判断长按）
                break;                                                  // 退出 switch

            case EventType.MouseUp when e.button == 0:                  // 左键松开：才真正落账
                var id = _pendingStepper;                               // 取出按下时记录的按钮
                _pendingStepper = null;                                 // 立刻清空，防止重复落账
                if (id == null) return;                                 // 本来就没按在按钮上：结束

                if (UnityEngine.Time.unscaledTime - _pendingStepperTime > 0.6f) return; // 按住超过 0.6 秒：视为取消
                if (HitStepper(bar, e.mousePosition, Rect.zero) != id) return;          // 松手时已经不在原按钮上：取消

                ApplyStepper(id);                                       // 落账：改配置并写 cfg
                break;                                                  // 退出 switch
        }                                                               // switch 结束
    }                                                                   // HandleStepperClick 结束

    private static readonly string[] StepperIds = { "guests", "combos" };

    /// <summary>
    /// 步进条几何：三格平分，格内 [标签][−][数值][+]。
    /// 面板窄时按钮跟着缩，保证一格的控件不压到下一格（以前固定 30+18+22+18+间距≈94px，
    /// PanelWidth 下限 220 时一格只有 ~71px，+ 号会落到下一格的标签上，点错按钮）。
    /// </summary>
    private static void StepperGeometry(
        float barWidth,
        int cellCount,
        out float labelWidth,
        out float btn,
        out float valueWidth,
        out float gap,
        out float cellWidth)
    {
        gap = 3f;
        valueWidth = 22f;
        btn = 18f;
        labelWidth = 30f;
        cellWidth = (barWidth - 8f) / Mathf.Max(1, cellCount);

        var needed = labelWidth + btn + gap + valueWidth + gap + btn;
        if (needed <= cellWidth - 2f) return;

        // 压缩顺序：标签先让到 20，再按剩余空间平均压两个按钮
        labelWidth = Mathf.Clamp(cellWidth * 0.28f, 18f, 30f);
        btn = Mathf.Clamp((cellWidth - labelWidth - valueWidth - gap * 2f - 2f) * 0.5f, 10f, 18f);
    }

    /// <summary>命中测试：把步进条切成三格，每格 [−][数值][+]，返回如 "guests+"。</summary>
    private static string? HitStepper(Rect bar, Vector2 mouse, Rect strategyBar)
    {
        if (strategyBar.Contains(mouse)) return "strategy";

        StepperGeometry(bar.width, StepperIds.Length, out var labelWidth, out var btn, out var valueWidth, out var gap, out var cellWidth);

        for (var i = 0; i < StepperIds.Length; i++)
        {
            var cellX = bar.x + 4f + cellWidth * i;
            var midY = bar.y + (bar.height - btn) * 0.5f;

            var minusRect = new Rect(cellX + labelWidth, midY, btn, btn);
            var valueRect = new Rect(minusRect.xMax + gap, bar.y, valueWidth, bar.height);
            var plusRect = new Rect(valueRect.xMax + gap, midY, btn, btn);

            if (minusRect.Contains(mouse)) return StepperIds[i] + "-";
            if (plusRect.Contains(mouse)) return StepperIds[i] + "+";
        }

        return null;
    }

    private static void ApplyStepper(string id)
    {
        // 双保险：同一次点击万一被派发两遍，0.15 秒内的第二次直接丢掉
        if (UnityEngine.Time.unscaledTime - _lastAppliedTime < 0.15f) return;
        _lastAppliedTime = UnityEngine.Time.unscaledTime;

        var guests = GuestTagConfig.GetMaxGuests();
        var combos = GuestTagConfig.GetCombos();

        switch (id)
        {
            case "guests-": guests = Mathf.Max(1, guests - 1); break;
            case "guests+": guests = Mathf.Min(10, guests + 1); break;
            case "combos-": combos = Mathf.Max(1, combos - 1); break;
            case "combos+": combos = Mathf.Min(3, combos + 1); break;
            default: return;
        }

        GuestTagConfig.ApplyDisplaySettings(guests, combos);
        SetMatchRecommender.ClearCache();
        // m08891：人数变了也不碰 _windowOffset。显示时用局部 page 夹取，页码本身只归玩家。

        Plugin.Logger.LogInfo(
            $"[GuestTag] 面板设置已更新（写入 cfg）：显示 {guests} 位 / 每人 {combos} 个套餐");
    }

    /// <summary>
    /// 鼠标按住标题栏拖动面板；松开时把坐标写回 cfg。
    /// 用 Event.current.delta 累加（不是绝对坐标），所以鼠标和面板不会脱节、不会闪。
    /// </summary>
    private static void HandleDrag(Rect panel, Rect titleBar)
    {
        var e = Event.current;
        if (e == null) return;

        var overTitle = titleBar.Contains(e.mousePosition);
        var overPanel = panel.Contains(e.mousePosition);

        // 步进条自己处理点击，拖拽必须让道，否则点一下 [-] 面板就跟着跑了
        var overStepper = new Rect(panel.x + 2f, panel.y + TitleBarHeight, panel.width - 4f, StepperHeight)
            .Contains(e.mousePosition);

        switch (e.type)
        {
            case EventType.MouseDown when e.button == 0 && overTitle && !overStepper:
                _dragging = true;
                _dragControlId = GUIUtility.GetControlID(FocusType.Passive);
                GUIUtility.hotControl = _dragControlId; // 拖动期间独占 IMGUI 事件
                _ownHotControl = true;
                CaptureCursorState();                   // 记住游戏原本的光标状态，松手后还回去
                e.Use();
                break;

            case EventType.MouseDrag when _dragging:
                // 增量累加：鼠标动多少、面板就动多少
                _panelPosition = ClampPosition((_panelPosition ?? panel.position) + e.delta, panel.size);
                e.Use();
                break;

            case EventType.MouseUp when _dragging:
                _dragging = false;
                if (_ownHotControl)
                {
                    GUIUtility.hotControl = 0;
                    _ownHotControl = false;
                }

                RestoreCursorState();

                if (_panelPosition.HasValue)
                {
                    GuestTagConfig.SavePosition(_panelPosition.Value.x, _panelPosition.Value.y);
                }

                e.Use();
                break;

            // 面板正文不再吞事件：以前这里 e.Use() 会把游戏底层的点击/光标更新一起掐掉，
            // 表现就是「鼠标一上面板，游戏的像素光标消失、冒出 Windows 白箭头」（2026-11-01 踩过）。
            // 现在只有标题栏吃拖拽，其余键鼠事件全部穿透给游戏，光标状态只在离开时收尾。
            case EventType.MouseDown:
            case EventType.MouseUp:
            case EventType.MouseDrag:
                if (!overPanel) RestoreCursorState();
                break;
        }
    }

    /// <summary>
    /// 光标状态守卫：只「记住 + 还回去」，不主动改 Cursor.visible。
    /// 游戏营业时用的是自己画的像素光标（并把系统光标藏了），插件强行 Cursor.visible = true
    /// 会冒出 Windows 白箭头 —— 2026-11-01 实机踩过。这里只在鼠标离开面板/松手时复原。
    /// </summary>
    private static void CaptureCursorState()
    {
        if (_cursorStateCaptured) return;
        _cursorVisibleBefore = Cursor.visible;
        _cursorStateCaptured = true;
    }

    private static void RestoreCursorState()
    {
        if (!_cursorStateCaptured) return;
        _cursorStateCaptured = false;
        if (Cursor.visible != _cursorVisibleBefore)
        {
            Cursor.visible = _cursorVisibleBefore;
        }
    }

    /// <summary>
    /// 保持游戏原生光标。营业时游戏自己画像素光标、并把硬件光标藏起来（Cursor.visible = false）；
    /// IMGUI 控件一和鼠标打交道，Unity 会把硬件光标亮出来，于是面板上就冒出 Windows 白箭头。
    /// 这里在鼠标压到面板上时，把硬件光标按游戏原本的状态压回去，并清掉任何 Cursor.SetCursor 贴图，
    /// 这样露出来的就是游戏自己画的那只光标。鼠标离开面板不做任何修改，交还给游戏。
    /// </summary>
    private static Vector2 ClampPosition(Vector2 position, Vector2 size) =>
        new(
            Mathf.Clamp(position.x, 0f, Mathf.Max(0f, Screen.width - size.x)),
            Mathf.Clamp(position.y, 0f, Mathf.Max(0f, Screen.height - size.y)));

    /// <summary>
    /// 文字绘制：单次 GUI.Label。
    /// 不再画 4 方向黑色描边：小字号下描边会糊住笔画，而且每条文字多 4 次
    /// GUI.Label + 一次 StripRichText 分配，是面板卡顿的主要来源之一。
    /// </summary>
    private static void DrawShadowedLabel(Rect rect, string text, GUIStyle style)
    {
        if (string.IsNullOrEmpty(text) || style == null) return;
        GUI.Label(rect, text, style);
    }

    /// <summary>画一条实心横线/矩形（用白色贴图染成指定颜色）。</summary>
    private static void DrawLine(Rect rect, Color color)
    {
        // 面板背景/边框/条带全部乘 PanelOpacity。0% 时直接不写像素，
        // 只留下 DrawShadowedLabel 画出的文字。
        var opacity = Mathf.Clamp01(GuestTagConfig.PanelOpacity.Value);
        if (opacity <= 0.001f) return;
        color.a = Mathf.Clamp01(color.a * opacity);

        var previousColor = GUI.color;
        GUI.color = color;

        var hole = _cursorHole;
        if (hole.width > 0f && rect.Overlaps(hole))
        {
            FillAroundCurrentColor(rect, hole);
        }
        else
        {
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
        }

        GUI.color = previousColor;
    }

    /// <summary>按当前 GUI.color 填充 rect，但跳过 hole（挖成透明，露出游戏光标）。</summary>
    private static void FillAroundCurrentColor(Rect area, Rect hole)
    {
        var top = Mathf.Max(0f, hole.y - area.y);
        if (top > 0f) GUI.DrawTexture(new Rect(area.x, area.y, area.width, top), Texture2D.whiteTexture);

        var bottomY = Mathf.Min(area.yMax, hole.yMax);
        var bottom = area.yMax - bottomY;
        if (bottom > 0f) GUI.DrawTexture(new Rect(area.x, bottomY, area.width, bottom), Texture2D.whiteTexture);

        var bandY = Mathf.Max(area.y, hole.y);
        var bandH = Mathf.Min(area.yMax, hole.yMax) - bandY;
        if (bandH <= 0f) return;

        var leftW = Mathf.Max(0f, hole.x - area.x);
        if (leftW > 0f) GUI.DrawTexture(new Rect(area.x, bandY, leftW, bandH), Texture2D.whiteTexture);

        var rightX = Mathf.Min(area.xMax, hole.xMax);
        var rightW = area.xMax - rightX;
        if (rightW > 0f) GUI.DrawTexture(new Rect(rightX, bandY, rightW, bandH), Texture2D.whiteTexture);
    }

    /// <summary>暖色木质底板：深棕半透明 + 一圈米金色细边（照着游戏里的食堂菜单配色）。</summary>
    /// <summary>面板底板上「给鼠标让路」的洞：IMGUI 画在游戏画面之上，不挖洞的话
    /// 游戏自己画的像素光标会被面板完全盖住（m05819）。</summary>

    /// <summary>本帧鼠标处的透明洞（cfg 默认 30x30）：所有实心填充都绕开它，游戏自己的光标才透得出来。</summary>
    private static Rect _cursorHole;

    // 页按钮已删除（用户 m07656：只留滚轮翻页）

    private static Rect CursorHole(Rect panel)
    {
        var current = Event.current;
        if (current == null) return Rect.zero;
        if (!panel.Contains(current.mousePosition)) return Rect.zero;

        var p = current.mousePosition;                                      // 鼠标在屏幕（IMGUI）坐标
        var size = Mathf.Clamp(GuestTagConfig.CursorHole.Value, 8f, 80f);   // 允许 cfg 实时调大小
        var half = size * 0.5f;                                             // 以鼠标为中心的半边长
        return new Rect(p.x - half, p.y - half, size, size);                // 以鼠标为中心的正方形透明洞
    }

    /// <summary>把 area 填色，但跳过 hole（挖成透明，让游戏本体的光标透出来）。</summary>
    private static void FillAround(Rect area, Color color, Rect hole)
    {
        if (hole.width <= 0f || !area.Overlaps(hole))
        {
            GUI.color = color;
            GUI.DrawTexture(area, Texture2D.whiteTexture);
            return;
        }

        GUI.color = color;

        var top = Mathf.Max(0f, hole.y - area.y);
        if (top > 0f)
        {
            GUI.DrawTexture(new Rect(area.x, area.y, area.width, top), Texture2D.whiteTexture);
        }

        var bottomY = Mathf.Min(area.yMax, hole.yMax);
        var bottom = area.yMax - bottomY;
        if (bottom > 0f)
        {
            GUI.DrawTexture(new Rect(area.x, bottomY, area.width, bottom), Texture2D.whiteTexture);
        }

        var bandY = Mathf.Max(area.y, hole.y);
        var bandH = Mathf.Min(area.yMax, hole.yMax) - bandY;
        if (bandH > 0f)
        {
            var leftW = Mathf.Max(0f, hole.x - area.x);
            if (leftW > 0f)
            {
                GUI.DrawTexture(new Rect(area.x, bandY, leftW, bandH), Texture2D.whiteTexture);
            }

            var rightX = Mathf.Min(area.xMax, hole.xMax);
            var rightW = area.xMax - rightX;
            if (rightW > 0f)
            {
                GUI.DrawTexture(new Rect(rightX, bandY, rightW, bandH), Texture2D.whiteTexture);
            }
        }
    }

    private static void DrawPanelBackground(Rect panel)
    {
        // BackgroundAlpha 以 0.7 为基准，映射到用户给的 RGBA(60,40,30,200)
        var alpha = Mathf.Clamp01(GuestTagConfig.BackgroundAlpha.Value / 0.7f * (200f / 255f));
        // PanelOpacity 只作用于背景/边框；文字由 DrawShadowedLabel 单独绘制，不乘这个值。
        var opacity = Mathf.Clamp01(GuestTagConfig.PanelOpacity.Value);
        if (opacity <= 0.001f) return;                       // 0%：连边框都不画
        const float border = 2f;
        var hole = CursorHole(panel);

        var previousColor = GUI.color;
        try
        {
            // 米金外框
            FillAround(panel, new Color(0.87f, 0.77f, 0.52f, Mathf.Clamp01((alpha + 0.12f) * opacity)), hole);

            // 暖棕底（内缩 2px），同样给鼠标挖洞
            FillAround(
                new Rect(panel.x + border, panel.y + border, panel.width - border * 2f, panel.height - border * 2f),
                new Color(60f / 255f, 40f / 255f, 30f / 255f, Mathf.Clamp01(alpha * opacity)),
                hole);
        }
        finally
        {
            GUI.color = previousColor;
        }
    }

    private static string FormatTagsRaw(SpecialGuestTracking.SeenGuest guest)
    {
        if (guest.Tags == null || guest.Tags.Length == 0)
        {
            return guest.StringId.Length > 0
                ? "<color=#BFAF8E>喜好　未收录</color>"
                : "<color=#BFAF8E>喜好　未知</color>";
        }

        var tags = guest.Tags;
        var joined = tags.Length > MaxVisibleTags
            ? string.Join(" · ", tags.Take(MaxVisibleTags)) + " …"
            : string.Join(" · ", tags);

        return "<color=#F2E6C9>喜好　" + Escape(joined) + "</color>";
    }

    /// <summary>厌恶标签行（浅红）；没有厌恶标签返回空串，调用方就不加这一行。</summary>
    private static string FormatHateTagsRaw(SpecialGuestTracking.SeenGuest guest)
    {
        var hates = guest.HateTags;
        if (hates.Length == 0)
        {
            return string.Empty;
        }

        var joined = hates.Length > MaxVisibleTags
            ? string.Join(" · ", hates.Take(MaxVisibleTags)) + " …"
            : string.Join(" · ", hates);

        // 暗粉 / 浅红，跟喜好的米白、推荐的绿、酒水的橙都区分开
        return "<color=#FF9E9E>厌恶　" + Escape(joined) + "</color>";
    }

    /// <summary>
    /// 套餐行：把 SetMatchRecommender 给出的「第 i 道菜 + 第 i 杯酒」原样摆在一行，
    /// 格式 `[推荐套餐 1] 豆腐味噌 (¥21) + 梅酒 (¥32)`。
    /// 这里不挑菜、不换菜、不补位——上游给什么就显示什么。
    /// 结果按「菜品数组 + 酒水数组」的引用缓存，OnGUI 每帧只做字典查找。
    /// </summary>
    private static string[] FormatCombos(SpecialGuestTracking.SeenGuest guest)
    {
        // 套餐只是把推荐器已经给出的「第 i 道菜 + 第 i 杯酒」摆在一行，
        // 不做任何额外筛选/补位。等待点单或没有菜品结果时返回空，交给上面两行直接显示状态文本。
        if (!guest.OrderKnown) return Array.Empty<string>();

        var food = guest.Recommendations;
        var drinks = guest.BeverageRecommendations;

        var statusLabel = (guest.FoodLabel ?? string.Empty) + (guest.BeverageLabel ?? string.Empty);
        if (food.Length == 0 ||
            statusLabel.Contains("等待") ||
            statusLabel.Contains("无匹配") ||
            statusLabel.Contains("无完美") ||
            statusLabel.Contains("预算不足") ||
            statusLabel.Contains("未收录") ||
            statusLabel.Contains("数据"))
        {
            return Array.Empty<string>();
        }

        // 缓存键带上预算与结果标签：预算变了、点单要求变了、结果状态变了都要重算，
        // 否则会出现「钱包变了但面板还显示上一单推荐」的串号。
        var key = guest.StringId + "|c" + GuestTagConfig.GetCombos() +
                  "|" + food.Length + "|" + drinks.Length +
                  "|b" + guest.Budget + "|r" + guest.RequestFoodTag + "." + guest.RequestBeverageTag +
                  "|f" + (guest.FoodLabel ?? string.Empty) + "|v" + (guest.BeverageLabel ?? string.Empty);
        if (ComboCache.TryGetValue(key, out var cached) &&
            ReferenceEquals(cached.Food, food) && ReferenceEquals(cached.Drinks, drinks))
        {
            return cached.Lines;
        }

        string[] lines;

        {
            var count = Mathf.Min(food.Length, GuestTagConfig.GetCombos());       // m11702：跟随配置（1..5）
            lines = new string[count];
            for (var i = 0; i < count; i++)
            {
                var dish = food[i];
                var drink = i < drinks.Length && !string.IsNullOrEmpty(drinks[i]) ? drinks[i] : null;
                var body = drink == null ? dish : dish + " + " + drink;
                lines[i] = "<color=#9BE86B>[推荐套餐 " + (i + 1) + "]</color> " + HighlightRating(ColorizeCooker(Escape(body)));
            }
        }

        ComboCache[key] = (food, drinks, lines);
        return lines;
    }

    /// <summary>推荐菜品：按 SetMatchRecommender 给出的顺序原样显示，前缀用推荐器给的标签。</summary>
    /// <summary>
    /// 推荐菜品这一行：文本 100% 来自 SetMatchRecommender.Recommend 的结果，
    /// UI 只负责加方括号前缀和上色，不再自己判断「有没有数据 / 要不要兜底」。
    /// 状态色：等待点单 → 米灰；无匹配 / 未收录 / 数据缺失 → 暗灰；正常命中 → 草绿。
    /// </summary>
    private static string FormatRecommendationsRaw(SpecialGuestTracking.SeenGuest guest)
    {
        var items = guest.Recommendations;
        var label = string.IsNullOrEmpty(guest.FoodLabel) ? "推荐菜品" : guest.FoodLabel;

        if (items.Length == 0)
        {
            // 推荐器说「没有」就是没有，UI 不补任何菜名。
            var emptyText = guest.HasFoodPreference ? "无匹配" : "无明显偏好";
            return "<color=#BFAF8E>[推荐菜品] " + emptyText + "</color>";
        }

        var color = RecommendLabelColor(label);
        return color + "[" + Escape(label) + "] " + HighlightRating(ColorizeCooker(Escape(string.Join("、", items)))) + "</color>";
    }


    /// <summary>
    /// 给评级标记上色（用户 m09994：完美/满意/普通/不满/极差要用颜色分开）。
    /// 必须放在 Escape 之后调用——Escape 会把 < > 换成 ‹ ›，先上色就会被吃掉。
    /// </summary>
    /// <summary>
    /// 厨具标记上色。必须放在 Escape 之后：SetMatchRecommender 只输出纯文本
    /// `[厨具: xxx]`，若先加 color 标签会被 Escape 转义成可见代码。
    /// </summary>
    private static string ColorizeCooker(string escapedText)
    {
        if (string.IsNullOrEmpty(escapedText)) return escapedText;

        var text = escapedText;
        text = text.Replace("[厨具: 煮锅]", "<b><color=#FFB74D>[厨具: 煮锅]</color></b>");
        text = text.Replace("[厨具: 烧烤架]", "<b><color=#FF7043>[厨具: 烧烤架]</color></b>");
        text = text.Replace("[厨具: 烤架]", "<b><color=#FF7043>[厨具: 烤架]</color></b>");
        text = text.Replace("[厨具: 油锅]", "<b><color=#FFD54F>[厨具: 油锅]</color></b>");
        text = text.Replace("[厨具: 蒸锅]", "<b><color=#4DD0E1>[厨具: 蒸锅]</color></b>");
        text = text.Replace("[厨具: 料理台]", "<b><color=#81C784>[厨具: 料理台]</color></b>");
        text = text.Replace("[厨具: 石窑]", "<b><color=#CE93D8>[厨具: 石窑]</color></b>");
        return text;
    }

    private static string HighlightRating(string escapedText)
    {
        if (string.IsNullOrEmpty(escapedText)) return escapedText;

        var text = escapedText;
        text = text.Replace("▶完美·符卡", "<color=#7CE38B>▶完美·符卡</color>");
        text = text.Replace("▶完美", "<color=#7CE38B>▶完美</color>");
        text = text.Replace("[⭐ 专属任务必点]", "<b><color=#FFD23F>[⭐ 专属任务必点]</color></b>");
        text = text.Replace("▶专属任务", "<color=#FFD23F>▶专属任务</color>");
        text = text.Replace("▶满意", "<color=#A8E6A1>▶满意</color>");
        text = text.Replace("▶普通推荐", "<color=#E8C26B>▶普通推荐</color>");
        text = text.Replace("▶普通", "<color=#C9C2B4>▶普通</color>");
        text = text.Replace("▶不满", "<color=#FFB86B>▶不满</color>");
        text = text.Replace("▶极差", "<color=#FF6B6B>▶极差</color>");
        return text;
    }

    /// <summary>按推荐器给出的标签决定这一行的颜色（只是配色，不含任何推荐判断）。</summary>
    private static string RecommendLabelColor(string label)
    {
        // 专属任务（用户 m09766）：无视喜好与预算，顶在第 1 位，用金黄色高亮
        if (!string.IsNullOrEmpty(label) && label.Contains("专属任务")) return "#FFD23F";
        if (!string.IsNullOrEmpty(label) && label.Contains("专属")) return "#7FD4FF";

        if (string.IsNullOrEmpty(label)) return "<color=#9BE86B>";
        if (label.Contains("等待")) return "<color=#BFAF8E>";
        if (label.Contains("无匹配") || label.Contains("无完美") || label.Contains("预算不足") || label.Contains("未收录") || label.Contains("数据")) return "<color=#E8C26B>";
        if (label.Contains("兜底") || label.Contains("普通推荐")) return "<color=#E8C26B>";
        return "<color=#9BE86B>";
    }

    /// <summary>推荐酒水：同上，没有匹配或处于等待点单状态时整行不画。</summary>
    /// <summary>
    /// 推荐酒水这一行：同样只渲染 SetMatchRecommender 的结果。
    /// 「等待点单」时返回空串——等待提示由菜品行统一显示一次，避免上下两行重复同一句话。
    /// </summary>
    private static string FormatBeveragesRaw(SpecialGuestTracking.SeenGuest guest)
    {
        var items = guest.BeverageRecommendations;
        var label = string.IsNullOrEmpty(guest.BeverageLabel) ? "推荐酒水" : guest.BeverageLabel;

        if (!string.IsNullOrEmpty(label) && label.Contains("等待")) return string.Empty;

        if (items.Length == 0)
        {
            var emptyText = guest.HasBeveragePreference ? "无匹配" : "无明显偏好";
            return "<color=#BFAF8E>[推荐酒水] " + emptyText + "</color>";
        }

        // 用户 m09378：手里没有一杯符合她喜好的酒 → 整行红字警告，宁可不上酒也不上错酒。
        var joined = string.Join("、", items);
        if (joined.Contains("无符合喜好的库存") || joined.Contains("无符合点单") || joined.Contains("无符合酒水") || label.Contains("无符合喜好"))
        {
            return "<color=#FF6B6B>" + Escape(joined) + "</color>";
        }

        return "<color=#7EC8E3>[" + Escape(label) + "] " + HighlightPrice(Escape(joined)) + "</color>";
    }

    /// <summary>酒水价格高亮：把 Escape 后的 ¥数字 包成黄色，提醒剩余预算。</summary>
    private static string HighlightPrice(string escapedText)
    {
        if (string.IsNullOrEmpty(escapedText)) return escapedText;

        var sb = new StringBuilder(escapedText.Length + 24);
        for (var i = 0; i < escapedText.Length; i++)
        {
            var c = escapedText[i];
            if (c != '¥')
            {
                sb.Append(c);
                continue;
            }

            var j = i + 1;
            while (j < escapedText.Length && (char.IsDigit(escapedText[j]) || escapedText[j] == '.')) j++;
            if (j == i + 1)
            {
                sb.Append(c);
                continue;
            }

            sb.Append("<color=#FFD54F>¥");
            sb.Append(escapedText, i + 1, j - i - 1);
            sb.Append("</color>");
            i = j - 1;
        }

        return sb.ToString();
    }


    // ── 带缓存的行格式化（m03065：只在新数据到来时重建字符串） ──

    /// <summary>酒水喜好行：没有就不占行（用户 m09378）。</summary>
    private static string FormatBeverageLikes(SpecialGuestTracking.SeenGuest guest)
    {
        var likes = guest.BeverageLikes;
        if (likes == null || likes.Length == 0) return string.Empty;

        // 用户 m10018：酒水喜好全部列出，一条都不省略（最多也就 5~6 个词）。
        var joined = string.Join(" · ", likes);

        return "<color=#FFC078>酒水喜好　" + Escape(joined) + "</color>";
    }

    private static string FormatTags(SpecialGuestTracking.SeenGuest guest)
        => CachedLine(guest.StringId, "tags", guest.Tags, _ => FormatTagsRaw(guest));

    private static string FormatHateTags(SpecialGuestTracking.SeenGuest guest)
        => CachedLine(guest.StringId, "hate", guest.HateTags, _ => FormatHateTagsRaw(guest));

    private static string FormatRecommendations(SpecialGuestTracking.SeenGuest guest)
        => CachedLine(guest.StringId, "food|" + (guest.FoodLabel ?? string.Empty), guest.Recommendations,
            _ => FormatRecommendationsRaw(guest));

    private static string FormatBeverages(SpecialGuestTracking.SeenGuest guest)
        => CachedLine(guest.StringId, "bev|" + (guest.BeverageLabel ?? string.Empty),
            guest.BeverageRecommendations, _ => FormatBeveragesRaw(guest));

    /// <summary>用当前字号的 <see cref="GUIStyle"/> 量这段富文本要占多高（自动换行）。</summary>
    private static float Measure(GUIStyle style, string? text, float minHeight, float innerWidth)
    {
        if (string.IsNullOrEmpty(text)) return minHeight;

        try
        {
            var width = Mathf.Max(60f, innerWidth);
            return Mathf.Max(minHeight, style.CalcHeight(new GUIContent(text), width) + 2f);
        }
        catch
        {
            return minHeight;
        }
    }

    private static Styles? EnsureStyles(int size)
    {
        if (StyleCache.TryGetValue(size, out var cached) && cached != null)
        {
            return cached;
        }

        try
        {
            var font = LoadCjkFont(size);
            var styles = new Styles
            {
                Title = BuildStyle(font, size, new Color(0.95f, 0.84f, 0.58f), bold: true),
                Name = BuildStyle(font, size, new Color(1f, 0.88f, 0.4f), bold: false),
                Line = BuildStyle(font, size, new Color(0.95f, 0.9f, 0.79f), bold: false),
                Story = BuildStyle(font, size + 1, new Color(1f, 0.16f, 0.12f), bold: true),
                Badge = BuildStyle(font, Mathf.Max(9, size - 1), new Color(1f, 0.84f, 0.36f), bold: true),
            };
            styles.Story.wordWrap = false;
            styles.Story.alignment = TextAnchor.MiddleLeft;
            styles.Badge.wordWrap = false;
            styles.Badge.alignment = TextAnchor.MiddleCenter;

            StyleCache[size] = styles;
            return styles;
        }
        catch (Exception ex)
        {
            if (!_styleFailureLogged)
            {
                _styleFailureLogged = true;
                Plugin.Logger.LogWarning($"{HarmonyTag} 创建 GUIStyle 失败，面板不会显示: {ex.Message}");
            }

            return null;
        }
    }

    private static GUIStyle BuildStyle(Font? font, int size, Color color, bool bold)
    {
        var style = new GUIStyle(GUI.skin != null ? GUI.skin.label : new GUIStyle())
        {
            fontSize = size,
            richText = true,
            wordWrap = true,
            alignment = TextAnchor.UpperLeft,
            fontStyle = bold ? FontStyle.Bold : FontStyle.Normal,
            normal = { textColor = color },
        };

        style.padding.left = 0;
        style.padding.right = 0;
        style.padding.top = 0;
        style.padding.bottom = 0;
        style.margin.left = 0;
        style.margin.right = 0;
        style.margin.top = 0;
        style.margin.bottom = 0;

        if (font != null)
        {
            style.font = font;
        }

        return style;
    }

    private static Font? LoadCjkFont(int size)
    {
        if (_font != null) return _font;

        try
        {
            // 默认 GUI 字体（Arial）不带中文字形，会全变成方块，所以显式挂系统的微软雅黑等字体。
            var candidates = new[]
            {
                "Microsoft YaHei UI",
                "Microsoft YaHei",
                "SimHei",
                "SimSun",
                "Segoe UI",
            };

            _font = Font.CreateDynamicFontFromOSFont(candidates, size);
            if (_font != null)
            {
                Diag.DbgSb(() => $"{HarmonyTag} 面板字体已加载: {_font.name}");
            }
            else
            {
                Plugin.Logger.LogWarning($"{HarmonyTag} 没找到可用的中文字体，面板里的中文可能显示为方块");
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"{HarmonyTag} 加载中文字体失败（用默认字体）: {ex.Message}");
        }

        return _font;
    }

    /// <summary>面板矩形：Middle* 竖向居中；Bottom* 底边再往上让出 BottomMargin。</summary>
    private static Rect ResolvePanelRect(float width, float height)
    {
        // 只压宽度；高度由 TryBuildLayout 保证放得下，这里再压会把内容顶出底边
        width = Mathf.Min(width, Screen.width - Margin * 2f);

        var corner = GuestTagConfig.ResolveCorner();
        var bottomInset = Mathf.Clamp(GuestTagConfig.BottomMargin.Value, 0, 600);

        float x;
        float y;

        switch (corner)
        {
            case OverlayCorner.TopLeft:
                x = Margin;
                y = Margin + TopInset;
                break;
            case OverlayCorner.TopRight:
                x = Screen.width - width - Margin;
                y = Margin + TopInset;
                break;
            case OverlayCorner.BottomLeft:
                x = Margin;
                y = Screen.height - bottomInset - Margin - height;
                break;
            case OverlayCorner.BottomRight:
                x = Screen.width - width - Margin;
                y = Screen.height - bottomInset - Margin - height;
                break;
            case OverlayCorner.MiddleRight:
                x = Screen.width - width - Margin;
                y = (Screen.height - height) * 0.5f;
                break;
            default: // MiddleLeft
                x = Margin;
                y = (Screen.height - height) * 0.5f;
                break;
        }

        // 拖拽过的位置优先；没拖过就用 cfg 里上次保存的坐标
        if (_panelPosition.HasValue)
        {
            var dragged = ClampPosition(_panelPosition.Value, new Vector2(width, height));
            return new Rect(dragged.x, dragged.y, width, height);
        }

        if (GuestTagConfig.TryGetSavedPosition(out var savedX, out var savedY))
        {
            var saved = ClampPosition(new Vector2(savedX, savedY), new Vector2(width, height));
            return new Rect(saved.x, saved.y, width, height);
        }

        // 保证不出屏
        x = Mathf.Clamp(x, Margin, Mathf.Max(Margin, Screen.width - width - Margin));
        y = Mathf.Clamp(y, Margin, Mathf.Max(Margin, Screen.height - height - Margin));

        return new Rect(x, y, width, height);
    }

    private static float AvailableHeight()
    {
        var corner = GuestTagConfig.ResolveCorner();

        return corner switch
        {
            OverlayCorner.TopLeft or OverlayCorner.TopRight => Screen.height - Margin * 2f,
            OverlayCorner.BottomLeft or OverlayCorner.BottomRight =>
                Screen.height - Mathf.Clamp(GuestTagConfig.BottomMargin.Value, 0, 600) - Margin,
            _ => Screen.height - Margin * 2f,
        };
    }

    private static string ColorFor(string stringId)
    {
        var hash = 0;
        foreach (var ch in stringId)
        {
            hash = unchecked(hash * 31 + ch);
        }

        var index = (hash & 0x7fffffff) % NameColors.Length; // Math.Abs(int.MinValue) 会抛 OverflowException
        return NameColors[index];
    }

    /// <summary>IMGUI 的富文本会把 &lt; 当标签，名字里出现就转义掉。</summary>
    private static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        return text!.Replace("<", "‹").Replace(">", "›");
    }
}
