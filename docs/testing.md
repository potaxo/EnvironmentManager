# 测试指南

## 自动化测试

在 Windows 11 x64 上使用 .NET 10 SDK 构建并运行。

```powershell
dotnet build EnvironmentManager.slnx -c Release
dotnet test --solution EnvironmentManager.slnx -c Release --no-build
```

核心测试使用可控平台覆盖应用身份、幂等协调、未知状态、超时、取消、配置恢复和并发写入。Windows 套件也测试管理员目标白名单和消息大小上限。

交互式 Windows 会话中可启用真实窗口测试。受控 Win32 夹具覆盖普通启动和关闭、最小化恢复、多个窗口、确认弹窗、后台进程以及并发执行。Calculator 测试覆盖打包应用发现、启动和关闭窗口，发现 Calculator 处于活动状态时会跳过。

```powershell
$env:EM_RUN_DESKTOP_TESTS = '1'
$env:EM_RUN_CALCULATOR_TEST = '1'
dotnet test --solution EnvironmentManager.slnx -c Release --no-build --max-parallel-test-modules 1
```

## 桌面验证

测试前给 `EM_DATA_DIRECTORY` 指定新的目录，隔离日用配置和历史记录。

1. 启动 EM，确认没有模式时首页显示 **Create mode**。点击后应进入 **Modes**，名称输入框应获得焦点。保存首个模式后，首页应显示对应模式按钮。
2. 新建多个模式，验证按钮换行和滚动。选一个没有应用规则的测试模式，点击一次即可应用，最近应用的模式应高亮。
3. 使用受控应用验证应用行的右键菜单。检查 **Details**，并核对 **Start**、**Close windows** 和 **Exit app** 的目标及结果。
4. 如需测试管理员助手，先构建可选的原生启动程序。在普通 Windows 桌面会话中通过 UAC 安装，再启用会话。验证 Task Manager 或 Windows Features 的正常启动和退出。勾选启动偏好后重开 EM，检查自动连接及退出后的任务状态。

操作历史、应用配置和命令输出可能包含本机路径、应用名称或其他本地数据。公开问题报告前请检查并删去这些信息。
