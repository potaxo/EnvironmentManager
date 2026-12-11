# EM — Environment Manager

EM 是面向 Windows 的本地应用生命周期与工作环境管理器。它可以发现桌面和 Microsoft Store 应用，检查关联进程和窗口，按需启动或请求正常关闭，并一次性应用用户配置的工作环境规则。

## 安装与启动

使用 Windows 11 x64 和 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)。完成下方源码构建后，保持发布文件夹中的文件在一起，以普通用户运行 `EM.Desktop.exe`。

1. 在 **Applications** 搜索应用。右键点击对应应用行，即可查看 **Details**，或执行 **Start**、**Close windows**、**Exit app**。用 **Add app** 注册未发现的 EXE 或 LNK。
2. 首次使用时，在 **Overview** 点击 **Create mode**，即可进入 **Modes** 并输入首个模式的名称。之后可在 **Modes** 用 **New mode** 新建，用右键菜单重命名、复制或删除。名称在按 Enter 或移开焦点时保存，按 Esc 取消。修改目标会自动保存，点击左侧模式即可查看执行计划。右上角提供导入与导出。在 **Overview** 点击任一模式按钮即可应用，或使用托盘菜单。新增模式会出现在首页，按钮自动换行，超过可见高度时可滚动。**Ensure window open** 会恢复最小化窗口，并为模式中最后一项可执行的窗口规则请求前台焦点。
3. 在 **Activity** 查看核验结果。**Close windows** 允许关联进程留在后台，**Exit app** 需要核验关联进程已退出。应用要求保存或确认时，由用户处理提示。
4. 在 **Settings** 设置主题、刷新频率、操作超时、关闭确认和托盘行为。首次打开时 EM 保存当前系统主题，后续沿用设置。选择 **Use system theme once** 可重新取用一次当前系统主题。启用托盘时，关主窗口会隐藏 EM。在托盘菜单或设置页选择 **Exit EM** 可完整退出。
5. 如果构建了可选的管理员组件，在 **Settings → Administrator access** 选择 **Install administrator access**，通过一次 Windows UAC 为当前管理员账户登记助手。勾选 **Enable administrator access for this session** 后，可用 **Keep enabled when EM starts** 保存启动偏好，之后 EM 会复用登记的授权。该偏好默认关闭。取消子选项会保留当前会话，关闭主开关会结束会话并清除启动偏好。完整退出 EM 会结束助手。**Revoke authorization** 可以撤销登记。助手只处理 Task Manager 和 Windows Features 的查询、启动和正常关闭。

配置与有限的操作历史保存在 `%LOCALAPPDATA%\EnvironmentManager\configuration.json`。便携测试可设置 `EM_DATA_DIRECTORY` 指定独立目录。首次运行时模式列表为空，可按需创建 Work、VR 或其他模式。模式导出保存应用 ID，导入到不同设备后应确认这些 ID 能解析。

## 构建与测试

```powershell
dotnet build EnvironmentManager.slnx -c Release
dotnet test --solution EnvironmentManager.slnx -c Release
$emOutput = Join-Path $PWD 'artifacts\EM-win-x64'
dotnet publish src/EM.Desktop -c Release -o $emOutput
dotnet publish src/EM.Cli -c Release -o $emOutput
```

构建需要 .NET 10 SDK。要同时发布可选的管理员组件，请安装 x64 MinGW-w64 GCC，确保 `gcc` 在 PATH 中，并给 EM.Desktop 的发布命令加上 `-p:EMBuildProtectedLauncher=true`。Windows 桌面集成测试需要交互会话和显式启用。 [测试指南](docs/testing.md)

## CLI

```powershell
.\artifacts\EM-win-x64\em.exe apps list
.\artifacts\EM-win-x64\em.exe apps inspect 'Windows Features'
.\artifacts\EM-win-x64\em.exe modes preview 'Work'
.\artifacts\EM-win-x64\em.exe history
```

CLI 输出 JSON。应用操作支持 `apps start <ID>` 和 `apps close <ID> windows|exit`。模式操作支持 `modes list`、`modes preview <ID>` 和 `modes apply <ID>`。GUI 与 CLI 共用运行时、配置文件和操作协调。退出码 0 表示成功或目标已满足，1 表示调用错误，2 表示目标未完全达成，130 表示取消。

## 当前范围

基础版本支持普通权限下的通用应用操作，并为两项固定 Windows 应用提供会话级提权。独立 CLI 仍使用其自身的权限。扩展受支持的管理员应用、后台托盘退出命令、服务停止和 MCP 接口仍在路线图中。不同 Store 应用可以由不同运行机制实现，完整退出以各应用的可观察结果为准。

## 项目文档

- [架构](docs/architecture.md)
- [应用生命周期](docs/application-lifecycle.md)
- [路线图](docs/roadmap.md)
- [测试指南](docs/testing.md)

## 许可证

EM 源码采用 MIT 许可证。第三方 NuGet 依赖沿用各自的许可证。 [EM 许可证](LICENSE) · [WPF UI](https://www.nuget.org/packages/WPF-UI/4.3.0) · [CommunityToolkit.Mvvm](https://www.nuget.org/packages/CommunityToolkit.Mvvm/8.4.2) · [xUnit v3](https://www.nuget.org/packages/xunit.v3/4.0.4)
