using System;
using System.Runtime.InteropServices;

namespace EasyViewer;

/// <summary>
/// AppBar 封装：把一块矩形区域注册给系统，系统会把它从「工作区」里扣除，
/// 最大化窗口不会再覆盖它。
///
/// 用途：Win11 的任务栏内部由系统排版，第三方无法在其中“预留位置”；
/// 要让显示条不被任务栏里的窗口按钮盖住，只能让显示条离开任务栏，
/// 在任务栏上方占一条高度，并注册为 AppBar。
/// </summary>
internal sealed class TaskbarAppBar : IDisposable
{
    private const int AbmNew = 0x00000000;
    private const int AbmRemove = 0x00000001;
    private const int AbmQueryPos = 0x00000002;
    private const int AbmSetPos = 0x00000003;
    private const int AbeBottom = 3;

    private readonly IntPtr _hwnd;
    private bool _registered;

    public TaskbarAppBar(IntPtr hwnd) => _hwnd = hwnd;

    /// <summary>当前占用的矩形（物理像素）。</summary>
    public Native.RECT ReservedRect { get; private set; }

    public bool Register()
    {
        if (_registered) return true;

        var data = NewData();
        _registered = Native.SHAppBarMessage(AbmNew, ref data) != IntPtr.Zero;
        Log.Write($"[AppBar] ABM_NEW -> {_registered}");
        return _registered;
    }

    /// <summary>
    /// 在屏幕底部申请一条 height 高的区域。系统会把它排在其他底部 AppBar（任务栏）之上。
    /// </summary>
    public bool Reserve(int height)
    {
        if (!_registered) return false;

        var screenWidth = Native.GetSystemMetrics(Native.SM_CXSCREEN);
        var screenHeight = Native.GetSystemMetrics(Native.SM_CYSCREEN);

        var data = NewData();
        data.uEdge = AbeBottom;
        data.rc = new Native.RECT
        {
            Left = 0,
            Top = Math.Max(0, screenHeight - height),
            Right = screenWidth,
            Bottom = screenHeight,
        };

        var query = Native.SHAppBarMessage(AbmQueryPos, ref data);

        // ABE_BOTTOM 的标准做法：以系统调整后的 bottom 为基准向上量出高度。
        // 直接提交原矩形会被任务栏顶掉（实测被压成高度 0）。
        data.rc.Top = data.rc.Bottom - height;

        var set = Native.SHAppBarMessage(AbmSetPos, ref data);

        ReservedRect = data.rc;
        Log.Write($"[AppBar] QUERYPOS={query} SETPOS={set} rect=({data.rc.Left},{data.rc.Top},{data.rc.Right},{data.rc.Bottom})");
        return data.rc.Bottom > data.rc.Top;
    }

    private Native.APPBARDATA NewData() => new()
    {
        cbSize = Marshal.SizeOf<Native.APPBARDATA>(),
        hWnd = _hwnd,
    };

    public void Dispose()
    {
        if (!_registered) return;

        var data = NewData();
        Native.SHAppBarMessage(AbmRemove, ref data);
        _registered = false;
        Log.Write("[AppBar] ABM_REMOVE");
    }
}
