// ─── 一键静音（v1.1.1 重写：纯虚拟按键，彻底放弃 CoreAudio 写）────────────────
//
// 【事故复盘 · 静音暴雷 / 音量炸到 100%】
//   旧方案用 CoreAudio 的 SetMute/SetMasterVolumeLevelScalar 直接改设备。问题在于：
//   某些音频驱动/端点会把「解除静音」实现成恢复到硬件默认音量（常是 100%），
//   即便做了「快照-比对-恢复」，不同驱动行为不一，实机仍会炸音量。
//
//   v1.1.1 彻底换路：**不再碰 CoreAudio 的任何 Set/写接口**。
//   一键静音 = 模拟用户按下键盘的静音键（VK_VOLUME_MUTE 0xAD），静音切换
//   完全交给系统自己的音频策略处理——和我们手按键盘静音键完全等价，不存在
//   「音量被驱动拨到 100%」的可能。
//
//   读写分工：
//     · 读：仍用 CoreAudio 的 GetMute（只读，拿真实状态刷新 UI）；
//     · 写：只用 keybd_event 发 VK_VOLUME_MUTE，绝不 SetMute。
//   不再有任何缓存/本地记账——状态只信「读回来的真实值」。

using System;
using System.Threading;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.Services;

/// <summary>静音状态快照。</summary>
/// <param name="Muted">null = 读不到（此时 UI 不应展示具体状态）。</param>
/// <param name="VolumeScalar">主音量 0–1；null = 读不到。</param>
/// <param name="Synthetic">保留字段（兼容旧 UI），恒为 false——现在状态都是真实读回。</param>
/// <param name="Diagnostics">设备解析链（HRESULT 串），排查用。</param>
public readonly record struct MuteInfo(bool? Muted, double? VolumeScalar, bool Synthetic, string Diagnostics);

/// <summary>翻转结果。</summary>
public readonly record struct MuteToggleResult(bool? Muted, bool Synthetic, string Note);

public sealed class AudioMuteService
{
    /// <summary>读当前状态（静音 + 音量）。只读，绝不写入。</summary>
    public MuteInfo Read()
    {
        CoreAudio.IAudioEndpointVolume? volume = null;
        try
        {
            volume = CoreAudio.TryGetEndpointVolume(out var diagnostics);
            if (volume is null)
            {
                return new MuteInfo(null, null, Synthetic: false, diagnostics);
            }

            var muteHr = volume.GetMute(out var muted);
            var scalar = ReadScalar(volume);

            if (muteHr != 0)
            {
                return new MuteInfo(null, scalar, Synthetic: false, $"GetMute=0x{muteHr:X8}; {diagnostics}");
            }

            return new MuteInfo(muted, scalar, Synthetic: false, diagnostics);
        }
        catch (Exception ex)
        {
            PluginLog.Warn("读取静音状态异常：" + ex.Message);
            return new MuteInfo(null, null, Synthetic: false, ex.Message);
        }
        finally
        {
            CoreAudio.Release(volume);
        }
    }

    /// <summary>翻转静音：只发系统静音键，回读确认。绝不碰 SetMute。</summary>
    public MuteToggleResult Toggle()
    {
        try
        {
            var before = Read().Muted;

            // 关键：模拟用户按下键盘静音键。切换交给系统，等价于手按 VK_VOLUME_MUTE。
            SyntheticKeys.SendVolumeMute();

            // 虚拟按键是异步生效的，稍等片刻再回读，避免读到旧状态。
            Thread.Sleep(80);

            var after = Read().Muted;
            var note = after == true
                ? "已静音（系统静音键）"
                : after == false
                    ? "已取消静音（系统静音键）"
                    : "已发送系统静音键（当前状态读不到）";

            PluginLog.Info($"静音键已发送：{(before?.ToString() ?? "未知")} → {(after?.ToString() ?? "未知")}；{note}");
            return new MuteToggleResult(after, Synthetic: false, note);
        }
        catch (Exception ex)
        {
            PluginLog.Error("发送静音键异常", ex);
            return new MuteToggleResult(null, Synthetic: false, "异常：" + ex.Message);
        }
    }

    private static double? ReadScalar(CoreAudio.IAudioEndpointVolume volume)
    {
        try
        {
            return volume.GetMasterVolumeLevelScalar(out var scalar) == 0 ? scalar : null;
        }
        catch
        {
            return null;
        }
    }
}
