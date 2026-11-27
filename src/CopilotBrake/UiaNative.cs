using System.Runtime.InteropServices;
using static CopilotBrake.NativeMethods;

namespace CopilotBrake;

/// <summary>
/// UI Automation 的裸虚表封装。
///
/// 为什么不用 Interop.UIAutomationClient：那个包的 coclass 与 RCW 依赖运行时的
/// COM 编组基础设施，Native AOT 下分别抛 InvalidProgramException 与
/// "COM Interop requires ComWrapper"，等于直接用不了。
/// 而 AOT 并不禁止直接读虚表指针调函数——那只是裸指针，与 AOT 无冲突。
///
/// 槽位全部取自 Windows SDK 10.0.26100 的 UIAutomationClient.h，
/// 规则是「槽号 = 该接口内 virtual 声明序号 + 3」（0/1/2 被 QI/AddRef/Release 占）。
/// 改动槽位前请回查头文件，不要凭记忆。
/// </summary>
internal static unsafe class UiaNative
{
    // 属性 id
    public const int BoundingRectanglePropertyId = 30001;
    public const int ControlTypePropertyId = 30003;
    public const int NamePropertyId = 30005;
    public const int HasKeyboardFocusPropertyId = 30008;
    public const int ClassNamePropertyId = 30012;

    // 模式 id
    public const int ValuePatternId = 10002;
    public const int TextPatternId = 10014;

    // TreeScope
    public const int TreeScopeDescendants = 4;

    // TextPatternRangeEndpoint
    public const int EndpointStart = 0;
    public const int EndpointEnd = 1;

    internal static void** Vtbl(void* instance) => *(void***)instance;

    /// <summary>释放一个 COM 引用。调用后指针即失效，调用方必须置空。</summary>
    internal static void Release(void* instance)
    {
        if (instance is null)
        {
            return;
        }

        ((delegate* unmanaged[Stdcall]<void*, uint>)Vtbl(instance)[2])(instance);
    }

    /// <summary>
    /// 读 BSTR：指针前 4 字节是字节长度，直接按 UTF-16 解，不经过任何编组。
    /// </summary>
    internal static string ReadBstr(char* value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        var byteLength = ((int*)value)[-1];
        return byteLength <= 0 ? string.Empty : new string(value, 0, byteLength / 2);
    }

    [DllImport("oleaut32.dll")]
    internal static extern void SysFreeString(char* value);

    [DllImport("ole32.dll")]
    internal static extern int CoInitializeEx(IntPtr reserved, uint concurrencyModel);

    [DllImport("ole32.dll")]
    internal static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    internal static extern int CoCreateInstance(
        in Guid classId, IntPtr outer, uint context, in Guid interfaceId, out IntPtr instance);
}

/// <summary>IUIAutomation。除了 Create 之外只暴露本项目用到的四件事。</summary>
internal sealed unsafe class UiaAutomation : IDisposable
{
    private static readonly Guid ClassId = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
    private static readonly Guid InterfaceId = new("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");
    private const uint ClsCtxInprocServer = 0x1;

    private void* _instance;
    private UiaWalker? _walker;

    private UiaAutomation(void* instance) => _instance = instance;

    /// <summary>创建实例。必须在已 CoInitializeEx 的线程上调用。</summary>
    public static UiaAutomation Create()
    {
        var result = UiaNative.CoCreateInstance(
            ClassId, IntPtr.Zero, ClsCtxInprocServer, InterfaceId, out var instance);
        if (result != 0 || instance == IntPtr.Zero)
        {
            throw new InvalidOperationException($"CoCreateInstance(IUIAutomation) 失败，HRESULT=0x{result:X8}");
        }

        return new UiaAutomation((void*)instance);
    }

    /// <summary>slot 6 ElementFromHandle。</summary>
    public UiaElement? ElementFromHandle(IntPtr window)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, IntPtr, void**, int>)UiaNative.Vtbl(_instance)[6];
        void* element;
        return fn(_instance, window, &element) == 0 && element is not null ? new UiaElement(element) : null;
    }

    /// <summary>
    /// slot 23 CreatePropertyCondition。只做 int 属性值（本项目只用 ControlType），
    /// 避开 VARIANT 的其余分支。x64 上 VARIANT 是 24 字节、按引用传递，
    /// 这里用 long[3] 保证 8 字节对齐。
    /// </summary>
    public UiaCondition? CreateIntPropertyCondition(int propertyId, int value)
    {
        var variant = stackalloc long[3];
        *(ushort*)variant = 3;          // VT_I4
        *(long*)((byte*)variant + 8) = value;

        var fn = (delegate* unmanaged[Stdcall]<void*, int, void*, void**, int>)UiaNative.Vtbl(_instance)[23];
        void* condition;
        return fn(_instance, propertyId, variant, &condition) == 0 && condition is not null
            ? new UiaCondition(condition)
            : null;
    }

    /// <summary>slot 14 get_ControlViewWalker。缓存在实例上，由本对象负责释放。</summary>
    public UiaWalker ControlViewWalker
    {
        get
        {
            if (_walker is null)
            {
                var fn = (delegate* unmanaged[Stdcall]<void*, void**, int>)UiaNative.Vtbl(_instance)[14];
                void* walker;
                if (fn(_instance, &walker) != 0 || walker is null)
                {
                    throw new InvalidOperationException("取 ControlViewWalker 失败。");
                }

                _walker = new UiaWalker(walker);
            }

            return _walker;
        }
    }

    public void Dispose()
    {
        _walker?.Dispose();
        _walker = null;

        if (_instance is not null)
        {
            UiaNative.Release(_instance);
            _instance = null;
        }
    }
}

/// <summary>IUIAutomationElement。只读属性用强类型 getter，不碰 VARIANT。</summary>
internal sealed unsafe class UiaElement : IDisposable
{
    private void* _instance;

    internal UiaElement(void* instance) => _instance = instance;

    internal void* Instance => _instance;

    /// <summary>slot 20 get_CurrentProcessId。</summary>
    public int ProcessId
    {
        get
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, int*, int>)UiaNative.Vtbl(_instance)[20];
            int value;
            return fn(_instance, &value) == 0 ? value : 0;
        }
    }

    /// <summary>slot 21 get_CurrentControlType。</summary>
    public int ControlType
    {
        get
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, int*, int>)UiaNative.Vtbl(_instance)[21];
            int value;
            return fn(_instance, &value) == 0 ? value : 0;
        }
    }

    /// <summary>slot 23 get_CurrentName。</summary>
    public string Name => ReadString(23);

    /// <summary>slot 30 get_CurrentClassName。</summary>
    public string ClassName => ReadString(30);

    /// <summary>slot 26 get_CurrentHasKeyboardFocus。</summary>
    public bool HasKeyboardFocus
    {
        get
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, int*, int>)UiaNative.Vtbl(_instance)[26];
            int value;
            return fn(_instance, &value) == 0 && value != 0;
        }
    }

    /// <summary>
    /// slot 43 get_CurrentBoundingRectangle。返回的是绝对坐标的 RECT
    /// （不是宽高），与 <see cref="NativeMethods.RECT"/> 布局一致。
    /// </summary>
    public RECT BoundingRectangle
    {
        get
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, RECT*, int>)UiaNative.Vtbl(_instance)[43];
            RECT rect;
            return fn(_instance, &rect) == 0 ? rect : default;
        }
    }

    /// <summary>slot 6 FindAll。</summary>
    public UiaElementArray? FindAll(int scope, UiaCondition condition)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, int, void*, void**, int>)UiaNative.Vtbl(_instance)[6];
        void* array;
        return fn(_instance, scope, condition.Instance, &array) == 0 && array is not null
            ? new UiaElementArray(array)
            : null;
    }

    /// <summary>slot 16 GetCurrentPattern，取 ValuePattern。</summary>
    public UiaValuePattern? GetValuePattern()
    {
        var pattern = GetPattern(UiaNative.ValuePatternId);
        return pattern is null ? null : new UiaValuePattern(pattern);
    }

    /// <summary>slot 16 GetCurrentPattern，取 TextPattern。</summary>
    public UiaTextPattern? GetTextPattern()
    {
        var pattern = GetPattern(UiaNative.TextPatternId);
        return pattern is null ? null : new UiaTextPattern(pattern);
    }

    private void* GetPattern(int patternId)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, int, void**, int>)UiaNative.Vtbl(_instance)[16];
        void* pattern;
        return fn(_instance, patternId, &pattern) == 0 ? pattern : null;
    }

    private string ReadString(int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, char**, int>)UiaNative.Vtbl(_instance)[slot];
        char* text;
        if (fn(_instance, &text) != 0)
        {
            return string.Empty;
        }

        var value = UiaNative.ReadBstr(text);
        UiaNative.SysFreeString(text);
        return value;
    }

    public void Dispose()
    {
        if (_instance is not null)
        {
            UiaNative.Release(_instance);
            _instance = null;
        }
    }
}

/// <summary>IUIAutomationCondition。只是个令牌，本项目不对它做任何操作。</summary>
internal sealed unsafe class UiaCondition : IDisposable
{
    private void* _instance;

    internal UiaCondition(void* instance) => _instance = instance;

    internal void* Instance => _instance;

    public void Dispose()
    {
        if (_instance is not null)
        {
            UiaNative.Release(_instance);
            _instance = null;
        }
    }
}

/// <summary>IUIAutomationElementArray：slot 3 get_Length，slot 4 GetElement。</summary>
internal sealed unsafe class UiaElementArray : IDisposable
{
    private void* _instance;

    internal UiaElementArray(void* instance) => _instance = instance;

    public int Length
    {
        get
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, int*, int>)UiaNative.Vtbl(_instance)[3];
            int length;
            return fn(_instance, &length) == 0 ? length : 0;
        }
    }

    public UiaElement? GetElement(int index)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, int, void**, int>)UiaNative.Vtbl(_instance)[4];
        void* element;
        return fn(_instance, index, &element) == 0 && element is not null ? new UiaElement(element) : null;
    }

    public void Dispose()
    {
        if (_instance is not null)
        {
            UiaNative.Release(_instance);
            _instance = null;
        }
    }
}

/// <summary>IUIAutomationTreeWalker：slot 3 GetParentElement。</summary>
internal sealed unsafe class UiaWalker : IDisposable
{
    private void* _instance;

    internal UiaWalker(void* instance) => _instance = instance;

    public UiaElement? GetParentElement(UiaElement element)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, void*, void**, int>)UiaNative.Vtbl(_instance)[3];
        void* parent;
        return fn(_instance, element.Instance, &parent) == 0 && parent is not null
            ? new UiaElement(parent)
            : null;
    }

    public void Dispose()
    {
        if (_instance is not null)
        {
            UiaNative.Release(_instance);
            _instance = null;
        }
    }
}

/// <summary>IUIAutomationValuePattern：slot 4 get_CurrentValue（BSTR）。</summary>
internal sealed unsafe class UiaValuePattern : IDisposable
{
    private void* _instance;

    internal UiaValuePattern(void* instance) => _instance = instance;

    /// <summary>草稿全文；读取失败返回 null（区别于空草稿的空串）。</summary>
    public string? CurrentValue
    {
        get
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, char**, int>)UiaNative.Vtbl(_instance)[4];
            char* text;
            if (fn(_instance, &text) != 0)
            {
                return null;
            }

            var value = UiaNative.ReadBstr(text);
            UiaNative.SysFreeString(text);
            return value;
        }
    }

    public void Dispose()
    {
        if (_instance is not null)
        {
            UiaNative.Release(_instance);
            _instance = null;
        }
    }
}

/// <summary>IUIAutomationTextPattern：slot 5 GetSelection，slot 7 get_DocumentRange。</summary>
internal sealed unsafe class UiaTextPattern : IDisposable
{
    private void* _instance;

    internal UiaTextPattern(void* instance) => _instance = instance;

    /// <summary>slot 7 get_DocumentRange。</summary>
    public UiaTextRange? DocumentRange
    {
        get
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void**, int>)UiaNative.Vtbl(_instance)[7];
            void* range;
            return fn(_instance, &range) == 0 && range is not null ? new UiaTextRange(range) : null;
        }
    }

    /// <summary>slot 5 GetSelection，返回 IUIAutomationTextRangeArray。</summary>
    public UiaTextRangeArray? GetSelection()
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, void**, int>)UiaNative.Vtbl(_instance)[5];
        void* ranges;
        return fn(_instance, &ranges) == 0 && ranges is not null ? new UiaTextRangeArray(ranges) : null;
    }

    public void Dispose()
    {
        if (_instance is not null)
        {
            UiaNative.Release(_instance);
            _instance = null;
        }
    }
}

/// <summary>IUIAutomationTextRangeArray：slot 3 get_Length，slot 4 GetElement。</summary>
internal sealed unsafe class UiaTextRangeArray : IDisposable
{
    private void* _instance;

    internal UiaTextRangeArray(void* instance) => _instance = instance;

    public int Length
    {
        get
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, int*, int>)UiaNative.Vtbl(_instance)[3];
            int length;
            return fn(_instance, &length) == 0 ? length : 0;
        }
    }

    public UiaTextRange? GetElement(int index)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, int, void**, int>)UiaNative.Vtbl(_instance)[4];
        void* range;
        return fn(_instance, index, &range) == 0 && range is not null ? new UiaTextRange(range) : null;
    }

    public void Dispose()
    {
        if (_instance is not null)
        {
            UiaNative.Release(_instance);
            _instance = null;
        }
    }
}

/// <summary>IUIAutomationTextRange：slot 3 Clone，slot 12 GetText，slot 15 MoveEndpointByRange。</summary>
internal sealed unsafe class UiaTextRange : IDisposable
{
    private void* _instance;

    internal UiaTextRange(void* instance) => _instance = instance;

    internal void* Instance => _instance;

    public UiaTextRange? Clone()
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, void**, int>)UiaNative.Vtbl(_instance)[3];
        void* clone;
        return fn(_instance, &clone) == 0 && clone is not null ? new UiaTextRange(clone) : null;
    }

    /// <summary>slot 12 GetText。maxLength 取 -1 表示不限长。</summary>
    public string GetText(int maxLength = -1)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, int, char**, int>)UiaNative.Vtbl(_instance)[12];
        char* text;
        if (fn(_instance, maxLength, &text) != 0)
        {
            return string.Empty;
        }

        var value = UiaNative.ReadBstr(text);
        UiaNative.SysFreeString(text);
        return value;
    }

    /// <summary>slot 15 MoveEndpointByRange。</summary>
    public void MoveEndpointByRange(int sourceEndpoint, UiaTextRange target, int targetEndpoint)
    {
        var fn = (delegate* unmanaged[Stdcall]<void*, int, void*, int, int>)UiaNative.Vtbl(_instance)[15];
        fn(_instance, sourceEndpoint, target.Instance, targetEndpoint);
    }

    public void Dispose()
    {
        if (_instance is not null)
        {
            UiaNative.Release(_instance);
            _instance = null;
        }
    }
}
