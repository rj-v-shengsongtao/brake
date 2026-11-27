# Copilot 刹车片（CopilotBrake）

Windows 托盘小工具：在 VS Code Copilot 聊天输入框里滚动滚轮，切换「回复长度」档位，并把一条指令写进草稿末尾，形如 `300字以内回复我。`

档位循环：执行（不刹车）→ 100 → 300 → 500 → 1000 → 执行

## 目录

| 路径 | 说明 |
| --- | --- |
| `src/CopilotBrake/` | **AOT 版**（成品方向）：纯 P/Invoke + 自写 COM 虚表，不含 WinForms |
| `src/CopilotBrake.Recovered/` | **WinForms 参照版**：功能最全，便于对照调试 |
| `publish/AOT/`、`publish/Recovered/` | 发布产物，路径由两个 csproj 的 `PublishDir` 固定 |
| `probe-uia-native/` | UIA 只读探针，直接链接 AOT 版源码，用来看 VS Code 暴露了什么 |
| `assets/icons/` | 图标源文件（svg 源 + 编译进程序的 bin） |

## 两个项目

| | `CopilotBrake`（AOT） | `CopilotBrake.Recovered`（WinForms） |
| --- | --- | --- |
| 界面 | 自绘窗口（`NativeSettingsWindow.cs`） | WinForms（`SettingsForm.cs`） |
| UIA | 自写 COM 互操作（`UiaNative.cs`） | `Interop.UIAutomationClient` |
| 发布方式 | `PublishAot`，原生单文件 | 框架依赖发布 |
| 产物 | `CopilotBrake.exe` + `.pdb` | 8 个文件（见下） |
| 运行前提 | 无需安装 .NET | 需 .NET 10 桌面运行时 |

两版共用同一个单实例互斥名 `Local\CopilotBrake.SingleInstance`，**不能同时运行**；同时开第二个只会弹一句提示。

## 使用

托盘图标右键：

- **设置…**：切配色（5 套）与动效（5 种），当场预览，确定后生效
- **输入框内滚轮切档**：默认开启，关掉后滚轮完全交还 VS Code
- **打开日志**、**退出**

行为约定：

- 草稿为空时只记住档位，不往输入框里塞文字；等真正开始输入再补写
- 输入法正在组合（未上屏）时不动草稿
- 连续滚动只落最后一次：停手 250 ms 后才写，滚动过程中只有候选条即时预览
- 候选条宽 310 px，鼠标停在上面不会卡住转圈

## 识别与写入（关键前提）

- **定位**：UIA 枚举 Edit 控件，向上 6 层找祖先类名 `chat-input-container`，用容器矩形当命中区域。类名来自 DOM，`editor-instance`、`xterm-screen`、`chat-markdown-part` 都不会误判；名称里的「聊天输入」只作兜底
- **读草稿**：`ValuePattern`
- **写草稿**：键盘模拟。Monaco 声称可写，但 `SetValue` 会被静默丢弃（已实测）
- **无障碍模式**：Chromium 的 `native-edit-context` 只有在 VS Code 屏幕阅读器优化模式下才暴露草稿内容，否则读到的是「现在无法访问编辑器」占位文本，读写都会失效

本仓库 `.vscode/settings.json` 已设 `"editor.accessibilitySupport": "on"`，但它**只对当前工作区生效**。其它窗口请在用户设置里同样开启，或用命令面板执行 `Toggle Screen Reader Accessibility Mode`，状态栏出现 `Screen Reader Optimized` 即生效。

## 构建与发布

```powershell
# WinForms 参照版：构建 / 发布到 publish/Recovered（框架依赖）
dotnet build   ./src/CopilotBrake.Recovered/CopilotBrake.csproj -c Release
dotnet publish ./src/CopilotBrake.Recovered/CopilotBrake.csproj -c Release

# AOT 版：发布到 publish/AOT（原生单文件）
dotnet publish ./src/CopilotBrake/CopilotBrake.csproj -c Release -r win-x64
```

不要用 `-o` 另指目录，两个 csproj 已经把 `PublishDir` 固定好了。AOT 发布耗时明显更长。

## 为什么两版产物「散装程度」不同

`publish/Recovered` 里是 8 个文件：

```
CopilotBrake.exe  CopilotBrake.dll  CopilotBrake.deps.json  CopilotBrake.runtimeconfig.json
CopilotBrake.pdb  Svg.dll  ExCSS.dll  Interop.UIAutomationClient.dll
```

这不是 Recovered 特有，也不是后来又变散的：**框架依赖发布必然如此**。

- `Svg`、`ExCSS`（Svg 的依赖）、`Interop.UIAutomationClient` 来自 NuGet 包，框架自带的程序集不会进发布目录，但这三个必须跟着走
- `.deps.json`、`.runtimeconfig.json` 是框架依赖程序集的必需清单，缺了起不来
- 重写前的 WinForms 项目（如 `ghjA.csproj`）引用的是同样两个包，发布出来的也是这 8 个文件
- AOT 版之所以只有一个 exe，是因为它把这些全部静态链进了原生映像

若仍希望 Recovered 版也出一个文件：

```powershell
dotnet publish ./src/CopilotBrake.Recovered/CopilotBrake.csproj -c Release -r win-x64 `
  -p:PublishSingleFile=true -p:SelfContained=true
```

代价是体积从约 2 MB 涨到几十 MB，且首次启动要解包。

## 日志

`%LOCALAPPDATA%\CopilotBrake\m1.log`

排查「滚轮没反应」时看两行就够：`[诊断] 前台命中/未命中…`（是否识别到输入框）和 `[钩子] 命中…`（滚轮是否落在输入框内）。

## 已知情况

- 配色、动效、拦截开关只在本次运行有效，重启回到默认（翡翠晴蓝 / 粘滞虫 / 拦截开）
- `src/CopilotBrake/SettingsForm.cs` 是 WinForms 遗留文件，被 AOT 项目用 `<Compile Remove>` 排除，不参与编译
- `src/CopilotBrake.Recovered/BrakeApp.cs.before-peak-restore` 是改动前备份，不参与编译，可删
