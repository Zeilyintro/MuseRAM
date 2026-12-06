using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal Func<DateTimeOffset> ApplicationRuleStartedAt { get; set; } = () => DateTimeOffset.UtcNow;
    internal Func<UiYield> YieldForRender { get; set; } = () => default;

    internal ProcessFamilySnapshot[] ResolveOptimizationTarget(OptimizationTargetIdentity? target)
    {
        if (target is null) return Array.Empty<ProcessFamilySnapshot>();
        if (target.ProtectedExecutablePaths is { } paths)
            return ResolveProtectedTargetFamilies(new(target.FamilyKey, target.DisplayName, paths));
        var family = ResolveCurrentTargetFamily(target.FamilyKey, target.ExecutablePath);
        return family is null ? Array.Empty<ProcessFamilySnapshot>() : new[] { family };
    }

    internal ProcessFamilySnapshot? ResolveCurrentTargetFamily(string familyKey, string? path)
    {
        var byKey = _families.FirstOrDefault(family =>
            string.Equals(family.Key, familyKey, StringComparison.OrdinalIgnoreCase));
        if (byKey is not null) return byKey;
        if (string.IsNullOrWhiteSpace(path)) return null;
        var normalized = NormalizeExecutablePath(path);
        return _families.FirstOrDefault(family => family.Processes.Any(process =>
            !string.IsNullOrWhiteSpace(process.ExecutablePath) && string.Equals(
                NormalizeExecutablePath(process.ExecutablePath), normalized, StringComparison.OrdinalIgnoreCase)));
    }
}
