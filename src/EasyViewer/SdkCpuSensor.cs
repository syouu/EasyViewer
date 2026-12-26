using System;
using System.IO;
using System.Runtime.InteropServices;

namespace EasyViewer.Sensors;

/// <summary>
/// CPU 温度：在进程内直接调用 AMD Ryzen Master SDK（Platform.dll / Device.dll），
/// 走 IPlatform -> IDeviceManager -> ICPUEx::GetCPUParameters，读 CPUParameters.dTemperature。
///
/// 之所以替换掉“每 2.5s 起一个 CLI 进程”的方式：
/// 1) 每次 CLI 都会 Init/UnInit 整个平台，长期高频调用容易把驱动带进坏状态；
/// 2) 只有让平台对象跨睡眠存活，才能在唤醒时调用 SDK 的
///    ICPUEx::EnablePowerMonitorFromResume()（头文件注明“仅 S3/S4 唤醒时调用”），
///    而 CLI 是一次性进程，做不到这一点。
///
/// 注意：不要用 GetCPUParametersData —— CPUParameters 里有 std::vector，用裸缓冲区调用会在 native 层
/// 崩溃（实测 2026-12-26：0xC0000005，栈在 SdkCpuSensor.TryRead）。改用
/// GetCPUParameters（无 vector 成员）同样能拿到 dTemperature。
///
/// vtable 索引与结构体偏移由 SDK 头文件推导：
///   IPlatform:       Init=0, UnInit=1, GetIDeviceManager=2
///   IDeviceManager:  Init=0, UnInit=1, GetDevice(type,index)=2, GetDevice(index)=3,
///                    GetDeviceCount(type)=4, GetDeviceCount(name)=5, GetTotalDeviceCount=6
///   IDevice 基类 10 个槽（Init,UnInit,GetName,GetDescription,GetVendor,GetRole,
///                    GetClassName,GetType,GetIndex,虚析构），ICPUEx 又覆盖了其中 7 个，
///                    之后的新虚函数从槽 10 开始：
///                    GetCPUParameters=17, EnablePowerMonitorFromResume=70, GetCPUParametersData=76
///   CPUParameters（x64 MSVC）：OCMode 4B + 对齐 4B + EffectiveFreqData 32B
///                    -> 7 个 double（dPeakCoreVoltage/_1, dSocVoltage, dTemperature, ...）
///                    -> dTemperature 位于 64；后面还有 22 个 float，结构体共 184B，取 256B 缓冲
/// </summary>
public sealed class SdkCpuSensor : ISensorSource
{
    public string Name => "Ryzen Master SDK（进程内）";

    private const string PlatformDllPath = @"C:\Program Files\AMD\RyzenMasterSDK\bin\Platform.dll";

    private const int PlatInit = 0;
    private const int PlatUnInit = 1;
    private const int PlatGetDeviceManager = 2;

    private const int DevMgrGetDeviceByType = 2;

    private const int CpuGetCpuParameters = 17;

    private const int ParamsSize = 256;
    private const int ParamsPeakCoreVoltageOffset = 40;
    private const int ParamsSocVoltageOffset = 56;
    private const int ParamsTemperatureOffset = 64;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetPlatformFn();

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool InitFn(IntPtr pThis, IntPtr boardVendor, [MarshalAs(UnmanagedType.I1)] bool useCpuOnly);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool UnInitFn(IntPtr pThis);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate IntPtr GetDeviceManagerFn(IntPtr pThis);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate IntPtr GetDeviceFn(IntPtr pThis, int deviceType, uint index);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate int GetParamsFn(IntPtr pThis, IntPtr pmTable);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    private const uint LoadWithAlteredSearchPath = 0x00000008;

    private readonly object _gate = new();

    private IntPtr _module;
    private IntPtr _platform;
    private IntPtr _deviceManager;
    private IntPtr _cpu;
    private IntPtr _paramsBuffer;
    private CpuCliSensor? _cliFallback;
    private bool _fallbackLogged;

    public bool IsAvailable { get; private set; }
    public string? LastError { get; private set; }

    public SdkCpuSensor()
    {
        try
        {
            Initialize();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Write("[CPU] SDK 进程内初始化异常: " + ex);
        }
    }

    private void Initialize()
    {
        if (!File.Exists(PlatformDllPath))
        {
            LastError = "找不到 Platform.dll";
            return;
        }

        _module = LoadLibraryEx(PlatformDllPath, IntPtr.Zero, LoadWithAlteredSearchPath);
        if (_module == IntPtr.Zero)
        {
            LastError = $"加载 Platform.dll 失败（{Marshal.GetLastWin32Error()}）";
            return;
        }

        var getPlatformPtr = GetProcAddress(_module, "GetPlatform");
        if (getPlatformPtr == IntPtr.Zero)
        {
            LastError = "Platform.dll 缺少 GetPlatform 导出";
            return;
        }

        var getPlatform = Marshal.GetDelegateForFunctionPointer<GetPlatformFn>(getPlatformPtr);
        _platform = getPlatform();
        if (_platform == IntPtr.Zero)
        {
            LastError = "GetPlatform() 返回空";
            return;
        }

        var init = Call<InitFn>(_platform, PlatInit);
        if (!init(_platform, IntPtr.Zero, false))
        {
            LastError = "Platform init failed";
            return;
        }

        var getDeviceManager = Call<GetDeviceManagerFn>(_platform, PlatGetDeviceManager);
        _deviceManager = getDeviceManager(_platform);
        if (_deviceManager == IntPtr.Zero)
        {
            LastError = "GetIDeviceManager() 返回空";
            return;
        }

        var getDevice = Call<GetDeviceFn>(_deviceManager, DevMgrGetDeviceByType);
        _cpu = getDevice(_deviceManager, 0 /*dtCPU*/, 0);
        if (_cpu == IntPtr.Zero)
        {
            LastError = "GetDevice(dtCPU, 0) 返回空";
            return;
        }

        _paramsBuffer = Marshal.AllocHGlobal(ParamsSize);
        ZeroParamsBuffer();

        IsAvailable = true;
        Log.Write("[CPU] Ryzen Master SDK 进程内初始化成功");
    }

    public bool TryRead(out double celsius)
    {
        celsius = 0;
        if (IsAvailable && TryReadSdk(out celsius)) return true;

        // 进程内平台失效时（睡眠唤醒后实测 GetCPUParameters 返回 -1）回退 CLI：
        // CLI 每次都是新进程重新 Init，驱动/SDK 稳定后能重新读到温度。
        if (!_fallbackLogged)
        {
            _fallbackLogged = true;
            Log.Write($"[CPU] 进程内 SDK 读取失败（{LastError}），回退 CLI");
        }

        _cliFallback ??= new CpuCliSensor();
        return _cliFallback.TryRead(out celsius);
    }

    private bool TryReadSdk(out double celsius)
    {
        celsius = 0;
        if (!IsAvailable) return false;

        lock (_gate)
        {
            try
            {
                var rc = Call<GetParamsFn>(_cpu, CpuGetCpuParameters)(_cpu, _paramsBuffer);
                if (rc != 0)
                {
                    LastError = $"GetCPUParameters rc={rc}";
                    return false;
                }

                var temperature = ReadDouble(ParamsTemperatureOffset);
                var voltage = ReadDouble(ParamsPeakCoreVoltageOffset);
                var socVoltage = ReadDouble(ParamsSocVoltageOffset);

                // 布局校验：两个电压都在合理区间才说明结构体偏移正确
                if (!(voltage > 0.2 && voltage < 2.0 && socVoltage > 0.2 && socVoltage < 2.0))
                {
                    LastError = $"CPUParameters 布局校验失败（v={voltage:0.###}, vsoc={socVoltage:0.###}）";
                    return false;
                }

                if (!(temperature > 1 && temperature < 150))
                {
                    LastError = $"CPUParameters 温度异常（{temperature:0.0}）";
                    return false;
                }

                celsius = temperature;
                LastError = null;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return false;
            }
        }
    }

    // 注意：不要在这里调用 ICPUEx::EnablePowerMonitorFromResume（vtable 槽 70）。
    // 实测（2026-12-26 22:24 / 22:26）在唤醒通知里调它会直接 0xC0000005 崩溃，
    // 在没有唤醒上下文时调用同样崩溃，这个 SDK/平台版本上用不了。

    private double ReadDouble(int offset) => Marshal.PtrToStructure<double>(IntPtr.Add(_paramsBuffer, offset));

    private void ZeroParamsBuffer()
    {
        var zeros = new byte[ParamsSize];
        Marshal.Copy(zeros, 0, _paramsBuffer, zeros.Length);
    }

    private static T Call<T>(IntPtr instance, int slot) where T : Delegate
    {
        var vtbl = Marshal.ReadIntPtr(instance);
        var fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    public void Dispose()
    {
        if (!IsAvailable) return;
        IsAvailable = false;

        lock (_gate)
        {
            try
            {
                if (_platform != IntPtr.Zero)
                    Call<UnInitFn>(_platform, PlatUnInit)(_platform);
            }
            catch
            {
                // 退出路径不允许抛异常
            }

            try
            {
                if (_paramsBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_paramsBuffer);
            }
            catch { }
            finally
            {
                _paramsBuffer = IntPtr.Zero;
                _cpu = IntPtr.Zero;
                _deviceManager = IntPtr.Zero;
                _platform = IntPtr.Zero;
            }
        }
    }
}
