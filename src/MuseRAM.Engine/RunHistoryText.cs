namespace MuseRAM.Engine;

// Diagnostic history retains the original localized log text and on-disk arguments.
internal static class RunHistoryText
{
    private static string Text(string key, UiLanguage language) => key switch
    {
        "DeepReleaseHistoryFormat" => language == UiLanguage.English ? "Deep release: reviewed {0} apps and stopped {1} related services." : "深度释放：检查了 {0} 个应用，停止了 {1} 个关联服务。",
        "HistoryScheduledOptimizationFormat" => language == UiLanguage.English ? "Scheduled optimization: {0}" : "定时优化：{0}",
        "HistoryApplicationRuleOptimizationFormat" => language == UiLanguage.English ? "Application optimization rule: {0}" : "应用优化规则：{0}",
        "HistoryLongIdleOptimizationFormat" => language == UiLanguage.English ? "Long-idle optimization: {0}" : "长期闲置优化：{0}",
        "HistoryManualOptimizationFormat" => language == UiLanguage.English ? "Manual optimization: {0}" : "手动优化：{0}",
        "HistoryAutomaticOptimizationFormat" => language == UiLanguage.English ? "Automatic optimization: {0}" : "自动优化：{0}",
        "PlanCandidatesFormat" => language == UiLanguage.English ? "Found {0} optimization candidates." : "已找到 {0} 个可优化候选应用。",
        "PlanLowPressure" => language == UiLanguage.English ? "Memory pressure is low; optimization is not needed." : "内存压力较低，暂不需要优化。",
        "PlanNoCandidates" => language == UiLanguage.English ? "No application matches the current optimization policy." : "没有找到符合当前策略的可优化应用。",
        "OptimizationNoSuccessfulRequestsWithReason" => language == UiLanguage.English ? "No process completed optimization ({0} skipped: {1})" : "没有进程完成优化（跳过 {0} 个：{1}）",
        "OptimizationNoSuccessfulRequests" => language == UiLanguage.English ? "No process completed optimization" : "没有进程完成优化",
        "OptimizationResultFormat" => language == UiLanguage.English ? "Working set -{0}, available memory {1}" : "工作集 -{0}，可用内存 {1}",
        "SkipReasonForeground" => language == UiLanguage.English ? "a related program is in the foreground" : "相关程序在前台",
        "SkipReasonVisibleWindow" => language == UiLanguage.English ? "the program has a visible window" : "程序有可见窗口",
        "SkipReasonIdentity" => language == UiLanguage.English ? "the process was replaced" : "进程已被替换",
        _ => key
    };

    internal static string Format(ActivityHistoryEntry entry, UiLanguage language)
    {
        if (!string.IsNullOrWhiteSpace(entry.LegacyText)) return entry.LegacyText;
        if (string.IsNullOrWhiteSpace(entry.ResourceKey)) return string.Empty;
        var arguments = entry.Arguments.Cast<object?>().ToArray();
        if (!string.IsNullOrWhiteSpace(entry.NestedResourceKey) &&
            entry.NestedArgumentIndex >= 0 && entry.NestedArgumentIndex < arguments.Length)
            arguments[entry.NestedArgumentIndex] = string.Format(Text(entry.NestedResourceKey, language),
                (entry.NestedArguments ?? Array.Empty<string>()).Cast<object?>().ToArray());
        return $"{entry.OccurredAt.ToLocalTime():HH:mm:ss}  {string.Format(Text(entry.ResourceKey, language), arguments)}";
    }

    internal static string? SummarizeSkipReasons(IReadOnlyList<string> reasons, UiLanguage language)
    {
        if (reasons.Count == 0) return null;
        var top = reasons.GroupBy(Classify).OrderByDescending(group => group.Count()).First();
        return top.Key is "SkipReasonForeground" or "SkipReasonVisibleWindow" or "SkipReasonIdentity"
            ? Text(top.Key, language) : top.First();
    }

    internal static string ResolveSkipCode(string code, UiLanguage language) => code is
        "SkipReasonForeground" or "SkipReasonVisibleWindow" or "SkipReasonIdentity" ? Text(code, language) : code;

    internal static string Classify(string reason) =>
        reason.StartsWith("应用已切换到前台", StringComparison.Ordinal) ? "SkipReasonForeground"
        : reason.StartsWith("应用已有可见或最小化窗口", StringComparison.Ordinal) ? "SkipReasonVisibleWindow"
        : reason.Contains("PID 已属于另一个进程", StringComparison.Ordinal) ? "SkipReasonIdentity" : reason;
}
