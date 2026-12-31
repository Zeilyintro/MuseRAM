# Changelog / 变更日志

All notable changes to MuseRAM are listed here, newest first. Each entry has an English line followed by the original Chinese release note.
以下按时间倒序列出 MuseRAM 的重要变更,每条先给英文,再给中文。完整说明见 [Releases](https://github.com/Zeilyintro/MuseRAM/releases)。

## [1.0.0.2] - 2026-12-31 — System Clean / 系统清理

- New: system clean. Seven items for memory held by Windows itself, such as the system file cache and duplicate memory pages, run along with optimization and global reclaim under set conditions. Each has its own switch and a "Recommended" or "Not recommended" hint.
- New installations start with the four lighter items on; when upgrading, your settings stay as they are and the new items are off until you turn them on (if you never changed a setting, you count as a new installation).
- New: conditions (size and shortest interval) can be adjusted under Custom > System clean, and results appear at the bottom of the memory health page.
- Improved: on the Custom page, Discard and Save stay in a fixed bar at the bottom, and unsaved edits are discarded when you leave. The update download window shows progress, size, and speed (seen from the next update on).
- Fixed: rule-list switches clicked with the mouse looked changed but were not saved.
- 新增：系统清理。针对 Windows 自身占用的内存（系统文件缓存、重复内存页等）提供 7 个项目，按条件随优化和全域回收执行；每项可单独开关，并标出“建议打开”或“不建议打开”。
- 新安装默认打开 4 个影响较小的项目；升级用户的设置保持不变，新项目默认关闭，需要自行打开（从未改过任何设置的，按新安装处理）。
- 新增：在“自定义 → 系统清理”中可调整占用大小和最短间隔，效果显示在内存体检页底部。
- 改进：自定义页的放弃和保存固定在底部，离开时自动放弃未保存的修改；更新下载窗口显示进度、大小和速度（从下一次更新开始可见）。
- 修复：规则列表中的开关用鼠标点击后显示已切换，但实际没有保存。

## [1.0.0.1] - 2026-12-22 — In-app Feedback / 程序内反馈

- New: report a problem from Settings. Submitting opens a prefilled GitHub issue in the browser; nothing is posted until you confirm there. Version details and recent warnings and errors can be attached.
- Paths, app names, your user name, and your computer name are hidden in the attached log by default, and the content can be reviewed or copied before submitting.
- The "engine stopped" and "update failed" dialogs now offer to report the problem.
- 新增：设置中可以直接反馈问题。提交会在浏览器打开已填好的 GitHub 页面，确认后才会发布；可附上版本信息和最近的警告、错误。
- 附带的日志默认隐去路径、应用名称、用户名和电脑名，提交前可以查看或复制内容。
- “引擎已停止”和更新失败的弹窗中新增“反馈此问题”。

## [1.0.0.0] - 2026-12-08 — Official Release / 正式版

- A new interface: layout, colors, and animation rebuilt, with three palettes (Monochrome / Blue / Vibrant Orange) in light and dark.
- Much lighter on its own resources: the background engine and the window are now separate processes. In the tray only the natively compiled engine runs; resident memory (Task Manager "Memory" column) drops from about 45 MB to about 13 MB, and the tray no longer needs .NET installed.
- Memory health check: memory composition, top process trends, load heatmap, and runtime notes on long-term growth and persistent background usage.
- Smarter automatic optimization: pacing follows the actual results, so apps that quickly grow back are trimmed less often.
- New: optimize while away, manual freeze / unfreeze, background memory limits (experimental, off by default), tray quick panel, settings import and export, process search.
- New: automatic update check that also runs while only the tray is up (about a minute after start, then at most once a day). New versions are offered in the tray menu and the window; nothing downloads until you choose to, and "manual only" is still available.
- Changed: opening the main window now requires the .NET 10 Desktop Runtime (previously .NET 8); MuseRAM explains this and offers the download page if it is missing.
- Fixed: several issues, including a system process being handled by the pre-run check, blurry dialog text at 125% scaling, and an unresponsive window when the engine stopped unexpectedly.
- Fixed: the tray icon disappearing or losing its position after tray tools such as MyDock restart; it also comes back by itself after Explorer restarts.
- 距离上一个版本将近两个月，MuseRAM 迎来一次大更新：1.0.0.0 正式版。
- 全新界面：布局、配色到动画全部重做，提供三套配色（简约黑白 / 蓝色 / 活力橙）与明暗主题。
- 针对程序自身做了大量优化：后台引擎与界面分离，托盘常驻时只运行原生编译的引擎，托盘常驻内存约 45 MB → 约 13 MB，托盘常驻不再需要安装 .NET。
- 新增内存体检、运行观察、离开时优化、应用冻结、后台内存限额（实验）、托盘快捷面板、配置导入导出等。
- 新增自动检查更新：只开托盘时也会检查，发现新版本时在托盘菜单和窗口中提示，不会自动下载。
- 修复：托盘图标在 MyDock 等托盘工具重启后消失或位置复原；资源管理器重启后图标会自动恢复。
- 自动优化按实际效果调整节奏，减少无效的反复释放。
- 变更：打开主窗口需要 .NET 10 桌面运行时（原为 .NET 8），未安装时会提示并提供下载入口。
- 完整更新条见 [1.0.0.0 更新说明](./docs/releases/1.0.0.0.md)。

## [0.1.7.11] - 2026-10-12 — Performance / 性能优化

- Lighter on its own resources: in a local sampler benchmark, per-sample time dropped by about 76% and temporary allocations by about 93%. Figures are averages of 20 samples per group and vary by device and load; fewer temporary allocations do not mean resident memory or system usage fall by the same proportion.
- Quieter in the background: while hidden or minimized, the spinner animation and benefit-analysis table stop refreshing. Background sampling and learning continue, and the latest data appears when the window is reopened.
- Fixed: the Optimize Now button is no longer disabled by mistake while checking for updates.
- 本次让 MuseRAM 自身更轻:本机独立采样器对照测试中,单次采样耗时约降低 76%,临时内存分配约减少 93%(每组 20 次采样平均值,实际表现因设备与负载而异)。
- 隐藏或最小化后,转圈动画与收益分析表暂停刷新,后台采样和学习照常运行。
- 修复:检查更新时,“立即优化”按钮不再被误禁用。

## [0.1.7.10] - 2026-09-28 — Fix / 修复版

- Fixed: on some Windows input-device setups, the process stayed in the background after exiting from the system tray.
- 修复:部分 Windows 输入设备环境下,从系统托盘退出后程序进程仍留在后台的问题。

## [0.1.7.9] - 2026-09-04

- Minor maintenance update.
- 小幅维护更新。

## [0.1.7.8] - 2026-08-15

- Clearer wording and status messages.
- 优化文案与状态提示,让信息更清楚、更好理解。

## [0.1.7.7] - 2026-08-14

- Improved steady-state sample review and progress display; smoother scheduled operations and interface details.
- 优化稳态样本复核与进度展示,定时操作和界面细节也更顺手。

## [0.1.7.6] - 2026-08-13

- Added Global Reclaim: frees more background memory quickly, but may cause more noticeable memory rebound or reloading later.
- Fixed some strategy issues and refined usage details.
- 新增全域回收:快速释放更多后台内存,但可能带来更明显的回弹或重新加载。
- 修复部分策略问题,并优化了一些使用细节。

## [0.1.7.5] - 2026-08-12

- Fixed a crash in the protection list.
- 修复了保护列表中的闪退问题。

## [0.1.7.4] - 2026-08-12

- Refined usage details.
- 优化了一些使用细节,让 MuseRAM 更顺手。

## [0.1.7.3] - 2026-08-11

- Improved the steady-state strategy.
- 优化稳态策略。

## [0.1.7.2] - 2026-08-11

- Improved the interface presentation.
- 优化 UI 界面展示。

## [0.1.7.1] - 2026-08-11

- Fixed: the "minimized, observing" state now shows the same gray eye icon as regular observation.
- This release also verified the full automatic-update flow from 0.1.7 to 0.1.7.1.
- 修复:“最小化观察中”现在显示与普通活动观察一致的灰色眼睛图标。
- 本版本同时用于验证 MuseRAM 从 0.1.7 自动更新至 0.1.7.1 的完整流程。

## [0.1.7] - 2026-08-11 — First public beta / 首个公开测试版本

- Memory overview, process and candidate lists.
- Manual and automatic optimization, application protection, and benefit learning.
- Custom profiles, light and dark themes, Chinese and English interface.
- Built-in update check with safe replacement flow.
- Requires Windows 10/11 x64 and the .NET 8 Desktop Runtime.
- 提供内存概览、进程与候选列表。
- 支持手动与自动优化、应用保护和收益学习。
- 支持自定义档位、明暗主题与中英文界面。
- 内置更新检查与安全替换流程。
- 运行要求:Windows 10/11 x64、.NET 8 Desktop Runtime。

[0.1.7.11]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.11
[0.1.7.10]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.10
[0.1.7.9]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.9
[0.1.7.8]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.8
[0.1.7.7]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.7
[0.1.7.6]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.6
[0.1.7.5]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.5
[0.1.7.4]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.4
[0.1.7.3]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.3
[0.1.7.2]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.2
[0.1.7.1]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7.1
[0.1.7]: https://github.com/Zeilyintro/MuseRAM/releases/tag/v0.1.7
