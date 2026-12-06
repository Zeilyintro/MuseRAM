using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public partial class MainWindow
{
    private string FormatDeepReleaseCandidate(DeepReleaseCandidateDto candidate)
    {
        var state = candidate.ActivityState switch
        {
            BackgroundActivityState.Idle => T("DeepReleaseIdle"),
            BackgroundActivityState.Working => T("DeepReleaseWorking"),
            BackgroundActivityState.Visible => T("DeepReleaseVisible"),
            _ => T("DeepReleaseObserving")
        };
        return $"{candidate.Identity.DisplayName}  ·  {DisplayFormat.Bytes(candidate.WorkingSetBytes)}  ·  {state}";
    }

    private string FormatDeepReleaseSelection(IReadOnlyCollection<DeepReleaseCandidateDto> candidates) =>
        candidates.Count == 0 ? T("DeepReleaseSelectionEmpty") : TF("DeepReleaseSelectionFormat",
            candidates.Count, DisplayFormat.Bytes(candidates.Sum(candidate => candidate.WorkingSetBytes)));
}
