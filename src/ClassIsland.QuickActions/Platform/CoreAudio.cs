// ─── Windows Core Audio（静音控制）─────────────────────────────────────────
// 只用 Core Audio 的三个 COM 接口，不引 NAudio 之类的第三方库（红线：不引入臃肿依赖）。
//
// 注意 TFM：本项目是 net8.0（无 -windows 后缀）。.NET 8 起，非 -windows 目标默认可能
// 关闭「内置 COM 互操作」，表现为 Activator/CreateInstance 直接失败、RCW 建不出来。
// 所以 csproj 里必须显式 <BuiltInComInteropSupport>true</BuiltInComInteropSupport>，
// 并且首次调用前再设一次 AppContext 开关兜底（这条经验来自 ClassSlideSync 的 1.2.9.2 修复）。
//
// 接口方法顺序严格按 mmdeviceapi.h / endpointvolume.h 的 vtable 顺序声明，
// 顺序错一位就会调到别的槽，轻则 E_NOINTERFACE，重则访问冲突。

using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace ClassIsland.QuickActions.Platform;

internal static class CoreAudio
{
    private static bool _comSwitchApplied;

    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private const int EDataFlowRender = 0;      // eRender
    private const int ERoleConsole = 0;         // eConsole
    private const int ClsctxAll = 23;           // CLSCTX_ALL

    /// <summary>拿默认播放设备的音量接口。失败返回 null（绝不抛）。</summary>
    public static IAudioEndpointVolume? TryGetDefaultEndpointVolume()
    {
        try
        {
            EnsureComSupported();

            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

            // 必须先按 eRender/eConsole 取默认设备；没有输出设备（拔了耳机又没扬声器）会返回错误码。
            var hr = enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleConsole, out var device);
            if (hr != 0 || device is null)
            {
                return null;
            }

            var iid = IidAudioEndpointVolume;
            hr = device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var obj);
            if (hr != 0 || obj is not IAudioEndpointVolume volume)
            {
                return null;
            }

            return volume;
        }
        catch
        {
            return null;
        }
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
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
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
#pragma warning disable CA1416 // 插件只在 Windows 上运行（宿主是 Windows 构建）；TFM 保持 net8.0 是为了与宿主一致。

        if (com is null)
        {
            return;
        }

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
