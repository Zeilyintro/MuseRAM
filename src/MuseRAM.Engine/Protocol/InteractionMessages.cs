using MuseRAM.Core;

namespace MuseRAM.Engine.Protocol;

public sealed record EngineApplicationIdentity(string FamilyKey, string DisplayName, string? ExecutablePath = null);
public sealed record BusyLeaseRequest(string Reason, TimeSpan MaxDuration);
public enum BusyLeaseCode { Acquired, Busy, Released, InvalidRequest }
public sealed record BusyLeaseResult(BusyLeaseCode Code, string? LeaseId = null);
public enum DeepReleaseCode { Prepared, Completed, Busy, NoCandidates, SnapshotUnavailable, NeedsForceTermination, LeaseExpired, Failed }
public sealed record DeepReleaseCandidateDto(EngineApplicationIdentity Identity, long WorkingSetBytes,
    BackgroundActivityState ActivityState, bool IsSuggested);
public sealed record ExecuteDeepReleaseCommand(string LeaseId, EngineApplicationIdentity[] Applications, string[] ServiceNames);
public sealed record DeepReleaseResult(DeepReleaseCode Code, string? LeaseId = null,
    DeepReleaseCandidateDto[]? Candidates = null, ServiceSuggestion[]? Services = null,
    bool EnhancedSafety = false, int RemainingCount = 0);
public sealed record EngineFreezeResult(FreezeRefusal Refusal, string? DisplayName = null,
    long WorkingSetBeforeBytes = 0, bool Busy = false);
public sealed record EngineThawResult(string FamilyKey, string DisplayName, ThawReason Reason, int ResumeFailures);
public sealed record EngineThawed(EngineThawResult[] Results, bool UserRequested, bool NeedsPrompt);
