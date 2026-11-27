using CopilotBrake;
using static CopilotBrake.NativeMethods;

// 直接链接 src/CopilotBrake/UiaNative.cs，验证真实代码路径：
// 找 chat-input-container → 读矩形 → 读 ValuePattern 草稿 → 读 TextPattern 光标位置。
// 用 AOT 发布运行，证明这些能力在 Native AOT 下确实可用。
internal static class Program
{
    private const int EditControlTypeId = 50004;
    private const int ContainerLookupDepth = 6;
    private const string ContainerClass = "chat-input-container";

    private static void Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        UiaNative.CoInitializeEx(IntPtr.Zero, 0);
        try
        {
            using var automation = UiaAutomation.Create();

            var window = args.Length > 0 ? (IntPtr)long.Parse(args[0]) : GetForegroundWindow();
            GetWindowThreadProcessId(window, out var pid);
            Console.WriteLine($"目标窗口 0x{(long)window:X}  PID={pid}");

            using var root = automation.ElementFromHandle(window);
            if (root is null)
            {
                Console.WriteLine("ElementFromHandle 失败");
                return;
            }

            Console.WriteLine($"窗口根 class=\"{root.ClassName}\" name=\"{root.Name}\"");

            using var condition = automation.CreateIntPropertyCondition(
                UiaNative.ControlTypePropertyId, EditControlTypeId);
            using var matches = root.FindAll(UiaNative.TreeScopeDescendants, condition!);
            var count = matches?.Length ?? 0;
            Console.WriteLine($"Edit 数量 = {count}");

            UiaElement? hit = null;
            try
            {
                for (var index = 0; index < count; index++)
                {
                    using var candidate = matches!.GetElement(index);
                    if (candidate is null)
                    {
                        continue;
                    }

                    var container = FindContainer(automation, candidate);
                    if (container is null)
                    {
                        Console.WriteLine($"  Edit[{index}] class=\"{candidate.ClassName}\" 无容器");
                        continue;
                    }

                    using (container)
                    {
                        var rect = container.BoundingRectangle;
                        Console.WriteLine($"  Edit[{index}] ★ 容器 {rect.Width}x{rect.Height} @ {rect.Left},{rect.Top}");

                        using var value = candidate.GetValuePattern();
                        Console.WriteLine($"    ValuePattern: {(value is null ? "不可用" : "可用")}");
                        if (value is not null)
                        {
                            var draft = value.CurrentValue;
                            Console.WriteLine($"    草稿长度={draft?.Length ?? -1}  内容=\"{Trim(draft, 60)}\"");
                        }

                        using var text = candidate.GetTextPattern();
                        Console.WriteLine($"    TextPattern : {(text is null ? "不可用" : "可用")}");
                        if (text is not null)
                        {
                            using var selection = text.GetSelection();
                            using var document = text.DocumentRange;
                            Console.WriteLine($"    选区数={selection?.Length ?? -1}  文档范围={(document is null ? "无" : "有")}");
                        }

                        Console.WriteLine($"    有键盘焦点={candidate.HasKeyboardFocus}");
                    }

                    hit = candidate;
                    break;
                }
            }
            finally
            {
                hit?.Dispose();
            }

            Console.WriteLine(hit is null ? "未命中聊天输入容器" : "✔ 命中聊天输入容器");
        }
        finally
        {
            UiaNative.CoUninitialize();
        }
    }

    private static UiaElement? FindContainer(UiaAutomation automation, UiaElement element)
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

                if (current.ClassName.Contains(ContainerClass, StringComparison.OrdinalIgnoreCase))
                {
                    var found = current;
                    current = null;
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

    private static string Trim(string? value, int length)
        => string.IsNullOrEmpty(value) ? string.Empty
            : value.Length <= length ? value
            : value[..length] + "…";
}
