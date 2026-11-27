using System.Runtime.InteropServices;
using static CopilotBrake.NativeMethods;

namespace CopilotBrake;

/// <summary>
/// M2：常驻托盘，识别 Copilot 聊天输入框，滚轮切档位，验证"命中判定"是否准确、
/// 是否干扰日常滚轮。默认不吞滚轮。
/// </summary>
internal sealed class BrakeApp : IDisposable
{
    private const uint TrayIconId = 1;
    private const uint PollTimerId = 1;
    private const int PollIntervalMs = 50;
    private const uint WM_APPLY_WHEEL = WM_APP + 2;

    private ContextMenuStrip? _trayMenu;

    private const int WheelDeltaPerLevel = 120;

    /// <summary>草稿内容稳定这么久才认为用户已停笔，可以补写指令。</summary>
    private const int CommitIdleMs = 900;

    /// <summary>四档对应 100/300/500/1000 字；-1 表示「执行」档，不加任何限制。</summary>
    private static readonly int[] Levels = [100, 300, 500, 1000];

    private readonly WndProcDelegate _windowProcedure;
    private readonly IntPtr _handle;
    private readonly ChatInputTracker _tracker = new();
    private readonly MouseHook _hook;
    private readonly CandidateWindow _candidates = new();

    /// <summary>滚动停止这么久才真正写入，把一次连续滚动合并成一次写入。</summary>
    private const int CommitDebounceMs = 250;
    private const int WheelBurstGapMs = 600;

    private bool _interceptWheel = true;
    private bool _trayAdded;
    private int _interceptCount;
    private string _lastTip = string.Empty;

    /// <summary>已生效档位下标；-1 表示「执行」档（不刹车）。只在主线程读写。</summary>
    private int _levelIndex = -1;

    private int _wheelRemainder;
    private long _lastWheelTick;
    private IntPtr _gestureWindow;
    private int? _queuedLevel;
    private bool _queuedByClick;

    /// <summary>合并窗口到期时间：到点后才把累积的步数写进草稿。</summary>
    private long _commitDueTick;

    /// <summary>已发出但还没回结果的写入目标档位。</summary>
    private int? _inflightLevel;

    /// <summary>本次写入的触发原因，只用于日志措辞。</summary>
    private string _writeReason = "滚轮切档";

    private long _lastHookLogTick;
    private int _lastLoggedInterceptCount;

    /// <summary>组字中暂存的档位；输入法组字结束后自动补写并清空。空草稿不暂存。</summary>
    private int? _pendingLevel;

    /// <summary>上一次写入判定的草稿空状态：已知为空时滚轮不预览新档位。</summary>
    private bool _draftKnownEmpty;

    /// <summary>
    /// 草稿空状态是否已经确认过。初始为 false：在真正读到一次草稿之前，
    /// 不能假定它非空——否则用户在空草稿上第一次滚轮就会看到候选条闪出来。
    /// </summary>
    private bool _draftEmptyKnown;

    /// <summary>滚轮刚切了档，候选条等这次探测结果再画：空草稿不该闪条子。</summary>
    private bool _previewOnProbe;

    private long _lastProbeTick = long.MinValue / 2;
    private int _lastBodyLength = -1;
    private long _lastBodyChangeTick;

    public BrakeApp()
    {
        _windowProcedure = WindowProcedure;

        var instance = GetModuleHandle(null);
        var windowClass = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_windowProcedure),
            hInstance = instance,
            lpszClassName = "CopilotBrakeMain",
        };
        RegisterClassEx(ref windowClass);

        _handle = CreateWindowEx(
            0, "CopilotBrakeMain", "Copilot 刹车片", WS_POPUP,
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);

        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("创建主窗口失败。");
        }

        _hook = new MouseHook { WheelHandler = OnWheel };
        _candidates.SlotClicked = SelectLevel;
    }

    public int Run()
    {
        _tracker.Start();

        if (!_hook.Install())
        {
            Log.Write("警告：全局钩子未安装，命中检测将不可用。");
        }

        AddTrayIcon();
        SetTimer(_handle, (UIntPtr)PollTimerId, PollIntervalMs, IntPtr.Zero);
        Log.Write("M2 已启动：识别输入框并滚轮切档，默认拦截输入框内滚轮。");

        while (true)
        {
            var result = GetMessage(out var message, IntPtr.Zero, 0, 0);
            if (result <= 0)
            {
                break;
            }

            var menuMessage = Message.Create(message.hwnd, (int)message.message, unchecked((IntPtr)message.wParam), message.lParam);
            if (Application.FilterMessage(ref menuMessage)) continue;

            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        return 0;
    }

    private IntPtr WindowProcedure(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case WM_TRAYICON:
                var mouseMessage = (int)(lParam.ToInt64() & 0xFFFF);
                if (mouseMessage == WM_RBUTTONUP)
                {
                    ShowMenu();
                }
                else if (mouseMessage == WM_LBUTTONUP)
                {
                    ShowMenu();
                }

                return IntPtr.Zero;

            case WM_TIMER:
                Poll();
                return IntPtr.Zero;

            case WM_APPLY_WHEEL:
                ApplyWheel((int)wParam.ToInt64(), lParam);
                return IntPtr.Zero;

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return DefWindowProc(hWnd, message, wParam, lParam);
        }
    }

    /// <summary>
    /// 钩子回调：只做常量时间判断，命中就投递消息并吞掉滚轮。
    /// 绝不在回调里做 UI 自动化，否则会超过低级钩子超时导致被系统移除。
    /// </summary>
    private bool OnWheel(MSLLHOOKSTRUCT data)
    {
        var foreground = GetForegroundWindow();
        var snapshot = _tracker.ForWindow(foreground);
        var overInput = snapshot is not null && snapshot.Bounds.Contains(data.pt.X, data.pt.Y);

        // 鼠标落在候选条上也算命中：用户把鼠标移上去准备点击时，滚轮仍应能切档。
        if (!_interceptWheel || snapshot is null ||
            (!overInput && !_candidates.ContainsPoint(data.pt.X, data.pt.Y)))
        {
            return false;
        }

        var delta = -(int)(short)(data.mouseData >> 16);
        if (delta == 0 || !PostMessage(_handle, WM_APPLY_WHEEL, delta, foreground))
        {
            return false;
        }

        _interceptCount++;
        return true;
    }

    private void ApplyWheel(int delta, IntPtr window)
    {
        if (!_interceptWheel || window != GetForegroundWindow())
        {
            return;
        }

        ResetGestureForWindow(window);
        var now = Environment.TickCount64;
        if (now - _lastWheelTick >= WheelBurstGapMs ||
            (_wheelRemainder != 0 && Math.Sign(_wheelRemainder) != Math.Sign(delta)))
        {
            _wheelRemainder = 0;
        }

        _lastWheelTick = now;
        _wheelRemainder += delta;
        var steps = _wheelRemainder / WheelDeltaPerLevel;
        _wheelRemainder %= WheelDeltaPerLevel;
        if (steps != 0)
        {
            var baseline = _inflightLevel ?? _levelIndex;
            var target = DraftWriter.CycleIndex(_queuedLevel ?? baseline, steps);
            _queuedLevel = target == baseline ? null : target;
            _queuedByClick = false;
        }

        if (!_queuedByClick)
        {
            _commitDueTick = now + CommitDebounceMs;
        }

        // 已知草稿为空时不预览：档位不会生效，预览只会闪一下再退回。
        // 但“非空”这个判断来自上一次写入结果，用户随时可能把草稿删空，
        // 过期状态直接画条子就会在空草稿上闪一下（用户明确反馈过）。
        // 所以先投一次探测，用真实的草稿内容决定画不画。
        if (!_draftKnownEmpty)
        {
            _previewOnProbe = true;
            if (!_tracker.BeginProbe())
            {
                _previewOnProbe = false;
                ShowCandidates();
            }
        }
    }

    /// <summary>鼠标点击候选条某一格：直接切到该档位（不循环，点哪就是哪）。</summary>
    private void SelectLevel(int levelIndex)
    {
        ResetGestureForWindow(GetForegroundWindow());
        _wheelRemainder = 0;
        _queuedLevel = levelIndex;
        _queuedByClick = true;
        _commitDueTick = 0;
        FlushSelection();
        if (!_draftKnownEmpty)
        {
            ShowCandidates();
        }
    }

    /// <summary>发出一次绝对档位写入；已有请求在飞时返回 false。</summary>
    private bool StartWrite(int levelIndex, string reason)
    {
        if (!_tracker.BeginApplyLevel(levelIndex))
        {
            return false;
        }

        _inflightLevel = levelIndex;
        _writeReason = reason;
        return true;
    }

    private void FlushSelection()
    {
        if (_queuedLevel is not { } target || _inflightLevel.HasValue ||
            Environment.TickCount64 < _commitDueTick || _gestureWindow != GetForegroundWindow())
        {
            return;
        }

        if (StartWrite(target, _queuedByClick ? "点击选档" : "滚轮切档"))
        {
            _queuedLevel = null;
            _queuedByClick = false;
        }
    }

    private void ResetGestureForWindow(IntPtr window)
    {
        if (_gestureWindow != window)
        {
            _gestureWindow = window;
            _queuedLevel = null;
            _queuedByClick = false;
            _wheelRemainder = 0;
            _commitDueTick = 0;
        }
    }

    /// <summary>
    /// 组字中暂缓的档位，等输入法组字结束后补写到末尾。
    /// 用“内容稳定一段时间未变化”判定用户已停笔，避免打断输入法组词。
    /// </summary>
    private void TryCommitPending()
    {
        if (!_pendingLevel.HasValue)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (_queuedLevel.HasValue || now < _commitDueTick || _inflightLevel.HasValue || now - _lastProbeTick < 300)
        {
            return;
        }

        _lastProbeTick = now;

        // 只投递探测，不等待：结果在 Poll 的 OnProbe 里处理。
        _tracker.BeginProbe();
    }

    /// <summary>把 UIA 线程已经完成的请求全部取回并处理。绝不阻塞。</summary>
    private void DrainCompleted()
    {
        while (_tracker.TryTakeCompleted(out var completed))
        {
            if (completed.IsProbe)
            {
                OnProbe(completed.Probe);
            }
            else
            {
                OnWritten(completed.Write);
            }
        }
    }

    /// <summary>处理一次写入结果。</summary>
    private void OnWritten(WriteResult result)
    {
        var target = _inflightLevel ?? _levelIndex;
        _inflightLevel = null;
        var reason = _writeReason;

        switch (result.Outcome)
        {
            case WriteOutcome.Written:
                _levelIndex = result.Level is null ? -1 : Array.IndexOf(Levels, result.Level.Value);
                _pendingLevel = null;
                _draftKnownEmpty = false;
                _draftEmptyKnown = true;
                Log.Write($"{reason} → {DescribeLevel()}。");
                break;

            case WriteOutcome.Empty:
                // 草稿为空：没有东西可改，不换档也不暂存。档位只在真正写进草稿后才生效。
                _draftKnownEmpty = true;
                _draftEmptyKnown = true;
                Log.Write($"[空草稿] 无内容可写，档位保持 {DescribeLevel()}。");
                break;

            case WriteOutcome.Unconfirmed:
                // 按键没写进草稿，或者写完没读回预期内容：草稿可能处于残缺状态。
                // 这时候绝不能把档位记下来，否则下一次会基于错内容继续累加。
                Log.Write($"{reason}：未确认写入，档位保持 {DescribeLevel()}。");
                break;

            case WriteOutcome.Composing:
                // 输入法在组字：此刻注入按键会把候选窗锚点打乱，档位先存着。
                _levelIndex = target;
                _pendingLevel = target >= 0 ? target : null;
                _draftKnownEmpty = false;
                Log.Write($"[组字中] 输入法候选串未提交，档位 {DescribeLevel()} 暂缓写入。");
                break;

            case WriteOutcome.NoFocus:
                Log.Write($"{reason}：输入框没有键盘焦点，跳过写入。");
                break;
        }

        ShowCandidates();
    }

    /// <summary>处理一次探测结果，决定暂存档位是否可以落地。</summary>
    private void OnProbe(ChatInputTracker.DraftProbe probe)
    {
        // 滚轮预览等这次探测：以真实草稿内容为准，空草稿就不画条子。
        if (_previewOnProbe)
        {
            _previewOnProbe = false;
            if (probe.Exists)
            {
                _draftEmptyKnown = true;
                _draftKnownEmpty = probe.IsEmpty;
            }

            if (_draftKnownEmpty)
            {
                _candidates.Hide();
            }
            else
            {
                ShowCandidates();
            }
        }

        if (_pendingLevel is not { } pending || _queuedLevel.HasValue ||
            Environment.TickCount64 < _commitDueTick || _inflightLevel.HasValue)
        {
            return;
        }

        var text = probe.Text;
        if (text is null || text.Trim().Length == 0 || !probe.HasFocus || !probe.CaretAtEnd)
        {
            // 光标不在末尾时绝不落地：用户正在中间改字，Ctrl+End 会把人拽走。
            _lastBodyLength = -1;
            return;
        }

        var now = Environment.TickCount64;
        if (text.Length != _lastBodyLength)
        {
            _lastBodyLength = text.Length;
            _lastBodyChangeTick = now;
            return;
        }

        if (now - _lastBodyChangeTick < CommitIdleMs)
        {
            return;
        }

        _lastBodyLength = -1;
        StartWrite(pending, "落地");
    }

    private void ShowCandidates()
    {
        // 草稿为空、或还没确认过空状态时都不预览：
        // 空草稿写不进去，条子只会闪一下再退回；状态未知时画出来也可能是一次误闪。
        // 这里必须自己判，不能只靠调用点——OnWritten 收到 Empty 后也会走到这里。
        if (!_draftEmptyKnown || _draftKnownEmpty)
        {
            _candidates.Hide();
            return;
        }

        var snapshot = _tracker.ForWindow(GetForegroundWindow());
        if (snapshot is null)
        {
            return;
        }

        var shown = _queuedLevel ?? _inflightLevel ?? _levelIndex;
        _candidates.Show(snapshot.Bounds, shown, _queuedLevel.HasValue || _inflightLevel.HasValue || _pendingLevel.HasValue);
    }

    private void Poll()
    {
        var foreground = GetForegroundWindow();
        ResetGestureForWindow(foreground);
        DrainCompleted();

        var snapshot = _tracker.ForWindow(foreground);
        if (snapshot is null)
        {
            _candidates.Hide();
            UpdateTrayTip($"识别到 {_tracker.Current.Count} 个输入框，当前窗口无");
            return;
        }

        UpdateTrayTip($"已锁定 {snapshot.Bounds.Width}x{snapshot.Bounds.Height}，档位 {DescribeLevel()}");

        FlushSelection();
        TryCommitPending();

        var now = Environment.TickCount64;
        if (_interceptCount != _lastLoggedInterceptCount && now - _lastHookLogTick >= 400)
        {
            _lastHookLogTick = now;
            _lastLoggedInterceptCount = _interceptCount;
            Log.Write($"[钩子] 命中累计 {_interceptCount}");
        }

        // 鼠标停在输入框内或候选条上时都保持显示；否则收起。
        // 候选条在输入框上方，鼠标移上去时已经离开输入框，不特判就永远点不到。
        GetCursorPos(out var cursor);
        var overInput = snapshot.Bounds.Contains(cursor.X, cursor.Y);
        if (!overInput && !_candidates.ContainsPoint(cursor.X, cursor.Y))
        {
            _candidates.Hide();
        }
        else
        {
            _candidates.UpdateHover(cursor.X, cursor.Y);
        }
    }

    private string DescribeLevel()
        => _levelIndex < 0 ? "执行（不刹车）" : $"{Levels[_levelIndex]} 字";

    private IntPtr _trayIcon;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);

    private void AddTrayIcon()
    {
        var lightTaskbar = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "SystemUsesLightTheme", 0) is 1;
        using var bitmap = BrakeArtwork.Render(lightTaskbar ? "brake-tray-dark.svg" : "brake-tray-light.svg");
        _trayIcon = bitmap.GetHicon();
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _handle,
            uID = TrayIconId,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _trayIcon,
            szTip = "Copilot 刹车片 M1",
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };

        _trayAdded = Shell_NotifyIcon(NIM_ADD, ref data);
        if (!_trayAdded)
        {
            Log.Write("添加托盘图标失败。");
        }
    }

    private void UpdateTrayTip(string tip)
    {
        if (!_trayAdded || tip == _lastTip)
        {
            return;
        }

        _lastTip = tip;
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _handle,
            uID = TrayIconId,
            uFlags = NIF_TIP,
            szTip = $"Copilot 刹车片 M1\n{tip}",
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private void ShowMenu()
    {
        if (_trayMenu is { Visible: true })
        {
            _trayMenu.Close();
            return;
        }

        var snapshot = _tracker.ForWindow(GetForegroundWindow());
        var menu = new ContextMenuStrip
        {
            Renderer = new ToolStripProfessionalRenderer(new BrakeMenuColors()),
            BackColor = SettingsForm.Surface,
            ForeColor = SettingsForm.Ink,
            ShowImageMargin = false,
        };
        _trayMenu = menu;
        menu.Closed += (_, _) =>
        {
            _trayMenu = null;
            menu.BeginInvoke(new Action(menu.Dispose));
        };

        var status = snapshot is null ? "当前未识别输入框" : $"已锁定 {snapshot.Bounds.Width} × {snapshot.Bounds.Height}";
        menu.Items.Add(new ToolStripLabel($"{status}  ·  {DescribeLevel()}")
        {
            ForeColor = Color.FromArgb(183, 174, 182),
            Margin = new Padding(9, 6, 9, 5),
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("设置…", null, (_, _) => ShowSettings());
        var intercept = new ToolStripMenuItem("输入框内滚轮切档") { Checked = _interceptWheel };
        intercept.Click += (_, _) =>
        {
            _interceptWheel = !_interceptWheel;
            Log.Write($"拦截滚轮：{(_interceptWheel ? "开" : "关")}");
        };
        menu.Items.Add(intercept);
        menu.Items.Add("打开日志", null, (_, _) => OpenLog());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => DestroyWindow(_handle));

        GetCursorPos(out var cursor);
        SetForegroundWindow(_handle);
        menu.Show(new Point(cursor.X, cursor.Y), ToolStripDropDownDirection.AboveLeft);
    }

    private sealed class BrakeMenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => SettingsForm.Surface;
        public override Color MenuBorder => SettingsForm.Edge;
        public override Color MenuItemBorder => SettingsForm.Edge;
        public override Color MenuItemSelected => Color.FromArgb(61, 48, 53);
        public override Color SeparatorDark => SettingsForm.Edge;
        public override Color SeparatorLight => SettingsForm.Surface;
        public override Color CheckBackground => Color.FromArgb(66, 43, 42);
        public override Color CheckSelectedBackground => SettingsForm.Accent;
    }

    private SettingsForm? _settings;

    private void ShowSettings()
    {
        if (_settings is not null)
        {
            _settings.Activate();
            return;
        }

        _candidates.Hide();
        using var settings = new SettingsForm(_candidates);
        _settings = settings;
        try { settings.ShowDialog(); }
        finally { _settings = null; }
    }

    private static void OpenLog()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CopilotBrake", "m1.log");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, string.Empty);
        }

        ShellExecute(IntPtr.Zero, "open", path, null, null, 1);
    }

    public void Dispose()
    {
        _trayMenu?.Dispose();
        KillTimer(_handle, (UIntPtr)PollTimerId);
        _hook.Dispose();
        _tracker.Dispose();
        _candidates.Dispose();

        if (_trayAdded)
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _handle,
                uID = TrayIconId,
            };
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _trayAdded = false;
        }

        if (_trayIcon != IntPtr.Zero)
        {
            DestroyIcon(_trayIcon);
            _trayIcon = IntPtr.Zero;
        }

        if (_handle != IntPtr.Zero)
        {
            DestroyWindow(_handle);
        }

        // 保持窗口过程委托存活到销毁之后。
        GC.KeepAlive(_windowProcedure);
    }
}
