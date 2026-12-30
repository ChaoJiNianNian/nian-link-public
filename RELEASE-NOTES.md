# 年年互联 0.3.3 · Windows 安装版

**接着键鼠的电脑安装 [Windows 主控 Host](https://github.com/ChaoJiNianNian/nian-link-public/releases/download/v0.3.3/NianLink-Host-0.3.3-Setup.exe)，另一台 Windows 安装 [被控 Peer](https://github.com/ChaoJiNianNian/nian-link-public/releases/download/v0.3.3/NianLink-Peer-0.3.3-Setup.exe)。** 双击安装后，从开始菜单打开年年互联。主控内可直接导出被控安装程序和 [Apple 芯片 Mac 0.3.2](https://github.com/ChaoJiNianNian/nian-link-public/releases/download/v0.3.2/NianLink-Mac-0.3.2-arm64.zip)。

如果遇到「请使用显示联动测试包中的专用启动入口」，请退出旧程序，换用这次的安装器。无需移动文件、添加参数或调整显示器。

## 修复与改进

- 修复旧 Windows ZIP 双击误入测试入口、键鼠引擎目录不匹配以及误用单设备引擎、缺少独立配置标记的问题。
- 直接双击、开始菜单和开机启动使用相同的产品入口。重复打开可唤回对应角色的托盘窗口。设置保存失败时保留原值并显示原因。
- 增加「只收回键鼠」、断网后确认恢复，修正共用显示器重复切换、两组快捷键互相覆盖和设备状态显示。默认 Ctrl + Alt + F11 归还控制。
- 主控内嵌可校验的 Windows 被控安装器和 Mac 客户端，无需在第二台电脑上重新下载。

## 使用范围

Windows 10 19041 或以上、Windows 11，x64，自带 .NET。若缺少 WebView2 或 Visual C++ x64 运行库，安装器会提示。升级前请从托盘退出。请核对 SHA256SUMS.txt，仅在可信局域网内使用，配对前核对双方完整指纹。

本次为公开预发布，Windows 未签名。Mac 沿用 0.3.2，未公证，版本差异可能显示提示。真实双机跨平台、实体显示器切源和四台被控并发仍待实机复验。第三方许可与对应源码审查仍在进行。

[图文教程](https://github.com/ChaoJiNianNian/nian-link-public/blob/v0.3.3/docs/USER-GUIDE.md) · [反馈问题](https://github.com/ChaoJiNianNian/nian-link-public/issues)
