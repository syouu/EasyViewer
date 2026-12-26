using System;
using System.Security.Principal;
using System.Windows;

namespace EasyViewer;

public partial class App : Application
{
    private AppSettings _settings = new();
    private TaskbarBarWindow? _bar;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write("[异常] " + args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Write("[崩溃] " + args.ExceptionObject);

        var isAdmin = IsAdministrator();
        Log.Write($"===== EasyViewer 启动 base={AppContext.BaseDirectory} admin={isAdmin} =====");

        if (!isAdmin)
            Log.Write("[权限] 非管理员运行，CPU 温度将不可用（FR-6.3）");

        if (isAdmin)
        {
            // 自愈：确保 AMD 驱动服务可用，否则 CLI 会报 "Platform init failed"、CPU 温度不显示
            var driverOk = AmdDriverService.Ensure();
            Log.Write($"[驱动] 自愈结果可用={driverOk}");
        }

        _settings = SettingsStore.Load(out var firstRun);
        Log.Write($"[配置] 首次运行={firstRun} 间隔={_settings.RefreshIntervalMs}ms 自启={_settings.AutoStart} 路径={SettingsStore.FilePath}");

        // 首次运行落盘默认配置，之后不再重复判定"首次运行"
        if (firstRun) SettingsStore.Save(_settings);

        SyncAutoStart(firstRun);

        _bar = new TaskbarBarWindow(_settings);
        _bar.SettingsRequested += OpenSettings;
        _bar.VisibilityChanged += visible => _tray?.SetBarVisible(visible);
        MainWindow = _bar;
        _bar.Show();

        _tray = new TrayIcon(_settings.AutoStart, barVisible: true);

        // WinForms 菜单的回调统一转到 Dispatcher，避免在 WinForms 的消息循环里弹 WPF 模态窗
        _tray.ToggleRequested += () => Dispatcher.BeginInvoke(new Action(() => _bar?.ToggleUserVisibility()));
        _tray.SettingsRequested += () => Dispatcher.BeginInvoke(new Action(OpenSettings));
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(new Action(Shutdown));
        _tray.AutoStartChanged += enabled =>
            Dispatcher.BeginInvoke(new Action(() => ChangeAutoStart(enabled)));
    }

    /// <summary>
    /// FR-6.2 / R6：每次启动都与计划任务对账——这样用户把绿色版目录改名或搬家后，
    /// 任务里记录的旧路径会被自动修正。
    /// </summary>
    private void SyncAutoStart(bool firstRun)
    {
        try
        {
            if (_settings.AutoStart)
            {
                // 每次启动都幂等重写一次任务定义（/F，约 50ms）：
                // 绿色版目录改名或搬家后，任务里的旧路径会被自动修正（FR-6.5 / R6）。
                // 只在"任务不存在"时才创建是不够的——实测遇到过任务指向旧目录、启动的却是旧版本。
                if (!AutoStart.Enable())
                    Log.Write("[自启] 创建/更新任务失败，用户需手动开启");
            }
            else if (AutoStart.IsEnabled())
            {
                AutoStart.Disable();
            }
        }
        catch (Exception ex)
        {
            Log.Write("[自启] 同步异常: " + ex.Message);
        }
    }

    private void ChangeAutoStart(bool enabled)
    {
        if (enabled && !AutoStart.Enable())
        {
            _tray?.ShowBalloon("EasyViewer", "开机自启设置失败，请以管理员身份重试");
            _tray?.SetAutoStart(false);
            return;
        }

        if (!enabled && !AutoStart.Disable())
        {
            _tray?.ShowBalloon("EasyViewer", "关闭开机自启失败");
            _tray?.SetAutoStart(true);
            return;
        }

        _settings.AutoStart = enabled;
        SettingsStore.Save(_settings);
        _tray?.SetAutoStart(enabled);
    }

    private void OpenSettings()
    {
        var dialog = new SettingsWindow(_settings);
        var accepted = dialog.ShowDialog();

        if (accepted != true || dialog.Result is not AppSettings updated) return;

        var autoStartChanged = updated.AutoStart != _settings.AutoStart;
        _settings = updated;
        SettingsStore.Save(_settings);

        if (autoStartChanged) ChangeAutoStart(_settings.AutoStart);

        _bar?.ApplySettings(_settings);
        _tray?.SetAutoStart(_settings.AutoStart);
    }

    private static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
