using System;
using System.Windows;

namespace EasyViewer;

/// <summary>
/// GPU 高温提醒弹窗：显示在屏幕右下角（工作区内），不点「关闭」会一直显示。
/// 由 TaskbarBarWindow 在温度超过阈值且不在全屏游戏时显示。
/// </summary>
public partial class GpuAlertWindow : Window
{
    private double _celsius;
    private int _threshold;

    public GpuAlertWindow()
    {
        InitializeComponent();

        Loaded += (_, _) => PositionBottomRight();
        SizeChanged += (_, _) => PositionBottomRight();
    }

    public void UpdateValue(double celsius, int threshold)
    {
        _celsius = celsius;
        _threshold = threshold;

        DetailText.Text =
            $"当前温度 {celsius:0.0}°C，超过设定的 {threshold}°C。{Environment.NewLine}" +
            "点击「关闭」前会一直显示。";
    }

    /// <summary>贴在主屏工作区右下角（任务栏之上），留 12px 边距。</summary>
    public void PositionBottomRight()
    {
        var area = SystemParameters.WorkArea;

        Left = Math.Max(area.Left, area.Right - ActualWidth - 12);
        Top = Math.Max(area.Top, area.Bottom - ActualHeight - 12);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
