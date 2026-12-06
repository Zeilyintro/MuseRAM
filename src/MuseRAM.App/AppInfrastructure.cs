using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using MuseRAM.Core;

namespace MuseRAM.App;

public readonly record struct WindowBounds(double Left, double Top, double Width, double Height);

public static class WindowBoundsPolicy
{
    public static WindowBounds CenterAndClamp(
        WindowBounds current,
        double targetWidth,
        double targetHeight,
        WindowBounds workingArea)
    {
        var centerX = current.Left + current.Width / 2;
        var centerY = current.Top + current.Height / 2;
        var maxLeft = workingArea.Left + Math.Max(0, workingArea.Width - targetWidth);
        var maxTop = workingArea.Top + Math.Max(0, workingArea.Height - targetHeight);
        var left = Math.Clamp(centerX - targetWidth / 2, workingArea.Left, maxLeft);
        var top = Math.Clamp(centerY - targetHeight / 2, workingArea.Top, maxTop);
        return new WindowBounds(left, top, targetWidth, targetHeight);
    }
}

public static class EnhancedSafetyBehavior
{
    public static TimeSpan PostTrimSamplingDelay(bool enabled) =>
        enabled ? TimeSpan.FromMilliseconds(150) : TimeSpan.Zero;

    public static TimeSpan DeepReleaseGracePeriod(bool enabled) =>
        enabled ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(900);

    public static bool RequiresForceTerminationConfirmation(bool enabled) => enabled;
}

public enum ApplicationProtectionState
{
    None,
    Partial,
    EntireFamily
}

public sealed record RunningProtectionProcess(
    int ProcessId,
    long WorkingSetBytes);

public sealed record RunningProtectionExecutable(
    string Name,
    string ExecutablePath,
    int InstanceCount,
    long WorkingSetBytes,
    bool IsProtected,
    IReadOnlyList<RunningProtectionProcess> Processes);

public sealed record RunningProtectionCandidate(
    string FamilyKey,
    string DisplayName,
    string ApplicationExecutablePath,
    long WorkingSetBytes,
    int ProcessCount,
    ApplicationProtectionState ProtectionState,
    IReadOnlyList<RunningProtectionExecutable> Executables,
    IReadOnlyList<string> MatchedRuleApplicationPaths);

public sealed record RunningProtectionSelection(
    string ApplicationExecutablePath,
    ApplicationProtectionState ProtectionState,
    IReadOnlyList<string> ProtectedExecutablePaths,
    IReadOnlyList<string> ReplacedRuleApplicationPaths);

public static class RunningProtectionCandidateCatalog
{
    public static IReadOnlyList<RunningProtectionCandidate> Create(
        IReadOnlyList<ProcessFamilySnapshot> families,
        IReadOnlyList<ApplicationProtectionRule> rules)
    {
        var displayFamilies = families;
        var allProcesses = displayFamilies.SelectMany(family => family.Processes).ToArray();
        var wholeFamilyContexts = rules
            .Where(rule => rule.ProtectEntireFamily)
            .Select(rule =>
            {
                var protection = new ProtectionRules(new[] { rule });
                return new WholeFamilyRuleContext(
                    rule,
                    protection,
                    protection.CreateContext(allProcesses));
            })
            .ToArray();
        return displayFamilies
            .Select(family => CreateCandidate(family, rules, wholeFamilyContexts))
            .Where(candidate => candidate is not null)
            .Select(candidate => candidate!)
            .GroupBy(candidate => candidate.ProtectionState == ApplicationProtectionState.EntireFamily
                    ? "protected:" + candidate.ApplicationExecutablePath
                    : "family:" + candidate.FamilyKey,
                StringComparer.OrdinalIgnoreCase)
            .Select(MergeRelatedCandidates)
            .OrderByDescending(candidate => candidate.ProtectionState)
            .ThenByDescending(candidate => candidate.WorkingSetBytes)
            .ThenBy(candidate => candidate.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(candidate => candidate.ApplicationExecutablePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<ApplicationProtectionRule> MergeSelections(
        IReadOnlyList<ApplicationProtectionRule> currentRules,
        IReadOnlyList<RunningProtectionSelection> selections)
    {
        var replacedPaths = selections
            .SelectMany(selection => selection.ReplacedRuleApplicationPaths)
            .Select(TryNormalizePath)
            .Where(path => path is not null)
            .Select(path => path!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var merged = currentRules
            .Where(rule => !replacedPaths.Contains(TryNormalizePath(rule.ApplicationExecutablePath) ?? string.Empty))
            .Select(CloneRule)
            .ToList();

        foreach (var selection in selections)
        {
            if (selection.ProtectionState == ApplicationProtectionState.None) continue;
            merged.Add(new ApplicationProtectionRule
            {
                ApplicationExecutablePath = selection.ApplicationExecutablePath,
                ProtectEntireFamily = selection.ProtectionState == ApplicationProtectionState.EntireFamily,
                ProtectedExecutablePaths = selection.ProtectionState == ApplicationProtectionState.Partial
                    ? selection.ProtectedExecutablePaths.ToList()
                    : new List<string>()
            });
        }
        return merged;
    }

    private static RunningProtectionCandidate? CreateCandidate(
        ProcessFamilySnapshot family,
        IReadOnlyList<ApplicationProtectionRule> rules,
        IReadOnlyList<WholeFamilyRuleContext> wholeFamilyContexts)
    {
        var executables = family.Processes
            .Select(process => new
            {
                Process = process,
                Path = TryNormalizePath(process.ExecutablePath)
            })
            .Where(item => item.Path is not null)
            .GroupBy(item => item.Path!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Path = group.Key,
                Name = group
                    .OrderByDescending(item => item.Process.WorkingSetBytes)
                    .Select(item => item.Process.Name)
                    .First(),
                InstanceCount = group.Count(),
                WorkingSetBytes = group.Sum(item => Math.Max(0, item.Process.WorkingSetBytes)),
                Processes = group
                    .Select(item => new RunningProtectionProcess(
                        item.Process.ProcessId,
                        Math.Max(0, item.Process.WorkingSetBytes)))
                    .OrderByDescending(process => process.WorkingSetBytes)
                    .ThenBy(process => process.ProcessId)
                    .ToArray()
            })
            .OrderByDescending(executable => executable.WorkingSetBytes)
            .ThenBy(executable => executable.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (executables.Length == 0) return null;

        var executablePaths = executables
            .Select(executable => executable.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matchingRules = rules
            .Where(rule => RuleMatchesFamily(rule, executablePaths) ||
                           wholeFamilyContexts.Any(context =>
                               ReferenceEquals(context.Rule, rule) &&
                               context.Protection.IsProtected(family, context.Context)))
            .GroupBy(rule => TryNormalizePath(rule.ApplicationExecutablePath) ?? string.Empty,
                StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(rule => rule.ProtectEntireFamily).First())
            .ToArray();
        var wholeFamilyRule = matchingRules.FirstOrDefault(rule => rule.ProtectEntireFamily);
        var protectedPaths = wholeFamilyRule is not null
            ? executablePaths
            : matchingRules
                .SelectMany(rule => rule.ProtectedExecutablePaths ?? new List<string>())
                .Select(TryNormalizePath)
                .Where(path => path is not null && executablePaths.Contains(path))
                .Select(path => path!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var state = wholeFamilyRule is not null
            ? ApplicationProtectionState.EntireFamily
            : protectedPaths.Count > 0
                ? ApplicationProtectionState.Partial
                : ApplicationProtectionState.None;
        var displayExecutable = executables.FirstOrDefault(executable => string.Equals(
            NormalizeProcessName(executable.Name),
            NormalizeProcessName(family.DisplayName),
            StringComparison.OrdinalIgnoreCase));
        var matchedApplicationPath = matchingRules
            .Select(rule => TryNormalizePath(rule.ApplicationExecutablePath))
            .FirstOrDefault(path => path is not null && executablePaths.Contains(path));
        var applicationPath = wholeFamilyRule is not null
            ? TryNormalizePath(wholeFamilyRule.ApplicationExecutablePath) ?? executables[0].Path
            : displayExecutable?.Path ?? matchedApplicationPath ?? executables[0].Path;
        var entries = executables.Select(executable => new RunningProtectionExecutable(
            executable.Name,
            executable.Path,
            executable.InstanceCount,
            executable.WorkingSetBytes,
            protectedPaths.Contains(executable.Path),
            executable.Processes)).ToArray();
        var matchedRulePaths = matchingRules
            .Select(rule => TryNormalizePath(rule.ApplicationExecutablePath))
            .Where(path => path is not null)
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new RunningProtectionCandidate(
            family.Key,
            family.DisplayName,
            applicationPath,
            family.WorkingSetBytes,
            family.Processes.Count,
            state,
            entries,
            matchedRulePaths);
    }

    private static RunningProtectionCandidate MergeRelatedCandidates(
        IGrouping<string, RunningProtectionCandidate> group)
    {
        var candidates = group.ToArray();
        if (candidates.Length == 1) return candidates[0];
        var applicationPath = candidates[0].ApplicationExecutablePath;
        var primary = candidates.FirstOrDefault(candidate => candidate.Executables.Any(executable =>
                          string.Equals(
                              executable.ExecutablePath,
                              applicationPath,
                              StringComparison.OrdinalIgnoreCase))) ?? candidates[0];
        var executables = candidates
            .SelectMany(candidate => candidate.Executables)
            .GroupBy(executable => executable.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .Select(executablesByPath =>
            {
                var processes = executablesByPath
                    .SelectMany(executable => executable.Processes)
                    .GroupBy(process => process.ProcessId)
                    .Select(processesById => processesById
                        .OrderByDescending(process => process.WorkingSetBytes)
                        .First())
                    .OrderByDescending(process => process.WorkingSetBytes)
                    .ThenBy(process => process.ProcessId)
                    .ToArray();
                return new RunningProtectionExecutable(
                    executablesByPath
                        .OrderByDescending(executable => executable.WorkingSetBytes)
                        .Select(executable => executable.Name)
                        .First(),
                    executablesByPath.Key,
                    processes.Length,
                    processes.Sum(process => process.WorkingSetBytes),
                    executablesByPath.Any(executable => executable.IsProtected),
                    processes);
            })
            .OrderByDescending(executable => executable.WorkingSetBytes)
            .ThenBy(executable => executable.ExecutablePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new RunningProtectionCandidate(
            primary.FamilyKey,
            primary.DisplayName,
            applicationPath,
            candidates.Sum(candidate => candidate.WorkingSetBytes),
            candidates.Sum(candidate => candidate.ProcessCount),
            ApplicationProtectionState.EntireFamily,
            executables,
            candidates
                .SelectMany(candidate => candidate.MatchedRuleApplicationPaths)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());
    }

    private static bool RuleMatchesFamily(
        ApplicationProtectionRule rule,
        IReadOnlySet<string> executablePaths)
    {
        var applicationPath = TryNormalizePath(rule.ApplicationExecutablePath);
        if (applicationPath is not null && executablePaths.Contains(applicationPath)) return true;
        return !rule.ProtectEntireFamily &&
               (rule.ProtectedExecutablePaths ?? new List<string>())
               .Select(TryNormalizePath)
               .Any(path => path is not null && executablePaths.Contains(path));
    }

    private static ApplicationProtectionRule CloneRule(ApplicationProtectionRule rule) => new()
    {
        ApplicationExecutablePath = rule.ApplicationExecutablePath,
        ProtectEntireFamily = rule.ProtectEntireFamily,
        ProtectedExecutablePaths = rule.ProtectedExecutablePaths?.ToList() ?? new List<string>()
    };

    private static string? TryNormalizePath(string? path) =>
        ExecutablePathIdentity.TryNormalize(path, out var normalized) ? normalized : null;

    private static string NormalizeProcessName(string name)
    {
        var normalized = name.Trim();
        return normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? normalized[..^4]
            : normalized;
    }

    private sealed record WholeFamilyRuleContext(
        ApplicationProtectionRule Rule,
        ProtectionRules Protection,
        ProtectionContext Context);
}

public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private bool _disposed;

    public SingleInstanceGuard(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Mutex name is required.", nameof(name));
        _mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
        IsPrimary = createdNew;
    }

    public bool IsPrimary { get; }

    public static bool HasOlderProcess(
        string processName,
        int currentProcessId,
        DateTime currentProcessStartedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                try
                {
                    if (IsOlderProcessCandidate(
                            process.Id,
                            process.StartTime.ToUniversalTime(),
                            currentProcessId,
                            currentProcessStartedAtUtc))
                    {
                        return true;
                    }
                }
                catch
                {
                    // A process can exit while the duplicate-instance check is running.
                }
            }
        }
        return false;
    }

    public static bool IsOlderProcessCandidate(
        int candidateProcessId,
        DateTime candidateStartedAtUtc,
        int currentProcessId,
        DateTime currentProcessStartedAtUtc) =>
        candidateProcessId != currentProcessId &&
        candidateStartedAtUtc < currentProcessStartedAtUtc;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (IsPrimary)
        {
            try { _mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
        _mutex.Dispose();
    }
}

public sealed class SingleInstanceActivation : IDisposable
{
    private readonly EventWaitHandle _event;
    private readonly RegisteredWaitHandle _registration;
    private bool _disposed;

    public SingleInstanceActivation(string name, Action callback)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Event name is required.", nameof(name));
        ArgumentNullException.ThrowIfNull(callback);
        _event = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        _registration = ThreadPool.RegisterWaitForSingleObject(
            _event,
            static (state, timedOut) =>
            {
                if (!timedOut) ((Action)state!).Invoke();
            },
            callback,
            Timeout.InfiniteTimeSpan,
            executeOnlyOnce: false);
    }

    public static bool TrySignal(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            using var activationEvent = EventWaitHandle.OpenExisting(name);
            return activationEvent.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _registration.Unregister(null);
        _event.Dispose();
    }
}

public static class DeepReleaseSelectionPolicy
{
    public static bool IsCheckedByDefault(DeepReleaseCandidate candidate)
    {
        return candidate.IsSuggested;
    }
}

public static class DeepReleaseDialogFlow
{
    public static bool ShouldContinueToServices(bool applicationDialogWasShown, bool applicationDialogConfirmed) =>
        !applicationDialogWasShown || applicationDialogConfirmed;
}

public static class DeepReleasePresentation
{
    public static string FormatCandidate(DeepReleaseCandidate candidate, UiLanguage language)
    {
        var state = candidate.Activity.State switch
        {
            BackgroundActivityState.Idle => Text(language, "DeepReleaseIdle"),
            BackgroundActivityState.Working => Text(language, "DeepReleaseWorking"),
            BackgroundActivityState.Visible => Text(language, "DeepReleaseVisible"),
            _ => Text(language, "DeepReleaseObserving")
        };
        return $"{candidate.Family.DisplayName}  ·  {DisplayFormat.Bytes(candidate.Family.WorkingSetBytes)}  ·  {state}";
    }

    public static string FormatSelection(
        IReadOnlyCollection<DeepReleaseCandidate> candidates,
        UiLanguage language)
    {
        if (candidates.Count == 0) return Text(language, "DeepReleaseSelectionEmpty");
        var workingSetBytes = candidates.Sum(candidate => candidate.Family.WorkingSetBytes);
        return string.Format(
            Text(language, "DeepReleaseSelectionFormat"),
            candidates.Count,
            DisplayFormat.Bytes(workingSetBytes));
    }

    private static string Text(UiLanguage language, string key) => UiTextCatalog.For(language)[key];
}

public static class WindowThemeService
{
    private const int DwmwaCloak = 13;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const long WsCaption = 0x00C00000L;
    private const long WsSysMenu = 0x00080000L;
    private const long WsMinimizeBox = 0x00020000L;
    private const long WsMaximizeBox = 0x00010000L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    public static void EnableNativeWindowAnimations(Window window)
    {
        ApplyNativeWindowStyle(window);
        _ = window.Dispatcher.BeginInvoke(
            () => ApplyNativeWindowStyle(window),
            DispatcherPriority.Loaded);
    }

    public static long NativeAnimationStyle(long style) => style | WsCaption;

    public static string DescribeNativeWindowState(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return "HWND=0x0";
        var style = GetWindowLongPtr(handle, GwlStyle).ToInt64();
        var extendedStyle = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        return $"HWND=0x{handle.ToInt64():X}; Style=0x{style:X}; ExStyle=0x{extendedStyle:X}; " +
               $"Caption={(style & WsCaption) == WsCaption}; SysMenu={(style & WsSysMenu) != 0}; " +
               $"MinBox={(style & WsMinimizeBox) != 0}; MaxBox={(style & WsMaximizeBox) != 0}; " +
               $"AppWindow={(extendedStyle & WsExAppWindow) != 0}; ToolWindow={(extendedStyle & WsExToolWindow) != 0}; " +
               $"NativeVisible={IsWindowVisible(handle)}; Iconic={IsIconic(handle)}";
    }

    private static void ApplyNativeWindowStyle(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var style = GetWindowLongPtr(handle, GwlStyle).ToInt64();
        style = NativeAnimationStyle(style);
        _ = SetWindowLongPtr(handle, GwlStyle, new IntPtr(style));
        _ = SetWindowPos(
            handle,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    public static void ApplyDarkTitleBar(Window window, bool dark)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var enabled = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
        _ = DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
        _ = SetWindowPos(
            handle,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        _ = DwmFlush();
    }

    /// <summary>
    /// Windows 11: paints the native caption in the app's own colours so the title bar blends
    /// into the page while staying a real system title bar (snap, dock and minimize animations).
    /// Older Windows versions ignore the attributes.
    /// </summary>
    public static void ApplyCaptionColors(Window window, System.Windows.Media.Color caption, System.Windows.Media.Color text)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var captionRef = ColorRef(caption);
        var textRef = ColorRef(text);
        _ = DwmSetWindowAttribute(handle, DwmwaCaptionColor, ref captionRef, sizeof(int));
        _ = DwmSetWindowAttribute(handle, DwmwaTextColor, ref textRef, sizeof(int));
    }

    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    /// <summary>COLORREF layout: 0x00BBGGRR. Exposed for tests.</summary>
    public static int ColorRef(System.Windows.Media.Color color) => color.R | (color.G << 8) | (color.B << 16);

    public static bool TrySetCloaked(Window window, bool cloaked)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        var enabled = cloaked ? 1 : 0;
        return DwmSetWindowAttribute(handle, DwmwaCloak, ref enabled, sizeof(int)) == 0;
    }

    public static void FlushComposition() => _ = DwmFlush();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr window,
        int attribute,
        ref int value,
        int valueSize);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}

internal static class ForegroundProcessProbe
{
    public static int? GetProcessId()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero ||
            GetWindowThreadProcessId(window, out var processId) == 0 ||
            processId > int.MaxValue)
        {
            return null;
        }

        return (int)processId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}

public static class AppVersion
{
    public static Version Current => System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0);
}
