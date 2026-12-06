using System.Runtime.CompilerServices;

namespace MuseRAM.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--engine-poc", StringComparer.Ordinal))
            return EnginePocHost.Run(args);
        return RunWpf();
    }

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
