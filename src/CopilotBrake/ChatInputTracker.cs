using static CopilotBrake.NativeMethods;

namespace CopilotBrake;

/// <summary>缓存下来的聊天输入框位置。矩形是屏幕物理像素。</summary>
internal sealed class ChatInputSnapshot(IntPtr window, RECT bounds, string name)
{
    public IntPtr Window { get; } = window;
    public RECT Bounds { get; } = bounds;
    public string Name { get; } = name;

    public bool SameAs(ChatInputSnapshot? other)
        => other is not null
           && other.Window == Window
           && other.Bounds.Left == Bounds.Left
           && other.Bounds.Top == Bounds.Top
           && other.Bounds.Right == Bounds.Right
           && other.Bounds.Bottom == Bounds.Bottom;
}

/// <summary>
/// 后台线程用 UI 自动化定位 VS Code 的 Copilot 聊天输入框。
/// 只读：读取控件名与矩形，从不写入目标进程。
/// </summary>
internal sealed class ChatInputTracker : IDisposable
{
    /// <summary>
    /// 聊天输入框容器的 DOM 类名，与无障碍模式无关，所以屏幕阅读器
    /// 优化开关不开也能定位。
    /// </summary>
    private const string ChatInputContainerClass = "chat-input-container";

    private const int ContainerLookupDepth = 6;
    private const int UiaEditControlTypeId = 50004;
    private const int RefreshIntervalMs = 500;

    private static readonly string[] NameMarkers = ["聊天输入", "Chat input"];

    private readonly CancellationTokenSource _cancellation = new();
    private readonly object _gate = new();
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);

    /// <summary>无锁读取：钩子线程只读这个引用，绝不等待锁。</summary>
    private volatile ChatInputSnapshot[] _snapshotArray = [];

    // 请求/结果交换用 _gate 短锁：主线程只做字段搬运，持锁时间以微秒计。
    private UiRequest? _pending;
    private UiRequest? _completed;
    private bool _busy;

    private UiaElement? _foregroundElement;
    private bool _loggedFailure;
    private long _lastDiagnosticTick = long.MinValue / 2;

    public ChatInputTracker()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "CopilotBrake.UIA",
        };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>所有 VS Code 窗口里识别到的聊天输入框；为空表示没有。</summary>
    public IReadOnlyList<ChatInputSnapshot> Current => _snapshotArray;

    /// <summary>取指定窗口的输入框，用于匹配当前前台窗口。</summary>
    public ChatInputSnapshot? ForWindow(IntPtr window)
    {
        foreach (var snapshot in _snapshotArray)
        {
            if (snapshot.Window == window)
            {
                return snapshot;
            }
        }

        return null;
    }

    private enum RequestKind
    {
        Step,
        ApplyLevel,
        Probe,
    }

    private sealed class UiRequest(RequestKind kind, int value)
    {
        public RequestKind Kind { get; } = kind;
        public int Value { get; } = value;
        public WriteResult Result { get; set; } = new(WriteOutcome.Unsupported, null);
        public string? Text { get; set; }
        public bool HasFocus { get; set; }
        public bool CaretAtEnd { get; set; }
    }

    /// <summary>只读探测结果：草稿全文 + 是否持有焦点 + 光标是否在末尾。</summary>
    public readonly record struct DraftProbe(string? Text, bool HasFocus, bool CaretAtEnd)
    {
        public bool Exists => Text is not null;
        public bool IsEmpty => string.IsNullOrWhiteSpace(Text);
    }

    /// <summary>
    /// 投递一次写请求后立刻返回，不等结果。
    /// 之前这里是同步 Wait，主线程最多被卡 2.5 秒——窗口消息没人处理，
    /// 鼠标停在候选条上就会被系统判定“未响应”，光标转圈甚至崩溃。
    /// </summary>
    private bool Begin(RequestKind kind, int value)
    {
        lock (_gate)
        {
            if (_busy)
            {
                return false;
            }

            _busy = true;
            _pending = new UiRequest(kind, value);
        }

        _wake.Set();
        return true;
    }

    public bool BeginStep(int step) => Begin(RequestKind.Step, step);

    public bool BeginApplyLevel(int levelIndex) => Begin(RequestKind.ApplyLevel, levelIndex);

    public bool BeginProbe() => Begin(RequestKind.Probe, 0);

    /// <summary>一次已完成请求的对主线程投递结果。探测和写入合并在一个结构里。</summary>
    public readonly record struct UiCompleted(bool IsProbe, WriteResult Write, DraftProbe Probe);

    /// <summary>非阻塞取回已完成的请求；没有就返回 false。</summary>
    public bool TryTakeCompleted(out UiCompleted completed)
    {
        lock (_gate)
        {
            if (_completed is not { } request)
            {
                completed = default;
                return false;
            }

            _completed = null;
            completed = request.Kind == RequestKind.Probe
                ? new UiCompleted(true, default, new DraftProbe(request.Text, request.HasFocus, request.CaretAtEnd))
                : new UiCompleted(false, request.Result, default);
            return true;
        }
    }

    /// <summary>是否有请求在飞（不论读写）。</summary>
    public bool Busy
    {
        get
        {
            lock (_gate)
            {
                return _busy;
            }
        }
    }

    public void Start() => _thread.Start();

    private void Run()
    {
        CoInitializeEx(IntPtr.Zero, COINIT_MULTITHREADED);
        UiaAutomation? automation = null;
        try
        {
            automation = UiaAutomation.Create();
            while (!_cancellation.IsCancellationRequested)
            {
                // 请求优先处理：用户刚滚完，等待越短体感越好。
                UiRequest? request;
                lock (_gate)
                {
                    request = _pending;
                    _pending = null;
                }

                if (request is not null)
                {
                    try
                    {
                        switch (request.Kind)
                        {
                            case RequestKind.Step:
                                request.Result = DraftWriter.Step(_foregroundElement, request.Value);
                                Log.Write($"档位步进 {request.Value:+#;-#;0} → {request.Result.Level?.ToString() ?? "执行"}：{request.Result.Outcome}");
                                break;

                            case RequestKind.ApplyLevel:
                                request.Result = DraftWriter.ApplyLevel(_foregroundElement, request.Value);
                                Log.Write($"档位落地 → {request.Result.Level?.ToString() ?? "执行"}：{request.Result.Outcome}");
                                break;

                            case RequestKind.Probe:
                                request.HasFocus = DraftWriter.HasFocus(_foregroundElement);
                                request.Text = DraftWriter.ReadText(_foregroundElement);
                                request.CaretAtEnd = DraftWriter.IsCaretAtEnd(_foregroundElement);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        request.Result = new WriteResult(WriteOutcome.Unsupported, null);
                        Log.Write($"UI 请求异常：{ex.GetType().Name} {ex.Message}");
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            _completed = request;
                            _busy = false;
                        }
                    }
                }

                try
                {
                    Refresh(automation);
                    _loggedFailure = false;
                }
                catch (Exception ex)
                {
                    if (!_loggedFailure)
                    {
                        _loggedFailure = true;
                        Log.Write($"UIA 刷新失败：{ex.GetType().Name} {ex.Message}");
                    }
                }

                var wait = WaitHandle.WaitAny([_cancellation.Token.WaitHandle, _wake], RefreshIntervalMs);
                if (wait == 0)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"UIA 初始化失败：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            // COM 对象必须在本线程、在 CoUninitialize 之前释放。
            _foregroundElement?.Dispose();
            _foregroundElement = null;

            automation?.Dispose();
            CoUninitialize();
        }
    }

    private void Refresh(UiaAutomation automation)
    {
        // 滚轮和写入只对前台窗口生效，没必要遍历全部 VS Code 窗口。
        // 遍历多个窗口时 UIA 跨进程查询会明显拖慢刷新周期。
        var foreground = GetForegroundWindow();
        UiaElement? foregroundElement = null;
        ChatInputSnapshot? snapshot = null;

        if (foreground != IntPtr.Zero && IsWindowVisible(foreground))
        {
            GetWindowThreadProcessId(foreground, out var processId);
            var imagePath = GetProcessImagePath(processId);
            if (imagePath.EndsWith("Code.exe", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    snapshot = FindChatInput(automation, foreground, out foregroundElement);
                }
                catch (Exception ex)
                {
                    if (!_loggedFailure)
                    {
                        _loggedFailure = true;
                        Log.Write($"窗口识别失败：{ex.GetType().Name} {ex.Message}");
                    }
                }
            }
            else
            {
                Diagnose($"前台进程不是 VS Code：pid={processId} path=[{imagePath}]");
            }
        }
        else
        {
            Diagnose($"前台无效：hwnd=0x{foreground.ToInt64():X} visible={IsWindowVisible(foreground)}");
        }

        _foregroundElement?.Dispose();
        _foregroundElement = foregroundElement;
        Diagnose(snapshot is null ? "前台未命中输入框。" : $"前台命中 {snapshot.Bounds.Width}x{snapshot.Bounds.Height}。");
        Publish(snapshot is null ? [] : [snapshot]);
    }

    private ChatInputSnapshot? FindChatInput(UiaAutomation automation, IntPtr window, out UiaElement? element)
    {
        element = null;

        using var root = automation.ElementFromHandle(window);
        if (root is null)
        {
            Diagnose($"FindChatInput: ElementFromHandle 返回 null，hwnd=0x{window.ToInt64():X}");
            return null;
        }

        using var condition = automation.CreateIntPropertyCondition(
            UiaNative.ControlTypePropertyId, UiaEditControlTypeId);
        if (condition is null)
        {
            Diagnose("FindChatInput: CreateIntPropertyCondition 返回 null");
            return null;
        }

        using var matches = root.FindAll(UiaNative.TreeScopeDescendants, condition);
        if (matches is null)
        {
            Diagnose("FindChatInput: FindAll 返回 null");
            return null;
        }

        if (matches.Length == 0)
        {
            Diagnose($"FindChatInput: FindAll 长度 0，root-class={root.ClassName}");
            return null;
        }

        for (var index = 0; index < matches.Length; index++)
        {
            var candidate = matches.GetElement(index);
            if (candidate is null)
            {
                continue;
            }

            // 命中时要把 candidate 的所有权交出去，所以不能直接 using。
            var keep = false;
            try
            {
                var textBounds = candidate.BoundingRectangle;
                if (textBounds.IsEmpty)
                {
                    continue;
                }

                // 主判据：聊天输入框祖先里一定有 chat-input-container。
                // 编辑器是 editor-instance / pane-body，终端是 xterm-screen，
                // 聊天回复里的代码块是 chat-markdown-part，都不会误判。
                using var container = FindChatInputContainer(automation, candidate);
                if (container is not null)
                {
                    var containerBounds = container.BoundingRectangle;
                    if (!containerBounds.IsEmpty)
                    {
                        element = candidate;
                        keep = true;
                        return new ChatInputSnapshot(window, containerBounds, DescribeChatInput(candidate));
                    }
                }

                // 兜底：类名若变动，无障碍模式开启时名称仍含「聊天输入」。
                var name = candidate.Name;
                if (IsChatInputName(name))
                {
                    // 文本行本身很矮（约 20px），真正可点的输入框更大。
                    // 向上找宽度相近、高度合理的祖先容器，作为命中区域。
                    var bounds = ExpandToContainer(automation, candidate, textBounds);
                    element = candidate;
                    keep = true;
                    return new ChatInputSnapshot(window, bounds, name);
                }
            }
            finally
            {
                if (!keep)
                {
                    candidate.Dispose();
                }
            }
        }

        Diagnose($"FindChatInput: 遍历 {matches.Length} 个 Edit 均未命中聊天输入容器");
        return null;
    }

    /// <summary>
    /// 从输入控件向上找聊天输入容器。命中时把容器元素的所有权交给调用方，
    /// 未命中返回 null（沿途取的祖先引用都已释放）。
    /// </summary>
    private static UiaElement? FindChatInputContainer(UiaAutomation automation, UiaElement element)
    {
        var walker = automation.ControlViewWalker;
        UiaElement? current = null;

        try
        {
            var cursor = element;
            for (var depth = 0; depth < ContainerLookupDepth; depth++)
            {
                var parent = walker.GetParentElement(cursor);
                current?.Dispose();
                current = parent;
                if (current is null)
                {
                    return null;
                }

                if (current.ClassName.Contains(ChatInputContainerClass, StringComparison.OrdinalIgnoreCase))
                {
                    var found = current;
                    current = null;   // 所有权转给调用方
                    return found;
                }

                cursor = current;
            }

            return null;
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>日志描述：名称有意义就用名称，否则用固定标签。</summary>
    private static string DescribeChatInput(UiaElement element)
    {
        var name = element.Name;
        return !string.IsNullOrWhiteSpace(name) && IsChatInputName(name) ? name : "聊天输入（容器定位）";
    }

    /// <summary>从文本行向上找输入框容器，限制宽度与高度避免取到整个侧栏。</summary>
    private static RECT ExpandToContainer(UiaAutomation automation, UiaElement element, RECT textBounds)
    {
        var best = textBounds;
        var walker = automation.ControlViewWalker;
        UiaElement? current = null;

        try
        {
            var cursor = element;
            for (var depth = 0; depth < 6; depth++)
            {
                var parent = walker.GetParentElement(cursor);
                current?.Dispose();
                current = parent;
                if (current is null)
                {
                    break;
                }

                var candidate = current.BoundingRectangle;
                if (candidate.IsEmpty
                    || candidate.Width < textBounds.Width * 0.9
                    || candidate.Width > textBounds.Width * 1.6
                    || candidate.Height > 280
                    || candidate.Height < textBounds.Height)
                {
                    break;
                }

                best = candidate;
                cursor = current;
            }

            return best;
        }
        finally
        {
            current?.Dispose();
        }
    }

    private static bool IsChatInputName(string name)
    {
        foreach (var marker in NameMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>诊断日志限流：每 3 秒最多一条，便于定位问题又不刷屏。</summary>
    private void Diagnose(string message)
    {
        var now = Environment.TickCount64;
        if (now - _lastDiagnosticTick < 3000)
        {
            return;
        }

        _lastDiagnosticTick = now;
        Log.Write($"[诊断] {message}");
    }

    private void Publish(List<ChatInputSnapshot> snapshots)
    {
        var previous = _snapshotArray;
        var same = previous.Length == snapshots.Count;
        if (same)
        {
            for (var index = 0; index < snapshots.Count; index++)
            {
                if (!snapshots[index].SameAs(previous[index]))
                {
                    same = false;
                    break;
                }
            }
        }

        if (same)
        {
            return;
        }

        _snapshotArray = snapshots.ToArray();
        foreach (var snapshot in snapshots)
        {
            Log.Write($"输入框：{snapshot.Bounds.Left},{snapshot.Bounds.Top} {snapshot.Bounds.Width}x{snapshot.Bounds.Height} 「{snapshot.Name}」");
        }

        if (snapshots.Count == 0)
        {
            Log.Write("输入框：全部丢失");
        }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        if (_thread.IsAlive)
        {
            _thread.Join(1000);
        }

        // 元素的释放必须回到创建它的 UIA 线程；这里线程已经退出，
        // 只能在退出前释放，见 Run 的 finally。这一句是垫底清理。
        _foregroundElement = null;

        _cancellation.Dispose();
    }
}
