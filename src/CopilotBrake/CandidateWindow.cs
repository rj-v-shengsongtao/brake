using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using static CopilotBrake.NativeMethods;

namespace CopilotBrake;

/// <summary>
/// 输入法风格的候选条：横向五格（执行 + 四档），当前档高亮。
/// 不抢焦点（WS_EX_NOACTIVATE），但可鼠标点击选档。
/// </summary>
internal sealed class CandidateWindow : IDisposable
{
    internal const int PanelWidth = 310;
    internal const int PanelHeight = 40;
    private const int GearWidth = 40;
    private const int GearHeight = 28;
    private const int SlotLeft = 56;
    private const int SlotWidth = 44;
    private const int SlotHeight = 30;
    private const int DividerWidth = 5;
    private const int CornerRadius = 8;
    private const byte Alpha = 242;
    private const int ArrowCursor = 32512;
    private const int HandCursor = 32649;
    private const uint WmSetCursor = 0x0020;
    private const int HitTestClient = 1;

    /// <summary>箭头与手形光标：手形只给可点击的档位格子。</summary>
    private static readonly IntPtr ArrowHandle = LoadCursor(IntPtr.Zero, (IntPtr)ArrowCursor);
    private static readonly IntPtr HandHandle = LoadCursor(IntPtr.Zero, (IntPtr)HandCursor);
    private static readonly UIntPtr SlideTimerId = (UIntPtr)1;

    private static readonly string[] Labels = ["100", "300", "500", "1000"];
    internal static readonly string[] MotionNames = ["粘滞虫", "果冻态", "赛博线框", "磁吸卡扣", "粘滞虫 + 磁吸卡扣"];
    internal static readonly string[] PaletteNames = ["珊瑚薄荷", "冰蓝青柠", "琥珀湖青", "莓粉雾蓝", "翡翠晴蓝"];
    private static readonly int[] MotionDurations = [210, 230, 190, 190, 240];
    private static readonly (Color Limit, Color Run)[] Palettes =
    [
        (Color.FromArgb(255, 151, 127), Color.FromArgb(165, 231, 199)),
        (Color.FromArgb(137, 201, 255), Color.FromArgb(189, 231, 167)),
        (Color.FromArgb(255, 202, 117), Color.FromArgb(133, 221, 214)),
        (Color.FromArgb(247, 167, 206), Color.FromArgb(167, 220, 244)),
        (Color.FromArgb(103, 219, 157), Color.FromArgb(139, 199, 255)),
    ];

    private static WndProcDelegate? s_windowProcedure;

    /// <summary>候选条是单例，静态窗口过程通过它回调实例方法。</summary>
    private static CandidateWindow? s_current;

    private readonly IntPtr _handle;
    private readonly Bitmap _gearSheet = BrakeArtwork.Render("brake-gears.svg");
    private int _selected = -1;
    private int _hovered = -1;
    private bool _pending;
    private bool _visible;
    private bool _sliding;
    private RectangleF _slideFrom;
    private long _slideStart;
    private bool _shortTransition;
    private int _direction;

    public int MotionIndex { get; private set; }
    public int PaletteIndex { get; private set; } = Array.IndexOf(PaletteNames, "翡翠晴蓝");
    private int MotionDuration => MotionDurations[MotionIndex];

    public void SetMotion(int index)
    {
        StopSlide();
        MotionIndex = index;
        if (_handle != IntPtr.Zero) InvalidateRect(_handle, IntPtr.Zero, false);
    }

    public void SetPalette(int index)
    {
        PaletteIndex = index;
        if (_handle != IntPtr.Zero) InvalidateRect(_handle, IntPtr.Zero, false);
    }

    internal static (Color Limit, Color Run) PaletteColors(int index) => Palettes[index];

    internal bool PreviewAnimating => _sliding && Environment.TickCount64 - _slideStart < MotionDuration;

    internal void PreviewLevel(int selected, bool animate = true)
    {
        UpdateSelection(selected, animate);
    }

    /// <summary>用户点击某一格时回调，参数为档位下标（-1 表示执行档）。</summary>
    public Action<int>? SlotClicked { get; set; }

    /// <summary>
    /// 候选条当前屏幕矩形，供钩子线程只读判断鼠标是否落在条上。
    /// 四个字段分别读写，最多造成一帧误判，不会越界。
    /// </summary>
    private volatile int _hitLeft;
    private volatile int _hitTop;
    private volatile int _hitRight;
    private volatile int _hitBottom;

    /// <summary>纵向锚点：记住输入框底边与对应的窗口 Y，底边不变就不挪。</summary>
    private int _anchorBottom = int.MinValue;
    private int _anchorY = int.MinValue;

    public CandidateWindow() : this(false) { }

    internal CandidateWindow(bool previewOnly)
    {
        if (previewOnly) return;
        s_current = this;
        var instance = GetModuleHandle(null);
        s_windowProcedure ??= WindowProcedure;

        var windowClass = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_windowProcedure),
            hInstance = instance,
            hCursor = ArrowHandle,
            lpszClassName = "CopilotBrakeCandidates",
        };
        RegisterClassEx(ref windowClass);

        _handle = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
            "CopilotBrakeCandidates", string.Empty, WS_POPUP,
            0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);

        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("创建候选条窗口失败。");
        }

        SetLayeredWindowAttributes(_handle, 0, Alpha, LWA_ALPHA);
        var region = CreateRoundRectRgn(0, 0, PanelWidth + 1, PanelHeight + 1, CornerRadius * 2, CornerRadius * 2);
        if (region != IntPtr.Zero && SetWindowRgn(_handle, region, false) == 0)
        {
            DeleteObject(region);
        }
    }

    /// <summary>
    /// 显示候选条并高亮指定档位（-1 表示“不限制”）。
    /// <paramref name="pending"/> 为 true 表示档位已选定但草稿还是空的，尚未写入。
    /// </summary>
    public void Show(RECT inputBounds, int selected, bool pending = false)
    {
        var appearanceChanged = _selected != selected || _pending != pending;
        UpdateSelection(selected, _visible);
        _pending = pending;
        var width = PanelWidth;
        var height = PanelHeight;

        // 水平锚定右边缘：输入框宽度不变，这个位置天然稳定。
        var x = Math.Max(4, Math.Min(inputBounds.Right - width, ScreenWidth - width - 4));

        // 聊天输入框会随草稿变长向上生长（底边不动），所以纵向锚定底边：
        // 底边没变就沿用上次的纵向位置，切档位时条不会跟着上下来回跳。
        int y;
        if (_anchorBottom == inputBounds.Bottom && _anchorY != int.MinValue)
        {
            y = _anchorY;
        }
        else
        {
            var above = inputBounds.Top - height - 6;
            y = above >= 4
                ? above
                : Math.Min(inputBounds.Bottom + 6, ScreenHeight - height - 4);
            y = Math.Max(4, Math.Min(y, ScreenHeight - height - 4));
            _anchorBottom = inputBounds.Bottom;
            _anchorY = y;
        }

        var moved = _hitLeft != x || _hitTop != y || _hitRight != x + width || _hitBottom != y + height;
        if (moved)
        {
            MoveWindow(_handle, x, y, width, height, false);
            _hitLeft = x;
            _hitTop = y;
            _hitRight = x + width;
            _hitBottom = y + height;
        }

        if (!_visible)
        {
            ShowWindow(_handle, SW_SHOWNOACTIVATE);
            _visible = true;
            appearanceChanged = true;
        }

        if (moved || appearanceChanged)
        {
            InvalidateRect(_handle, IntPtr.Zero, false);
        }
    }

    private void UpdateSelection(int selected, bool animate)
    {
        if (!animate) StopSlide();
        if (animate && _selected != selected)
        {
            var now = Environment.TickCount64;
            _slideFrom = HighlightFrame(now).Bounds;
            _slideStart = now;
            _direction = Math.Sign(selected - _selected);
            _shortTransition = Math.Abs(selected - _selected) > 1 ||
                Math.Abs(Center(_slideFrom) - Center(SlotBounds(selected + 1))) > (SlotWidth + DividerWidth) * 1.7f;
            _sliding = _handle == IntPtr.Zero || SetTimer(_handle, SlideTimerId, 15, IntPtr.Zero) != UIntPtr.Zero;
        }

        _selected = selected;
    }

    public void Hide()
    {
        if (!_visible)
        {
            return;
        }

        ShowWindow(_handle, SW_HIDE);
        _visible = false;

        // 光标还停在格子上就恢复箭头，免得条子收走后鼠标仍是手形。
        if (_hovered >= 0)
        {
            SetCursor(ArrowHandle);
        }

        _hovered = -1;
        StopSlide();
    }

    private readonly record struct MotionFrame(RectangleF Bounds, float Opacity = 1, float Flow = 0);

    private MotionFrame HighlightFrame(long now)
    {
        RectangleF target = SlotBounds(_selected + 1);
        if (!_sliding)
        {
            return new(target);
        }

        var progress = Math.Clamp((now - _slideStart) / (float)MotionDuration, 0, 1);
        if (progress >= 1) return new(target);

        if (MotionIndex == 1)
        {
            var pressed = Scale(target, 1.22f, .59f);
            var rebound = Scale(target, .91f, 1.13f);
            return new(progress < .30f ? Tween(Scale(target, .82f, 1.08f), pressed, progress / .30f)
                : progress < .66f ? Tween(pressed, rebound, (progress - .30f) / .36f)
                : Tween(rebound, target, (progress - .66f) / .34f));
        }

        if (MotionIndex == 2)
        {
            var width = Math.Max(3, target.Width * Ease(progress));
            return new(new RectangleF(_direction > 0 ? target.Left : target.Right - width, target.Top, width, target.Height));
        }

        var overshoot = target;
        overshoot.Offset(_direction * 9, 0);
        if (_shortTransition)
        {
            return new(Tween(Scale(target, .38f, .88f), target, Ease(progress)), .4f + .6f * Ease(progress));
        }

        if (MotionIndex == 3)
        {
            return new(progress < .58f ? Tween(_slideFrom, overshoot, Ease(progress / .58f))
                : Tween(overshoot, target, (progress - .58f) / .42f));
        }

        var stretched = _direction > 0
            ? RectangleF.FromLTRB(Math.Max(_slideFrom.Left, target.Left - SlotWidth), target.Top, target.Right, target.Bottom)
            : RectangleF.FromLTRB(target.Left, target.Top, Math.Min(_slideFrom.Right, target.Right + SlotWidth), target.Bottom);
        if (stretched.Width < target.Width) stretched = target;
        if (progress < .38f) return new(Tween(_slideFrom, stretched, Ease(progress / .38f)), Flow: Ease(progress / .24f > 1 ? 1 : progress / .24f));
        if (MotionIndex == 0)
        {
            var settle = (progress - .38f) / .62f;
            return new(Tween(stretched, target, settle * settle), Flow: 1 - Ease(settle));
        }

        return new(progress < .72f ? Tween(stretched, overshoot, (progress - .38f) / .34f)
            : Tween(overshoot, target, (progress - .72f) / .28f), Flow: Math.Max(0, 1 - (progress - .38f) / .34f));
    }

    private static void AddHighlightPath(GraphicsPath path, MotionFrame frame, int direction, bool outline)
    {
        var bounds = frame.Bounds;
        if (frame.Flow <= 0)
        {
            var radius = Math.Min(outline ? 4 : 7, bounds.Width / 2);
            path.AddRoundedRectangle(bounds, new SizeF(radius, radius));
            return;
        }

        var width = bounds.Width;
        var height = bounds.Height;
        var flow = frame.Flow;
        PointF Point(float along, float down) => new(direction > 0 ? bounds.Left + along : bounds.Right - along, bounds.Top + down);
        var rear = Point(7, 0);
        var trough = Point(width * .55f, height * .65f * flow);
        var shoulder = Point(width - 7, height * .48f * flow);
        var tip = Point(width, 7 + height * .56f * flow);
        var toe = Point(width - 7, height);
        var heel = Point(7, height);
        var back = Point(0, 7);
        path.AddBezier(rear, Point(width * .32f, 0), Point(width * .36f, height * .65f * flow), trough);
        path.AddBezier(trough, Point(width * .72f, height * .65f * flow), Point(width - 15, height * .38f * flow), shoulder);
        path.AddBezier(shoulder, Point(width - 3, shoulder.Y - bounds.Top + 2 * flow), Point(width, tip.Y - bounds.Top - 4), tip);
        path.AddBezier(tip, Point(width, height - 3), Point(width - 3, height), toe);
        path.AddLine(toe, heel);
        path.AddBezier(heel, Point(3, height), Point(0, height - 3), Point(0, height - 7));
        path.AddLine(Point(0, height - 7), back);
        path.AddBezier(back, Point(0, 3), Point(3, 0), rear);
        path.CloseFigure();
    }

    private static float Center(RectangleF bounds) => bounds.Left + bounds.Width / 2;

    private static float Ease(float fraction) => 1 - (1 - fraction) * (1 - fraction);

    private static RectangleF Scale(RectangleF bounds, float width, float height)
        => new(bounds.X + bounds.Width * (1 - width) / 2, bounds.Y + bounds.Height * (1 - height) / 2,
            bounds.Width * width, bounds.Height * height);

    private static RectangleF Tween(RectangleF from, RectangleF target, float fraction)
        => new(from.X + (target.X - from.X) * fraction, from.Y + (target.Y - from.Y) * fraction,
            from.Width + (target.Width - from.Width) * fraction, from.Height + (target.Height - from.Height) * fraction);

    private void StopSlide()
    {
        if (_sliding)
        {
            if (_handle != IntPtr.Zero) KillTimer(_handle, SlideTimerId);
            _sliding = false;
        }
    }

    private void TickSlide()
    {
        if (!_sliding)
        {
            return;
        }

        if (Environment.TickCount64 - _slideStart >= MotionDuration)
        {
            StopSlide();
        }

        InvalidateRect(_handle, IntPtr.Zero, false);
    }

    private static int ScreenWidth => GetSystemMetrics(0);
    private static int ScreenHeight => GetSystemMetrics(1);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr window, ref POINT point);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    private static IntPtr WindowProcedure(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == 0x000F) // WM_PAINT
        {
            s_current?.Paint(hWnd);
            return IntPtr.Zero;
        }

        if (msg == WmSetCursor)
        {
            // 只接管客户区：鼠标压在可点的档位格子上显示手形，其余（齿轮、单位、边距）保持箭头。
            if ((lParam.ToInt64() & 0xFFFF) == HitTestClient && s_current is not null)
            {
                s_current.ApplyCursor(hWnd);
                return (IntPtr)1;
            }

            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        if (msg == WM_LBUTTONDOWN)
        {
            s_current?.ClickAt(lParam);
            return IntPtr.Zero;
        }

        if (msg == WM_TIMER && wParam.ToInt64() == (long)SlideTimerId.ToUInt64())
        {
            s_current?.TickSlide();
            return IntPtr.Zero;
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>鼠标是否落在候选条上（含已隐藏时一律为 false）。</summary>
    public bool ContainsPoint(int x, int y)
        => _visible && x >= _hitLeft && x < _hitRight && y >= _hitTop && y < _hitBottom;

    public void UpdateHover(int x, int y)
    {
        var hovered = ContainsPoint(x, y) ? SlotAt(x - _hitLeft, y - _hitTop) : -1;
        if (_hovered != hovered)
        {
            _hovered = hovered;

            // 轮询兜底：鼠标快速掠过时 WM_SETCURSOR 可能来不及发，这里补一次。
            SetCursor(hovered >= 0 ? HandHandle : ArrowHandle);
            InvalidateRect(_handle, IntPtr.Zero, false);
        }
    }

    /// <summary>按当前鼠标位置设置光标：档位格子上是手形，其余是箭头。</summary>
    private void ApplyCursor(IntPtr hWnd)
    {
        if (!GetCursorPos(out var point) || !ScreenToClient(hWnd, ref point))
        {
            SetCursor(ArrowHandle);
            return;
        }

        SetCursor(SlotAt(point.X, point.Y) >= 0 ? HandHandle : ArrowHandle);
    }

    /// <summary>把点击位置换算成格子：0 是执行档，1~4 对应 100/300/500/1000。</summary>
    private static int SlotAt(int x, int y)
    {
        for (var slot = 0; slot <= Labels.Length; slot++)
        {
            if (SlotBounds(slot).Contains(x, y))
            {
                return slot;
            }
        }

        return -1;
    }

    private static Rectangle SlotBounds(int slot)
        => new(SlotLeft + slot * SlotWidth + (slot == 0 ? 0 : DividerWidth), (PanelHeight - SlotHeight) / 2, SlotWidth, SlotHeight);

    private void ClickAt(IntPtr lParam)
    {
        // lParam 低 16 位是客户区 X（有符号），高 16 位是 Y。
        var x = (short)(lParam.ToInt64() & 0xFFFF);
        var y = (short)(lParam.ToInt64() >> 16);
        var slot = SlotAt(x, y);
        if (slot < 0)
        {
            return;
        }

        // 格子 0 是执行档，对应档位下标 -1。
        SlotClicked?.Invoke(slot - 1);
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
            using var buffer = BufferedGraphicsManager.Current.Allocate(target, new Rectangle(0, 0, PanelWidth, PanelHeight));
            DrawPanel(buffer.Graphics);
            buffer.Render(target);
        }
        finally
        {
            EndPaint(hWnd, ref paintStruct);
        }
    }

    internal void DrawPanel(Graphics graphics)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        var panel = new Rectangle(0, 0, PanelWidth, PanelHeight);
        using var surface = new LinearGradientBrush(panel, Color.FromArgb(45, 42, 48), Color.FromArgb(35, 33, 38), LinearGradientMode.Vertical);
        graphics.FillRectangle(surface, panel);
        using var edge = new Pen(_selected < 0 ? Color.FromArgb(64, 76, 71) : Color.FromArgb(77, 65, 71));
        graphics.DrawRoundedRectangle(edge, new RectangleF(0.5f, 0.5f, PanelWidth - 1, PanelHeight - 1), new SizeF(CornerRadius, CornerRadius));

        var gearColumn = _selected < 0 ? 0 : Labels.Length - _selected;
        var gearRow = _pending ? GearHeight : 0;
        var gearBounds = new Rectangle(7, 6, GearWidth, GearHeight);
        graphics.DrawImage(_gearSheet, gearBounds,
            new Rectangle(gearColumn * GearWidth, gearRow, GearWidth, GearHeight), GraphicsUnit.Pixel);

        using var chinese = new Font("Microsoft YaHei UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        using var brand = new Font("Microsoft YaHei UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);
        using var unit = new Font("Microsoft YaHei UI", 10, FontStyle.Regular, GraphicsUnit.Pixel);
        using var digit = new Font("Bahnschrift", 14, FontStyle.Regular, GraphicsUnit.Pixel);
        using var activeDigit = new Font("Bahnschrift", 17, FontStyle.Bold, GraphicsUnit.Pixel);
        using var inactive = new SolidBrush(Color.FromArgb(222, 216, 223));
        var palette = Palettes[PaletteIndex];
        var accent = _selected < 0 ? palette.Run : palette.Limit;
        using var unitInk = new SolidBrush(Color.FromArgb(170, 166, 175));
        using var activeInk = new SolidBrush(Color.FromArgb(36, 26, 29));
        using var accentInk = new SolidBrush(accent);
        using var hover = new SolidBrush(Color.FromArgb(63, 59, 65));
        using var divider = new Pen(Color.FromArgb(91, 83, 93));
        var dividerX = SlotBounds(0).Right + DividerWidth / 2;
        graphics.DrawLine(divider, dividerX, 13, dividerX, 26);

        if (_hovered >= 0 && _hovered != _selected + 1)
        {
            graphics.FillRoundedRectangle(hover, SlotBounds(_hovered), new SizeF(7, 7));
        }

        using var pill = new GraphicsPath();
        var frame = HighlightFrame(Environment.TickCount64);
        var outline = MotionIndex == 2;
        AddHighlightPath(pill, frame, _direction, outline);
        using var highlight = new SolidBrush(Color.FromArgb(outline ? 38 : (int)(255 * frame.Opacity), accent));
        graphics.FillPath(highlight, pill);
        if (outline)
        {
            using var stroke = new Pen(accent, 1.25f);
            graphics.DrawPath(stroke, pill);
        }

        using var glyphs = new GraphicsPath();
        for (var slot = 0; slot <= Labels.Length; slot++)
        {
            var active = slot == _selected + 1;
            var font = slot == 0 ? (active ? brand : chinese) : (active ? activeDigit : digit);
            AddCenteredGlyphs(glyphs, slot == 0 ? "执行" : Labels[slot - 1], font, SlotBounds(slot));
        }

        graphics.FillPath(inactive, glyphs);
        var unclipped = graphics.Save();
        graphics.SetClip(pill, CombineMode.Intersect);
        if (outline || frame.Opacity >= .7f)
        {
            graphics.FillPath(outline ? accentInk : activeInk, glyphs);
        }
        graphics.Restore(unclipped);

        using var unitGlyph = new GraphicsPath();
        AddCenteredGlyphs(unitGlyph, "字", unit, new Rectangle(SlotBounds(Labels.Length).Right + 6, 0, 11, PanelHeight));
        graphics.FillPath(unitInk, unitGlyph);
    }

    private static void AddCenteredGlyphs(GraphicsPath target, string text, Font font, Rectangle bounds)
    {
        using var glyph = new GraphicsPath();
        glyph.AddString(text, font.FontFamily, (int)font.Style, font.Size, PointF.Empty, StringFormat.GenericTypographic);
        var ink = glyph.GetBounds();
        using var offset = new Matrix();
        offset.Translate(bounds.Left + (bounds.Width - ink.Width) / 2 - ink.Left,
            bounds.Top + (bounds.Height - ink.Height) / 2 - ink.Top);
        glyph.Transform(offset);
        target.AddPath(glyph, false);
    }

    public void Dispose()
    {
        StopSlide();
        _gearSheet.Dispose();
        if (s_current == this)
        {
            s_current = null;
        }

        if (_handle != IntPtr.Zero)
        {
            DestroyWindow(_handle);
        }
    }
}
