namespace CopilotBrake;

internal sealed class SettingsForm : Form
{
    internal static readonly Color Surface = Color.FromArgb(27, 26, 29);
    internal static readonly Color Ink = Color.FromArgb(241, 235, 239);
    internal static readonly Color Accent = Color.FromArgb(255, 151, 127);
    internal static readonly Color Edge = Color.FromArgb(92, 78, 86);
    private readonly CandidateWindow _preview = new(previewOnly: true);
    private readonly System.Windows.Forms.Timer _frames = new() { Interval = 15 };
    private readonly ToolTip _tips = new();
    private readonly PreviewSurface _stage;
    private int _level = 1;

    public SettingsForm(CandidateWindow candidate)
    {
        Text = "刹车片 · 外观设置";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(532, 372);
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Surface;
        ForeColor = Ink;
        Font = new Font("Microsoft YaHei UI", 9);

        _preview.SetPalette(candidate.PaletteIndex);
        _preview.SetMotion(candidate.MotionIndex);
        _preview.PreviewLevel(_level, animate: false);
        _stage = new PreviewSurface(_preview) { Bounds = new Rectangle(24, 65, 484, 88) };
        Controls.Add(_stage);
        _frames.Tick += (_, _) =>
        {
            _stage.Invalidate();
            if (!_preview.PreviewAnimating) _frames.Stop();
        };

        var heading = AddLabel("外观设置", 24, 20, 436, 32, 16);
        heading.MouseDown += DragHeader;
        MouseDown += DragHeader;
        var close = AddAction("×", "关闭外观设置", new Rectangle(476, 20, 32, 32), Close);
        Controls.Add(close);
        var previous = AddAction("‹", "试上一档", new Rectangle(0, 0, 32, 32), () => Step(-1));
        var next = AddAction("›", "试下一档", new Rectangle(0, 0, 32, 32), () => Step(1));
        _stage.Controls.AddRange([previous, next]);
        _stage.SizeChanged += (_, _) => ArrangeArrows(previous, next);
        ArrangeArrows(previous, next);
        _stage.MouseWheel += (_, args) => Step(args.Delta > 0 ? -1 : 1);

        AddLabel("配色", 24, 173, 160, 22);
        var paletteGroup = AddGroup("候选条配色", 199, 46);
        for (var index = 0; index < CandidateWindow.PaletteNames.Length; index++)
        {
            var palette = index;
            var choice = AddChoice(paletteGroup, CandidateWindow.PaletteNames[index], index, 0, 94, 46,
                candidate.PaletteIndex == index, swatches: CandidateWindow.PaletteColors(index));
            choice.CheckedChanged += (_, _) =>
            {
                if (!choice.Checked) return;
                candidate.SetPalette(palette);
                _preview.SetPalette(palette);
                _stage.Invalidate();
            };
        }

        AddLabel("切档动效", 24, 266, 160, 22);
        var motionGroup = AddGroup("切档动效", 292, 32);
        for (var index = 0; index < CandidateWindow.MotionNames.Length; index++)
        {
            var motion = index;
            var choice = AddChoice(motionGroup, CandidateWindow.MotionNames[index], index, 0, index == 4 ? 160 : 77, 32,
                candidate.MotionIndex == index);
            choice.CheckedChanged += (_, _) =>
            {
                if (!choice.Checked) return;
                candidate.SetMotion(motion);
                _preview.SetMotion(motion);
                Step(_level >= 2 ? -1 : 1);
            };
        }

        var done = AddAction("完成", "关闭设置", new Rectangle(432, 335, 76, 27), Close);
        Controls.Add(done);
        CancelButton = done;
    }

    private void Step(int delta)
    {
        _level = DraftWriter.CycleIndex(_level, delta);
        _preview.PreviewLevel(_level);
        _frames.Start();
        _stage.Invalidate();
    }

    private void ArrangeArrows(Control previous, Control next)
    {
        previous.Location = new Point(_stage.ClientSize.Width / 12, (_stage.ClientSize.Height - previous.Height) / 2);
        next.Location = new Point(_stage.ClientSize.Width - previous.Left - next.Width, previous.Top);
    }

    private Label AddLabel(string text, int left, int top, int width, int height, float size = 9)
    {
        var label = new Label
        {
            Text = text, Bounds = new Rectangle(left, top, width, height), TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font(Font.FontFamily, size, FontStyle.Bold),
        };
        Controls.Add(label);
        return label;
    }

    private void DragHeader(object? sender, MouseEventArgs args)
    {
        if (args.Button != MouseButtons.Left || (sender == this && args.Y >= 60 * DeviceDpi / 96)) return;
        ReleaseCapture();
        SendMessage(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero);
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        using var edge = new Pen(Edge);
        args.Graphics.DrawRectangle(edge, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private Panel AddGroup(string name, int top, int height)
    {
        var group = new Panel { AccessibleName = name, Bounds = new Rectangle(24, top, 484, height) };
        Controls.Add(group);
        return group;
    }

    private static RadioButton AddChoice(Panel group, string name, int index, int top, int width, int height, bool selected,
        (Color Limit, Color Run)? swatches = null)
    {
        var left = index * (swatches.HasValue ? 97 : 81);
        var option = new RadioButton
        {
            Appearance = Appearance.Button, Text = name, TextAlign = swatches.HasValue ? ContentAlignment.BottomCenter : ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(left, top, width, height), FlatStyle = FlatStyle.Flat, Checked = selected,
            Padding = swatches.HasValue ? new Padding(0, 0, 0, 5) : Padding.Empty, Cursor = Cursors.Hand,
        };
        void RefreshChoice()
        {
            option.BackColor = option.Checked ? Color.FromArgb(66, 43, 42) : Color.FromArgb(39, 36, 41);
            option.FlatAppearance.CheckedBackColor = option.BackColor;
            option.FlatAppearance.BorderColor = option.Checked ? Accent : Color.FromArgb(78, 70, 77);
            option.Invalidate();
        }
        option.CheckedChanged += (_, _) => RefreshChoice();
        if (swatches is { } colors)
        {
            option.Paint += (_, args) =>
            {
                args.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var diameter = option.Height * .19f;
                var center = option.Width / 2f;
                using var limit = new SolidBrush(colors.Limit);
                using var run = new SolidBrush(colors.Run);
                args.Graphics.FillEllipse(limit, center - diameter * 1.2f, diameter, diameter, diameter);
                args.Graphics.FillEllipse(run, center + diameter * .2f, diameter, diameter, diameter);
            };
        }
        RefreshChoice();
        group.Controls.Add(option);
        return option;
    }

    private Button AddAction(string text, string name, Rectangle bounds, Action action)
    {
        var button = new Button
        {
            Text = text, AccessibleName = name, Bounds = bounds, FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(46, 41, 46), Cursor = Cursors.Hand,
        };
        button.FlatAppearance.BorderColor = Edge;
        button.Click += (_, _) => action();
        _tips.SetToolTip(button, name);
        return button;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _frames.Dispose();
            _tips.Dispose();
            _preview.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class PreviewSurface(CandidateWindow preview) : Panel
    {
        protected override void OnPaint(PaintEventArgs args)
        {
            base.OnPaint(args);
            var scale = DeviceDpi / 96f;
            var graphics = args.Graphics;
            var state = graphics.Save();
            graphics.Clear(Color.FromArgb(22, 21, 24));
            graphics.TranslateTransform((Width - CandidateWindow.PanelWidth * scale) / 2, (Height - CandidateWindow.PanelHeight * scale) / 2);
            graphics.ScaleTransform(scale, scale);
            preview.DrawPanel(graphics);
            graphics.Restore(state);
        }

        protected override void OnHandleCreated(EventArgs args)
        {
            DoubleBuffered = true;
            base.OnHandleCreated(args);
        }
    }
}