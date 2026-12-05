// ─── 一键静音（v0.3.2 重写）──────────────────────────────────────────────
//
// 【事故复盘 · 音量炸到 100%】
//   症状：系统本来静音 → 插件启动后 UI 显示「未静音」→ 点一下 → 按钮变「取消静音」，
//         同时实际音量被拉到 100%。
//   原因有两层：
//     1) UI 层：`IsMuted` 初始是 null，`UpdateMuteAction` 的默认分支画成了"未静音"的样子，
//        而且启动时从来没有做过一次真实读取 —— 状态是猜的，不是读的。
//     2) 设备层：解除静音时只调了 SetMute(false)，没有任何音量守卫。
//        某些音频驱动/端点会把"解除静音"实现为恢复到硬件默认音量（常常是满值 100%），
//        于是音量直接炸掉。
//
//   修复原则（写死在这里，别再改回去）：
//     · 启动即读真实 GetMute，UI 只信读回来的值，读不到就显示"读不到"，绝不默认 false；
//     · 切静音只调 SetMute(bool)，绝不用 SetMasterVolume* 去"改音量"；
//     · 唯一允许的写音量场景：**解除静音后把音量恢复到静音前的快照值**；
//     · 每次操作都回读 mute + scalar 并写日志，出现异常音量立刻恢复。

using System;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.Services;

/// <summary>静音状态快照。</summary>
/// <param name="Muted">null = 读不到（此时 UI 不应展示具体状态）。</param>
/// <param name="VolumeScalar">主音量 0–1；null = 读不到。</param>
/// <param name="Synthetic">true 表示走的是虚拟按键兜底，状态是本地记账推测。</param>
/// <param name="Diagnostics">设备解析链（HRESULT 串），排查用。</param>
public readonly record struct MuteInfo(bool? Muted, double? VolumeScalar, bool Synthetic, string Diagnostics);

/// <summary>翻转结果。</summary>
public readonly record struct MuteToggleResult(bool? Muted, bool Synthetic, string Note);

public sealed class AudioMuteService
{
    private static readonly Guid NoContext = Guid.Empty;

    /// <summary>静音前的音量快照。解除静音时用它把音量拨回去。</summary>
    private double? _savedScalar;

    private bool _syntheticMuted;

    /// <summary>读当前状态（静音 + 音量）。不做任何写入。</summary>
    public MuteInfo Read()
    {
        CoreAudio.IAudioEndpointVolume? volume = null;
        try
        {
            volume = CoreAudio.TryGetEndpointVolume(out var diagnostics);
            if (volume is null)
            {
                return new MuteInfo(_syntheticMuted, null, Synthetic: true, diagnostics);
            }

            var muteHr = volume.GetMute(out var muted);
            var scalar = ReadScalar(volume);

            if (muteHr != 0)
            {
                return new MuteInfo(null, scalar, Synthetic: false, $"GetMute=0x{muteHr:X8}; {diagnostics}");
            }

            // 启动时系统就已经是静音的情况：这里也要记一份音量基准，
            // 否则解除静音时没有可比对的值，只能任由驱动把音量拨到硬件默认。
            if (muted && _savedScalar is null && scalar is { } s0)
            {
                _savedScalar = s0;
            }

            return new MuteInfo(muted, scalar, Synthetic: false, diagnostics);
        }
        catch (Exception ex)
        {
            PluginLog.Warn("读取静音状态异常：" + ex.Message);
            return new MuteInfo(null, null, Synthetic: true, ex.Message);
        }
        finally
        {
            CoreAudio.Release(volume);
        }
    }

    /// <summary>翻转静音。返回翻转后的真实状态。</summary>
    public MuteToggleResult Toggle()
    {
        CoreAudio.IAudioEndpointVolume? volume = null;
        try
        {
            volume = CoreAudio.TryGetEndpointVolume(out var diagnostics);

            if (volume is null)
            {
                return ToggleByVirtualKey(diagnostics);
            }

            var muteHr = volume.GetMute(out var muted);
            if (muteHr != 0)
            {
                // 读不到就不动 —— 盲目翻转正是上次炸音量的根源。
                PluginLog.Error($"GetMute 失败（0x{muteHr:X8}），本次不做任何修改");
                return new MuteToggleResult(null, false, "读不到当前静音状态，未执行");
            }

            var beforeScalar = ReadScalar(volume);
            var target = !muted;
            var ctx = NoContext;
            var setHr = volume.SetMute(target, ref ctx);
            if (setHr != 0)
            {
                PluginLog.Error($"SetMute({target}) 失败（0x{setHr:X8}）");
                return new MuteToggleResult(muted, false, $"设置静音失败（0x{setHr:X8}）");
            }

            var verifyHr = volume.GetMute(out var after);
            var effective = verifyHr == 0 ? after : target;

            string note;
            if (target)
            {
                // 进入静音：记下静音前的音量，供解除时恢复。
                _savedScalar = beforeScalar;
                note = $"已静音（记录音量 {(beforeScalar is { } v ? $"{v:P0}" : "未知")}）";
            }
            else
            {
                note = RestoreVolumeAfterUnmute(volume, ReadScalar(volume));
            }

            PluginLog.Info($"静音状态 → {(effective ? "已静音" : "未静音")}；{note}；设备={diagnostics}");
            return new MuteToggleResult(effective, false, note);
        }
        catch (Exception ex)
        {
            PluginLog.Error("设置静音异常", ex);
            return new MuteToggleResult(null, false, "异常：" + ex.Message);
        }
        finally
        {
            CoreAudio.Release(volume);
        }
    }

    /// <summary>
    /// 解除静音后把音量拨回静音前的值。
    /// 只在「系统确实改动了音量」时才写，避免无谓地碰音量 API。
    /// </summary>
    private string RestoreVolumeAfterUnmute(CoreAudio.IAudioEndpointVolume volume, double? scalarAfterUnmute)
    {
        if (_savedScalar is not { } saved)
        {
            return "已取消静音（无静音前音量快照）";
        }

        var current = scalarAfterUnmute ?? ReadScalar(volume);
        if (current is null)
        {
            return "已取消静音（当前音量读不到，未做恢复）";
        }

        if (Math.Abs(current.Value - saved) < 0.01)
        {
            return $"已取消静音（音量未变，{current.Value:P0}）";
        }

        var ctx = NoContext;
        var hr = volume.SetMasterVolumeLevelScalar((float)Math.Clamp(saved, 0, 1), ref ctx);
        if (hr != 0)
        {
            PluginLog.Error($"恢复音量失败（0x{hr:X8}）：系统把音量改成了 {current.Value:P0}");
            return $"已取消静音，但系统把音量改成了 {current.Value:P0}，恢复失败";
        }

        PluginLog.Warn($"解除静音时系统把音量改成 {current.Value:P0}，已恢复为 {saved:P0}");
        return $"已取消静音（系统曾把音量改成 {current.Value:P0}，已恢复为 {saved:P0}）";
    }

    /// <summary>设备完全不可用时的最后手段：模拟系统静音键。</summary>
    private MuteToggleResult ToggleByVirtualKey(string diagnostics)
    {
        try
        {
            PluginLog.Warn($"取不到 Core Audio 设备，降级为 VK_VOLUME_MUTE。诊断：{diagnostics}");
            SyntheticKeys.SendVolumeMute();
            _syntheticMuted = !_syntheticMuted;
            var note = _syntheticMuted
                ? "已静音（虚拟静音键，本地记账）"
                : "已取消静音（虚拟静音键，本地记账）";
            PluginLog.Info(note);
            return new MuteToggleResult(_syntheticMuted, true, note);
        }
        catch (Exception ex)
        {
            PluginLog.Error("虚拟静音键失败", ex);
            return new MuteToggleResult(null, true, "设备与虚拟按键均失败");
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
