namespace MuseRAM.App;

public partial class MainWindow
{
    bool IEngineScheduleHooks.IsBusy => _runtime.IsBusy;
    IEngineObservationHooks IEngineScheduleHooks.ObservationHooks => this;
    IEngineRunHooks IEngineScheduleHooks.CreateRunHooks() => new EngineRunHooks(this, null, null);
    DateTimeOffset IEngineScheduleHooks.ApplicationRuleMuseRamStartedAt() => ApplicationRuleMuseRamStartedAt();
}
