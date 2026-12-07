using System.Runtime.InteropServices;

namespace MuseRAM.App.Tests.AotBaseline;

internal static class OriginalStartupRegistration
{
    private const string TaskName = "MuseRAM";
    private const int TaskLogonInteractiveToken = 3, TaskRunLevelHighest = 1;
    internal static bool IsTaskCurrent(StartupTaskSpec expected, Func<ITaskService>? createService = null)
    {
        ITaskService? service = null;
        ITaskFolder? folder = null;
        IRegisteredTask? task = null;
        try
        {
            service = (createService ?? CreateTaskService)();
            service.Connect();
            folder = service.GetFolder("\\");
            task = folder.GetTask(TaskName);
            var definition = task.Definition;
            var action = (IExecAction)definition.Actions.GetItem(1);
            var trigger = definition.Triggers.GetItem(1);
            return task.Enabled &&
                string.Equals((string?)action.Path, expected.ExecutablePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(((string?)action.Arguments)?.Trim(), expected.Arguments, StringComparison.OrdinalIgnoreCase) &&
                string.Equals((string?)action.WorkingDirectory, expected.WorkingDirectory, StringComparison.OrdinalIgnoreCase) &&
                StartupLaunchPolicy.UserIdsReferToSameAccount(
                    (string?)definition.Principal.UserId,
                    expected.UserId) &&
                (int)definition.Principal.LogonType == TaskLogonInteractiveToken &&
                (int)definition.Principal.RunLevel == TaskRunLevelHighest &&
                StartupTaskValidationPolicy.IsExpectedLogonTrigger(
                    (int)trigger.Type,
                    (string?)((ILogonTrigger)trigger).UserId,
                    expected.UserId);
        }
        catch (COMException exception) when ((uint)exception.HResult == 0x80070002)
        {
            return false;
        }
        catch (FileNotFoundException exception) when ((uint)exception.HResult == 0x80070002)
        {
            return false;
        }
        finally
        {
            ReleaseComObject(task);
            ReleaseComObject(folder);
            ReleaseComObject(service);
        }
    }

    private static ITaskService CreateTaskService() =>
        (ITaskService)Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service") ??
            throw new PlatformNotSupportedException("Windows Task Scheduler is unavailable."))!;

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }
}
