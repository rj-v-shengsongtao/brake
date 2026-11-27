# Copilot 刹车片（CopilotBrake）

在 VS Code Copilot 聊天输入框里滚动滚轮，就能切换 Copilot 的回复长度，并在草稿末尾自动写上一句限制，比如 `300字以内回复我。`

档位：执行（不刹车）→ 100 → 300 → 500 → 1000 → 执行

## 下载

到 [Releases](../../releases) 页面下载，两个版本二选一：

| 下载 | 适合 | 需要装 .NET |
| --- | --- | --- |
| `CopilotBrake-aot-win-x64.zip` | 一般使用，推荐 | 不需要 |
| `CopilotBrake-framework-win-x64.zip` | 想少占点磁盘 / 开发调试 | 需要 .NET 10 桌面运行时 |

解压后双击 `CopilotBrake.exe` 即可，程序常驻系统托盘，不占任务栏。

## 使用前必须做的一步

**开启 VS Code 的屏幕阅读器优化模式**，否则程序读不到聊天框里的内容，滚轮不会有反应。

- 命令面板（`Ctrl+Shift+P`）执行 `Toggle Screen Reader Accessibility Mode`
- 状态栏右下角出现 `Screen Reader Optimized` 就是开好了
- 想长期生效：在设置里把 `Editor: Accessibility Support` 设为 `on`

这是 VS Code 的限制，不是本工具的选择。

## 使用

托盘图标右键：

- **设置…** — 切换配色（5 套）和动效（5 种），可当场预览
- **输入框内滚轮切档** — 默认开启；关掉后滚轮完全交还 VS Code
- **打开日志** — 排查问题用
- **退出**

把鼠标放进 Copilot 聊天输入框，滚动滚轮即可切档，候选条会立刻显示当前档位。

几点行为说明：

- 草稿为空时只记住档位，不会往输入框里塞字；等你开始输入才补写
- 连续滚动只落最后一次，停手约 0.25 秒后写入，滚动过程中不打断你
- 输入法正在打拼音（未上屏）时不会动你的草稿
- 候选条宽度固定，鼠标停上去不会卡住

同一条限制不会重复追加，滚回 1000 再继续是回到执行档。

## 从源码构建

需要 .NET 10 SDK。

```powershell
# 免安装 .NET 的单文件版
dotnet publish ./src/CopilotBrake/CopilotBrake.csproj -c Release -r win-x64

# 框架依赖版
dotnet publish ./src/CopilotBrake.Recovered/CopilotBrake.csproj -c Release
```

产物分别落在 `publish/AOT/` 和 `publish/Recovered/`。

`src/CopilotBrake` 是 AOT 版（不用 WinForms，纯 Win32 自绘），`src/CopilotBrake.Recovered` 是功能参照的实现。两者不能同时运行。
