using System;
using System.Windows;

namespace EasyViewer;

/// <summary>FR-5 设置面板。保存后由调用方负责落盘并即时生效（FR-5.3）。</summary>
public partial class SettingsWindow : Window
{
    private static readonly int[] Intervals = { 500, 1000, 2000, 2500, 5000 };

    private readonly AppSettings _settings;

    public AppSettings? Result { get; private set; }

    public SettingsWindow(AppSettings current)
    {
        InitializeComponent();

        _settings = current.Clone();

        var index = Array.IndexOf(Intervals, _settings.RefreshIntervalMs);
        IntervalBox.SelectedIndex = index >= 0 ? index : 1;

        ShowCpuBox.IsChecked = _settings.ShowCpu;
        ShowGpuBox.IsChecked = _settings.ShowGpu;
        ShowCpuUsageBox.IsChecked = _settings.ShowCpuUsage;
        ShowGpuUsageBox.IsChecked = _settings.ShowGpuUsage;
        PlacementBox.SelectedIndex = _settings.PlaceAboveTaskbar ? 1 : 0;
        AutoStartBox.IsChecked = _settings.AutoStart;
        GpuAlertBox.Text = _settings.GpuAlertThresholdC.ToString();

        PathText.Text = "配置文件：" + SettingsStore.FilePath;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var intervalIndex = IntervalBox.SelectedIndex;
        if (intervalIndex < 0 || intervalIndex >= Intervals.Length) intervalIndex = 1;

        var updated = _settings.Clone();
        updated.RefreshIntervalMs = Intervals[intervalIndex];
        updated.ShowCpu = ShowCpuBox.IsChecked == true;
        updated.ShowGpu = ShowGpuBox.IsChecked == true;
        updated.ShowCpuUsage = ShowCpuUsageBox.IsChecked == true;
        updated.ShowGpuUsage = ShowGpuUsageBox.IsChecked == true;
        updated.PlaceAboveTaskbar = PlacementBox.SelectedIndex == 1;
        updated.AutoStart = AutoStartBox.IsChecked == true;
        if (int.TryParse(GpuAlertBox.Text.Trim(), out var threshold))
            updated.GpuAlertThresholdC = threshold;

        Result = updated.Sanitized();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Result = null;
        DialogResult = false;
        Close();
    }
}
