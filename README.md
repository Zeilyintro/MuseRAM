# MuseRAM

[简体中文](./README.md) | [English](./README.en.md)

**面向游戏玩家和进阶用户的 Windows 内存管理工具：先看清内存压力，再决定怎么处理，并如实展示优化的真实效果。**

[![最新版本](https://img.shields.io/github/v/release/Zeilyintro/MuseRAM?label=%E6%9C%80%E6%96%B0%E7%89%88%E6%9C%AC)](https://github.com/Zeilyintro/MuseRAM/releases/latest)
[![下载次数](https://img.shields.io/github/downloads/Zeilyintro/MuseRAM/total?label=%E4%B8%8B%E8%BD%BD)](https://github.com/Zeilyintro/MuseRAM/releases)
[![许可证](https://img.shields.io/github/license/Zeilyintro/MuseRAM?label=%E8%AE%B8%E5%8F%AF%E8%AF%81)](./LICENSE)
![平台](https://img.shields.io/badge/%E5%B9%B3%E5%8F%B0-Windows%2010%20%7C%2011%20x64-blue)

### [⬇ 前往下载最新版本](https://github.com/Zeilyintro/MuseRAM/releases/latest)

![MuseRAM 1.0：全新界面，三套配色与明暗主题](./docs/images/hero.png)

MuseRAM 会安静地观察系统状态，帮助你识别适合处理的后台应用，并在尽量不打扰当前工作的前提下进行内存优化。

> 当前版本：`1.0.0.2`

距离上一个版本将近两个月，MuseRAM 终于迎来一次大更新：

- **全新界面**：从布局、配色到动画全部重做，提供三套配色与明暗主题。
- **针对程序自身做了大量优化**：后台引擎与界面分离，托盘常驻时只运行原生编译的引擎，常驻内存从约 45 MB 降到约 13 MB。
- **内存体检**：看清内存去了哪里，自动记录长期增长、后台持续占用等情况。
- **更聪明的自动优化**：根据实际效果调整节奏，减少无效的反复释放。
- **更多新功能**：离开时优化、应用冻结、后台内存限额、配置导入导出等。

完整更新内容见 [1.0.0.0 更新说明](./docs/releases/1.0.0.0.md)，之后的更新见 [1.0.0.1](./docs/releases/1.0.0.1.md) 和 [1.0.0.2](./docs/releases/1.0.0.2.md)。

![MuseRAM 1.0.0.0 与 0.1.7.11 性能对比](./docs/images/release-performance-1.0.0.0.png)

## 为什么选择 MuseRAM

- **不夸大数字**：同时展示进程工作集的缩减，以及系统可用内存的真实变化，让你判断这次优化是否真的有意义。
- **重要应用有保护**：游戏、创作和工作软件可以整体或按具体程序加入保护，不会被自动处理。
- **每一步都能看懂**：候选列表会说明哪些应用可参与优化，以及哪些被暂缓、为什么暂缓。
- **会学习，也很克制**：记录不同应用的历史优化收益，让后续判断更贴合你的实际使用；设置和数据全部保存在本机。

> MuseRAM 与 [Mem Reduct](https://github.com/henrypp/memreduct) 等工具的目标相近。Mem Reduct 是成熟、轻量的开源内存清理工具；MuseRAM 的取向是更透明的候选判断、应用级保护，以及对优化效果的如实呈现。可以按自己的使用习惯选择。

最新变更见 [CHANGELOG](./CHANGELOG.md) 与 [Releases](https://github.com/Zeilyintro/MuseRAM/releases)。

## 主要功能

- **清晰了解内存状态**：集中查看内存占用、变化趋势、近期优化结果和程序自身开销。
- **内存体检**：查看内存构成、主要进程趋势和负载分布，自动记录长期增长、后台持续占用等异常情况。
- **手动或自动优化**：可以随时立即优化，也可以让 MuseRAM 根据当前状态与实际效果自动处理。
- **离开时优化**：长时间无操作时处理闲置应用，播放视频或全屏时不执行。
- **全域回收**：快速回收未保护后台进程的内存占用，适合需要在短时间释放更多内存的场景。
- **系统清理**：按条件清理系统文件缓存、重复内存页等 Windows 自身占用的内存，每一项都可以单独开关，效果显示在内存体检页。
- **透明的候选判断**：直接查看哪些应用可参与优化，以及暂缓处理的原因。
- **应用保护与冻结**：支持保护整个应用或其中的特定程序，也可以手动冻结暂时不用的应用。
- **收益学习**：记录不同应用的历史优化表现，让后续判断更贴合实际使用情况。
- **多种使用档位**：提供 Lite、Turbo 和 Ultimate，并支持按需要调整自定义档位。
- **三套配色与明暗主题、中英文界面**：可跟随 Windows 主题，也可以手动切换。

![MuseRAM 内存优化效果：系统情景模拟与单进程历史样例](./docs/images/optimization-effects.png)

## 界面预览

### 内存体检

查看内存构成、高负载时段和主要占用进程，运行观察会记录值得留意的变化。

![MuseRAM 内存体检](./docs/images/health.png)

### 运行进程

查看正在运行的应用、当前状态以及保护或保留情况。

![MuseRAM 运行进程](./docs/images/processes.png)

### 应用保护

按整个应用或具体程序设置保护，展开后可以查看相关进程。

![MuseRAM 应用保护](./docs/images/protection.png)

### 收益学习

查看不同应用的历史优化表现、稳定释放情况和样本进度，支持排序与搜索。

![MuseRAM 收益学习](./docs/images/benefit-learning.png)

### 自定义档位

在默认档位之外调整优化范围、等待时间和其他偏好。

![MuseRAM 自定义档位](./docs/images/custom-profile.png)

### 设置

按分类整理，支持搜索。

![MuseRAM 设置](./docs/images/settings.png)

## 下载与使用

1. 前往 [GitHub Releases](https://github.com/Zeilyintro/MuseRAM/releases) 下载 `MuseRAM.exe`。
2. 将程序放在一个固定目录中再运行，设置与记录会保存在同一目录。
3. 按系统提示授予管理员权限。
4. 初次使用建议保留默认设置，并将工作、创作或游戏中的重要应用加入保护。

运行要求：

- Windows 10 或 Windows 11，64 位版本
- 托盘常驻与自动优化无需安装 .NET
- 打开主窗口需要 .NET 10 桌面运行时，64 位版本（[微软官方下载页](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)，在“.NET 桌面运行时”一栏选择 Windows x64）。未安装时 MuseRAM 会提示并提供下载入口
- 执行内存优化时需要管理员权限

MuseRAM 目前没有代码签名。首次运行时 Windows 可能提示“Windows 已保护你的电脑”，确认来源是本仓库的 Releases 后，点击“更多信息”→“仍要运行”即可。

## 使用提醒

常规内存优化不会关闭应用，但应用再次使用相关内容时，可能发生重新载入或短暂响应变化。对于正在编辑文档、处理创作内容或运行重要任务的应用，建议先加入保护。

“深度释放”与常规优化不同，它用于处理你已经确认不再需要的后台应用。执行前请检查是否存在未保存的内容。

“全域回收”会绕过部分常规限制以快速释放更多后台内存，不会关闭应用；但应用后续使用时更可能发生内存回弹或重新加载。重要应用请先加入保护。

## 本地数据与隐私

MuseRAM 的设置、保护规则、历史记录和学习数据保存在本地。诊断数据默认不会收集；即使手动开启，也只写入本地文件，不会自动上传。最近的少量警告和错误只保留在内存中，仅在你主动反馈问题并选择附上时使用。

## 问题反馈

建议优先使用默认档位。遇到可复现的问题时，可以在“设置 → 反馈问题”中填写，提交会在浏览器打开已填好的 GitHub 页面；也可以直接前往 [GitHub Issues](https://github.com/Zeilyintro/MuseRAM/issues)。

提交问题时，请尽量附上 MuseRAM 版本、Windows 版本、问题发生前的操作步骤和必要截图。公开截图或日志前，请先移除用户名、文件路径及其他私人信息。
