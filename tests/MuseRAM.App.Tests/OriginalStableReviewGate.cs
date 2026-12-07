using System.Reflection;
using MuseRAM.Core;
namespace MuseRAM.App.Tests;
internal static class OriginalStableReviewGate
{
    private static T Field<T>(EngineHost host, string name) => (T)typeof(EngineHost).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
    internal static IReadOnlyList<NaturalStableStateSnapshot> ApplyFirstBootStableReviewGate(EngineHost host, IEngineObservationHooks hooks,
        IReadOnlyList<NaturalStableStateSnapshot> snapshots)
    {
        var bootStartedAt = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        // TickCount and UtcNow are sampled separately.  Persist a minute bucket so a
        // MuseRAM restart during the same Windows boot cannot look like a new boot.
        var bootTicks = bootStartedAt.UtcTicks -
                        bootStartedAt.UtcTicks % TimeSpan.TicksPerMinute;
        if (host.Settings.FirstBootStableReviewBootUtcTicks != bootTicks)
        {
            if (!hooks.TryUpdateSettings(settings =>
                {
                    settings.FirstBootStableReviewBootUtcTicks = bootTicks;
                    settings.FirstBootStableReviewLaunches.Clear();
                }))
            {
                return snapshots;
            }
            Field<HashSet<string>>(host, "_firstBootAnchorExceededScopeKeys").Clear();
        }

        var seen = host.Settings.FirstBootStableReviewLaunches.ToHashSet(StringComparer.Ordinal);
        var changed = false;
        var result = new List<NaturalStableStateSnapshot>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            var identity = $"{snapshot.ScopeKey}|{snapshot.LaunchSignature}";
            var isFirstInstanceThisBoot = !seen.Contains(identity);
            if (isFirstInstanceThisBoot)
            {
                seen.Add(identity);
                changed = true;
                Field<HashSet<string>>(host, "_firstBootAnchorExceededScopeKeys").Remove(snapshot.ScopeKey);
                Field<Dictionary<string, string>>(host, "_firstBootAnchorPendingLaunchesByScope")[snapshot.ScopeKey] = snapshot.LaunchSignature;
            }
            var requiresAnchorGate = Field<Dictionary<string, string>>(host, "_firstBootAnchorPendingLaunchesByScope").TryGetValue(
                snapshot.ScopeKey, out var pendingLaunchSignature) &&
                string.Equals(pendingLaunchSignature, snapshot.LaunchSignature, StringComparison.Ordinal);
            result.Add(snapshot with { RequiresFirstBootAnchorGate = requiresAnchorGate });
        }
        if (changed)
        {
            _ = hooks.TryUpdateSettings(settings =>
            {
                settings.FirstBootStableReviewLaunches = seen.Take(512).ToList();
            });
        }
        return result;
    }

}
