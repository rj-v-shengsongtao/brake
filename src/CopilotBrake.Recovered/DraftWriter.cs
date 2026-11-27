using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Interop.UIAutomationClient;
using static CopilotBrake.NativeMethods;

namespace CopilotBrake;

internal enum WriteOutcome
{
    Written,
    NoElement,
    NoFocus,
    Unsupported,

    /// <summary>草稿为空：档位只记在程序里，一个字都不往草稿写。</summary>
    Empty,

    /// <summary>
    /// 输入法正在组字：这时注入 Ctrl+End / Backspace / 字符会打断组字上下文，
    /// 候选窗找不到光标锚点就会飘到屏幕左上角。只能等组字结束再写。
    /// </summary>
    Composing,

    /// <summary>
    /// 发出去的按键没写进草稿：SendInput 被系统丢弃，或写完后在超时内没读回预期内容。
    /// 这时草稿可能处于残缺状态，绝不能当成写成功——否则档位会基于错内容继续累加。
    /// </summary>
    Unconfirmed,
}

internal readonly record struct WriteResult(WriteOutcome Outcome, int? Level);

/// <summary>
/// 在聊天草稿末尾维护一条长度指令。
/// 读取用 UI 自动化（只读），写入用键盘模拟：
/// 因为 Monaco 报告可写，但 SetValue 会被静默丢弃（已实测）。
/// </summary>
internal static partial class DraftWriter
{
    private const int UiaHasKeyboardFocusPropertyId = 30008;
    private const int UiaValuePatternId = 10002;
    private const int UiaTextPatternId = 10014;

    public static readonly int[] Levels = [100, 300, 500, 1000];

    /// <summary>写入后等待草稿读回的时间上限。Chromium 的 UIA 值刷新慢，短了会误判失败。</summary>
    private const int ConfirmTimeoutMs = 1500;

    /// <summary>确认轮询间隔。UIA 调用本身有开销，不宜过于密集。</summary>
    private const int ConfirmPollMs = 30;

    /// <summary>每次注入的字符数。太大会被 Chromium 节流吞字，太小则拖慢写入。</summary>
    private const int TypeChunkSize = 4;

    /// <summary>批与批之间的间隔，给渲染线程消化的时间。</summary>
    private const int TypeChunkGapMs = 12;

    /// <summary>
    /// 匹配末尾的长度指令，例如 "300字以内回复我。"，可带前导空白。
    /// 结尾句号是可选的：写入被打断时会留下 ``100字以内回复我`` 这种残缺指令，
    /// 认不出来的话下一次会把它当正文，换行后追加新指令，于是草稿里堆出两行。
    /// </summary>
    [GeneratedRegex(@"\s*(\d+)字以内回复我[。.]?\s*$")]
    private static partial Regex TrailingDirective();

    public static string LevelSuffix(int level) => $"{level}字以内回复我。";

    /// <summary>
    /// 以草稿实际内容为基准，把档位移动 <paramref name="step"/> 格（+1 加长 / -1 缩短）。
    /// 档位是**循环**的：执行 → 100 → 300 → 500 → 1000 → 执行，
    /// 所以在 1000 上继续加长会回到执行档（清空指令）。
    /// 每次都以草稿真实状态计算，因此用户手动改过草稿也不会跑偏。
    /// 必须在持有该 UIA 元素的线程上调用。
    /// </summary>
    public static WriteResult Step(IUIAutomationElement? element, int step)
    {
        var (value, text, match, error) = Prepare(element);
        if (error is { } failure)
        {
            return failure;
        }

        // 空草稿只记档位、不写文字：这时用户多半只是想滚聊天记录，
        // 凭空塞一行指令进去属于污染，也让人以为程序在乱写。
        if (text.Trim().Length == 0)
        {
            return new WriteResult(WriteOutcome.Empty, null);
        }

        if (IsComposing())
        {
            return new WriteResult(WriteOutcome.Composing, null);
        }

        return Apply(element!, value!, text, match, CycleIndex(ResolveIndex(match), step));
    }

    /// <summary>
    /// 在「执行 + 四档」共 5 个位置之间循环。下标 -1 是执行档，0~3 是字数档。
    /// </summary>
    public static int CycleIndex(int levelIndex, int step)
    {
        var total = Levels.Length + 1;
        var position = levelIndex + 1;                        // -1..3 → 0..4
        var next = ((position + step) % total + total) % total; // C# 取模可能为负，补一轮
        return next - 1;
    }

    /// <summary>
    /// 把末尾指令直接设成指定档位（-1 表示清除）。用于空草稿时暂存的档位在
    /// 用户真正开始输入后补写。草稿仍为空时返回 <see cref="WriteOutcome.Empty"/>。
    /// </summary>
    public static WriteResult ApplyLevel(IUIAutomationElement? element, int levelIndex)
    {
        var (value, text, match, error) = Prepare(element);
        if (error is { } failure)
        {
            return failure;
        }

        if (text.Trim().Length == 0)
        {
            return new WriteResult(WriteOutcome.Empty, null);
        }

        if (IsComposing())
        {
            return new WriteResult(WriteOutcome.Composing, null);
        }

        return Apply(element!, value!, text, match, Math.Clamp(levelIndex, -1, Levels.Length - 1));
    }

    /// <summary>只读：草稿全文；不可读或元素失效返回 null。</summary>
    public static string? ReadText(IUIAutomationElement? element)
    {
        if (element is null)
        {
            return null;
        }

        try
        {
            return element.GetCurrentPattern(UiaValuePatternId) is IUIAutomationValuePattern value
                ? value.CurrentValue ?? string.Empty
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>只读：输入法是否正在组字（候选串非空）。读不到组字状态时返回 false。</summary>
    public static bool IsComposing()
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return false;
        }

        // 输入法上下文挂在真正持有焦点的窗口上，不一定是顶层窗口。
        var info = new GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>() };
        var threadId = GetWindowThreadProcessId(foreground, out _);
        var target = threadId != 0 && GetGUIThreadInfo(threadId, ref info) && info.hwndFocus != IntPtr.Zero
            ? info.hwndFocus
            : foreground;

        var context = ImmGetContext(target);
        if (context == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            const int GcsCompStr = 0x0008;
            return ImmGetCompositionStringW(context, GcsCompStr, IntPtr.Zero, 0) > 0;
        }
        finally
        {
            ImmReleaseContext(target, context);
        }
    }

    /// <summary>只读：输入框当前是否持有键盘焦点。</summary>
    public static bool HasFocus(IUIAutomationElement? element)
    {
        if (element is null)
        {
            return false;
        }

        try
        {
            return element.GetCurrentPropertyValue(UiaHasKeyboardFocusPropertyId) is bool focused && focused;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 只读：光标是否停在草稿末尾。
    /// 落地指令会用到 Ctrl+End，如果用户正在中间改字，这一跳会把人拽到末尾，
    /// 所以拿不到末尾位置时宁可不写。控件不支持 TextPattern 时返回 true（放行）。
    /// </summary>
    public static bool IsCaretAtEnd(IUIAutomationElement? element)
    {
        if (element is null)
        {
            return false;
        }

        try
        {
            if (element.GetCurrentPattern(UiaTextPatternId) is not IUIAutomationTextPattern text)
            {
                return true;
            }

            var selection = text.GetSelection();
            if (selection is null || selection.Length == 0)
            {
                return true;
            }

            var caret = (IUIAutomationTextRange)selection.GetElement(0).Clone();
            caret.MoveEndpointByRange(
                TextPatternRangeEndpoint.TextPatternRangeEndpoint_End,
                text.DocumentRange,
                TextPatternRangeEndpoint.TextPatternRangeEndpoint_End);

            return string.IsNullOrEmpty(caret.GetText(1));
        }
        catch
        {
            return true;
        }
    }

    /// <summary>统一的前置检查：元素存在、有焦点、可读值。</summary>
    private static (IUIAutomationValuePattern? Value, string Text, Match Match, WriteResult? Error) Prepare(
        IUIAutomationElement? element)
    {
        if (element is null)
        {
            return (null, string.Empty, Match.Empty, new WriteResult(WriteOutcome.NoElement, null));
        }

        // 安全门：没有键盘焦点时绝不注入，否则文字会打到别处。
        if (!HasFocus(element))
        {
            return (null, string.Empty, Match.Empty, new WriteResult(WriteOutcome.NoFocus, null));
        }

        if (element.GetCurrentPattern(UiaValuePatternId) is not IUIAutomationValuePattern value)
        {
            return (null, string.Empty, Match.Empty, new WriteResult(WriteOutcome.Unsupported, null));
        }

        var text = value.CurrentValue ?? string.Empty;
        return (value, text, TrailingDirective().Match(text), null);
    }

    private static int ResolveIndex(Match match)
    {
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var parsed))
        {
            return -1;
        }

        var index = Array.IndexOf(Levels, parsed);
        return index < 0 ? -1 : index; // 指令里的数字不在四档内，视为无
    }

    /// <summary>删除旧指令并把目标档位写回末尾。必须在 MTA 线程上调用。</summary>
    private static WriteResult Apply(
        IUIAutomationElement element, IUIAutomationValuePattern value, string text, Match match, int nextIndex)
    {
        var removedLength = match.Success ? match.Length : 0;
        var body = text[..(text.Length - removedLength)];

        // 不再调 element.SetFocus()：调用前 Prepare 已确认输入框持有键盘焦点，
        // 重复聚焦会让 Chromium 把输入法锚点挪到隐藏的中间元素，候选窗因此跑到左上角。

        if (removedLength > 0)
        {
            if (!SelectEnd() || !DeleteBackwards(removedLength))
            {
                return new WriteResult(WriteOutcome.Unconfirmed, null);
            }

            Thread.Sleep(25);
        }

        if (nextIndex < 0)
        {
            var cleared = WaitForValue(
                value, current => current.TrimEnd('\r', '\n') == body.TrimEnd('\r', '\n'), ConfirmTimeoutMs);
            return new WriteResult(cleared ? WriteOutcome.Written : WriteOutcome.Unconfirmed, null);
        }

        var level = Levels[nextIndex];

        // 绝不用裸 Enter 换行：聊天框默认「Enter 发送」，那等于帮你把消息发了。
        // Shift+Enter 才是这个框里“插入换行”的手势。
        if (body.Length > 0 && !body.EndsWith('\n'))
        {
            if (!SelectEnd() || !PressShiftEnter())
            {
                return new WriteResult(WriteOutcome.Unconfirmed, null);
            }

            Thread.Sleep(60);
        }

        if (!SelectEnd() || !TypeText(LevelSuffix(level)))
        {
            return new WriteResult(WriteOutcome.Unconfirmed, null);
        }

        // 只有读回确认了才算写入成功。超时仍然返回 Written 会让档位与草稿脱节。
        var expectedTail = LevelSuffix(level);
        var confirmed = WaitForValue(
            value, current => current.TrimEnd('\r', '\n').EndsWith(expectedTail, StringComparison.Ordinal), ConfirmTimeoutMs);
        return new WriteResult(confirmed ? WriteOutcome.Written : WriteOutcome.Unconfirmed, level);
    }

    /// <summary>
    /// 轮询等待草稿读回满足条件。Chromium 的 ValuePattern 刷新有滞后，
    /// 400ms 内常常还读到旧值，于是把已经写成功的动作误判成 Unconfirmed、
    /// 档位停在原地，用户继续滚就永远进不了下一档。这里给足确认窗口。
    /// 返回是否在超时前确认成功。
    /// </summary>
    private static bool WaitForValue(IUIAutomationValuePattern value, Func<string, bool> satisfied, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (satisfied(value.CurrentValue ?? string.Empty))
            {
                return true;
            }

            Thread.Sleep(ConfirmPollMs);
        }

        return false;
    }

    private static bool SelectEnd() => PressChord(VK_CONTROL, VK_END);

    private static bool DeleteBackwards(int count)
    {
        for (var index = 0; index < count; index++)
        {
            if (!PressKey(VK_BACK))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Shift+Enter：在聊天输入框里安全地插入换行（不会触发发送）。</summary>
    private static bool PressShiftEnter()
    {
        var buffer = new INPUT[4];
        buffer[0].type = INPUT_KEYBOARD;
        buffer[0].u.ki.wVk = VK_SHIFT;
        buffer[1].type = INPUT_KEYBOARD;
        buffer[1].u.ki.wVk = VK_RETURN;
        buffer[2].type = INPUT_KEYBOARD;
        buffer[2].u.ki.wVk = VK_RETURN;
        buffer[2].u.ki.dwFlags = KEYEVENTF_KEYUP;
        buffer[3].type = INPUT_KEYBOARD;
        buffer[3].u.ki.wVk = VK_SHIFT;
        buffer[3].u.ki.dwFlags = KEYEVENTF_KEYUP;
        return SendInputChecked(buffer);
    }

    /// <summary>
    /// 真正的组合键：修饰键保持按下，中间按目标键。
    /// 不能写成「按一下 Ctrl，再按一下 End」——那样 Ctrl 已经松开，只是两个独立按键。
    /// </summary>
    private static bool PressChord(ushort modifier, ushort virtualKey)
    {
        var buffer = new INPUT[4];
        buffer[0].type = INPUT_KEYBOARD;
        buffer[0].u.ki.wVk = modifier;
        buffer[1].type = INPUT_KEYBOARD;
        buffer[1].u.ki.wVk = virtualKey;
        buffer[2].type = INPUT_KEYBOARD;
        buffer[2].u.ki.wVk = virtualKey;
        buffer[2].u.ki.dwFlags = KEYEVENTF_KEYUP;
        buffer[3].type = INPUT_KEYBOARD;
        buffer[3].u.ki.wVk = modifier;
        buffer[3].u.ki.dwFlags = KEYEVENTF_KEYUP;
        return SendInputChecked(buffer);
    }

    private static bool PressKey(ushort virtualKey)
    {
        var buffer = new INPUT[2];
        buffer[0].type = INPUT_KEYBOARD;
        buffer[0].u.ki.wVk = virtualKey;
        buffer[1].type = INPUT_KEYBOARD;
        buffer[1].u.ki.wVk = virtualKey;
        buffer[1].u.ki.dwFlags = KEYEVENTF_KEYUP;
        return SendInputChecked(buffer);
    }

    /// <summary>
    /// 分批注入文字。一次性发十几个字符时，Chromium 的输入处理会节流，
    /// 事件全被 SendInput 接受、却在渲染层丢掉几个字，于是草稿里留下
    /// ``500字以内`` 这种缺尾巴的指令。分成小批、批间留间隔可以避开。
    /// </summary>
    private static bool TypeText(string text)
    {
        if (text.Length == 0)
        {
            return true;
        }

        for (var start = 0; start < text.Length; start += TypeChunkSize)
        {
            var count = Math.Min(TypeChunkSize, text.Length - start);
            var buffer = new INPUT[count * 2];
            for (var offset = 0; offset < count; offset++)
            {
                var character = text[start + offset];
                buffer[offset * 2].type = INPUT_KEYBOARD;
                buffer[offset * 2].u.ki.wScan = character;
                buffer[offset * 2].u.ki.dwFlags = KEYEVENTF_UNICODE;

                buffer[offset * 2 + 1].type = INPUT_KEYBOARD;
                buffer[offset * 2 + 1].u.ki.wScan = character;
                buffer[offset * 2 + 1].u.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
            }

            if (!SendInputChecked(buffer))
            {
                return false;
            }

            if (start + count < text.Length)
            {
                Thread.Sleep(TypeChunkGapMs);
            }
        }

        return true;
    }

    /// <summary>
    /// 发送按键序列，并确认全部插入成功。
    /// SendInput 返回**实际插入**的事件数，少于请求数说明被系统丢弃
    /// （输入队列满、UIPI 拦截、快速连发），必须补发剩余部分，
    /// 否则会写出 ``100字以内回复我`` 这种缺尾巴的残缺指令。
    /// </summary>
    private static bool SendInputChecked(INPUT[] buffer)
    {
        var size = Marshal.SizeOf<INPUT>();
        var sent = 0;
        while (sent < buffer.Length)
        {
            var remaining = new INPUT[buffer.Length - sent];
            Array.Copy(buffer, sent, remaining, 0, remaining.Length);

            var inserted = (int)SendInput((uint)remaining.Length, remaining, size);
            if (inserted <= 0)
            {
                return false;
            }

            sent += inserted;
        }

        return true;
    }
}
