using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal Func<IReadOnlySet<int>?> QueryAudioSessions { get; set; } = AudioSessionProbe.ActiveProcessIds;
    internal event Action<Func<EngineEvent>>? FreezeEvent;

    private ProcessFamilySnapshot? ResolveFreezeTarget(EngineApplicationIdentity identity, out bool isProtected, out IReadOnlySet<int> audio)
    {
        var family = ResolveCurrentTargetFamily(identity.FamilyKey, identity.ExecutablePath);
        isProtected = false;
        audio = new HashSet<int>();
        if (family is null) return null;
        var protection = CurrentProtectionRules();
        var context = protection.CreateContext(_families.SelectMany(item => item.Processes).ToArray());
        var unprotected = protection.FilterUnprotectedProcesses(family, context);
        isProtected = unprotected is null || unprotected.Processes.Count < family.Processes.Count;
        var active = QueryAudioSessions();
        if (active is null) _diagnosticLog.Info("Freeze: audio sessions could not be queried; audio check skipped.");
        audio = active ?? new HashSet<int>();
        return family;
    }

    internal EngineFreezeResult CheckFreeze(EngineApplicationIdentity identity)
    {
        var family = ResolveFreezeTarget(identity, out var isProtected, out var audio);
        return new(family is null ? FreezeRefusal.MissingIdentity : _freezes.Check(family, isProtected, audio, out _));
    }

    internal EngineFreezeResult Freeze(EngineApplicationIdentity identity)
    {
        var family = ResolveFreezeTarget(identity, out var isProtected, out var audio);
        if (family is null) return new(FreezeRefusal.MissingIdentity);
        // Preserve the crash recovery ordering, including refusals on the second check in Freeze.
        PersistFrozenProcesses(family.Processes.Where(process => process.StartTimeFileTimeUtc is not null)
            .Select(process => new FrozenProcessIdentity(process.ProcessId, process.StartTimeFileTimeUtc!.Value)));
        var result = _freezes.Freeze(family, isProtected, audio, DateTimeOffset.UtcNow);
        PersistFrozenProcesses();
        if (!result.Succeeded)
        {
            _diagnosticLog.Info($"Freeze refused: {family.DisplayName} ({family.Key}), {result.Refusal}, pid {result.FailedProcessId}.");
            return new(result.Refusal);
        }
        var frozen = result.Application!;
        _diagnosticLog.Info(
            $"Froze {frozen.DisplayName} ({frozen.FamilyKey}): {frozen.Processes.Count} processes " +
            $"[{string.Join(", ", frozen.Processes.Select(process => process.ProcessId))}], " +
            $"working set before {frozen.WorkingSetBeforeBytes / 1048576d:0} MB.");
        NotifyCoreSnapshot(EngineSnapshotReason.StateChanged);
        return new(FreezeRefusal.None, frozen.DisplayName, frozen.WorkingSetBeforeBytes);
    }

    internal void Thaw(EngineApplicationIdentity identity)
    {
        var family = ResolveCurrentTargetFamily(identity.FamilyKey, identity.ExecutablePath);
        var application = family is null
            ? _freezes.FrozenApplications.FirstOrDefault(item => string.Equals(item.FamilyKey, identity.FamilyKey, StringComparison.OrdinalIgnoreCase))
            : _freezes.FindFrozen(family);
        if (application is not null)
            ReportThaw(new[] { _freezes.Thaw(application, ThawReason.User) }.OfType<ThawResult>().ToArray(), announce: true);
    }
}
