using System.Buffers.Binary;
using System.Text.Json;

namespace MuseRAM.Engine.Protocol;

public enum EngineDecodeStatus { Success, NeedMoreData, InvalidLength, InvalidMessage, ProtocolMismatch, EndOfStream }
public sealed record EngineDecodeResult(EngineDecodeStatus Status, EngineMessage? Message = null);

public static class EngineMessageCodec
{
    // Includes a 168-hour x 200-app health reply with independent long names (~6 MiB).
    // Expanded health JSON has its own fixed 64 MiB cap.
    public const int MaximumPayloadBytes = 16 * 1024 * 1024;

    public static byte[] Encode(EngineMessage message)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, EngineJsonContext.Default.EngineMessage);
        if (payload.Length > MaximumPayloadBytes) throw new ArgumentException("Engine message is too large.", nameof(message));
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame, 4);
        return frame;
    }

    public static EngineDecodeResult Decode(ReadOnlySpan<byte> frame, out int consumed)
    {
        consumed = 0;
        if (frame.Length < 4) return new(EngineDecodeStatus.NeedMoreData);
        var length = BinaryPrimitives.ReadInt32LittleEndian(frame);
        if (length <= 0 || length > MaximumPayloadBytes) return new(EngineDecodeStatus.InvalidLength);
        if (frame.Length - 4 < length) return new(EngineDecodeStatus.NeedMoreData);
        consumed = length + 4;
        try
        {
            using var document = JsonDocument.Parse(frame.Slice(4, length).ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(nameof(EngineMessage.ProtocolVersion), out var versionElement) ||
                versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out var version)) return new(EngineDecodeStatus.InvalidMessage);
            if (version != EngineMessage.CurrentProtocolVersion)
                return new(EngineDecodeStatus.ProtocolMismatch);
            var message = JsonSerializer.Deserialize(frame.Slice(4, length), EngineJsonContext.Default.EngineMessage);
            if (message is null) return new(EngineDecodeStatus.InvalidMessage);
            var payloads = (message.Hello is null ? 0 : 1) + (message.Snapshot is null ? 0 : 1) +
                (message.ProcessSnapshot is null ? 0 : 1) + (message.Event is null ? 0 : 1) + (message.Request is null ? 0 : 1) + (message.Response is null ? 0 : 1);
            var valid = payloads == 1 && message.Kind switch
            {
                EngineMessageKind.Hello => message.Hello is not null && Enum.IsDefined(message.Hello.Status),
                EngineMessageKind.Snapshot => message.Snapshot is { } snapshot && snapshot.Revision == message.Revision && Enum.IsDefined(snapshot.Reason),
                EngineMessageKind.ProcessSnapshot => message.ProcessSnapshot is { } processes && processes.Revision == message.Revision && processes.Families is not null,
                EngineMessageKind.Event => message.Event is { } notification && Enum.IsDefined(notification.Code) &&
                    (notification.RunResult is null || Enum.IsDefined(notification.RunResult.Value)) &&
                    ValidPlan(notification.Plan) && (notification.Arguments is null || notification.Arguments.All(arg =>
                        arg is not null && Enum.IsDefined(arg.Kind))),
                EngineMessageKind.Request => message.Request is not null && message.RequestId.HasValue && Enum.IsDefined(message.Request.Command) &&
                    (message.Request.Optimize?.Target is not { } target || !string.IsNullOrWhiteSpace(target.FamilyKey)) &&
                    (message.Request.Learning is not { } learning || Enum.IsDefined(learning.Action)) &&
                    (message.Request.UiLog is not { } uiLog || Enum.IsDefined(uiLog.Level)),
                EngineMessageKind.Response => message.Response is not null && message.RequestId.HasValue &&
                    Enum.IsDefined(message.Response.Status) &&
                    (message.Response.StateResult is not { } stateResult || Enum.IsDefined(stateResult.Code)) &&
                    (message.Response.ProcessSnapshot is not { } queriedProcesses ||
                        queriedProcesses.Revision == message.Revision && queriedProcesses.Families is not null) &&
                    (message.Response.Run is not { } run || Enum.IsDefined(run.Code) && ValidPlan(run.Plan)) && (message.Response.Snapshot is not { } queried ||
                    queried.Revision == message.Revision && Enum.IsDefined(queried.Reason)),
                _ => false
            };
            return new(valid ? EngineDecodeStatus.Success : EngineDecodeStatus.InvalidMessage, message);
        }
        catch (JsonException) { return new(EngineDecodeStatus.InvalidMessage); }
    }

    private static bool ValidPlan(EnginePlanSummary? plan) => plan is null ||
        Enum.IsDefined(plan.Outcome) && plan.CandidateCount >= 0 && plan.ExclusionReasons is not null &&
        plan.ExclusionReasons.All(reason => Enum.IsDefined(reason));

    public static async ValueTask WriteAsync(Stream stream, EngineMessage message, CancellationToken cancellationToken = default) =>
        await stream.WriteAsync(Encode(message), cancellationToken);

    public static async ValueTask<EngineDecodeResult> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var prefix = new byte[4];
        var read = await FillAsync(stream, prefix, cancellationToken);
        if (read == 0) return new(EngineDecodeStatus.EndOfStream);
        if (read != 4) return new(EngineDecodeStatus.NeedMoreData);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length <= 0 || length > MaximumPayloadBytes) return new(EngineDecodeStatus.InvalidLength);
        var frame = new byte[length + 4];
        prefix.CopyTo(frame, 0);
        if (await FillAsync(stream, frame.AsMemory(4), cancellationToken) != length)
            return new(EngineDecodeStatus.NeedMoreData);
        return Decode(frame, out _);
    }

    private static async ValueTask<int> FillAsync(Stream stream, Memory<byte> bytes, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < bytes.Length)
        {
            var count = await stream.ReadAsync(bytes[total..], cancellationToken);
            if (count == 0) break;
            total += count;
        }
        return total;
    }

    internal static LocalSettings CopySettings(LocalSettings settings) => JsonSerializer.Deserialize(
        JsonSerializer.SerializeToUtf8Bytes(settings, EngineJsonContext.Default.LocalSettings),
        EngineJsonContext.Default.LocalSettings)!;
}
