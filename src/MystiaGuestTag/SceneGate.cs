using System;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MystiaGuestTag;

/// <summary>
/// 场景级硬闸门（m08103）：只缓存一次场景名，之后每帧只读静态 bool。
/// 为什么不再每帧问 Unity：SceneManager.GetActiveScene().name 本身是 native 调用，
/// 返回的 string 还可能产生托管分配；白天跑图时每帧问一次纯属浪费。
/// 现在只在 sceneLoaded 事件里更新，白天/夜晚的判断是纯字段读取，零 native、零分配。
/// 若 IL2CPP 事件订阅失败，则退回 1 秒一次的低频轮询，绝不退回每帧查询。
/// </summary>
internal static class SceneGate
{
    private static bool _installed;                       // 事件是否已挂上
    private static bool _usePolling;                      // 事件订阅失败后的低频兜底
    private static float _lastPollAt = -999f;
    private static string _sceneName = string.Empty;      // 最近一次加载的场景名
    private static bool _isDay;                           // 最近一次加载的场景是否白天
    private static string _lastLogged = string.Empty;     // 上次打印过的场景名（避免刷屏）
    private static int _sceneVersion;                     // 每次场景加载递增：供面板识别“新的一晚”

    /// <summary>
    /// 启动时调用一次：订阅 sceneLoaded，并用当前场景初始化缓存。
    /// 之后所有 IsDayScene() 都只读 _isDay，不再碰 Unity API。
    /// </summary>
    internal static void Install()
    {
        if (_installed) return;
        _installed = true;

        try
        {
            // IL2CPP 的 UnityAction 不是普通 C# delegate，必须走 DelegateSupport 转换。
            var handler = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<
                UnityEngine.Events.UnityAction<Scene, LoadSceneMode>>(
                new Action<Scene, LoadSceneMode>(OnSceneLoaded));

            // 用事件 add 访问器注册：Unity 自己会保留已有处理器并完成多播。
            // 不要读 sceneLoaded 再 Delegate.Combine 后强转——返回的是 Il2CppSystem.Delegate，
            // 强转 UnityAction 会在 IL2CPP 下抛 InvalidCastException（m08612 的掉帧根因）。
            SceneManager.sceneLoaded += handler;
            Plugin.Logger.LogInfo("[GuestTag] sceneLoaded 事件已订阅：场景切换零轮询");
        }
        catch (Exception ex)
        {
            // 关键：订阅失败不能把白天判断永久留在 false，否则白天所有闸门全部失效。
            _usePolling = true;
            Plugin.Logger.LogWarning($"[GuestTag] sceneLoaded 订阅失败，启用 1 秒低频场景轮询：{ex.Message}");
        }

        try
        {
            Apply(SceneManager.GetActiveScene().name);      // 插件加载时已经在某个场景里：先记下
        }
        catch (Exception ex)
        {
            _usePolling = true;
            Plugin.Logger.LogWarning($"[GuestTag] 初始场景读取失败，启用 1 秒低频场景轮询：{ex.Message}");
        }
    }

    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        Apply(scene.name);
    }

    private static void Apply(string? name)
    {
        _sceneName = name ?? string.Empty;
        _isDay = _sceneName.IndexOf("day", StringComparison.OrdinalIgnoreCase) >= 0;
        _sceneVersion++;

        if (!string.Equals(_sceneName, _lastLogged, StringComparison.Ordinal))
        {
            _lastLogged = _sceneName;
            Plugin.Logger.LogInfo($"[GuestTag] 当前场景：{(_sceneName.Length == 0 ? "(未知)" : _sceneName)}，白天={_isDay}");
        }
    }

    /// <summary>缓存的场景名；绝不再每帧问 Unity。</summary>
    internal static string SceneName() => _sceneName;

    /// <summary>场景版本：每次 sceneLoaded Apply 递增；用来识别“回到 Work 就是新的一晚”。</summary>
    internal static int SceneVersion => _sceneVersion;

    /// <summary>是否白天场景：只读缓存字段；只有订阅失败时才每秒补一次。</summary>
    internal static bool IsDayScene()
    {
        if (_usePolling)
        {
            var now = Time.unscaledTime;
            if (now - _lastPollAt >= 1f)
            {
                _lastPollAt = now;
                try
                {
                    Apply(SceneManager.GetActiveScene().name);
                }
                catch
                {
                    // 读不到就保持上次缓存；下次再试。
                }
            }
        }

        return _isDay;
    }
}
