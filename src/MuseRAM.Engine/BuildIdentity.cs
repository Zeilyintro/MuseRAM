using System.Reflection;

namespace MuseRAM.Engine;

public static class BuildIdentity
{
    public static string Current { get; } = Read(typeof(BuildIdentity).Assembly);

    public static string Read(Assembly assembly) => assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == "MuseRAM.BuildId").Value
        ?? throw new InvalidOperationException("Missing build identity.");
}
