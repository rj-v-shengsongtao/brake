using static CopilotBrake.NativeMethods;

namespace CopilotBrake;

internal static class Program
{
    private const string InstanceMutexName = @"Local\CopilotBrake.SingleInstance";

    [STAThread]
    private static int Main()
    {
        // 单实例：多开会装两个全局钩子、两个托盘图标，滚一格跳两档。
        using var instanceLock = new Mutex(initiallyOwned: true, InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBoxW(
                IntPtr.Zero,
                "Copilot 刹车片已经在运行了。\n到系统托盘里找那个图标即可。",
                "Copilot 刹车片",
                MB_OK | MB_ICONINFORMATION);
            return 0;
        }

        try
        {
            using var app = new BrakeApp();
            return app.Run();
        }
        catch (Exception exception)
        {
            Log.Write($"启动失败：{exception}");
            return 1;
        }
    }
}
