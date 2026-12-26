using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using EasyViewer.Sensors;
using Microsoft.Win32;

namespace EasyViewer;

public partial class TaskbarBarWindow : Window
{
    /// <summary>FR-5 初始宽度（DIP）；实际宽度按内容自适应，见 <see cref="MeasureContent"/>。</summary>
    private const double BarWidth = 84;

    /// <summary>FR-1.3 与托盘图标区的最小间距（DIP）。</summary>
    private const double TrayGap = 2;

    private double _contentWidth = BarWidth;

    private readonly ISensorSource _gpu;
    private readonly ISensorSource _cpu;
    private readonly CpuUsageMeter _cpuUsageMeter = new();
    private readonly DispatcherTimer _dockTimer;
    private CancellationTokenSource? _cts;

    private bool _isDocked;
    private bool _lightsOut;
    private bool _userHidden;
    private int _tickCount;
    private IntPtr _ownerHandle;
    private TaskbarAppBar? _appBar;
    private bool _appBarRegistered;
    private Native.RECT _lastTaskbarRect;
    private bool _hasTaskbarRect;
    private System.Windows.Interop.HwndSource? _hwndSource;
    private uint _taskbarCreatedMessage;
    private double? _lastCpu;
    private string? _lastCpuError;
    private double? _lastGpu;
    private double? _lastCpuUsage;
    private double? _lastGpuUsage;
    private GpuAlertWindow? _alertWindow;
    private bool _alertDismissed;
    private bool _alertSuppressed;
    private AppSettings _settings;

    /// <summary>GPU 温度到达该值判定为高温（红色 + 弹窗）。</summary>
    private int GpuHotThreshold => _settings.GpuAlertThresholdC;

    /// <summary>GPU 温度到达该值判定为偏高（黄色）。</summary>
    private int GpuWarnThreshold => Math.Min(75, _settings.GpuAlertThresholdC - 1);

    /// <summary>FR-4.3/FR-1.11：请求打开设置面板。</summary>
    public event Action? SettingsRequested;

    /// <summary>覆盖窗显隐变化（用于同步托盘菜单文案）。</summary>
    public event Action<bool>? VisibilityChanged;

    public TaskbarBarWindow(AppSettings settings)
    {
        InitializeComponent();

        _settings = settings;
        _gpu = new AdlxGpuSensor();
        _cpu = CpuSensorFactory.Create();

        _dockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300),
        };
        _dockTimer.Tick += (_, _) =>
        {
            if (_tickCount < 3) Log.Write($"[心跳] tick {++_tickCount}");
            Dock();
        };

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += OnClosed;

        ApplySettings(settings);
    }

    /// <summary>FR-5.3：设置即时生效，无需重启。</summary>
    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;

        CpuRow.Visibility = settings.ShowCpu ? Visibility.Visible : Visibility.Collapsed;
        GpuRow.Visibility = settings.ShowGpu ? Visibility.Visible : Visibility.Collapsed;
        CpuUsageText.Visibility = settings.ShowCpuUsage ? Visibility.Visible : Visibility.Collapsed;
        GpuUsageText.Visibility = settings.ShowGpuUsage ? Visibility.Visible : Visibility.Collapsed;

        // 阈值可能被改过：立即重绘 GPU 颜色（红色判据随阈值变化）
        Update(GpuValue, _lastGpu, warn: GpuWarnThreshold, hot: GpuHotThreshold);
        Log.Write($"[提醒] GPU 高温阈值={_settings.GpuAlertThresholdC}°C（黄色>{GpuWarnThreshold}°C）");

        MeasureContent();

        _isDocked = false;
        Dock();
    }

    /// <summary>托盘菜单/左键：手动显隐（与"全屏自动隐藏"互不干扰）。</summary>
    public void ToggleUserVisibility()
    {
        _userHidden = !_userHidden;
        Log.Write($"[手动] 用户切换显示 = {!_userHidden}");

        if (_userHidden) HideBar("用户手动隐藏");
        else Dock();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;

        // FR-1.1 不抢焦点、不进 Alt+Tab、不生成任务栏按钮
        Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);

        // FR-1.7 / FR-7.2 / NFR-6：订阅 explorer 重建、系统主题变化、DPI 变化
        _hwndSource = System.Windows.Interop.HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        _taskbarCreatedMessage = Native.RegisterWindowMessage("TaskbarCreated");

        Log.Write($"[窗口] hwnd=0x{hwnd:X} dpi={Native.GetDpiForWindow(hwnd)} taskbarCreatedMsg=0x{_taskbarCreatedMessage:X}");

        // AppBar 仅在“任务栏上方占位”模式下注册（见 Dock），默认在任务栏内
        _appBar = new TaskbarAppBar(hwnd);

        ApplyTheme();
        Dock();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmSettingChange = 0x001A;
        const int WmDpiChanged = 0x02E0;
        const int WmPowerBroadcast = 0x0218;
        const int PbtApmSuspend = 0x0004;
        const int PbtApmResumeSuspend = 0x0007;
        const int PbtApmResumeAutomatic = 0x0012;

        if (msg == WmPowerBroadcast)
        {
            var evt = (int)wParam.ToInt64();
            if (evt == PbtApmSuspend)
            {
                // 不要在这里停驱动的内核服务：实测该驱动 sc stop 会永久卡在 STOP_PENDING
                // （2026-12-26 21:58 的教训），唤醒后 sc start 得到 1056，驱动失效直到重启。
                Log.Write("[电源] 收到挂起通知");
            }
            else if (evt == PbtApmResumeSuspend || evt == PbtApmResumeAutomatic)
            {
                Log.Write("[电源] 收到唤醒通知");
                // 不要调 SDK 的 EnablePowerMonitorFromResume：实测该版本会崩溃（0xC0000005）。
                // 唤醒后进程内 SDK 可能暂时读失败，SdkCpuSensor 会自动回退到 CLI（新进程 Init），
                // 等驱动恢复后读数自动回来。
                AmdDriverService.Ensure();
            }
        }
        else if (_taskbarCreatedMessage != 0 && msg == (int)_taskbarCreatedMessage)
        {
            // FR-1.7：explorer.exe 重启后，旧的 owner 与任务栏句柄都已失效，必须整体重挂
            Log.Write("[事件] TaskbarCreated（explorer 重启），1s 后重新挂载");
            _ownerHandle = IntPtr.Zero;
            _isDocked = false;
            _lightsOut = false;

            var once = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            once.Tick += (_, _) =>
            {
                once.Stop();
                Dock();
            };
            once.Start();
        }
        else if (msg == WmSettingChange)
        {
            // FR-7.2：lParam 指向发生变化的区域名，"ImmersiveColorSet" = 深浅色主题
            var area = lParam == IntPtr.Zero ? null : Marshal.PtrToStringUni(lParam);
            if (string.IsNullOrEmpty(area) || area == "ImmersiveColorSet")
            {
                Log.Write("[主题] 收到 WM_SETTINGCHANGE，重读配色");
                ApplyTheme();
            }
        }
        else if (msg == WmDpiChanged)
        {
            // NFR-6：缩放变化后重新计算尺寸
            Log.Write("[DPI] 收到 WM_DPICHANGED");
            _isDocked = false;
            Dock();
        }

        return IntPtr.Zero;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        _dockTimer.Start();

        _cts = new CancellationTokenSource();

        // 必须放到线程池启动：若在 UI 线程同步进入循环，首次 CPU 采样（起进程 + ReadToEnd）
        // 会阻塞 UI 线程，导致窗口不渲染、定时器不跳（M1 实测踩坑）。
        var token = _cts.Token;
        _ = Task.Run(() => GpuLoopAsync(token));
        _ = Task.Run(() => CpuLoopAsync(token));
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _dockTimer.Stop();
        try { _hwndSource?.RemoveHook(WndProc); } catch { }
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cpu.Dispose();
        _gpu.Dispose();
        try { _appBar?.Dispose(); } catch { }
        try { _alertWindow?.Close(); } catch { }
        Log.Write("[窗口] 已退出");
    }

    // ───────────────────────────── 任务栏停靠 ─────────────────────────────

    /// <summary>
    /// FR-1.3/1.4/1.5：贴托盘图标区左侧；任务栏隐藏时同步隐藏。
    /// </summary>
    private void Dock()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (_userHidden)
        {
            HideBar("用户手动隐藏");
            return;
        }

        var taskbar = Native.FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero)
        {
            HideBar("找不到 Shell_TrayWnd");
            return;
        }

        // R3：任务栏是 topmost 窗口，会周期性把自己重新提到最顶层，把我们的覆盖窗压到下面。
        // 把任务栏设为本窗口的 owner 是唯一稳定的解法（子窗口必然绘制在 owner 之上）。
        // 注意：注册为 AppBar 后窗口必须是没有 owner 的顶层窗口，否则 ABM_SETPOS 不生效。
        if (!_appBarRegistered && _ownerHandle != taskbar)
        {
            Native.SetWindowLongPtr(hwnd, Native.GWLP_HWNDPARENT, taskbar);
            _ownerHandle = taskbar;
            Log.Write($"[停靠] 已把任务栏设为 owner=0x{taskbar:X}");
        }

        // 注意：SHAppBarMessage(ABM_GETTASKBARPOS/ABM_GETSTATE) 在 Win11 26H2 上实测返回 0，
        // 故改用 GetWindowRect 取任务栏矩形（M0 已实测可用）。
        if (!Native.GetWindowRect(taskbar, out var tb))
        {
            HideBar("取任务栏矩形失败");
            return;
        }

        var screenWidth = Native.GetSystemMetrics(Native.SM_CXSCREEN);
        var screenHeight = Native.GetSystemMetrics(Native.SM_CYSCREEN);
        var taskbarHeight = tb.Bottom - tb.Top;
        var taskbarWidth = tb.Right - tb.Left;

        // 自动隐藏：任务栏被整体推出屏幕
        var taskbarVisible = taskbarHeight >= 8 && taskbarWidth >= 8
                             && tb.Top >= -2 && tb.Top < screenHeight - 2;
        if (!taskbarVisible)
        {
            HideBar($"任务栏不可见 rect=({tb.Left},{tb.Top},{tb.Right},{tb.Bottom}) screen={screenWidth}x{screenHeight}");
            return;
        }

        // FR-1.6：全屏应用时让位
        if (IsForegroundFullScreen())
        {
            HideBar("全屏应用");
            return;
        }

        var right = tb.Right;
        var tray = Native.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray != IntPtr.Zero && Native.GetWindowRect(tray, out var trayRect) && trayRect.Left > tb.Left)
        {
            right = trayRect.Left;
        }

        var dpi = Native.GetDpiForWindow(hwnd);
        var scale = dpi <= 0 ? 1.0 : dpi / 96.0;
        var widthPx = (int)Math.Round(_contentWidth * scale);
        var gapPx = (int)Math.Round(TrayGap * scale);

        var x = right - widthPx - gapPx;
        var y = tb.Top;
        var heightPx = taskbarHeight;

        // ── “占位”：注册 AppBar，让系统把这一条从工作区里扣掉 ──
        // 目的：任务栏里的窗口按钮够不到显示条，最大化窗口也会在显示条上方停住。
        // Win11 任务栏内部由系统排版，第三方无法在其中预留位置，所以只能把条放到任务栏上方。
        if (_settings.PlaceAboveTaskbar && _appBar is not null)
        {
            if (!_appBarRegistered)
            {
                // AppBar 要求窗口没有 owner；若之前设过 owner 需先解除
                if (_ownerHandle != IntPtr.Zero)
                {
                    Native.SetWindowLongPtr(hwnd, Native.GWLP_HWNDPARENT, IntPtr.Zero);
                    _ownerHandle = IntPtr.Zero;
                    Log.Write("[停靠] 解除 owner（AppBar 要求无 owner）");
                }

                _appBarRegistered = _appBar.Register();
            }

            if (_appBarRegistered)
            {
                if (!_hasTaskbarRect ||
                    _lastTaskbarRect.Top != tb.Top || _lastTaskbarRect.Bottom != tb.Bottom ||
                    _lastTaskbarRect.Left != tb.Left || _lastTaskbarRect.Right != tb.Right)
                {
                    _lastTaskbarRect = tb;
                    _hasTaskbarRect = true;

                    if (_appBar.Reserve(taskbarHeight))
                    {
                        var reserved = _appBar.ReservedRect;
                        Log.Write($"[AppBar] 占用 rect=({reserved.Left},{reserved.Top},{reserved.Right},{reserved.Bottom})");
                    }
                }

                var area = _appBar.ReservedRect;
                if (area.Bottom > area.Top)
                {
                    y = area.Top;
                    heightPx = area.Bottom - area.Top;
                }
            }
        }
        else if (_appBarRegistered)
        {
            // 切回任务栏内：释放占位，工作区恢复
            _appBarRegistered = false;
            _hasTaskbarRect = false;
            try { _appBar?.Dispose(); } catch { }
            Log.Write("[AppBar] 已切回任务栏内，释放占位");
        }

        // 越界保护：托盘探测失败时不要跑到屏幕外面
        if (x < tb.Left) x = tb.Right - widthPx - gapPx;
        if (x < 0) x = 0;

        Left = x / scale;
        Top = y / scale;
        Width = _contentWidth;
        Height = heightPx / scale;

        if (!_isDocked || _lightsOut)
        {
            if (!IsVisible) Show();

            // 用物理像素显式定位并强制显示：WPF 的 Left/Top 在 PerMonitorV2 下可能被换算覆盖
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, widthPx, heightPx,
                Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);

            _isDocked = true;
            _lightsOut = false;

            Native.GetWindowRect(hwnd, out var actual);
            Log.Write($"[停靠] 目标=({x},{y},{x + widthPx},{y + heightPx}) 实际=({actual.Left},{actual.Top},{actual.Right},{actual.Bottom}) visible={IsVisible}");
            VisibilityChanged?.Invoke(true);
        }
    }

    private void HideBar(string reason)
    {
        if (!_isDocked && _lightsOut) return;
        _isDocked = false;
        _lightsOut = true;
        Hide();

        // 隐藏时释放占位，避免白白占着 48px；重新显示时 Dock() 会再注册
        if (_appBarRegistered)
        {
            _appBarRegistered = false;
            _hasTaskbarRect = false;
            try { _appBar?.Dispose(); } catch { }
        }

        var cls = string.Empty;
        try
        {
            var fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                var sb = new StringBuilder(128);
                Native.GetClassName(fg, sb, sb.Capacity);
                cls = sb.ToString();
            }
        }
        catch
        {
            // 诊断信息拿不到就算了
        }

        Log.Write($"[隐藏] {reason} 前台类名={cls}");
        VisibilityChanged?.Invoke(false);
    }

    /// <summary>
    /// FR-1.6 双判据：
    /// 1.6.1 SHQueryUserNotificationState（QUNS_BUSY / D3D 全屏 / 演示模式）
    /// 1.6.2 兜底——前台窗口矩形完全覆盖屏幕（无边框全屏游戏/播放器常漏报 1.6.1，已实测）
    /// </summary>
    private static bool IsForegroundFullScreen()
    {
        var foreground = Native.GetForegroundWindow();

        if (foreground != IntPtr.Zero)
        {
            var buffer = new StringBuilder(128);
            Native.GetClassName(foreground, buffer, buffer.Capacity);

            // 桌面与 shell 自身的界面不算全屏应用：
            // Start 菜单、快速设置、托盘溢出、搜索等 Win11 XAML 岛都是"铺满屏幕"的窗口，
            // 若按矩形判断会被误判成全屏应用，表现就是点一下任务栏/托盘，条就消失。
            // 这一步必须在 QUNS 判据之前——否则 QUNS 可能先返回"全屏"。
            if (IsShellSurface(foreground, buffer.ToString())) return false;
        }

        try
        {
            if (Native.SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4)
                return true;
        }
        catch
        {
            // 忽略：拿不到状态就走兜底判据
        }

        try
        {
            if (foreground == IntPtr.Zero) return false;
            if (!Native.GetWindowRect(foreground, out var rect)) return false;

            var screenWidth = Native.GetSystemMetrics(Native.SM_CXSCREEN);
            var screenHeight = Native.GetSystemMetrics(Native.SM_CYSCREEN);

            return rect.Left <= 0 && rect.Top <= 0 && rect.Right >= screenWidth && rect.Bottom >= screenHeight;
        }
        catch
        {
            return false;
        }
    }

    private static readonly HashSet<string> ShellWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "XamlExplorerHostIslandWindow",         // 开始菜单 / 快速设置 / 通知中心
        "TopLevelWindowForOverflowXamlIsland",  // 托盘溢出面板
        "NotifyIconOverflowWindow",             // 托盘溢出（旧样式）
        "ForegroundStaging",
    };

    private static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "TextInputHost",
        "ShellHost",
    };

    /// <summary>前台窗口是否属于 shell 自身的界面（桌面/开始菜单/托盘溢出/搜索…）。</summary>
    private static bool IsShellSurface(IntPtr hwnd, string className)
    {
        if (ShellWindowClasses.Contains(className)) return true;

        try
        {
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return false;

            using var process = Process.GetProcessById((int)pid);
            return ShellProcesses.Contains(process.ProcessName);
        }
        catch
        {
            return false;
        }
    }

    // ───────────────────────────── 采样 ─────────────────────────────

    /// <summary>
    /// GPU 与 CPU 分成两条独立循环：CPU 侧（当前为 CLI 临时实现）单次约 1s 且可能失败，
    /// 不应拖慢 GPU 的刷新。
    /// </summary>
    private async Task GpuLoopAsync(CancellationToken token)
    {
        Log.Write($"[采集] GPU={_gpu.Name} 可用={_gpu.IsAvailable}");

        while (!token.IsCancellationRequested)
        {
            var stopwatch = Stopwatch.StartNew();
            double? value = null;
            double? usage = null;
            try
            {
                if (_gpu is AdlxGpuSensor adlx)
                {
                    if (adlx.TryReadMetrics(out var g, out var u))
                    {
                        if (g > 0) value = g;
                        usage = u;
                    }
                }
                else if (_gpu.TryRead(out var g))
                {
                    value = g;
                }
            }
            catch (Exception ex)
            {
                Log.Write("[采集] GPU 异常: " + ex.Message);
            }

            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    _lastGpu = value;
                    _lastGpuUsage = usage;
                    Update(GpuValue, value, warn: GpuWarnThreshold, hot: GpuHotThreshold);
                    UpdateUsage(GpuUsageText, usage);
                    UpdateTooltip();
                    UpdateGpuAlert(value);
                    MeasureContent();
                });
            }
            catch (Exception ex)
            {
                // 之前这里静默 break，GPU 刷新/弹窗逻辑出错时完全没有日志
                Log.Write("[采集] GPU 更新异常: " + ex);
                break;
            }

            var remaining = _settings.RefreshIntervalMs - (int)stopwatch.ElapsedMilliseconds;
            try { await Task.Delay(Math.Max(250, remaining), token); } catch { break; }
        }
    }

    private string? GetCpuError() => _cpu switch
    {
        CpuCliSensor cli => cli.LastError,
        SdkCpuSensor sdk => sdk.LastError,
        CpuBridgeSensor bridge => bridge.LastError,
        _ => null,
    };

    private async Task CpuLoopAsync(CancellationToken token)
    {
        Log.Write($"[采集] CPU={_cpu.Name} 可用={_cpu.IsAvailable}");

        while (!token.IsCancellationRequested)
        {
            var stopwatch = Stopwatch.StartNew();
            double? value = null;
            double? usage = null;
            try
            {
                if (_cpu.TryRead(out var c))
                {
                    value = c;
                    _lastCpuError = null;
                }
                else if (GetCpuError() is { Length: > 0 } err && err != _lastCpuError)
                {
                    _lastCpuError = err;
                    Log.Write("[CPU] 读取失败: " + err);
                }

                if (_cpuUsageMeter.TryRead(out var u)) usage = u;
            }
            catch (Exception ex)
            {
                Log.Write("[采集] CPU 异常: " + ex.Message);
            }

            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    _lastCpu = value;
                    _lastCpuUsage = usage;
                    Update(CpuValue, value, warn: 70, hot: 85);
                    UpdateUsage(CpuUsageText, usage);
                    UpdateTooltip();
                    MeasureContent();
                });
            }
            catch (Exception ex)
            {
                Log.Write("[采集] CPU 更新异常: " + ex);
                break;
            }

            // CPU 读取本身约 1s，按"距上次开始"补足到设定间隔，避免实际周期变成 间隔+读取耗时
            var remaining = _settings.RefreshIntervalMs - (int)stopwatch.ElapsedMilliseconds;
            try { await Task.Delay(Math.Max(200, remaining), token); } catch { break; }
        }
    }

    private void Update(TextBlock target, double? value, double warn, double hot)
    {
        if (value is null)
        {
            target.Text = "--°";
            target.Foreground = Brush(_invalid);
            return;
        }

        var rounded = (int)Math.Round(value.Value);
        target.Text = $"{rounded}°";
        target.Foreground = Brush(rounded >= hot ? _hot : rounded >= warn ? _warn : _normal);
    }

    // ───────────────────────────── 主题（FR-7）─────────────────────────────

    private Color _normal = Color.FromRgb(0xFF, 0xFF, 0xFF);
    private Color _label = Color.FromRgb(0x9A, 0x9A, 0x9A);
    private Color _warn = Color.FromRgb(0xFF, 0xC8, 0x3D);
    private Color _hot = Color.FromRgb(0xFF, 0x5A, 0x5A);
    private Color _invalid = Color.FromRgb(0x7A, 0x7A, 0x7A);
    private bool? _lightTheme;

    private void ApplyTheme()
    {
        var light = ReadLightTheme();
        _lightTheme = light;

        if (light)
        {
            _normal = Color.FromRgb(0x1A, 0x1A, 0x1A);
            _label = Color.FromRgb(0x5F, 0x5F, 0x5F);
            _warn = Color.FromRgb(0x9D, 0x5D, 0x00);
            _hot = Color.FromRgb(0xC4, 0x2B, 0x1C);
            _invalid = Color.FromRgb(0x8A, 0x8A, 0x8A);
        }
        else
        {
            _normal = Color.FromRgb(0xFF, 0xFF, 0xFF);
            _label = Color.FromRgb(0x9A, 0x9A, 0x9A);
            _warn = Color.FromRgb(0xFF, 0xC8, 0x3D);
            _hot = Color.FromRgb(0xFF, 0x5A, 0x5A);
            _invalid = Color.FromRgb(0x7A, 0x7A, 0x7A);
        }

        CpuLabel.Foreground = Brush(_label);
        GpuLabel.Foreground = Brush(_label);

        // 立即用缓存值重绘，不必等下一帧——FR-7.2 要求 ≤500ms 生效
        Update(CpuValue, _lastCpu, warn: 70, hot: 85);
        Update(GpuValue, _lastGpu, warn: GpuWarnThreshold, hot: GpuHotThreshold);
        UpdateUsage(CpuUsageText, _lastCpuUsage);
        UpdateUsage(GpuUsageText, _lastGpuUsage);
        UpdateTooltip();
    }

    /// <summary>
    /// GPU 高温弹窗（需求：不点关闭就一直显示；全屏游戏时不提示；阈值可在设置里改）。
    /// </summary>
    private void UpdateGpuAlert(double? gpu)
    {
        try
        {
            UpdateGpuAlertCore(gpu);
        }
        catch (Exception ex)
        {
            Log.Write("[提醒] 异常: " + ex);
        }
    }

    private void UpdateGpuAlertCore(double? gpu)
    {
        var threshold = _settings.GpuAlertThresholdC;

        if (gpu is not { } temperature || temperature <= threshold)
        {
            // 回落到阈值以下 → 重新允许下次触发；已经显示的弹窗不自动关闭（不点关闭就一直显示）
            _alertDismissed = false;
            return;
        }

        if (_alertDismissed) return;

        // 全屏游戏/全屏应用期间不提示；已显示的临时藏起来，退出后再恢复
        if (IsForegroundFullScreen())
        {
            if (!_alertSuppressed)
            {
                _alertSuppressed = true;
                Log.Write("[提醒] 检测到全屏应用/游戏，暂停提示");
            }

            if (_alertWindow is { IsVisible: true }) _alertWindow.Hide();
            return;
        }

        _alertSuppressed = false;

        if (_alertWindow is null)
        {
            _alertWindow = new GpuAlertWindow();
            _alertWindow.Closed += (_, _) =>
            {
                _alertDismissed = true;
                _alertWindow = null;
                Log.Write("[提醒] 用户关闭了 GPU 高温弹窗");
            };
        }

        _alertWindow.UpdateValue(temperature, threshold);

        if (!_alertWindow.IsVisible)
        {
            _alertWindow.Show();
            _alertWindow.PositionBottomRight();
            Log.Write($"[提醒] GPU {temperature:0.0}°C > 阈值 {threshold}°C，弹出提醒");
        }
    }

    /// <summary>占用率显示：整数百分比，无效时显示 --%。</summary>
    private void UpdateUsage(TextBlock target, double? percent)
    {
        target.Text = percent is null ? "--%" : $"{Math.Round(percent.Value):0}%";
        target.Foreground = Brush(_label);
    }

    /// <summary>
    /// 按内容自适应宽度。固定 84px 时文字只占约 50px，剩下的空白会让人感觉离托盘很远；
    /// 宽度一变，左边界（由右边界反推）就要跟着重算。
    /// </summary>
    private void MeasureContent()
    {
        Rows.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = Math.Ceiling(Rows.DesiredSize.Width) + 1;
        if (width < 40) width = 40;

        if (Math.Abs(width - _contentWidth) < 0.5) return;

        _contentWidth = width;
        _isDocked = false;
        Dock();
    }

    /// <summary>FR-1.10：悬停显示数值、数据来源与更新时间。</summary>
    private void UpdateTooltip()
    {
        var cpu = _lastCpu is { } c ? $"{c:0.0} ℃" : "不可用";
        var gpu = _lastGpu is { } g ? $"{g:0.0} ℃" : "不可用";
        var cpuUsage = _lastCpuUsage is { } cu ? $"{cu:0}%" : "不可用";
        var gpuUsage = _lastGpuUsage is { } gu ? $"{gu:0}%" : "不可用";

        Root.ToolTip =
            $"CPU  {cpu}  {cpuUsage}{Environment.NewLine}" +
            $"GPU  {gpu}  {gpuUsage}{Environment.NewLine}" +
            $"GPU 高温提醒阈值  {_settings.GpuAlertThresholdC}°C{Environment.NewLine}" +
            $"来源  {_cpu.Name} / {_gpu.Name}{Environment.NewLine}" +
            $"更新  {DateTime.Now:HH:mm:ss}";
    }

    private static bool ReadLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
        }
        catch
        {
            return false; // FR-7.5：读不到按深色处理
        }
    }

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void OnRelocateClick(object sender, RoutedEventArgs e)
    {
        _isDocked = false;
        Dock();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsRequested?.Invoke();
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        Application.Current.Shutdown();
    }
}
