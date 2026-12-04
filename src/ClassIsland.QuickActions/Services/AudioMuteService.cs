// ─── 一键静音 ──────────────────────────────────────────────────────────────
// 走 Windows Core Audio 的 IAudioEndpointVolume，切的是「默认播放设备的主静音」，
// 和音量键静音是同一个状态（任务栏扬声器图标会同步变）。
//
// 每次操作都重新取一次接口、用完立刻 ReleaseComObject：
// 老师可能中途换输出设备（插拔 HDMI / 蓝牙音箱），缓存住的接口会变成死引用。
// 取接口的开销在毫秒级，一秒钟最多几次，可以接受。

using System;
using ClassIsland.QuickActions.Logging;
using ClassIsland.QuickActions.Platform;

namespace ClassIsland.QuickActions.Services;

public sealed class AudioMuteService
{
    private static readonly Guid NoContext = Guid.Empty;

    /// <summary>读当前静音状态。失败返回 null（没有输出设备 / COM 不可用）。</summary>
    public bool? ReadMuted()
    {
        CoreAudio.IAudioEndpointVolume? volume = null;
        try
        {
            volume = CoreAudio.TryGetDefaultEndpointVolume();
            if (volume is null)
            {
                return null;
            }

            var hr = volume.GetMute(out var muted);
            return hr == 0 ? muted : null;
        }
        catch (Exception ex)
        {
            PluginLog.Warn("读取静音状态失败：" + ex.Message);
            return null;
        }
        finally
        {
            CoreAudio.Release(volume);
        }
    }

    /// <summary>设置静音状态。成功返回 true。</summary>
    public bool SetMuted(bool muted)
    {
        CoreAudio.IAudioEndpointVolume? volume = null;
        try
        {
            volume = CoreAudio.TryGetDefaultEndpointVolume();
            if (volume is null)
            {
                PluginLog.Warn("设置静音失败：拿不到默认播放设备");
                return false;
            }

            var ctx = NoContext;
            var hr = volume.SetMute(muted, ref ctx);
            if (hr != 0)
            {
                PluginLog.Warn($"SetMute 返回 HRESULT=0x{hr:X8}");
                return false;
            }

            PluginLog.Info($"静音状态 → {(muted ? "已静音" : "已取消静音")}");
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Error("设置静音异常", ex);
            return false;
        }
        finally
        {
            CoreAudio.Release(volume);
        }
    }

    /// <summary>翻转静音，返回翻转后的状态（失败返回 null）。</summary>
    public bool? Toggle()
    {
        var current = ReadMuted();
        if (current is null)
        {
            return null;
        }

        return SetMuted(!current.Value) ? !current.Value : null;
    }
}
