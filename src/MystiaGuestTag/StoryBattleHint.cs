// StoryBattleHint.cs —— 剧情对决/ Boss 战的 UI 提示层
//
// 说明：
//   底层 EventManager.GetFinalEval / OnEvaluate 里没有场景或 Boss 名称硬编码，
//   评分仍然完全交给 SpellCardJudge。这里只做两件事：
//     1) 给 GUI 一个“剧情对决场景”提示开关；
//     2) 给推荐器一个“剧情专属菜优先显示”的菜名。
//
//   不修改分数、不伪造 4 分、不绕过库存/气泡过滤。

using System;
using System.Collections.Generic;
using NightScene.EventUtility;

namespace MystiaGuestTag
{
    internal static class StoryBattleHint
    {
        internal const string BannerText = "[剧情对决场景：请优先按剧情点单上菜]";

        // 稀客数据：24 = 藤原妹红，25 = 蓬莱山辉夜。
        internal const int MokouId = 24;
        internal const int KaguyaId = 25;
        internal const string MokouDish = "不死鸟";
        internal const string KaguyaDish = "竹取姬";

        // 只读探测，不做任何写入。Boss Buff 是事件层真实存在的状态。
        private static readonly EventManager.BuffType[] BossBuffs =
        {
            EventManager.BuffType.Boss_Yuyuko,
            EventManager.BuffType.Boss_Totetsu,
            EventManager.BuffType.BOSS_KOISHI_PHASE_1,
            EventManager.BuffType.BOSS_KOISHI_PHASE_2,
            EventManager.BuffType.BOSS_KOISHI_PHASE_3,
            EventManager.BuffType.ShinmyoumaruBossBattle_MagicWallet,
            EventManager.BuffType.DLC5_BOSSBattle_Tan,
            EventManager.BuffType.DLC5_BOSSBattle_Tan_2,
            EventManager.BuffType.DLC5_BOSSBattle_Chen,
            EventManager.BuffType.DLC5_BOSSBattle_Chi,
            EventManager.BuffType.DLC5_BOSSBattle_Chi_2,
        };

        private const float ProbeInterval = 0.5f;
        private static float _nextProbe;
        private static bool _active;
        private static string _source = string.Empty;

        /// <summary>
        /// 当前是否有剧情对决/Boss 战迹象。
        /// 只读场景名、Boss Buff、场上稀客 ID；任何一项抛异常都按“无提示”处理。
        /// </summary>
        internal static bool IsActive(IReadOnlyList<SpecialGuestTracking.SeenGuest>? guests)
        {
            var now = UnityEngine.Time.unscaledTime;
            if (now < _nextProbe) return _active;
            _nextProbe = now + ProbeInterval;

            _active = false;
            _source = string.Empty;

            try
            {
                var scene = SceneGate.SceneName() ?? string.Empty;
                if (scene.IndexOf("bamboo", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _active = true;
                    _source = "scene:" + scene;
                }
            }
            catch
            {
                // 场景未就绪：继续看 Buff / 稀客。
            }

            if (!_active)
            {
                try
                {
                    var events = EventManager.Instance;
                    if (events != null)
                    {
                        for (var i = 0; i < BossBuffs.Length; i++)
                        {
                            if (!events.CheckTimedBuffExists(BossBuffs[i])) continue;
                            _active = true;
                            _source = "buff:" + BossBuffs[i];
                            break;
                        }
                    }
                }
                catch
                {
                    // EventManager 未初始化：不提示。
                }
            }

            if (!_active && guests != null)
            {
                for (var i = 0; i < guests.Count; i++)
                {
                    var id = guests[i].Id;
                    if (id != MokouId && id != KaguyaId) continue;
                    _active = true;
                    _source = "guest:" + id;
                    break;
                }
            }

            return _active;
        }

        internal static bool IsActive() => IsActive(null);

        /// <summary>
        /// 坐下快照专用：只探测“特殊活动/节日/Boss 战”，不访问场上客人列表。
        /// 场景名、Boss Buff、妹红/辉夜本身都算；常规营业返回 false，
        /// 这样 SpellCardJudge 在常规营业不会遍历 EventManager.EvalModifier。
        /// </summary>
        internal static bool IsSpecialActivity(int guestId)
        {
            if (guestId == MokouId || guestId == KaguyaId) return true;

            try
            {
                var scene = SceneGate.SceneName() ?? string.Empty;
                if (Contains(scene, "bamboo") ||
                    Contains(scene, "festival") ||
                    Contains(scene, "boss"))
                {
                    return true;
                }
            }
            catch
            {
                // 场景未就绪：继续看 Buff。
            }

            try
            {
                var events = EventManager.Instance;
                if (events == null) return false;

                for (var i = 0; i < BossBuffs.Length; i++)
                {
                    if (events.CheckTimedBuffExists(BossBuffs[i])) return true;
                }
            }
            catch
            {
                // EventManager 未初始化：按常规营业处理。
            }

            return false;
        }

        private static bool Contains(string text, string part)
            => text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>辉夜/妹红的剧情专属菜；只影响显示顺序，不改评分。</summary>
        internal static bool TryGetPriorityDish(int guestId, out string dish)
        {
            if (guestId == MokouId)
            {
                dish = MokouDish;
                return true;
            }

            if (guestId == KaguyaId)
            {
                dish = KaguyaDish;
                return true;
            }

            dish = string.Empty;
            return false;
        }

        internal static string Source => _source;
    }
}
