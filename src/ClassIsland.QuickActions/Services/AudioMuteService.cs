// ─── 一键静音（三级降级）─────────────────────────────────────────────────
// v0.2.0 的「找不到输出设备」：只用 eConsole 角色，一体机上取不到默认设备就直接失败。
//
// 现在的策略是三级：
//   1) Core Audio：按 eMultimedia → eConsole → eCommunications → 全设备枚举 的顺序拿接口；
//   2) 拿到接口就 GetMute/SetMute，并在设置后**回读一次**确认真的生效；
//   3) 拿不到接口时降级为模拟按下键盘静音键（VK_VOLUME_MUTE）—— 走系统全局静音，
//      任务栏图标一样会变。这条路读不到真实状态，所以状态由本地记账（Synthetic）。
//
// 为什么每次点击都重新枚举：插拔 HDMI / 蓝牙音箱之后，旧接口就成了死引用，
// 缓存接口会让第二次点击静默失败。枚举开销在毫秒级，人不感知。

using System;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.Services;

/// <summary>静音状态快照。</summary>
/// <param name="Muted">null = 完全读不到（此时不应展示具体状态）。</param>
/// <param name="Synthetic">true 表示这是「本地记账推测」，不是从 Core Audio 读到的真实状态。</param>
/// <param name="Diagnostics">解析过程中的 HRESULT 链，便于排查。</param>
public readonly record struct MuteStatus(bool? Muted, bool Synthetic, string Diagnostics);

public sealed class AudioMuteService
{
    private static readonly Guid NoContext = Guid.Empty;

    // VK 降级路径读不到真实状态，只能本地记：每按一次翻一次。
    private bool _syntheticMuted;

    /// <summary>读当前静音状态。拿不到接口时返回本地记账值（Synthetic=true）。</summary>
    public MuteStatus Read()
    {
        CoreAudio.IAudioEndpointVolume? volume = null;
        try
        {
            volume = CoreAudio.TryGetEndpointVolume(out var diagnostics);
            if (volume is null)
            {
                return new MuteStatus(_syntheticMuted, Synthetic: true, diagnostics);
            }

            var hr = volume.GetMute(out var muted);
            return hr == 0
                ? new MuteStatus(muted, Synthetic: false, diagnostics)
                : new MuteStatus(_syntheticMuted, Synthetic: true, $"GetMute=0x{hr:X8}; {diagnostics}");
        }
        catch (Exception ex)
        {
            PluginLog.Warn("读取静音状态异常：" + ex.Message);
            return new MuteStatus(_syntheticMuted, Synthetic: true, ex.Message);
        }
        finally
        {
            CoreAudio.Release(volume);
        }
    }

    /// <summary>翻转静音。返回翻转后的状态（失败返回 null）。</summary>
    public bool? Toggle()
    {
        CoreAudio.IAudioEndpointVolume? volume = null;
        try
        {
            volume = CoreAudio.TryGetEndpointVolume(out var diagnostics);

            if (volume is null)
            {
                // 第三级：模拟按下键盘静音键。
                PluginLog.Warn($"取不到 Core Audio 设备，降级为 VK_VOLUME_MUTE。诊断：{diagnostics}");
                if (!SendVolumeMuteKey(out var keyError))
                {
                    PluginLog.Error("静音全部路径均失败：" + keyError);
                    return null;
                }

                _syntheticMuted = !_syntheticMuted;
                PluginLog.Info($"静音状态 → {(_syntheticMuted ? "已静音" : "已取消静音")}（虚拟按键，本地记账）");
                return _syntheticMuted;
            }

            if (volume.GetMute(out var current) != 0)
            {
                current = _syntheticMuted;
            }

            var target = !current;
            var ctx = NoContext;
            var hr = volume.SetMute(target, ref ctx);
            if (hr != 0)
            {
                PluginLog.Warn($"SetMute 失败 HRESULT=0x{hr:X8}，尝试虚拟按键兜底");
                if (SendVolumeMuteKey(out var fallbackError))
                {
                    _syntheticMuted = target;
                    return target;
                }

                PluginLog.Error("SetMute 与虚拟按键均失败：" + fallbackError);
                return null;
            }

            // 回读确认：有些驱动会忽略 SetMute，不看一眼就当成功是自欺欺人。
            var verifyHr = volume.GetMute(out var after);
            var confirmed = verifyHr == 0 ? after : target;

            PluginLog.Info($"静音状态 → {(confirmed ? "已静音" : "已取消静音")}（设备：{diagnostics}）");
            return confirmed;
        }
        catch (Exception ex)
        {
            PluginLog.Error("设置静音异常", ex);
            return null;
        }
        finally
        {
            CoreAudio.Release(volume);
        }
    }

    /// <summary>模拟按下并松开键盘静音键。</summary>
    private static bool SendVolumeMuteKey(out string error)
    {
        try
        {
            SyntheticKeys.SendVolumeMute();
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
