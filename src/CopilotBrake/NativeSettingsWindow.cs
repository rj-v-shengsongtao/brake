using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using static CopilotBrake.NativeMethods;

namespace CopilotBrake;

/// <summary>
/// 外观设置面板的原生等效实现。
/// 原 WinForms 版（SettingsForm）在 AOT 下不可编译，这里用 P/Invoke + GDI+ 重画：
/// 同样的布局、同样的配色、同样的试档预览，不引入 WinForms。
/// </summary>
internal sealed class NativeSettingsWindow : IDisposable
{
    internal static readonly Color Surface = Color.FromArgb(27, 26, 29);
    internal static readonly Color Ink = Color.FromArgb(241, 235, 239);
    internal static readonly Color Accent = Color.FromArgb(255, 151, 127);
    internal static readonly Color Edge = Color.FromArgb(92, 78, 86);

    private const int Width = 532;
    private const int Height = 372;
    private const int CornerRadius = 8;
    private static readonly UIntPtr AnimationTimerId = (UIntPtr)2;

    private const int ArrowCursor = 32512;
    private const int HtCaption = 2;

    private static WndProcDelegate? s_windowProcedure;
    private static NativeSettingsWindow? s_current;

    private readonly CandidateWindow _owner;
    private readonly CandidateWindow _preview = new(previewOnly: true);
    private IntPtr _handle;
    private int _level = 1;
    private int _hovered = -1;

    private NativeSettingsWindow(CandidateWindow owner)
    {
        _owner = owner;
        _preview.SetPalette(owner.PaletteIndex);
        _preview.SetMotion(owner.MotionIndex);
        _preview.PreviewLevel(_level, animate: false);
    }

    // ---- 布局（与 WinForms 版一一对应） ----

    private static readonly Rectangle CloseRect = new(476, 20, 32, 32);
    private static readonly Rectangle StageRect = new(24, 65, 484, 88);
    private static readonly Rectangle PreviousRect = new(64, 93, 32, 32);
    private static readonly Rectangle NextRect = new(436, 93, 32, 32);
    private static readonly Rectangle HeadingRect = new(24, 20, 436, 32);
    private static readonly Rectangle PaletteLabelRect = new(24, 173, 160, 22);
    private static readonly Rectangle MotionLabelRect = new(24, 266, 160, 22);
    private static readonly Rectangle DoneRect = new(432, 335, 76, 27);

    private static Rectangle PaletteRect(int index) => new(24 + index * 97, 199, 94, 46);

    private static Rectangle MotionRect(int index) => new(24 + index * 81, 292, index == 4 ? 160 : 77, 32);

    /// <summary>模态打开设置面板：阻塞到用户关闭为止，与 ShowDialog 行为一致。</summary>
    public static void Run(CandidateWindow owner)
    {
        if (s_current is not null)
        {
            SetForegroundWindow(s_current._handle);
            return;
        }

        var window = new NativeSettingsWindow(owner);
        s_current = window;
        try
        {
            if (!window.Create())
            {
                return;
            }

            window.Loop();
        }
        finally
        {
            window.Dispose();
            s_current = null;
        }
    }

    private bool Create()
    {
        var instance = GetModuleHandle(null);
        s_windowProcedure ??= WindowProcedure;

        var windowClass = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_windowProcedure),
            hInstance = instance,
            hCursor = LoadCursor(IntPtr.Zero, (IntPtr)ArrowCursor),
            lpszClassName = "CopilotBrakeSettings",
        };
        RegisterClassEx(ref windowClass);

        var x = (GetSystemMetrics(0) - Width) / 2;
        var y = (GetSystemMetrics(1) - Height) / 2;

        // 必须带 WS_EX_LAYERED：普通（非分层）popup 窗口移动或销毁时，
        // 系统不会重绘它下方的桌面，于是旧位置留下一块图案，就是"残影"。
        // 分层窗口交给 DWM 合成，移动/关闭都由桌面合成器负责清场，
        // 候选条（CandidateWindow）一直是这么做的，所以从来不残影。
        _handle = CreateWindowEx(
            WS_EX_LAYERED, "CopilotBrakeSettings", "刹车片 · 外观设置", WS_POPUP,
            x, y, Width, Height, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);

        if (_handle == IntPtr.Zero)
        {
            Log.Write("创建设置窗口失败。");
            return false;
        }

        // 全不透明，只为拿到 DWM 合成路径。
        SetLayeredWindowAttributes(_handle, 0, 255, LWA_ALPHA);

        // redraw 传 true：让区域生效时立刻重绘，否则边缘可能留一次旧的直角色块。
        var region = CreateRoundRectRgn(0, 0, Width + 1, Height + 1, CornerRadius * 2, CornerRadius * 2);
        if (region != IntPtr.Zero && SetWindowRgn(_handle, region, true) == 0)
        {
            DeleteObject(region);
        }

        ShowWindow(_handle, SW_SHOW);
        SetForegroundWindow(_handle);
        SetFocus(_handle);
        return true;
    }

    /// <summary>模态消息循环：窗口销毁即返回。</summary>
    private void Loop()
    {
        while (IsWindow(_handle))
        {
            var result = GetMessage(out var message, IntPtr.Zero, 0, 0);
            if (result <= 0)
            {
                break;
            }

            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
    }

    private static IntPtr WindowProcedure(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (s_current is not { } window)
        {
            return DefWindowProc(hWnd, message, wParam, lParam);
        }

        switch (message)
        {
            case WM_ERASEBKGND:
                // 背景由 WM_PAINT 全量覆盖，这里直接返回 1 抑制系统擦除，
                // 既避免闪白也避免与双缓冲打架。
                return (IntPtr)1;

            case WM_PAINT:
                window.Paint(hWnd);
                return IntPtr.Zero;

            case WM_EXITSIZEMOVE:
                // 拖动结束再整窗重画一次，防止移动过程中留下的条带。
                RedrawWindow(hWnd, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwUpdateNow | RdwAllChildren);
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
                window.Click(lParam);
                return IntPtr.Zero;

            case WM_MOUSEMOVE:
                window.MoveHover(lParam);
                return IntPtr.Zero;

            case WM_MOUSEWHEEL:
                window.Wheel(wParam);
                return IntPtr.Zero;

            case WM_KEYDOWN:
                // Esc 或回车都关闭，和原 CancelButton/AcceptButton 一致。
                if ((int)wParam.ToInt64() is 0x1B or 0x0D)
                {
                    DestroyWindow(hWnd);
                }

                return IntPtr.Zero;

            case WM_TIMER:
                if (wParam.ToInt64() == (long)AnimationTimerId.ToUInt64())
                {
                    window.Tick();
                }

                return IntPtr.Zero;

            case WM_CLOSE:
                DestroyWindow(hWnd);
                return IntPtr.Zero;

            case WM_DESTROY:
                KillTimer(hWnd, AnimationTimerId);
                window._handle = IntPtr.Zero;
                return IntPtr.Zero;

            default:
                return DefWindowProc(hWnd, message, wParam, lParam);
        }
    }

    private void Click(IntPtr lParam)
    {
        var x = (short)(lParam.ToInt64() & 0xFFFF);
        var y = (short)(lParam.ToInt64() >> 16);
        var point = new Point(x, y);

        // 标题栏拖动：只有顶部一条可拖，避免拖到内容区。
        if (y < 60 && !CloseRect.Contains(point) && !PreviousRect.Contains(point) && !NextRect.Contains(point))
        {
            ReleaseCapture();
            SendMessage(_handle, 0x00A1, (IntPtr)HtCaption, IntPtr.Zero);
            return;
        }

        if (CloseRect.Contains(point) || DoneRect.Contains(point))
        {
            DestroyWindow(_handle);
            return;
        }

        if (PreviousRect.Contains(point))
        {
            Step(-1);
            return;
        }

        if (NextRect.Contains(point))
        {
            Step(1);
            return;
        }

        for (var index = 0; index < CandidateWindow.PaletteNames.Length; index++)
        {
            if (PaletteRect(index).Contains(point))
            {
                _owner.SetPalette(index);
                _preview.SetPalette(index);
                InvalidateRect(_handle, IntPtr.Zero, false);
                return;
            }
        }

        for (var index = 0; index < CandidateWindow.MotionNames.Length; index++)
        {
            if (MotionRect(index).Contains(point))
            {
                _owner.SetMotion(index);
                _preview.SetMotion(index);
                Step(_level >= 2 ? -1 : 1);
                return;
            }
        }
    }

    private void Wheel(IntPtr wParam)
    {
        // WM_MOUSEWHEEL 的 lParam 是屏幕坐标，得换算回窗口坐标才能判断在不在预览区。
        GetCursorPos(out var cursor);
        GetWindowRect(_handle, out var bounds);
        if (!StageRect.Contains(new Point(cursor.X - bounds.Left, cursor.Y - bounds.Top)))
        {
            return;
        }

        var delta = (short)(wParam.ToInt64() >> 16);
        Step(delta > 0 ? -1 : 1);
    }

    private void MoveHover(IntPtr lParam)
    {
        var x = (short)(lParam.ToInt64() & 0xFFFF);
        var y = (short)(lParam.ToInt64() >> 16);
        var hovered = HitTest(new Point(x, y));
        if (_hovered == hovered)
        {
            return;
        }

        _hovered = hovered;
        InvalidateRect(_handle, IntPtr.Zero, false);
    }

    /// <summary>可高亮的元素编号：100+ 是配色格，200+ 是动效格，其余是固定按钮。</summary>
    private static int HitTest(Point point)
    {
        if (CloseRect.Contains(point))
        {
            return 1;
        }

        if (DoneRect.Contains(point))
        {
            return 2;
        }

        if (PreviousRect.Contains(point))
        {
            return 3;
        }

        if (NextRect.Contains(point))
        {
            return 4;
        }

        for (var index = 0; index < CandidateWindow.PaletteNames.Length; index++)
        {
            if (PaletteRect(index).Contains(point))
            {
                return 100 + index;
            }
        }

        for (var index = 0; index < CandidateWindow.MotionNames.Length; index++)
        {
            if (MotionRect(index).Contains(point))
            {
                return 200 + index;
            }
        }

        return -1;
    }

    private void Step(int delta)
    {
        _level = DraftWriter.CycleIndex(_level, delta);
        _preview.PreviewLevel(_level);
        SetTimer(_handle, AnimationTimerId, 15, IntPtr.Zero);
        InvalidateRect(_handle, IntPtr.Zero, false);
    }

    private void Tick()
    {
        InvalidateRect(_handle, IntPtr.Zero, false);
        if (!_preview.PreviewAnimating)
        {
            KillTimer(_handle, AnimationTimerId);
        }
    }

    private void Paint(IntPtr hWnd)
    {
        var paint = BeginPaint(hWnd, out var paintStruct);
        if (paint == IntPtr.Zero)
        {
            return;
        }

        try
        {
            using var target = Graphics.FromHdc(paint);
            using var buffer = BufferedGraphicsManager.Current.Allocate(target, new Rectangle(0, 0, Width, Height));
            var graphics = buffer.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            // 这个 SolidBrush 原来没释放：hover 时 15ms 一帧重绘，会持续泄漏 GDI+ 对象。
            using (var background = new SolidBrush(Surface))
            {
                graphics.FillRectangle(background, 0, 0, Width, Height);
            }

            using (var edge = new Pen(Edge))
            {
                graphics.DrawRoundedRectangle(edge, new RectangleF(0.5f, 0.5f, Width - 1, Height - 1),
                    new SizeF(CornerRadius, CornerRadius));
            }

            using (var heading = new Font("Microsoft YaHei UI", 21, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var ink = new SolidBrush(Ink))
            {
                graphics.DrawString("外观设置", heading, ink, HeadingRect.Left, HeadingRect.Top + 2);
            }

            DrawButton(graphics, CloseRect, "×", _hovered == 1);
            DrawButton(graphics, DoneRect, "完成", _hovered == 2);
            DrawButton(graphics, PreviousRect, "‹", _hovered == 3);
            DrawButton(graphics, NextRect, "›", _hovered == 4);

            // 预览区：深底 + 真实候选条绘制，居中显示。
            using (var stage = new SolidBrush(Color.FromArgb(22, 21, 24)))
            {
                graphics.FillRoundedRectangle(stage, StageRect, new SizeF(CornerRadius, CornerRadius));
            }

            var state = graphics.Save();
            graphics.TranslateTransform(
                StageRect.Left + (StageRect.Width - CandidateWindow.PanelWidth) / 2f,
                StageRect.Top + (StageRect.Height - CandidateWindow.PanelHeight) / 2f);
            _preview.DrawPanel(graphics);
            graphics.Restore(state);

            using (var label = new Font("Microsoft YaHei UI", 12, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var ink = new SolidBrush(Ink))
            {
                graphics.DrawString("配色", label, ink, PaletteLabelRect.Left, PaletteLabelRect.Top);
                graphics.DrawString("切档动效", label, ink, MotionLabelRect.Left, MotionLabelRect.Top);
            }

            using (var text = new Font("Microsoft YaHei UI", 12, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                for (var index = 0; index < CandidateWindow.PaletteNames.Length; index++)
                {
                    DrawChoice(graphics, text, PaletteRect(index), CandidateWindow.PaletteNames[index],
                        selected: _owner.PaletteIndex == index, hovered: _hovered == 100 + index,
                        swatches: CandidateWindow.PaletteColors(index));
                }

                for (var index = 0; index < CandidateWindow.MotionNames.Length; index++)
                {
                    DrawChoice(graphics, text, MotionRect(index), CandidateWindow.MotionNames[index],
                        selected: _owner.MotionIndex == index, hovered: _hovered == 200 + index, swatches: null);
                }
            }

            buffer.Render(target);
        }
        finally
        {
            EndPaint(hWnd, ref paintStruct);
        }
    }

    private static void DrawButton(Graphics graphics, Rectangle bounds, string text, bool hovered)
    {
        var fill = hovered ? Color.FromArgb(66, 43, 42) : Color.FromArgb(46, 41, 46);
        using (var brush = new SolidBrush(fill))
        {
            graphics.FillRoundedRectangle(brush, bounds, new SizeF(5, 5));
        }

        using (var edge = new Pen(hovered ? Accent : Edge))
        {
            graphics.DrawRoundedRectangle(edge, bounds, new SizeF(5, 5));
        }

        using var font = new Font("Microsoft YaHei UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using var ink = new SolidBrush(Ink);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };
        graphics.DrawString(text, font, ink, bounds, format);
    }

    private static void DrawChoice(Graphics graphics, Font font, Rectangle bounds, string name, bool selected,
        bool hovered, (Color Limit, Color Run)? swatches)
    {
        var fill = selected ? Color.FromArgb(66, 43, 42) : hovered ? Color.FromArgb(50, 46, 52) : Color.FromArgb(39, 36, 41);
        using (var brush = new SolidBrush(fill))
        {
            graphics.FillRoundedRectangle(brush, bounds, new SizeF(5, 5));
        }

        using (var edge = new Pen(selected ? Accent : Color.FromArgb(78, 70, 77)))
        {
            graphics.DrawRoundedRectangle(edge, bounds, new SizeF(5, 5));
        }

        using var ink = new SolidBrush(Ink);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = swatches.HasValue ? StringAlignment.Far : StringAlignment.Center,
        };

        var textBounds = bounds;
        if (swatches.HasValue)
        {
            textBounds = new Rectangle(bounds.Left, bounds.Top, bounds.Width, bounds.Height - 5);
        }

        graphics.DrawString(name, font, ink, textBounds, format);

        if (swatches is { } colors)
        {
            // 两个小圆点代表该配色下的「限制色 / 放行色」，与 WinForms 版位置一致。
            var diameter = bounds.Height * .19f;
            var center = bounds.Left + bounds.Width / 2f;
            var top = bounds.Top + diameter;
            using var limit = new SolidBrush(colors.Limit);
            using var run = new SolidBrush(colors.Run);
            graphics.FillEllipse(limit, center - diameter * 1.2f, top, diameter, diameter);
            graphics.FillEllipse(run, center + diameter * .2f, top, diameter, diameter);
        }
    }

    public void Dispose()
    {
        _preview.Dispose();
        if (_handle != IntPtr.Zero)
        {
            DestroyWindow(_handle);
            _handle = IntPtr.Zero;
        }

        GC.KeepAlive(s_windowProcedure);
    }

    [DllImport("user32.dll", EntryPoint = "SetFocus")]
    private static extern IntPtr SetFocus(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr window, uint colorKey, byte alpha, int flags);

    private const uint RdwInvalidate = 0x0001;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr window, IntPtr rect, IntPtr region, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out RECT bounds);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
