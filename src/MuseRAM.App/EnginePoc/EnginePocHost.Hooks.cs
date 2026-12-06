using MuseRAM.Core;

namespace MuseRAM.App;

internal sealed partial class EnginePocHost
{
    public UiYield YieldForRender()
    {
        var context = SynchronizationContext.Current ?? throw new InvalidOperationException("Engine PoC requires its STA synchronization context.");
        return new UiYield(continuation => context.Post(_ => continuation(), null));
    }

    public TimeSpan CurrentSessionUptime() => _runtime.CurrentSessionUptime();
    public string Text(string key, params object?[] args)
    {
        var texts = UiTextCatalog.For(UiLanguageCatalog.FromCode(_engine.Settings.LanguageCode));
        var text = texts.GetValueOrDefault(key, key);
        return args.Length == 0 ? text : string.Format(text, args);
    }

    public bool TryUpdateSettings(Action<LocalSettings> mutate)
    {
        var result = _engine.TryUpdateSettings(mutate);
        if (result.Succeeded) return true;
        Log.Error("Unable to save settings.", result.Error!);
        return false;
    }

    private readonly MemoryCompositionReader _compositionReader = new();
    public MemoryComposition? ReadComposition()
    {
        try { return _compositionReader.Read(_engine.CurrentMemory, _engine.ProcessSampler.LastCaptureTotals); }
        catch (Exception exception)
        {
            Log.Warning("Memory composition could not be read.", exception);
            return null;
        }
    }

    public bool IsHealthWindowVisible => false;
    public void AfterThaw(IReadOnlyList<ThawResult> results, bool announce) { }
    public void KeepHealthSelfReading() { }
    public void AfterHealthStored() { }
    public void AfterRuleStatesObserved() { }
    public void AfterReboundHistoryObserved() { }
    public void AfterBenefitLearningObserved() { }
    public void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory) => UpdateMetricsIfDue(memory);
    // These two observations were embedded in the window's metric rendering. They mutate
    // tracker state, so the headless version must keep them even though it renders no text.
    public void UpdateMetrics(MemorySnapshot memory)
    {
        if (_engine.ReboundTracker.HasResult) _engine.ReboundTracker.Observe(memory, DateTimeOffset.Now);
        _engine.ObserveLongIdlePresence();
    }

    private DateTimeOffset? _lastMemoryMetricsAt;
    private void UpdateMetricsIfDue(MemorySnapshot memory)
    {
        var now = DateTimeOffset.UtcNow;
        if (_lastMemoryMetricsAt.HasValue && now - _lastMemoryMetricsAt.Value < TimeSpan.FromSeconds(2.5)) return;
        _lastMemoryMetricsAt = now;
        UpdateMetrics(memory);
    }
}
