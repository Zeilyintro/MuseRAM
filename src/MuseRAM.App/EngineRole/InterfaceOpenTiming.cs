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
        return string.Create(CultureInfo.InvariantCulture,
            $"Interface open: trigger={Request.Trigger}, target={(Request.Flyout ? "Flyout" : "Main")}, cold={Cold.ToString().ToLowerInvariant()}, process start {Ms(processStarted, start):0.000} ms, connected {Ms(connected, start):0.000} ms, window created {Ms(created, start):0.000} ms, first frame {Ms(report.FirstFrameAt, start):0.000} ms, total {Ms(report.FirstFrameAt, start):0.000} ms.");
    }
}
