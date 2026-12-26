using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace EasyViewer.Sensors;

public interface ISensorSource : IDisposable
{
    string Name { get; }
    bool IsAvailable { get; }

    /// <summary>读一次温度（℃）。失败返回 false，调用方显示 --°。</summary>
    bool TryRead(out double celsius);
}

/// <summary>
/// GPU 温度：ADLX（amdadlx64.dll）手工 vtable 调用。
/// 依据 M0 报告 §4.3 验证过的索引表；ADL 已废弃，勿回退。
/// </summary>
public sealed class AdlxGpuSensor : ISensorSource
{
    public string Name => "AMD ADLX";

    // IADLXSystem vtable —— 注意：该接口无基类，GetGPUs 在 1 而不是 4
    private const int SysGetGpus = 1;
    private const int SysGetPerfServices = 9;

    // IADLXGPUList（继承 IADLXInterface，前三个槽位固定 Acquire/Release/QueryInterface）
    private const int ListSize = 3;
    private const int ListAtGpu = 11;

    // IADLXPerformanceMonitoringServices
    private const int PerfGetCurrentGpuMetrics = 18;

    // IADLXGPUMetrics
    private const int MetricsGpuUsage = 4;
    private const int MetricsGpuTemperature = 7;
    private const int MetricsGpuHotspot = 8;

    private const int SlotAcquire = 0;
    private const int SlotRelease = 1;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitFn(ulong version, out IntPtr ppSystem);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int QueryVersionFn(out ulong version);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetGpusFn(IntPtr pThis, out IntPtr ppList);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint SizeFn(IntPtr pThis);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int AtGpuFn(IntPtr pThis, uint index, out IntPtr ppGpu);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPerfFn(IntPtr pThis, out IntPtr ppServices);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetCurrentGpuMetricsFn(IntPtr pThis, IntPtr pGpu, out IntPtr ppMetrics);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DoubleFn(IntPtr pThis, out double value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReleaseFn(IntPtr pThis);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    private IntPtr _list;
    private IntPtr _gpu;
    private IntPtr _services;

    private GetCurrentGpuMetricsFn? _getMetrics;

    public bool IsAvailable { get; private set; }
    public string? LastError { get; private set; }

    public AdlxGpuSensor()
    {
        try
        {
            Initialize();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Write("[ADLX] 初始化异常: " + ex);
        }
    }

    private void Initialize()
    {
        var module = LoadLibrary("amdadlx64.dll");
        if (module == IntPtr.Zero)
        {
            LastError = "amdadlx64.dll 加载失败";
            return;
        }

        // 先问驱动支持的 ADLX 版本，避免 SDK 版本高于驱动时初始化被拒
        ulong version = (2UL << 48) | 125UL;
        var queryPtr = GetProcAddress(module, "ADLXQueryFullVersion");
        if (queryPtr != IntPtr.Zero)
        {
            var query = Marshal.GetDelegateForFunctionPointer<QueryVersionFn>(queryPtr);
            if (query(out var driverVersion) == 0 && driverVersion != 0)
            {
                version = driverVersion;
                Log.Write($"[ADLX] 驱动 ADLX 版本 = 0x{driverVersion:X}");
            }
        }

        var initPtr = GetProcAddress(module, "ADLXInitialize");
        if (initPtr == IntPtr.Zero)
        {
            LastError = "找不到 ADLXInitialize";
            return;
        }

        var init = Marshal.GetDelegateForFunctionPointer<InitFn>(initPtr);
        var rc = init(version, out var system);
        if (rc != 0 || system == IntPtr.Zero)
        {
            LastError = $"ADLXInitialize rc={rc}";
            return;
        }

        if (Call<GetGpusFn>(system, SysGetGpus)(system, out _list) != 0 || _list == IntPtr.Zero)
        {
            LastError = "GetGPUs 失败";
            return;
        }

        var count = Call<SizeFn>(_list, ListSize)(_list);
        if (count == 0)
        {
            LastError = "GPU 数量为 0";
            return;
        }

        if (Call<AtGpuFn>(_list, ListAtGpu)(_list, 0, out _gpu) != 0 || _gpu == IntPtr.Zero)
        {
            LastError = "At_GPUList(0) 失败";
            return;
        }

        if (Call<GetPerfFn>(system, SysGetPerfServices)(system, out _services) != 0 || _services == IntPtr.Zero)
        {
            LastError = "GetPerformanceMonitoringServices 失败";
            return;
        }

        _getMetrics = Call<GetCurrentGpuMetricsFn>(_services, PerfGetCurrentGpuMetrics);

        IsAvailable = true;
        Log.Write($"[ADLX] 初始化成功，GPU 数量={count}");
    }

    public bool TryRead(out double celsius)
    {
        celsius = 0;
        if (!IsAvailable || _getMetrics is null) return false;

        try
        {
            var rc = _getMetrics(_services, _gpu, out var metrics);
            if (rc != 0 || metrics == IntPtr.Zero) return false;

            try
            {
                var temp = Call<DoubleFn>(metrics, MetricsGpuTemperature);
                if (temp(metrics, out var value) != 0) return false;

                celsius = value;
                return value > 0;
            }
            finally
            {
                Call<ReleaseFn>(metrics, SlotRelease)(metrics);
            }
        }
        catch (Exception ex)
        {
            Log.Write("[ADLX] 读取异常: " + ex.Message);
            return false;
        }
    }

    /// <summary>一次调用同时取温度与占用率（FR-2/FR-3 扩展）。任一失败不影响另一个。</summary>
    public bool TryReadMetrics(out double celsius, out double usagePercent)
    {
        celsius = 0;
        usagePercent = 0;
        if (!IsAvailable || _getMetrics is null) return false;

        try
        {
            var rc = _getMetrics(_services, _gpu, out var metrics);
            if (rc != 0 || metrics == IntPtr.Zero) return false;

            try
            {
                var temperatureRead = Call<DoubleFn>(metrics, MetricsGpuTemperature)(metrics, out var temperature);
                var usageRead = Call<DoubleFn>(metrics, MetricsGpuUsage)(metrics, out var usage);

                var okTemp = temperatureRead == 0 && temperature > 0;
                var okUsage = usageRead == 0;

                if (okTemp) celsius = temperature;
                if (okUsage) usagePercent = Math.Clamp(usage, 0, 100);

                return okTemp || okUsage;
            }
            finally
            {
                Call<ReleaseFn>(metrics, SlotRelease)(metrics);
            }
        }
        catch (Exception ex)
        {
            Log.Write("[ADLX] 读取指标异常: " + ex.Message);
            return false;
        }
    }

    private static T Call<T>(IntPtr instance, int slot) where T : class
    {
        var vtbl = Marshal.ReadIntPtr(instance);
        var fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    public void Dispose()
    {
        IsAvailable = false;
        try
        {
            if (_services != IntPtr.Zero) Call<ReleaseFn>(_services, SlotRelease)(_services);
            if (_gpu != IntPtr.Zero) Call<ReleaseFn>(_gpu, SlotRelease)(_gpu);
            if (_list != IntPtr.Zero) Call<ReleaseFn>(_list, SlotRelease)(_list);
        }
        catch
        {
            // 退出路径不允许抛异常
        }
        finally
        {
            _services = _gpu = _list = IntPtr.Zero;
        }
    }
}

/// <summary>
/// CPU 温度：EasyViewerBridge.dll（C++ 桥接），内部调用 Ryzen Master SDK 的
/// <c>ICPUEx::GetPMTableData</c>。相比 <see cref="CpuCliSensor"/> 无进程开销，可 1Hz 刷新。
/// </summary>
public sealed class CpuBridgeSensor : ISensorSource
{
    public string Name => "Ryzen Master SDK（桥接）";

    [DllImport("EasyViewerBridge.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int EV_Init();

    [DllImport("EasyViewerBridge.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int EV_GetCpuTemp(out double celsius);

    [DllImport("EasyViewerBridge.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void EV_Shutdown();

    public bool IsAvailable { get; private set; }
    public string? LastError { get; private set; }

    public CpuBridgeSensor()
    {
        try
        {
            var rc = EV_Init();
            if (rc != 0)
            {
                LastError = $"EV_Init rc={rc}";
                return;
            }

            IsAvailable = true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    public bool TryRead(out double celsius)
    {
        celsius = 0;
        if (!IsAvailable) return false;

        try
        {
            if (EV_GetCpuTemp(out var value) != 0) return false;
            celsius = value;
            return value > 0;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public void Dispose()
    {
        if (!IsAvailable) return;
        IsAvailable = false;
        try { EV_Shutdown(); } catch { }
    }
}

/// <summary>优先进程内直接调 SDK；失败再试桥接 DLL，最后回退 CLI 临时实现。</summary>
public static class CpuSensorFactory
{
    public static ISensorSource Create()
    {
        var sdk = new SdkCpuSensor();
        if (sdk.IsAvailable)
        {
            Log.Write("[CPU] 使用 Ryzen Master SDK（进程内）");
            return sdk;
        }

        Log.Write($"[CPU] 进程内 SDK 不可用（{sdk.LastError}），回退 CLI");
        sdk.Dispose();

        var bridge = new CpuBridgeSensor();
        if (bridge.IsAvailable)
        {
            Log.Write("[CPU] 使用桥接 DLL");
            return bridge;
        }

        bridge.Dispose();
        return new CpuCliSensor();
    }
}

/// <summary>
/// 临时 CPU 温度源：调用 AMD SDK 自带 CLI 的 GetPMTableData，解析 dTemperature。
/// TODO(M2)：替换为 EasyViewerBridge.dll（C++，直接调 ICPUEx::GetPMTableData），
///           当前实现每次要起一个进程（约 1s），仅用于 M1 打通链路。
/// </summary>
public sealed class CpuCliSensor : ISensorSource
{
    public string Name => "Ryzen Master CLI (临时)";

    private const string DefaultCliPath =
        @"C:\Program Files\AMD\RyzenMasterSDK\AMDRyzenMasterCLI\bin-prebuilt\AMDRyzenMasterCLI.exe";

    private static readonly Regex TempPattern = new(
        @"GetCurrentTemperature[^\d\-]*(-?\d+(?:\.\d+)?)\s*Celsius",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string _cliPath;

    public bool IsAvailable { get; }
    public string? LastError { get; private set; }

    public CpuCliSensor(string? cliPath = null)
    {
        _cliPath = cliPath ?? DefaultCliPath;
        IsAvailable = System.IO.File.Exists(_cliPath);
        if (!IsAvailable) LastError = "找不到 AMDRyzenMasterCLI.exe";
    }

    public bool TryRead(out double celsius)
    {
        celsius = 0;
        if (!IsAvailable) return false;

        try
        {
            var startInfo = new ProcessStartInfo(_cliPath, "-a GetPMTableData")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.Default,
            };

            using var process = Process.Start(startInfo);
            if (process is null) return false;

            // 非管理员时 CLI 可能永久阻塞在输出上，必须用带超时的异步读 + 强杀
            var readTask = process.StandardOutput.ReadToEndAsync();
            if (!readTask.Wait(2500))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                LastError = "CLI 读取超时（可能缺少管理员权限或驱动未运行）";
                return false;
            }

            var output = readTask.Result;
            process.WaitForExit(500);

            var match = TempPattern.Match(output);
            if (!match.Success)
            {
                LastError = "输出中未找到温度";
                return false;
            }

            if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return false;

            celsius = value;
            return value > 0;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// CPU 占用率：用 <c>GetSystemTimes</c> 前后差分计算。第一次调用只建立基线。
/// </summary>
public sealed class CpuUsageMeter
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    private ulong _previousIdle;
    private ulong _previousKernel;
    private ulong _previousUser;
    private bool _hasPrevious;

    public bool TryRead(out double percent)
    {
        percent = 0;
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return false;

        var idleValue = ToUInt64(idle);
        var kernelValue = ToUInt64(kernel);
        var userValue = ToUInt64(user);

        if (!_hasPrevious)
        {
            _previousIdle = idleValue;
            _previousKernel = kernelValue;
            _previousUser = userValue;
            _hasPrevious = true;
            return false; // 第一帧只建立基线
        }

        var idleDelta = idleValue - _previousIdle;
        var kernelDelta = kernelValue - _previousKernel;
        var userDelta = userValue - _previousUser;

        _previousIdle = idleValue;
        _previousKernel = kernelValue;
        _previousUser = userValue;

        // kernel 时间包含 idle，因此 total = kernel + user
        var total = kernelDelta + userDelta;
        if (total == 0) return false;

        percent = Math.Clamp((1.0 - (double)idleDelta / total) * 100.0, 0, 100);
        return true;
    }

    private static ulong ToUInt64(FileTime time) => ((ulong)time.High << 32) | time.Low;
}
