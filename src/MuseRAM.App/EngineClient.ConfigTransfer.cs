using System.IO;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public sealed partial class EngineClient
{
    public async Task<ConfigTransferResult> TransferConfigurationAsync(ConfigTransferCommand command)
    {
        var response = await SendAsync(new(EngineRequestKind.TransferConfiguration, ConfigTransfer: command), Timeout.InfiniteTimeSpan);
        return response.ConfigTransfer ?? new(false, Error: response.Status.ToString());
    }
}

// Preserve the original remote exception name in the existing UI diagnostic format.
internal sealed class EngineTransferException(string? message, string? remoteType) : IOException(message)
{
    internal string RemoteType { get; } = remoteType ?? nameof(IOException);
}
