using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace EasyViewer;

/// <summary>
/// FR-4：托盘图标与右键菜单。
/// 用 WinForms 的 NotifyIcon（WPF 没有等价物），菜单项与设置双向同步。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _autoStartItem;

    private bool _barVisible = true;

    public event Action? ToggleRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;
    public event Action<bool>? AutoStartChanged;

    public TrayIcon(bool autoStartEnabled, bool barVisible)
    {
        _barVisible = barVisible;

        _toggleItem = new ToolStripMenuItem("隐藏任务栏显示", null, (_, _) => ToggleRequested?.Invoke());

        // 用局部变量捕获，避免 lambda 里解引用尚未赋值的字段（CS8602）
        var autoStartItem = new ToolStripMenuItem("开机自启")
        {
            CheckOnClick = false,
            Checked = autoStartEnabled,
        };
        autoStartItem.Click += (_, _) => AutoStartChanged?.Invoke(!autoStartItem.Checked);
        _autoStartItem = autoStartItem;

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("设置…", null, (_, _) => SettingsRequested?.Invoke()));
        menu.Items.Add(_toggleItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, (_, _) => ExitRequested?.Invoke()));

        _notifyIcon = new NotifyIcon
        {
            Icon = CreateIcon(),
            Text = "EasyViewer — CPU/GPU 温度",
            Visible = true,
            ContextMenuStrip = menu,
        };

        // 左键单击 = 显示/隐藏任务栏条
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ToggleRequested?.Invoke();
        };
    }

    public void SetBarVisible(bool visible)
    {
        _barVisible = visible;
        _toggleItem.Text = visible ? "隐藏任务栏显示" : "显示任务栏显示";
    }

    public void SetAutoStart(bool enabled) => _autoStartItem.Checked = enabled;

    public void ShowBalloon(string title, string text)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);
        }
        catch
        {
            // 托盘提示失败不影响主流程
        }
    }

    /// <summary>程序内生成图标，避免额外资源文件（16×16 与 32×32 由系统缩放）。</summary>
    private static Icon CreateIcon()
    {
        var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            graphics.Clear(Color.Transparent);

            using var background = new SolidBrush(Color.FromArgb(255, 28, 28, 30));
            graphics.FillEllipse(background, 1, 1, 30, 30);

            using var ring = new Pen(Color.FromArgb(255, 255, 200, 60), 2f);
            graphics.DrawEllipse(ring, 2, 2, 28, 28);

            using var font = new Font("Segoe UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var foreground = new SolidBrush(Color.White);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
            };

            graphics.DrawString("T", font, foreground, new RectangleF(0, 0, 32, 33), format);
        }

        var handle = bitmap.GetHicon();
        return Icon.FromHandle(handle);
    }

    public void Dispose()
    {
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch
        {
            // 退出路径不抛异常
        }
    }
}
