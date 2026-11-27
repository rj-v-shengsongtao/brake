using static CopilotBrake.NativeMethods;

namespace CopilotBrake;

/// <summary>
/// 全局低级鼠标钩子。回调只做常量时间的判断，绝不调用 UI 自动化，
/// 以免超过系统对低级钩子的超时限制导致钩子被静默移除。
/// </summary>
internal sealed class MouseHook : IDisposable
{
    private readonly LowLevelMouseProc _callback;
    private IntPtr _handle;

    public MouseHook()
    {
        // 必须持有委托引用，否则会被 GC 回收导致回调崩溃。
        _callback = OnMouseEvent;
    }

    /// <summary>返回 true 表示吞掉该滚轮事件。</summary>
    public Func<MSLLHOOKSTRUCT, bool>? WheelHandler { get; set; }

    public bool IsInstalled => _handle != IntPtr.Zero;

    public bool Install()
    {
        if (_handle != IntPtr.Zero)
        {
            return true;
        }

        _handle = SetWindowsHookEx(WH_MOUSE_LL, _callback, GetModuleHandle(null), 0);
        if (_handle == IntPtr.Zero)
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            Log.Write($"安装鼠标钩子失败，错误码 {error}。");
            return false;
        }

        Log.Write("鼠标钩子已安装。");
        return true;
    }

    private IntPtr OnMouseEvent(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && wParam.ToInt32() == WM_MOUSEWHEEL)
        {
            var handler = WheelHandler;
            if (handler is not null)
            {
                var data = System.Runtime.InteropServices.Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                if (handler(data))
                {
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_handle, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
