# 年年互联 / Nian Link

> 一套键鼠，多台电脑。Windows / macOS 局域网多设备协同：共享键鼠、预览画面、互传文件。

[English](README.en.md) · [安装与使用](docs/USER-GUIDE.md) · [构建说明](docs/BUILDING.md) · [参与贡献](CONTRIBUTING.md) · [第三方组件](THIRD-PARTY-NOTICES.md)

![状态](https://img.shields.io/badge/status-experimental-orange)
![许可](https://img.shields.io/badge/license-GPL--2.0--only-blue)
![平台](https://img.shields.io/badge/platform-Windows%20%7C%20macOS-lightgrey)

**开发中 / 内测：多设备候选版本 0.3.2。** 目前提供便携内测包，不承诺稳定、自动重连或无人值守访问。Windows 包未签名，Mac 端未公证。第三方许可和对应源码审查尚未完成。

**main 分支更新**　Windows 主控新增「只收回键鼠」和断网后的「确认网络并恢复」，修正共用显示器的重复切换路径和快捷键冲突。上述改动尚未包含在 v0.3.2 下载包中。详见[操作说明](docs/USER-GUIDE.md)及[验证记录](docs/稳定性改进计划.md)。

## 第一次用年年互联

**[打开完整图文教程](docs/USER-GUIDE.md)**　[选下载包](docs/USER-GUIDE.md#下载与启动) · [配对两台电脑](docs/USER-GUIDE.md#首次配对) · [查看设备画面](docs/USER-GUIDE.md#设备画面) · [传文件](docs/USER-GUIDE.md#文件与剪贴板) · [排查问题](docs/USER-GUIDE.md#常见问题)

1. **选对包。** 接着键盘鼠标的 Windows 下载 Host。另一台 Windows 下载 Peer，Apple 芯片 Mac 下载 arm64。请到 [v0.3.2 下载页](https://github.com/ChaoJiNianNian/nian-link-public/releases/tag/v0.3.2) 选择对应 ZIP。
2. **连接两台电脑。** 两端进入「发现与配对」。被控端开放发现，主控选择设备发起安全配对。双方核对完整指纹，再确认两端都已连接。
3. **切过去，再切回来。** 在「设备」选目标，点「切换到这台电脑」。默认用 **Ctrl + Alt + F11** 归还主控。
4. **想在 Windows 看 Mac 桌面？** Mac 开启「允许对方看 Mac 画面」，Windows 选中这台 Mac 并开启「允许查看对方画面」。[分别检查两端权限](docs/USER-GUIDE.md#设备画面)。

![设备画面操作示意，预览、开始操作、打开文件夹、归还键鼠](docs/demos/device-preview.gif)

*上图是模拟桌面的操作动画，用来说明查看和控制的区别。实际画面取决于授权和网络。*

## 能做什么

- **键鼠共享**：一台 Windows 主控，最多 4 台 Windows / macOS 被控（同一局域网）；临时交接控制权后可归还，被控端保持本机操作。
- **画面预览**：主控/被控双向查看对方画面，支持小窗与独立窗口、手动开关与刷新频率。
- **文件互传**：拖拽发送、共享文件夹、收件目录。
- **剪贴板**：只同步文字与链接，不同步图片。
- **显示器切源**：一对一场景下按 DDC/CI 能力切换共用显示器输入（需硬件支持）。
- **无线顺畅模式（Mac）**：减少 AWDL 无线干扰导致的鼠标卡顿；首次开启需一次系统授权，之后可即时开关。

多设备候选以一台 Windows 为主控；目前只在两台被控同时在线的情况下做过实测，四台同时在线尚未验收。不提供互联网穿透或无人值守远程访问。

## 界面预览

<details>
<summary>展开查看 Windows 和 Mac 的 8 张界面参考图</summary>

以下测试截图展示入口位置，部分画面处于未连接或未授权状态。Windows 图来自 WPF 测试夹具，Mac 图来自 Avalonia Headless，设备和资料均为模拟数据。详见[图片来源与核查范围](docs/screenshots/README.md)。

| Windows 主控：设备 | Windows 主控：画面权限 |
| --- | --- |
| ![Windows 主控设备页面，合成设备示例](docs/screenshots/windows-devices.png) | ![Windows 主控画面权限页面](docs/screenshots/windows-screen.png) |

| Windows 被控：本机与主控 | Mac 被控：本机与主控 |
| --- | --- |
| ![Windows 被控设备页面](docs/screenshots/windows-controlled.png) | ![Mac 被控设备页面，Headless 渲染](docs/screenshots/mac-devices.png) |

| Mac：发现与配对 | Mac：画面权限 |
| --- | --- |
| ![Mac 发现与配对页面，Headless 渲染](docs/screenshots/mac-discovery.png) | ![Mac 画面权限页面，Headless 渲染](docs/screenshots/mac-screen.png) |

| Mac：键鼠共享 | Mac：文件与文字 |
| --- | --- |
| ![Mac 键鼠共享页面，Headless 渲染](docs/screenshots/mac-keyboard.png) | ![Mac 文件与文字页面，Headless 渲染](docs/screenshots/mac-files.png) |

</details>

## 技术栈

- Windows 主控 / 被控：.NET 10 + WPF（多设备候选经 `NianLink.DiscoveryPortable` 打包）。
- macOS 被控：.NET 10 + Avalonia 12。
- 键鼠核心：[Deskflow](https://github.com/deskflow/deskflow)（GPL-2.0）；自有托管层负责配对、加密通道、文件/剪贴板/画面消息与状态展示。
- 测试：xUnit 托管测试、Python 仓库自检脚本、Avalonia Headless 界面渲染与截图对比。

## 使用和开发资料

- 使用与配对流程：[安装与使用](docs/USER-GUIDE.md)、[功能详解](docs/功能详解.md)。
- 从源码构建：[构建说明](docs/BUILDING.md)；需要 .NET 10 SDK，Mac 端需要 macOS 14+ 与 Xcode Command Line Tools，原生预览/显示桥组件需另行准备。
- 仓库自检：托管测试、界面渲染检查与公开源码检查脚本见 `tests/` 与 `scripts/`。

## 下载与运行（0.3.2 内测）

- [GitHub Releases](https://github.com/ChaoJiNianNian/nian-link-public/releases/tag/v0.3.2) 提供可直接运行的测试包：
  - Windows 主控端 / 被控端：解压后保留 Keyboard 文件夹并运行 NianLink.DiscoveryPortable.exe（自包含，无需安装 .NET；内含键鼠引擎）
  - macOS 被控端：Apple Silicon，解压后把 NianDeskLink.app 拖到“应用程序”，右键打开
- 测试包未签名/未公证，系统会提示风险；首次配对两端需核对指纹，macOS 需授予辅助功能与屏幕录制权限。
- 当前为实验性内测：两台被控实测通过，断线恢复、四台同时在线与正式安装器仍未验收。

首次配对需两端用户核对设备指纹并确认；macOS 的辅助功能和屏幕录制权限需由用户本人授予。配对文件包含凭据，请勿公开或随源码提交。

## 项目状态与限制

- 三端 0.3.2 候选已完成 UI 复刻与 Mac 被控端逐页修复（状态胶囊、发现的设备列表、真实连接信息、无线顺畅模式）。
- 多设备正式安装包、干净设备安装、断线/应急归还、四台被控同时在线仍未完整验收。
- 旧工具箱的验收记录只证明旧版在特定设备上的表现，不能代替本独立版的自动检查、干净环境构建或双机验收。

## 开源与许可

项目自有且有权许可的代码采用 [GPL-2.0-only](LICENSE)；适用范围见 [许可说明](LICENSE-NOTICE.md)。Deskflow 等第三方组件保留各自的版权、许可证和例外，候选清单见 [第三方组件说明草案](THIRD-PARTY-NOTICES.md)。对应源码、依赖兼容性和内容权属仍需核验；当前不能声称发行许可审查已经完成。

## 进度与参与

- [开源准备计划](docs/开源准备计划.md)
- [参与贡献](CONTRIBUTING.md)
