using System.Diagnostics;
using System.Globalization;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

internal sealed record InterfaceOpenTiming(InterfaceOpenRequest Request, bool Cold, long ProcessStartedAt)
{
    internal string Format(InterfaceOpenReport report)
    {
        // Reject bogus or mixed-clock reports instead of silently clamping measurements.
        var start = Request.TriggeredAt;
        var processStarted = Cold && report.ProcessStartedAt > 0 ? report.ProcessStartedAt : ProcessStartedAt;
        var connected = Cold ? report.ConnectedAt : ProcessStartedAt;
        var created = Cold ? report.WindowCreatedAt : connected;
        if (processStarted < start || connected < processStarted || created < connected || report.FirstFrameAt < created)
            throw new ArgumentException("Interface timing stages are not monotonic.", nameof(report));
        double Ms(long end, long begin) => (end - begin) * 1000d / Stopwatch.Frequency;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"Interface open: trigger={Request.Trigger}, target={(Request.Flyout ? "Flyout" : "Main")}, cold={Cold.ToString().ToLowerInvariant()}, process start {Ms(processStarted, start):0.000} ms, connected {Ms(connected, start):0.000} ms, window created {Ms(created, start):0.000} ms, first frame {Ms(report.FirstFrameAt, start):0.000} ms, total {Ms(report.FirstFrameAt, start):0.000} ms.");
        // Older synthetic reports may omit details. Production always supplies both groups.
        if (report.Construction is not { } construct || report.Startup is not { } startup) return line;
        var resourceAt = Cold ? startup.AppResourcesAt : processStarted;
        var pipeAt = Cold ? startup.PipeConnectedAt : processStarted;
        var helloAt = Cold ? startup.HandshakeAt : processStarted;
        var snapshotAt = Cold ? startup.FirstSnapshotAt : processStarted;
        if (resourceAt < processStarted || pipeAt < resourceAt || helloAt < pipeAt ||
            snapshotAt < helloAt || snapshotAt > connected || construct.XamlTicks < 0 ||
            construct.LanguageTicks < 0 || construct.ThemeTicks < 0 || construct.RestTicks < 0)
            throw new ArgumentException("Interface timing details are not monotonic or nonnegative.", nameof(report));
        double Segment(long ticks) => Cold ? Ms(ticks, 0) : 0;
        return line + string.Create(CultureInfo.InvariantCulture,
            $" construct: xaml {Segment(construct.XamlTicks):0.000} ms, language {Segment(construct.LanguageTicks):0.000} ms, theme {Segment(construct.ThemeTicks):0.000} ms, rest {Segment(construct.RestTicks):0.000} ms; startup: app resources {Ms(resourceAt, processStarted):0.000} ms, pipe {Ms(pipeAt, resourceAt):0.000} ms, handshake {Ms(helloAt, pipeAt):0.000} ms, snapshot {Ms(snapshotAt, helloAt):0.000} ms.");
    }
}
