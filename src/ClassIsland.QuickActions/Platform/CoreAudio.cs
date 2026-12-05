// ─── Windows Core Audio（静音控制）─────────────────────────────────────────
// 只用 Core Audio 的 COM 接口，不引 NAudio 之类的第三方库（红线：不引入臃肿依赖）。
//
// 【v0.2.1 修复】v0.2.0 只用 eConsole 角色取默认设备，在一体机（HDMI + 板载声卡）上
// GetDefaultAudioEndpoint 直接返回 E_NOTFOUND，表现为「找不到输出设备」。现在的解析顺序：
//
//   1) eMultimedia（多媒体角色，播放音视频的默认设备，一体机上最靠谱）
//   2) eConsole（控制台角色，有些机器只有它会话是激活的）
//   3) eCommunications（通信角色）
//   4) 以上都失败 → 枚举所有「激活」的渲染设备，逐个 Activate，取第一个能用的
//   5) 仍然失败 → 由上层降级到 VK_VOLUME_MUTE 虚拟按键
//
// 每次调用都重新枚举（不缓存接口）：老师插拔 HDMI / 蓝牙音箱后，旧接口会变成死引用。
//
// 注意 TFM：本项目是 net8.0（无 -windows 后缀）。.NET 8 起，非 -windows 目标默认可能
// 关闭「内置 COM 互操作」，表现为 RCW 建不出来。csproj 里已显式
// <BuiltInComInteropSupport>true</BuiltInComInteropSupport>，首次调用前再设一次开关兜底。

using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ClassIsland.QuickActions.Platform;

internal static class CoreAudio
{
    private static bool _comSwitchApplied;

    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private const int EDataFlowRender = 0;          // eRender
    private const int ERoleConsole = 0;             // eConsole
    private const int ERoleMultimedia = 1;          // eMultimedia
    private const int ERoleCommunications = 2;      // eCommunications
    private const int DeviceStateActive = 0x1;      // DEVICE_STATE_ACTIVE
    private const int ClsctxAll = 23;               // CLSCTX_ALL

    private static readonly (int Role, string Name)[] RoleOrder =
    {
        (ERoleMultimedia, "eMultimedia"),
        (ERoleConsole, "eConsole"),
        (ERoleCommunications, "eCommunications"),
    };

    /// <summary>
    /// 取默认播放设备的音量接口。失败返回 null，并在 diagnostics 里留下每一步的 HRESULT，
    /// 方便下次再出问题时直接看出是哪一步断的。
    /// </summary>
    public static IAudioEndpointVolume? TryGetEndpointVolume(out string diagnostics)
    {
        var sb = new StringBuilder();

        try
        {
            EnsureComSupported();

            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

            // 1–3) 按角色依次尝试
            foreach (var (role, name) in RoleOrder)
            {
                var hr = enumerator.GetDefaultAudioEndpoint(EDataFlowRender, role, out var device);
                if (hr != 0 || device is null)
                {
                    sb.Append($"{name}:GetDefault=0x{hr:X8}; ");
                    continue;
                }

                var volume = ActivateVolume(device, out var activateHr);
                if (volume is not null)
                {
                    diagnostics = sb.Append($"{name}:OK").ToString();
                    return volume;
                }

                sb.Append($"{name}:Activate=0x{activateHr:X8}; ");
            }

            // 4) 兜底：枚举所有激活的渲染设备
            var enumHr = enumerator.EnumAudioEndpoints(EDataFlowRender, DeviceStateActive, out var collection);
            if (enumHr != 0 || collection is null)
            {
                diagnostics = sb.Append($"EnumAudioEndpoints=0x{enumHr:X8}").ToString();
                return null;
            }

            var countHr = collection.GetCount(out var count);
            if (countHr != 0 || count <= 0)
            {
                diagnostics = sb.Append($"GetCount=0x{countHr:X8} count={count}").ToString();
                return null;
            }

            sb.Append($"枚举到{count}个激活渲染设备; ");

            for (var index = 0; index < count; index++)
            {
                var itemHr = collection.Item(index, out var device);
                if (itemHr != 0 || device is null)
                {
                    continue;
                }

                var volume = ActivateVolume(device, out var activateHr);
                if (volume is not null)
                {
                    diagnostics = sb.Append($"枚举#{index}:OK").ToString();
                    return volume;
                }

                sb.Append($"枚举#{index}:Activate=0x{activateHr:X8}; ");
            }

            diagnostics = sb.Append("全部候选失败").ToString();
            return null;
        }
        catch (Exception ex)
        {
            diagnostics = sb.Append("异常:").Append(ex.GetType().Name).Append(':').Append(ex.Message).ToString();
            return null;
        }
    }

    private static IAudioEndpointVolume? ActivateVolume(IMMDevice device, out int hr)
    {
        var iid = IidAudioEndpointVolume;
        hr = device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var obj);
        return hr == 0 && obj is IAudioEndpointVolume volume ? volume : null;
    }

    private static void EnsureComSupported()
    {
        if (_comSwitchApplied)
        {
            return;
        }

        _comSwitchApplied = true;
        try
        {
            AppContext.SetSwitch("System.Runtime.InteropServices.BuiltInComInteropSupport", true);
        }
        catch
        {
            // 老运行时没有这个开关也无所谓。
        }
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice? device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? iface);

        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    /// <summary>IAudioEndpointVolume 的最小可用子集（只用到 GetMute/SetMute）。</summary>
    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out int count);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);
        [PreserveSig] int VolumeStepUp(ref Guid ctx);
        [PreserveSig] int VolumeStepDown(ref Guid ctx);
        [PreserveSig] int QueryHardwareSupport(out uint mask);
        [PreserveSig] int GetVolumeRange(out float min, out float max, out float increment);
    }

    /// <summary>
    /// 释放 COM 对象。用 ReleaseComObject（减一次引用）而非 FinalReleaseComObject，
    /// 避免打死别的组件还持有的同一实例。
    /// </summary>
    public static void Release(object? com)
    {
        if (com is null)
        {
            return;
        }

#pragma warning disable CA1416 // 插件只在 Windows 上运行（宿主是 Windows 构建）；TFM 保持 net8.0 是为了与宿主一致。
        try
        {
            if (Marshal.IsComObject(com))
            {
                Marshal.ReleaseComObject(com);
            }
        }
        catch
        {
            // 释放失败不影响后续操作，交给 GC。
        }
#pragma warning restore CA1416
    }
}
