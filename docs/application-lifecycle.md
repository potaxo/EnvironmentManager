# 应用生命周期

## 发现与身份

目录合并 Start Menu 快捷方式、Shell AppsFolder、当前会话的有窗口进程以及用户注册。HKCU、HKLM 的两个注册表视图可补充已匹配应用的发布者和安装位置。卸载项不作为启动入口。应用图标来自清单的图片资源或可执行文件。

Steam 的开始菜单入口可能是 `steam://rungameid/<数字>`。EM 组合 Steam 应用 ID、已安装清单和可精确定位的主 EXE，例如 VRCFaceTracking。启动交给 Steam，状态与关闭仍按对应主进程和窗口核对。主 EXE 无法从安装目录名确定的 Steam 入口可通过手动注册 EXE 添加。

Steam 客户端按 Valve 程序元数据及已发现的安装路径识别。`ExitApplication` 使用客户端自身的 `-shutdown` 请求，即使其主窗口已经关闭也可以发起。验证范围是客户端及同一安装目录的 Steam CEF 辅助进程。窗口关闭目标仍按普通窗口机制处理。后台客户端的窗口目标使用 Steam 的主界面入口。

传统应用按规范化完整 EXE 路径识别，可显式关联其他 EXE。打包应用按 AUMID 识别，结合包族名、版本化安装路径和清单中的可执行入口。缺少进程 AUMID 时，只在包族和可执行入口同时匹配时关联该进程。应用 ID 在同名 PID 更换时保持稳定，打包应用的版本变化也不改变 ID。

## 启动、关闭和验证

- Win32 启动使用 Windows Shell。打包应用先尝试 `IApplicationActivationManager`，激活失败时使用 Shell AppsFolder。已达到目标时跳过。只有目标明确要求窗口时，才尝试重新激活已在后台运行的打包应用。
- `WindowOpen` 要求可见且未最小化的窗口。应用模式时，最后一项可执行的窗口规则会明确请求前台焦点。Windows 可能拒绝切换焦点，此时 EM 保留窗口状态并在结果中显示焦点未授予。
- 可控制窗口需要有经过验证的会话归属。对于 `ApplicationFrameHost`，还需要通过窗口树找到唯一的打包应用进程，再向其专属顶层窗口发送消息。共享宿主进程始终保留。
- 发送 `WM_CLOSE` 前重新检查 PID、启动时间、应用身份、窗口线程、窗口类别与所属进程。检测到模态或禁用主窗口时返回等待用户操作。收到消息不代表窗口已经关闭。
- `CloseWindows` 使用可见窗口作为目标，窗口消失后可以成功。对于 `ExitApplication`，仅窗口关闭而进程仍存在时返回部分成功。权限不足、无法判定归属、取消或超时分别反映在结构化结果中。

通用适配器已验证 Calculator 的打包应用发现、启动和窗口关闭。托盘中完整退出、仍在运行的后台辅助进程、UWP 挂起和服务停止需要各自的状态证据或经验证的退出接口。

雷神加速器保留现有启动器应用 ID，并额外识别同一安装目录的 `leigod.exe` 主程序。已查看本机两个程序的嵌入清单，均请求管理员权限。识别进程后，Windows 仍可能按 UIPI 拒绝普通进程发出的窗口消息。此时 EM 报告访问被拒绝或操作受阻。完整退出目标需要验证关联进程已停止。

- [Windows 应用的打包、部署和进程](https://learn.microsoft.com/en-us/windows/apps/get-started/intro-pack-dep-proc)
- [Windows 应用身份 API](https://learn.microsoft.com/en-us/windows/win32/api/appmodel/)
- [打包应用激活 API](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-iapplicationactivationmanager-activateapplication)
- [Windows 消息与 UIPI](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-postmessagew)
