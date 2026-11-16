using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MuseRAM.Core.Tests;

public class SystemProcessQueryTests
{
    [Theory]
    [InlineData("chrome.exe", "chrome")]
    [InlineData("WeChat.EXE", "WeChat")]
    [InlineData(@"\Device\HarddiskVolume3\Apps\tool.exe", "tool")]
    [InlineData("svc.host", "svc.host")]
    [InlineData("app.exe.bak", "app.exe.bak")]
    [InlineData(@"C:\dir.v2\tool", "tool")]
    [InlineData("Registry", "Registry")]
    public void ShortNameFollowsProcessNameRules(string imageName, string expected) =>
        Assert.Equal(expected, SystemProcessQuery.ShortName(imageName));

    [Fact]
    public void LiveQueryMatchesTheProcessClassForThisProcess()
    {
        var query = new SystemProcessQuery();
        var entries = new List<SystemProcessQuery.Entry>();

        Assert.True(query.TryQuery(entries));
        using var current = Process.GetCurrentProcess();
        var self = Assert.Single(entries, entry => entry.ProcessId == Environment.ProcessId);
        Assert.Equal(current.ProcessName, query.ReadName(self));
        Assert.Equal(current.StartTime.ToUniversalTime().ToFileTimeUtc(), self.StartTimeFileTimeUtc);
        Assert.True(self.WorkingSetBytes > 0);
        Assert.True(self.TotalProcessorTime > TimeSpan.Zero);
        Assert.Contains(entries, entry => entry.ProcessId == 4 && query.ReadName(entry) == "System");
        Assert.True(entries.Count > 10);
    }

    [Fact]
    public void ReusedQueryKeepsReturningTheFullList()
    {
        var query = new SystemProcessQuery();
        var first = new List<SystemProcessQuery.Entry>();
        var second = new List<SystemProcessQuery.Entry>();

        Assert.True(query.TryQuery(first));
        Assert.True(query.TryQuery(second));
        Assert.Contains(second, entry => entry.ProcessId == Environment.ProcessId);
        Assert.InRange(second.Count, first.Count / 2, first.Count * 2);
    }

    [Fact]
    public void TruncatedBufferIsRejectedInsteadOfReadingPastTheEnd()
    {
        var size = Marshal.SizeOf<SystemProcessQuery.SystemProcessInformation>();
        var buffer = GC.AllocateArray<byte>(size * 2, pinned: true);
        var baseAddress = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0);
        var info = new SystemProcessQuery.SystemProcessInformation
        {
            NextEntryOffset = (uint)(size * 4), // points past the data
            UniqueProcessId = 1234
        };
        MemoryMarshal.Write(buffer.AsSpan(0, size), in info);

        var entries = new List<SystemProcessQuery.Entry>();
        Assert.False(SystemProcessQuery.Parse(buffer, buffer.Length, baseAddress, entries));

        // A name pointer outside the buffer is rejected too.
        info = new SystemProcessQuery.SystemProcessInformation
        {
            UniqueProcessId = 1234,
            ImageNameLength = 20,
            ImageNameBuffer = baseAddress + buffer.Length + 64
        };
        MemoryMarshal.Write(buffer.AsSpan(0, size), in info);
        Assert.False(SystemProcessQuery.Parse(buffer, buffer.Length, baseAddress, entries));
    }

    [Fact]
    public void ParsesNamesFromInsideTheBuffer()
    {
        var size = Marshal.SizeOf<SystemProcessQuery.SystemProcessInformation>();
        var name = "note pad.exe";
        var buffer = GC.AllocateArray<byte>(size + name.Length * 2, pinned: true);
        var baseAddress = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0);
        MemoryMarshal.AsBytes(name.AsSpan()).CopyTo(buffer.AsSpan(size));
        var info = new SystemProcessQuery.SystemProcessInformation
        {
            UniqueProcessId = 4321,
            InheritedFromUniqueProcessId = 77,
            CreateTime = 133_000_000_000_000_000,
            UserTime = 30,
            KernelTime = 12,
            WorkingSetSize = 4096,
            ReadTransferCount = 5,
            WriteTransferCount = 6,
            ImageNameLength = (ushort)(name.Length * 2),
            ImageNameBuffer = baseAddress + size
        };
        MemoryMarshal.Write(buffer.AsSpan(0, size), in info);

        var entries = new List<SystemProcessQuery.Entry>();
        Assert.True(SystemProcessQuery.Parse(buffer, buffer.Length, baseAddress, entries));
        var entry = Assert.Single(entries);
        Assert.Equal(4321, entry.ProcessId);
        Assert.Equal(77, entry.ParentProcessId);
        Assert.Equal(133_000_000_000_000_000, entry.StartTimeFileTimeUtc);
        Assert.Equal(TimeSpan.FromTicks(42), entry.TotalProcessorTime);
        Assert.Equal(4096, entry.WorkingSetBytes);
        Assert.Equal(5UL, entry.ReadTransferCount);
        Assert.Equal(6UL, entry.WriteTransferCount);
        Assert.Equal("note pad", SystemProcessQuery.ReadName(buffer, entry));
    }
}
