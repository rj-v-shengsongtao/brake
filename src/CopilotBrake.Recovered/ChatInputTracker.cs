using System.Text;
using Interop.UIAutomationClient;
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
    private const int UiaBoundingRectanglePropertyId = 30001;
    private const int UiaControlTypePropertyId = 30003;
    private const int UiaNamePropertyId = 30005;
    private const int UiaHasKeyboardFocusPropertyId = 30008;
    private const int UiaClassNamePropertyId = 30012;
    private const int UiaEditControlTypeId = 50004;
    private const int UiaValuePatternId = 10002;
    private const int UiaTextPatternId = 10014;
    private const int RefreshIntervalMs = 500;

    /// <summary>
    /// 临时诊断开关：把容器内每个 Edit 的关键属性写进日志，用于判断容器定位是否选错了元素。
    /// 只读，不参与选取决策。问题定位后置 false 即可。
    /// </summary>
    private const bool EditDiagnostics = false;

    /// <summary>
    /// 聊天输入框容器的 DOM 类名。这个类名与 VS Code 的无障碍模式无关，
    /// 所以不管屏幕阅读器优化开没开都能定位。
    /// </summary>
    private const string ChatInputContainerClass = "chat-input-container";

    /// <summary>向上找容器的层数上限：Edit → monaco-editor → 容器，通常 2 层就够。</summary>
    private const int ContainerLookupDepth = 6;

    /// <summary>兜底判据：无障碍模式开启时控件名称会带上这些字样。</summary>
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

    private IUIAutomationElement? _foregroundElement;
    private bool _loggedFailure;
    private long _lastDiagnosticTick = long.MinValue / 2;
    private string? _lastEditReport;
    private long _lastEditReportTick = long.MinValue / 2;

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
    /// 鼠标停在候选条上就会被系统判定“未响应”，光标转圈。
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
        try
        {
            var automation = new CUIAutomation();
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
            CoUninitialize();
        }
    }

    private void Refresh(CUIAutomation automation)
    {
        // 滚轮和写入只对前台窗口生效，没必要遍历全部 VS Code 窗口。
        // 遍历多个窗口时 UIA 跨进程查询会明显拖慢刷新周期。
        var foreground = GetForegroundWindow();
        IUIAutomationElement? foregroundElement = null;
        ChatInputSnapshot? snapshot = null;
        var diagnosis = "无可见前台窗口";

        if (foreground != IntPtr.Zero && IsWindowVisible(foreground))
        {
            GetWindowThreadProcessId(foreground, out var processId);
            var imagePath = GetProcessImagePath(processId);
            diagnosis = imagePath.Length == 0 ? $"无法获取前台进程路径，PID={processId}" : "前台进程不是 VS Code";
            if (imagePath.EndsWith("Code.exe", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    snapshot = FindChatInput(automation, foreground, out foregroundElement, out diagnosis);
                }
                catch (Exception ex)
                {
                    diagnosis = $"UIA 查询异常：{ex.GetType().Name}";
                    if (!_loggedFailure)
                    {
                        _loggedFailure = true;
                        Log.Write($"窗口识别失败：{ex.GetType().Name} {ex.Message}");
                    }
                }
            }
        }

        _foregroundElement = foregroundElement;
        Diagnose(snapshot is null ? $"前台未命中输入框：{diagnosis}。" : $"前台命中 {snapshot.Bounds.Width}x{snapshot.Bounds.Height}。");
        Publish(snapshot is null ? [] : [snapshot]);
    }

    private ChatInputSnapshot? FindChatInput(CUIAutomation automation, IntPtr window, out IUIAutomationElement? element, out string diagnosis)
    {
        element = null;
        diagnosis = "UIA 无前台窗口根节点";
        var root = automation.ElementFromHandle(window);
        if (root is null)
        {
            return null;
        }

        var condition = automation.CreatePropertyCondition(UiaControlTypePropertyId, UiaEditControlTypeId);
        var matches = root.FindAll(TreeScope.TreeScope_Descendants, condition);
        var editCount = matches?.Length ?? 0;
        if (matches is null || editCount == 0)
        {
            diagnosis = "UIA 未返回 Edit 控件";
            return null;
        }

        // 诊断只记录、不参与决策：遍历全部 Edit 把它们的关键属性写进日志，
        // 但胜出者仍然是「按索引顺序第一个命中判据的元素」，与加诊断前完全一致。
        var report = EditDiagnostics ? new StringBuilder() : null;
        var chosen = -1;
        IUIAutomationElement? chosenElement = null;
        RECT chosenBounds = default;
        string? chosenName = null;

        for (var index = 0; index < editCount; index++)
        {
            var candidate = matches.GetElement(index);
            if (candidate is null)
            {
                report?.AppendLine($"  #{index} 元素为空");
                continue;
            }

            var rawRectangle = candidate.GetCurrentPropertyValue(UiaBoundingRectanglePropertyId) as double[];
            var hasBounds = rawRectangle is { Length: 4 };
            var textBounds = hasBounds ? ToRect(rawRectangle!) : default;

            report?.AppendLine($"  #{index} {DescribeEdit(candidate, textBounds, hasBounds)}");

            if (!hasBounds || textBounds.IsEmpty)
            {
                continue;
            }

            if (chosen >= 0)
            {
                // 已经有胜出者：继续遍历只为把其余 Edit 的属性也记进诊断。
                continue;
            }

            // 主判据：聊天输入框的祖先里一定有 chat-input-container。
            // 编辑器是 editor-instance / pane-body，终端是 xterm-screen，
            // 聊天回复里的代码块是 chat-markdown-part，都不会误判。
            // 类名来自 DOM，不受无障碍模式影响，容器矩形就是命中区域。
            if (TryFindChatInputContainer(automation, candidate, out var containerBounds))
            {
                chosen = index;
                chosenElement = candidate;
                chosenBounds = containerBounds;
                chosenName = DescribeChatInput(candidate);
                continue;
            }

            // 兜底：万一以后类名变了，无障碍模式开启时名称里还有「聊天输入」。
            var name = candidate.GetCurrentPropertyValue(UiaNamePropertyId) as string;
            if (name is not null && IsChatInputName(name))
            {
                // 文本行本身很矮（约 20px），真正可点的输入框更大。
                // 向上找宽度相近、高度合理的祖先容器，作为命中区域。
                chosen = index;
                chosenElement = candidate;
                chosenBounds = ExpandToContainer(automation, candidate, textBounds);
                chosenName = name;
            }
        }

        if (report is not null)
        {
            DiagnoseEdits(report.ToString(), chosen);
        }

        if (chosenElement is not null)
        {
            element = chosenElement;
            return new ChatInputSnapshot(window, chosenBounds, chosenName!);
        }

        diagnosis = $"UIA 返回 {editCount} 个 Edit，均不在聊天输入容器内";
        return null;
    }

    /// <summary>从输入控件向上找聊天输入容器，用它的矩形当命中区域。</summary>
    private static bool TryFindChatInputContainer(CUIAutomation automation, IUIAutomationElement element, out RECT bounds)
    {
        bounds = default;
        var walker = automation.ControlViewWalker;
        var current = element;

        for (var depth = 0; depth < ContainerLookupDepth; depth++)
        {
            var parent = walker.GetParentElement(current);
            if (parent is null)
            {
                return false;
            }

            var className = parent.GetCurrentPropertyValue(UiaClassNamePropertyId) as string;
            if (className is not null && className.Contains(ChatInputContainerClass, StringComparison.OrdinalIgnoreCase))
            {
                if (parent.GetCurrentPropertyValue(UiaBoundingRectanglePropertyId) is not double[] rectangle || rectangle.Length != 4)
                {
                    return false;
                }

                var container = ToRect(rectangle);
                if (container.IsEmpty)
                {
                    return false;
                }

                bounds = container;
                return true;
            }

            current = parent;
        }

        return false;
    }

    /// <summary>日志用的描述：名称有意义就用名称，否则用固定标签，避免日志里出现提示语。</summary>
    private static string DescribeChatInput(IUIAutomationElement element)
    {
        var name = element.GetCurrentPropertyValue(UiaNamePropertyId) as string;
        return !string.IsNullOrWhiteSpace(name) && IsChatInputName(name) ? name : "聊天输入（容器定位）";
    }

    /// <summary>从文本行向上找输入框容器，限制宽度与高度避免取到整个侧栏。</summary>
    private static RECT ExpandToContainer(CUIAutomation automation, IUIAutomationElement element, RECT textBounds)
    {
        var best = textBounds;
        var current = element;
        var walker = automation.ControlViewWalker;

        for (var depth = 0; depth < 6; depth++)
        {
            var parent = walker.GetParentElement(current);
            if (parent is null)
            {
                break;
            }

            if (parent.GetCurrentPropertyValue(UiaBoundingRectanglePropertyId) is not double[] rectangle || rectangle.Length != 4)
            {
                break;
            }

            var candidate = ToRect(rectangle);
            if (candidate.IsEmpty
                || candidate.Width < textBounds.Width * 0.9
                || candidate.Width > textBounds.Width * 1.6
                || candidate.Height > 280
                || candidate.Height < textBounds.Height)
            {
                break;
            }

            best = candidate;
            current = parent;
        }

        return best;
    }

    private static RECT ToRect(double[] rectangle) => new()
    {
        Left = (int)Math.Round(rectangle[0]),
        Top = (int)Math.Round(rectangle[1]),
        Right = (int)Math.Round(rectangle[0] + rectangle[2]),
        Bottom = (int)Math.Round(rectangle[1] + rectangle[3]),
    };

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

    /// <summary>诊断：单个 Edit 的关键属性。只读，不改变任何状态。</summary>
    private static string DescribeEdit(IUIAutomationElement element, RECT bounds, bool hasBounds)
    {
        var className = element.GetCurrentPropertyValue(UiaClassNamePropertyId) as string ?? "?";
        var name = element.GetCurrentPropertyValue(UiaNamePropertyId) as string;
        var focused = element.GetCurrentPropertyValue(UiaHasKeyboardFocusPropertyId) is bool hasFocus && hasFocus;

        var valueState = "无Value模式";
        try
        {
            if (element.GetCurrentPattern(UiaValuePatternId) is IUIAutomationValuePattern value)
            {
                var current = value.CurrentValue ?? string.Empty;
                valueState = $"只读={value.CurrentIsReadOnly} 值长={current.Length}";
            }
        }
        catch
        {
            valueState = "Value模式读取异常";
        }

        var hasTextPattern = element.GetCurrentPattern(UiaTextPatternId) is not null;
        var rectText = hasBounds
            ? $"{bounds.Left},{bounds.Top} {bounds.Width}x{bounds.Height}"
            : "无矩形";

        return $"类={className} 名长={name?.Length ?? -1} 名匹配={name is not null && IsChatInputName(name)} "
             + $"{valueState} 文本模式={hasTextPattern} 焦点={focused} 矩形={rectText}";
    }

    /// <summary>诊断：把容器内全部 Edit 的属性写进日志。内容不变时不重复输出。</summary>
    private void DiagnoseEdits(string report, int chosen)
    {
        var message = $"选中 #{chosen}\n{report}";
        if (string.Equals(message, _lastEditReport, StringComparison.Ordinal))
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastEditReportTick < 2000)
        {
            return;
        }

        _lastEditReportTick = now;
        _lastEditReport = message;
        Log.Write($"[诊断-Edit] {message}");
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

        _cancellation.Dispose();
    }
}
