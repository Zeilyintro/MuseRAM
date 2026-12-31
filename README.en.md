# MuseRAM

[简体中文](./README.md) | [English](./README.en.md)

**A Windows memory manager for gamers and power users: see the memory pressure first, decide what to do about it, and get honest numbers on what actually changed.**

[![Latest release](https://img.shields.io/github/v/release/Zeilyintro/MuseRAM)](https://github.com/Zeilyintro/MuseRAM/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/Zeilyintro/MuseRAM/total)](https://github.com/Zeilyintro/MuseRAM/releases)
[![License](https://img.shields.io/github/license/Zeilyintro/MuseRAM)](./LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-blue)

### [⬇ Download the latest release](https://github.com/Zeilyintro/MuseRAM/releases/latest)

![MuseRAM 1.0: a new interface with three palettes in light and dark](./docs/images/hero-en.png)

MuseRAM quietly observes system activity, helps identify background applications suitable for optimization, and reduces memory usage while minimizing disruption to your work.

> Current version: `1.0.0.2`

After almost two months, MuseRAM gets its biggest update yet:

- **A new interface**: layout, colors, and animation rebuilt from scratch, with three palettes in light and dark.
- **Much lighter on its own resources**: the background engine and the window are now separate. In the tray only the natively compiled engine runs, and resident memory drops from about 45 MB to about 13 MB.
- **Memory health check**: see where memory goes, with automatic notes on long-term growth and persistent background usage.
- **Smarter automatic optimization**: pacing follows the actual results, reducing repeated trims that do not last.
- **More new features**: optimize while away, freeze applications, background memory limits, settings import and export, and more.

See the [1.0.0.0 release notes](./docs/releases/1.0.0.0.md) (Chinese) for the full list, and the [1.0.0.1](./docs/releases/1.0.0.1.md) and [1.0.0.2](./docs/releases/1.0.0.2.md) notes for what came after.

![MuseRAM 1.0.0.0 compared with 0.1.7.11](./docs/images/release-performance-1.0.0.0.png)

## Why MuseRAM

- **No inflated numbers**: MuseRAM shows both the working-set reduction of processes and the real change in system-available memory, so you can judge whether an optimization actually mattered.
- **Protection for what matters**: Games, creative tools, and work apps can be protected as a whole or by specific executables, and are never touched automatically.
- **Every decision is visible**: The candidate list shows which applications are eligible for optimization, which are deferred, and why.
- **Learns, with restraint**: It records how past optimizations performed for each app to inform later decisions. Settings and data stay on your machine.

> MuseRAM has goals similar to [Mem Reduct](https://github.com/henrypp/memreduct) and other tools. Mem Reduct is a mature, lightweight open-source memory cleaner; MuseRAM takes a different approach with transparent candidate decisions, per-application protection, and honest reporting of optimization results. Choose whichever suits how you work.

See the [CHANGELOG](./CHANGELOG.md) and [Releases](https://github.com/Zeilyintro/MuseRAM/releases) for recent changes.

## Main Features

- **Clear memory overview**: View memory usage, recent changes, optimization results, and MuseRAM's own resource usage in one place.
- **Memory health check**: Memory composition, top process trends, and load distribution, with automatic notes on unusual patterns.
- **Manual or automatic optimization**: Optimize immediately or let MuseRAM act automatically according to the current system state and actual results.
- **Optimize while away**: Handles idle applications after a long period without input; skipped while video plays or an app is full screen.
- **Global reclaim**: Quickly reclaim memory used by unprotected background processes when you need to free more memory in a short time.
- **System clean**: Cleans memory held by Windows itself, such as the system file cache and duplicate pages, under set conditions. Each item has its own switch, and results appear on the memory health page.
- **Transparent candidate decisions**: See which applications are eligible for optimization and why others are temporarily deferred.
- **Protection and freezing**: Protect an entire application or selected executables, or manually freeze applications you are not using.
- **Benefit learning**: Learn from previous optimization results to make future decisions better suited to real usage.
- **Multiple profiles**: Choose Lite, Turbo, or Ultimate, or adjust a custom profile to suit your needs.
- **Three palettes, light and dark themes, Chinese and English interfaces**: Follow the Windows theme or switch manually.

## Interface Preview

### Memory Health Check

Review memory composition, high-load periods, and top processes; runtime notes record changes worth a look.

![MuseRAM memory health check](./docs/images/health.png)

### Running Processes

View running applications, their current status, and whether they are protected or retained.

![MuseRAM running processes](./docs/images/processes.png)

### Application Protection

Protect an entire application or selected executables, and expand an entry to view related processes.

![MuseRAM application protection](./docs/images/protection.png)

### Benefit Learning

Review historical optimization results, stable memory release, and sample progress for each application, with sorting and search.

![MuseRAM benefit learning](./docs/images/benefit-learning.png)

### Custom Profile

Adjust optimization scope, waiting periods, and other preferences beyond the built-in profiles.

![MuseRAM custom profile](./docs/images/custom-profile.png)

### Settings

Grouped by category, with search.

![MuseRAM settings](./docs/images/settings.png)

## Download and Use

1. Visit [GitHub Releases](https://github.com/Zeilyintro/MuseRAM/releases) and download `MuseRAM.exe`.
2. Put it in a permanent folder before running it; settings and records are stored in the same folder.
3. Grant administrator permission when prompted by Windows.
4. For your first use, keep the default settings and protect important applications used for work, creative tasks, or games.

Requirements:

- 64-bit Windows 10 or Windows 11
- The tray and automatic optimization need no .NET installation
- Opening the main window requires the 64-bit .NET 10 Desktop Runtime ([official download page](https://dotnet.microsoft.com/download/dotnet/10.0); choose the Windows x64 installer under ".NET Desktop Runtime"). MuseRAM tells you and offers the download page if it is missing
- Administrator permission when performing memory optimization

MuseRAM is not code-signed yet. On first run Windows may show "Windows protected your PC". After confirming the file came from this repository's Releases, choose "More info" → "Run anyway".

## Usage Notes

Regular memory optimization does not close applications. However, an application may reload content or respond briefly when that content is used again. Protect applications that are editing documents, creating content, or running important tasks.

Deep Release is different from regular optimization. It is intended for background applications you have confirmed are no longer needed. Check for unsaved work before using it.

Global reclaim bypasses some normal limits to free more background memory quickly without closing applications. It may cause more noticeable memory rebound or reloading later, so protect important applications first.

## Local Data and Privacy

MuseRAM stores settings, protection rules, history, and learning data locally. Diagnostic data collection is disabled by default. When enabled manually, diagnostics are written only to local files and are never uploaded automatically. A small number of recent warnings and errors is kept in memory only, and used only if you choose to attach it to a problem report.

## Feedback

Start with the default profiles. To report a reproducible problem, use Settings > Report an issue, which opens a prefilled GitHub page in your browser, or go to [GitHub Issues](https://github.com/Zeilyintro/MuseRAM/issues) directly.

When reporting an issue, include the MuseRAM version, Windows version, steps leading to the problem, and relevant screenshots when possible. Remove usernames, file paths, and other private information before sharing screenshots or logs.
