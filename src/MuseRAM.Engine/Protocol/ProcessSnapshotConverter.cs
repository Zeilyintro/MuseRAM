using System.Text.Json;
using System.Text.Json.Serialization;
using MuseRAM.Core;

namespace MuseRAM.Engine.Protocol;

// Fixed positional wire schema, protocol v1. Core remains unchanged.
public sealed class ProcessSnapshotConverter : JsonConverter<ProcessSnapshot>
{
    public override ProcessSnapshot Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var e = document.RootElement;
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 26) throw new JsonException("Invalid process snapshot.");
        return new(
            e[0].GetInt32(),
            e[1].GetString()!,
            e[2].ValueKind == JsonValueKind.Null ? null : e[2].GetString(),
            e[3].ValueKind == JsonValueKind.Null ? null : e[3].GetInt32(),
            e[4].GetInt64(),
            e[5].GetDouble(),
            e[6].GetDouble(),
            e[7].GetBoolean(),
            e[8].GetBoolean(),
            e[9].GetBoolean(),
            e[10].GetDouble(),
            e[11].ValueKind == JsonValueKind.Null ? null : e[11].GetInt64(),
            e[12].ValueKind == JsonValueKind.Null ? null : e[12].GetString(),
            e[13].GetBoolean(),
            e[14].ValueKind == JsonValueKind.Null ? null : e[14].GetDateTimeOffset())
        {
            PageFaultCount = e[15].GetUInt32(),
            PrivateBytes = e[16].GetInt64(),
            HandleCount = e[17].GetUInt32(),
            PrivateWorkingSetBytes = e[18].GetInt64(),
            IoReadBytesPerSecond = e[19].GetDouble(),
            IoWriteBytesPerSecond = e[20].GetDouble(),
            IoSampleIntervalSeconds = e[21].GetDouble(),
            IoReadTransferCount = e[22].GetUInt64(),
            IoWriteTransferCount = e[23].GetUInt64(),
            IoReadDeltaBytes = e[24].GetUInt64(),
            IoWriteDeltaBytes = e[25].GetUInt64()
        };
    }

    public override void Write(Utf8JsonWriter writer, ProcessSnapshot value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(value.ProcessId);
        writer.WriteStringValue(value.Name);
        if (value.ExecutablePath is { } executablePath) writer.WriteStringValue(executablePath); else writer.WriteNullValue();
        if (value.ParentProcessId is { } parentProcessId) writer.WriteNumberValue(parentProcessId); else writer.WriteNullValue();
        writer.WriteNumberValue(value.WorkingSetBytes);
        writer.WriteNumberValue(value.CpuPercent);
        writer.WriteNumberValue(value.IoBytesPerSecond);
        writer.WriteBooleanValue(value.IsForeground);
        writer.WriteBooleanValue(value.HasVisibleWindow);
        writer.WriteBooleanValue(value.HasReliableActivitySample);
        writer.WriteNumberValue(value.IdleScore);
        if (value.StartTimeFileTimeUtc is { } startTimeFileTimeUtc) writer.WriteNumberValue(startTimeFileTimeUtc); else writer.WriteNullValue();
        if (value.MainWindowTitle is { } mainWindowTitle) writer.WriteStringValue(mainWindowTitle); else writer.WriteNullValue();
        writer.WriteBooleanValue(value.HasMinimizedWindow);
        if (value.LastForegroundAt is { } lastForegroundAt) writer.WriteStringValue(lastForegroundAt); else writer.WriteNullValue();
        writer.WriteNumberValue(value.PageFaultCount);
        writer.WriteNumberValue(value.PrivateBytes);
        writer.WriteNumberValue(value.HandleCount);
        writer.WriteNumberValue(value.PrivateWorkingSetBytes);
        writer.WriteNumberValue(value.IoReadBytesPerSecond);
        writer.WriteNumberValue(value.IoWriteBytesPerSecond);
        writer.WriteNumberValue(value.IoSampleIntervalSeconds);
        writer.WriteNumberValue(value.IoReadTransferCount);
        writer.WriteNumberValue(value.IoWriteTransferCount);
        writer.WriteNumberValue(value.IoReadDeltaBytes);
        writer.WriteNumberValue(value.IoWriteDeltaBytes);
        writer.WriteEndArray();
    }
}
