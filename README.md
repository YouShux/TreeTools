# TreeTools

Omni Toolbox 的通用运行时、基础设施与共享界面组件库。

本仓库统一封装插件宿主生命周期、分帧任务调度、原生互操作与特征码扫描、文件读写、数据检索及共享 UI 组件，供 Omni Toolbox 本体、公共库、内置模块、本地模块及在线模块复用。

## 基本信息

| 项目 | 说明 |
| --- | --- |
| 版本 | `1.0.0` |
| 目标框架 | `.NET 10 Windows`、`Dalamud API 15` |
| 上游依赖 | `OmenTools`、`FFXIVClientStructs.Expansion`、`TinyPinyin` |
| 适用范围 | Omni 宿主运行时、模块开发、通用工具与共享 UI |

## 模块与能力

| 命名空间 / 目录 | 职责说明 |
| --- | --- |
| `TreeTools` | 宿主运行时 `Runtime`、上游服务调度、SafetyHook 链式互操作适配、原生特征码扫描器、水晶记录与掉落/IPC 辅助 |
| `TreeTools.Threading` | 有界任务队列 `TaskHelper`、取消与超时重试、按帧预算分片执行的 `FrameworkWorkScheduler` |
| `TreeTools.Lifecycle` | 模块启用作用域 `FeatureLifetime`、Hook 注册、Addon 事件托管与逆序释放 |
| `TreeTools.Automation.Combat` | 战斗循环与外部战斗插件协作控制器 |
| `TreeTools.Dalamud` | Dalamud 内部插件管理器、配置文件与多显示器视口反射元数据缓存 `DalamudPluginInternals` |
| `TreeTools.Interop` | 原生界面节点状态判定、提示文本清洗与背包物品计数辅助 `GameUIHelper` |
| `TreeTools.Tooltips` | 物品、状态与文本悬浮提示无锁注册表 `TooltipHandlerRegistry` 及按需原生 Hook 适配器 |
| `TreeTools.Data` | 国服服务器表、特殊商店解锁索引与共享 Lumina 元数据清理 |
| `TreeTools.IO` | 避免半写入损坏配置的原子文件操作 `AtomicFile` 与文件名清洗辅助 `PathHelper` |
| `TreeTools.Text` | 简繁转换与拼音搜索匹配 |
| `TreeTools.Serialization` / `Reflection` | 可卸载程序集上下文的共享 JSON 与动态代理元数据清理 |
| `TreeTools.UI` | 独立 ImGui 字体图集管理 `Fonts` 与 Escape 关闭抑制器 `EscapeCloseController` / `IEscapeClosableWindow` |
| `SharedUI`（`OmniUI.projitems`） | 通过共享工程项复用的 ImGui 控件、主题、窗口框架、集合工具及可选 `LiquidGlass` 渲染组件 |

## 宿主接入

```csharp
using Dalamud.Plugin;
using TreeTools;

public sealed class Plugin : IAsyncDalamudPlugin
{
    private readonly Runtime runtime;

    public string Name => "MyPlugin";

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        runtime = Runtime.Prepare(pluginInterface);
    }

    public Task LoadAsync(CancellationToken cancellationToken) =>
        runtime.StartServicesAsync([], cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await runtime.StopTaskHelpersAsync();
        await runtime.DisposeAsync();
    }
}
```

- `Runtime.Prepare` 在后台基于模块副本启动 `FFXIVClientStructs.Expansion` 原生地址扫描，并在 `StartServicesAsync` 中按依赖顺序初始化服务。
- 卸载阶段先停止业务入口与任务队列，再调用 `DisposeAsync` 逆序释放服务、Hook 与原生地址状态。

## 模块任务托管

```csharp
using TreeTools.Lifecycle;
using TreeTools.Threading;

protected override void OnStart(FeatureLifetime activation)
{
    var tasks = new TaskHelper { TimeoutMS = 0 };
    activation.Add(tasks);

    tasks.EnqueueAsync(async token =>
    {
        await DoWorkAsync(token);
    });
}
```

将 `TaskHelper` 纳入 `FeatureLifetime` 后，模块停用会自动触发取消并等待队列收尾。

## 游戏数据维护工具

本工程提供独立构建模式用于维护 Omni 游戏数据资源（依赖 `OmniToolbox.Common` 源码）：

```powershell
dotnet build lib/TreeTools/TreeTools.csproj -p:TreeToolsGameDataTool=true -c Debug --artifacts-path <仓库外目录>
dotnet <仓库外目录>/bin/TreeTools/debug/TreeTools.dll <generate|verify|export> [参数]
```

## 依赖边界

| 接入场景 | 要求 |
| --- | --- |
| Omni 内置与本地模块 | 宿主已内置 `TreeTools`、`OmenTools` 与 `FFXIVClientStructs.Expansion`，无需单独携带 |
| 在线 `.cs` 模块 | 宿主自动提供编译引用，直接导入所需命名空间即可 |
| 在线 `.dll` 模块 | 使用与当前宿主一致的依赖版本编译，不将共享库打入模块产物 |
| 独立插件项目 | 需同时引用兼容版本的 `OmenTools` 与 `FFXIVClientStructs.Expansion` |

本仓库只承载可复用的运行时与适配层逻辑；插件专用的凭据、验证协议与授权策略由宿主自身维护。上游 `OmenTools`、`AddonToolkit` 与 `FFXIVClientStructs.Expansion` 保持固定提交，不在子模块内维护私有补丁；原生 UI 扩展控制器与宿主界面封装统一位于 [OmniToolbox.Common](https://github.com/YouShux/OmniToolbox.Common) 的 `OmniToolbox.NativeUI`。
