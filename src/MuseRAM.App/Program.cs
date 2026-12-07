using System.Runtime.CompilerServices;

namespace MuseRAM.App;

internal static class Program
{
    internal static long EnteredAt { get; private set; }
    [STAThread]
    public static int Main(string[] args)
    {
        EnteredAt = System.Diagnostics.Stopwatch.GetTimestamp();
        return SelectRole(args) == ProcessRole.Engine ? EngineRoleHost.Run(args) : RunWpf();
    }

    internal static ProcessRole SelectRole(string[] args) => UpdateCompletionService.IsRequested(args)
        ? ProcessRole.UpdateCompletion : args.Contains("--ui", StringComparer.Ordinal)
            ? ProcessRole.Interface : ProcessRole.Engine;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWpf()
    {
        // Resolve the generated entry only on the normal path. A delegate preserves its
        // exception semantics; command-line arguments remain owned by the generated entry.
        var entry = typeof(Program).Assembly.GetType(typeof(Program).Namespace + ".App", throwOnError: true)!
            .GetMethod("Main", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        entry.CreateDelegate<Action>()();
        return Environment.ExitCode;
    }
}

internal enum ProcessRole { Engine, Interface, UpdateCompletion }
