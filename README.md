# NTE Steam Bridge · 异环国服版

通过 Steam 启动已有的《异环》（Neverness to Everness）国服官服客户端，无需下载 Steam 国际服。支持 Steam 游玩时长、Shift+Tab 叠加层和 F12 截图。

本项目基于 [Endfield Steam Bridge](https://github.com/SoledadAki/endfield-steam-bridge)（MIT 开源协议）适配改造。

## 下载 v0.1.0

前往 [Releases v0.1.0](https://github.com/Joefixture/nte-steam-bridge/releases/tag/v0.1.0) 下载 [NTESteamBridge-0.1.0-win-x64.zip](https://github.com/Joefixture/nte-steam-bridge/releases/download/v0.1.0/NTESteamBridge-0.1.0-win-x64.zip)，解压后以管理员身份运行 `NTESteamBridge.exe`。

## Steam 信息

- Steam 游戏名（自动识别双区服版本）：
  - `異環`（港台/亚区 Steam）：AppID **`4706890`**
  - `NTE: Neverness to Everness`（国际服 Steam）：AppID **`4508340`**
- 桥接目录：`steamapps\common\NTE Steam CN Bridge`
- 标记文件：`.nte-steam-bridge`
- 数据与备份目录：`%LOCALAPPDATA%\NTESteamBridge`

## 使用方法

1. 登录 Steam，在商店将《异环》（AppID `4706890` 或 `4508340`）加入游戏库；安装并登录完美世界国服客户端。
2. 退出《异环》游戏，并在右下角系统托盘完全退出异环启动器。
3. 以管理员身份运行 `NTESteamBridge.exe`。
4. 确认检测到的启动器路径（`NTELauncher.exe` 或 `NTEGame.exe`）和客户端路径（`Client\WindowsNoEditor\HT\Binaries\Win64\HTGame.exe`）。
5. 点击**“一键载入国服”**，等待 Steam 自动重启完成后，从 Steam 游戏库点击“开始游戏”。

## 与终末地版的关键差异

1. **游戏期间保留官方启动器**
   - 《异环》客户端 `HTGame.exe` 在运行期间通过命名管道（Named Pipe）与 `NTEGame.exe` 通信，完成 OneSDK 自动登录与角色信息同步。
   - 因此本工具**不会**在游戏启动后关闭 `NTEGame.exe`，而是在正常退出 `HTGame.exe` 后自动收尾本轮启动器进程，以便 Steam 正确结束本次游玩计时。
2. **显示官方启动器界面**
   - `NTEGame.exe` 使用 Qt5 Quick（而非 QtWebEngine），无法通过 CDP 静默点击开始按钮。从 Steam 启动时会正常显示异环启动器，方便你完成更新或点击“开始游戏”（游戏启动后启动器会自动最小化/隐藏到托盘）。
3. **支持嵌套 Steam 启动路径**
   - Steam 元数据中的启动文件可能位于子目录（如 `NTEGlobal/NTEGlobalLauncher.exe`），本工具会自动从 `appinfo.vdf` / 分片缓存中读取 Windows 主启动项并完整支持嵌套相对路径的创建、校验、修复与撤回。
4. **重复叠加层清理**
   - 检测到 `HTGame.exe` 的 Steam 叠加层就绪后，会仅关闭辅助程序/启动器上重复的 `gameoverlayui64.exe`，保留游戏本体内的叠加层和 F12 截图通知，同时保持 `NTEGame.exe` 正常运行。

## 权限与安全说明

- Steam 可以使用普通权限或管理员权限运行，本工具不会修改 Steam 的权限、开机启动或兼容性设置。
- Steam 启动的入口程序 `NTEBridge.exe` 为 `asInvoker`；提权由计划任务中的辅助程序 `--assist` 完成（`HighestAvailable`），并加载 Steam 原生 `GameOverlayRenderer64.dll`，避免每次弹窗 UAC。
- 游戏更新后，如 Steam 提示“更新”，**切勿在 Steam 中下载国际服**。请在异环启动器中更新国服，并在本工具点击“同步游戏更新”跳过 Steam 国际服下载。
- 升级或卸除桥接前，请退出游戏和启动器，点击**“撤回载入国服”**即可还原 Steam 安装记录。

## 构建与测试

环境要求：Windows 10/11 x64，.NET Framework 4.8（使用系统自带 `csc.exe`，无需额外安装 SDK）。

```powershell
# 构建 dist\NTEBridge.exe 和 dist\NTESteamBridge.exe
.\build.ps1

# 构建并运行全部测试（manifest/资源校验 + CoreTests 单元测试）
.\test.ps1

# 打包发布 zip 与 SHA256SUMS.txt
.\package.ps1
```

## 致谢与协议

- 上游项目：[SoledadAki/endfield-steam-bridge](https://github.com/SoledadAki/endfield-steam-bridge)
- 开源协议：[MIT License](LICENSE)
