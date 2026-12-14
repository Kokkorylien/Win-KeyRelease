# KeyRelease · 释放卡键

Windows 10/11 x64 托盘工具。键盘已经松开、系统仍认为按键按住时，可用鼠标发送松键信号。

[下载 KeyRelease.exe](https://github.com/Kokkorylien/Win-KeyRelease/releases/latest/download/KeyRelease.exe)

1. 将 EXE 放在固定位置，双击运行。左键点击托盘图标手动释放，右键打开菜单，也可显示悬浮按钮。
2. 勾选「开机自启（登录后）」即可在当前用户登录时启动。移动文件后，请退出旧实例，在新位置重新勾选。
3. 自动释放默认 15 秒，无法区分真实长按和卡键。玩游戏前请在逐键规则中排除需要长按的键，或设置独立时限。

配置存放在 HKCU\Software\KeyRelease\Monitor。最近一次释放状态在 %LOCALAPPDATA%\KeyRelease 下，可能包含被释放的键名。程序不能定位卡键来源。

## 命令行

- --enable-startup 注册或修复当前用户的 KeyReleaseRescue 登录启动项。
- --disable-startup 取消该启动项。删除程序前请先取消自启并退出托盘。
- --background 在托盘运行，同一会话只启动一个实例。
- --release 立即手动释放并显示结果。

## 编译和测试

在安装了 .NET Framework 4.x 的 64 位 Windows 中运行 build.cmd。脚本调用系统 C# 编译器生成 KeyRelease.exe，并运行逐键超时、排除和松键事件构造测试。
