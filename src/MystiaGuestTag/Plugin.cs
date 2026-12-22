using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace MystiaGuestTag;

/// <summary>
/// 《东方夜雀食堂》稀客喜好标签提示插件（BepInEx 6 IL2CPP）。
///
/// 取数链路（全部经 interop 元数据核实，见 tools/dump_type.ps1）：
///   NightScene.GuestManagementUtility.GuestsManager.SpawnSpecialGuestGroup(...)
///     → 返回 SpecialGuestsController
///     → SpecialGuestsController.SpecialGuest（GameData.Core.Collections.NightSceneUtility.SpecialGuest）
///     → SpecialGuest.stringId / SpecialGuest.Id
/// 绘制链路：
///   Harmony postfix 挂到 NightScene.SceneManager.OnGUI()（营业场景常驻的私有 OnGUI），
///   在 postfix 里用 IMGUI 画右上角面板——不注入自定义 MonoBehaviour，
///   规避 Il2CppInterop 注入类 Update/OnGUI 不触发的已知问题。
/// </summary>
[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public class Plugin : BasePlugin
{
    public const string PluginGuid = "cc.mystia.guesttag";
    public const string PluginName = "Mystia Guest Tag";
    public const string PluginVersion = "4.0.0";

    internal static ManualLogSource Logger = null!;

    public override void Load()
    {
        Logger = base.Log;
        Logger.LogInfo($"{PluginName} v{PluginVersion} 载入中……");

        SceneGate.Install();                                               // 场景名只缓存一次，之后白天判断零 native 调用
        GuestTagConfig.Bind(Config);
        GuestTagConfig.LogStartupConfig();                                 // m10985：启动打一次全量配置诊断

        // 本地 JSON：复刻菜谱 / 酒水 / 稀客 / 食材（仅用于显示与导出，不参与推荐评分）。
        JsonDataStore.Load();

        var harmony = new Harmony(PluginGuid);

        // Hook 点 1：稀客生成（营业场景顾客生成逻辑）——本插件的主取数点
        Diag.Verbose = GuestTagConfig.VerboseLog.Value;                     // 把日志开关交给诊断模块（默认 false）
        SpecialGuestTracking.Install(harmony);
        ServeDataLogger.Install(harmony);                                   // 实时记录实际上菜快照与游戏真实结算结果

        // Hook 点 2：营业场景的常驻 OnGUI —— 面板绘制点
        GuestTagOverlay.Install(harmony);
        InputBlocker.Install(harmony);                                      // m10749：鼠标压在面板上时吃掉游戏键盘输入（滚轮由 e.Use 负责）

        // 附带：把游戏里的全量稀客权重数据导出成 JSON（数据加载完就写，只写一次）
        SpecialGuestExport.Install(harmony);
        SpecialGuestExport.TryExportOnce();

        Logger.LogInfo($"{PluginName} 已就绪：推荐按游戏反汇编口径实时计算（{JsonDataStore.Status}）；专属任务优先展示并继续列出 4 分完美套餐，普通推荐按已解锁菜谱、背包主料/加料、厨具、酒水库存、预算与点单条件枚举；凑不出 4 分时标注实际最高分；鼠标在面板上滚轮翻页，按住标题栏可拖动，F10 隐藏/显示，F8 打开设置。");
    }
}
