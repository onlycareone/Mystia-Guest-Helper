using System;
using System.Collections.Generic;
using System.Text;
using Common;
using GameData.Core.Collections.NightSceneUtility;
using HarmonyLib;
using NightScene.GuestManagementUtility;

namespace MystiaGuestTag;

/// <summary>
/// 游戏 API 兼容性探测（借鉴 MetaMystia.Extensions.SprintControl 的实际做法）。
///
/// 重要事实：SprintControl 没有特征码/AOB、也没有读硬编码偏移。
/// 它直接用 BepInEx 6 IL2CPP 的强类型 interop：
///     [HarmonyPatch(typeof(DayScenePlayerInputGenerator))]
///     __instance.Character.sprintMultiplier = multiplier;
/// 再用 Common.LoadingSceneManager.VersionData 做精确版本门（RELEASE 4.4.0e）。
///
/// 因此这里不做“扫特征码改偏移”——那反而更脆。我们做两层：
///   1. 记录真实游戏版本；
///   2. 启动时按成员名探测 SpecialGuest / GuestGroupController 的关键 API。
/// 只要字段还在，版本更新后依然能读；字段改名时只记录缺失项，
/// 由 SpecialGuestTracking / SpellCardJudge 的 Safe* 包装降级为“数据未就绪”，不闪退。
/// </summary>
internal static class GameCompatibility
{
    private static bool _probed;
    private static readonly List<string> Missing = new();

    internal static string Version { get; private set; } = "unknown";
    internal static bool HasAllMembers => Missing.Count == 0;

    /// <summary>第一次登记稀客时调用；只读一次版本/成员表，之后零开销。</summary>
    internal static void ProbeOnce()
    {
        if (_probed) return;
        _probed = true;

        try
        {
            var v = LoadingSceneManager.VersionData;
            Version = string.IsNullOrWhiteSpace(v) ? "unknown" : v!;
        }
        catch
        {
            Version = "unknown";
        }

        Check(typeof(SpecialGuest), "id", "stringId", "fundRange", "likeFoodTag", "likeBevTag", "HateFoodTagOriginal");
        Check(typeof(GuestGroupController), "ControllType", "MaxFundCarry", "AllOrdersData", "OnGetGuestName", "GetFund");
        Check(typeof(GuestsManager.SpecialOrder), "RequestFoodTag", "RequestBeverageTag");
        Check(typeof(GuestsManager.NormalOrder), "RequestFood");

        if (Missing.Count == 0)
        {
            Plugin.Logger.LogInfo($"[GuestTag] API 探测通过：游戏版本 {Version}，SpecialGuest/订单成员齐全（interop 字段，无硬编码偏移）");
        }
        else
        {
            var sb = new StringBuilder();
            for (var i = 0; i < Missing.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(Missing[i]);
            }

            Plugin.Logger.LogWarning($"[GuestTag] API 探测：游戏版本 {Version}，缺失 {Missing.Count} 项（{sb}）。" +
                                     "将按数据未就绪降级，不闪退；请更新插件适配新版本。");
        }
    }

    private static void Check(Type type, params string[] members)
    {
        foreach (var name in members)
        {
            try
            {
                if (AccessTools.Field(type, name) != null) continue;
                if (AccessTools.Property(type, name) != null) continue;
                Missing.Add(type.Name + "." + name);
            }
            catch
            {
                Missing.Add(type.Name + "." + name + "(probe-error)");
            }
        }
    }
}
