using System.Globalization;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

internal enum InterfacePresentationAction { Main, ShowFlyout, HideFlyout, Ignore }

internal static class InterfacePresentation
{
    internal static InterfacePresentationAction Action(bool flyout, bool toggle, bool visible, bool justHidden) =>
        !flyout ? InterfacePresentationAction.Main : toggle && visible ? InterfacePresentationAction.HideFlyout :
            justHidden ? InterfacePresentationAction.Ignore : InterfacePresentationAction.ShowFlyout;

    internal static void Present(InterfacePresentationAction action, Action showMain, Action showFlyout,
        Action hideFlyout, Action cancel)
    {
        switch (action)
        {
            case InterfacePresentationAction.Main: showMain(); hideFlyout(); break;
            case InterfacePresentationAction.ShowFlyout: showFlyout(); break;
            case InterfacePresentationAction.HideFlyout: cancel(); hideFlyout(); break;
            case InterfacePresentationAction.Ignore: cancel(); break;
        }
    }

    internal static string? Argument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    internal static TrayAnchor? ParseAnchor(string? value)
    {
        var parts = value?.Split(',');
        return parts is { Length: 2 } && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? new(x, y) : null;
    }

    internal static (double X, double Y) ToDips(double x, double y, double dpiX, double dpiY) =>
        (x * 96 / dpiX, y * 96 / dpiY);

    internal static InterfaceOpenRequest Startup(string[] args)
    {
        long.TryParse(Argument(args, "--open-id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id);
        var trigger = args.Contains("--open-update", StringComparer.Ordinal) ? InterfaceOpenTriggers.Update : "Activation";
        return new(id, trigger, args.Contains("--flyout", StringComparer.Ordinal), 0, ParseAnchor(Argument(args, "--anchor")));
    }

    internal static bool ShouldExit(bool mainVisible, bool flyoutVisible, bool changingPresentation,
        bool keepInterface = false) => !mainVisible && !flyoutVisible && !changingPresentation && !keepInterface;
}
