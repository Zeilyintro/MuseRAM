using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace MuseRAM.App;

// No custom Application.ThreadException handler exists on the engine path. Mirror its
// default continue / quit (exit code zero), noninteractive and WarningException behavior.
internal static class NativeThreadException
{
    [ThreadStatic] private static bool _handling;
    internal static void Handle(Exception exception) => Handle(exception, Environment.UserInteractive, Show, () => Environment.Exit(0));

    internal static void Handle(Exception exception, bool interactive, Func<Exception, int> show, Action quit)
    {
        if (_handling) return;
        _handling = true;
        try
        {
            if (AppContext.TryGetSwitch("System.Windows.Forms.DoNotCatchUnhandledExceptions", out var rethrow) && rethrow)
                ExceptionDispatchInfo.Capture(exception).Throw();
            if (!interactive) return;
            var result = show(exception);
            if (result == 3) quit(); // DialogResult.Abort
            else if (result == 6 && exception is WarningException { HelpUrl: { } url })
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        finally { _handling = false; }
    }

    private static int Show(Exception exception)
    {
        var warning = exception is WarningException;
        var chinese = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        var buttons = new List<(int Id, string Text)> { (2, chinese ? "继续" : "Continue") };
        if (!warning) buttons.Add((3, chinese ? "退出" : "Quit"));
        else if (exception is WarningException { HelpUrl: not null }) buttons.Add((6, chinese ? "帮助" : "Help"));
        var allocated = new List<nint>();
        nint Text(string value) { var pointer = Marshal.StringToHGlobalUni(value); allocated.Add(pointer); return pointer; }
        try
        {
            var size = Marshal.SizeOf<TaskButton>();
            var buffer = Marshal.AllocHGlobal(size * buttons.Count);
            allocated.Add(buffer);
            for (var i = 0; i < buttons.Count; i++)
                Marshal.StructureToPtr(new TaskButton { Id = buttons[i].Id, Text = Text(buttons[i].Text) }, buffer + i * size, false);
            var details = exception + "\n\n" + string.Join("\n", AppDomain.CurrentDomain.GetAssemblies().Select(a => a.FullName));
            var config = new TaskDialogConfig
            {
                Size = (uint)Marshal.SizeOf<TaskDialogConfig>(), Flags = 0x8, // allow cancellation = Continue
                Title = Text("Microsoft .NET Framework"), MainIcon = -2,
                Instruction = Text(warning ? exception.Message : chinese ? "应用程序中发生了未经处理的异常。" : "Unhandled exception has occurred in your application."),
                Content = Text(warning ? string.Empty : exception.Message),
                ButtonCount = (uint)buttons.Count, Buttons = buffer, DefaultButton = 2,
                Expanded = warning ? 0 : Text(details),
                ExpandedControl = Text(chinese ? "详细信息" : "Details"),
                CollapsedControl = Text(chinese ? "隐藏详细信息" : "Hide details")
            };
            if (TaskDialogIndirect(ref config, out var button, 0, 0) >= 0) return button;
            var fallback = NativeMethods.MessageBox(0, details, "Microsoft .NET Framework", 0x5 | 0x10 | 0x40000);
            return fallback == 2 ? 3 : 2;
        }
        finally { foreach (var pointer in allocated) Marshal.FreeHGlobal(pointer); }
    }
    // SDK TASKDIALOGCONFIG/TASKDIALOG_BUTTON use pack(1), including the pointer fields.
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct TaskButton { internal int Id; internal nint Text; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct TaskDialogConfig
    {
        internal uint Size;
        internal nint Parent, Instance;
        internal uint Flags, CommonButtons;
        internal nint Title, MainIcon, Instruction, Content;
        internal uint ButtonCount;
        internal nint Buttons;
        internal int DefaultButton;
        internal uint RadioCount;
        internal nint Radios;
        internal int DefaultRadio;
        internal nint Verification, Expanded, ExpandedControl, CollapsedControl, FooterIcon, Footer, Callback, CallbackData;
        internal uint Width;
    }
    [DllImport("comctl32.dll", ExactSpelling = true)] private static extern int TaskDialogIndirect(ref TaskDialogConfig config, out int button, nint radio, nint verification);
}
