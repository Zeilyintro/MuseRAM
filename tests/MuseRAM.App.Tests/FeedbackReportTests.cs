using System.IO;
using MuseRAM.App;
using MuseRAM.Engine;

namespace MuseRAM.App.Tests;

public sealed class FeedbackReportTests
{
    private static readonly FeedbackReport.Labels Labels = new("问题描述", "版本和系统", "日志", "没有记录。", "（省略 {0} 条）", "（已截断）");
    private const string Repository = "https://github.com/owner/repo";

    private static string Redact(string line, bool keep = false, params string[] names) =>
        FeedbackReport.Redact(line, keep, names, "alice", "DESK-01");

    [Theory]
    [InlineData(@"Unable to retire settings backup: F:\My Files\secret app\a.json | IOException: busy")]
    [InlineData(@"Failed | UnauthorizedAccessException: Access to the path 'C:\Users\alice\O'Neil secret\a.json' is denied.")]
    [InlineData(@"Failed for \\server\share\secret\a.json")]
    [InlineData("Working set of secret.exe failed")]
    [InlineData("Unable to stop service secret Updater: timeout")]
    [InlineData("alice on desk-01 failed")]
    public void DefaultReportHidesPathsExecutablesServicesAndIdentity(string line)
    {
        var redacted = Redact(line);
        Assert.DoesNotContain("secret", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("desk-01", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("O'Neil", redacted);
    }

    [Fact]
    public void RedactionKeepsTheUsefulPartOfTheMessage()
    {
        Assert.Equal("Failed | IOException: Access to the path <path> is denied.", Redact(@"Failed | IOException: Access to the path 'C:\a b\c.json' is denied."));
        Assert.Equal("Backup: <path> | IOException: busy", Redact(@"Backup: F:\a b\c.json | IOException: busy"));
        Assert.Equal("12-22 10:11:12 [WARN] MuseRAM.exe failed", Redact("12-22 10:11:12 [WARN] MuseRAM.exe failed"));
    }

    [Fact]
    public void KnownApplicationNamesAreHiddenAsWholeWords()
    {
        Assert.Equal("Trim of <app> failed; Codecs fine", Redact("Trim of Code failed; Codecs fine", false, "Code"));
        Assert.Equal("无法处理<app>窗口", Redact("无法处理微信窗口", false, "微信"));
    }

    [Fact]
    public void KeepingApplicationsStillHidesUserAndComputer()
    {
        Assert.Equal(@"C:\Users\<user>\app.exe on <pc>", Redact(@"C:\Users\alice\app.exe on DESK-01", keep: true));
    }

    [Fact]
    public void LongLogDropsTheOldestLinesAndStaysWithinTheLinkLimit()
    {
        var log = Enumerable.Range(0, 200).Select(index => $"line-{index:000} 出错 " + new string('x', 200)).ToArray();
        var link = FeedbackReport.CreateIssueLink(Repository, new("窗口打不开", "- MuseRAM 1.0", log), Labels);

        Assert.True(Uri.EscapeDataString(link.Url).Length <= FeedbackReport.MaximumEncodedLength);
        Assert.InRange(link.OmittedLogLines, 1, 199);
        Assert.False(link.DescriptionTruncated);
        var body = Uri.UnescapeDataString(link.Url);
        Assert.StartsWith(Repository + "/issues/new?title=窗口打不开&body=", body);
        Assert.Contains("line-199", body);
        Assert.DoesNotContain("line-000", body);
        Assert.Contains($"（省略 {link.OmittedLogLines} 条）", body);
    }

    [Fact]
    public void PlainTextLinkAlsoStaysWithinTheRawLengthLimit()
    {
        var log = Enumerable.Range(0, 200).Select(_ => new string('x', 480)).ToArray();
        var link = FeedbackReport.CreateIssueLink(Repository, new("broken", null, log), Labels);

        Assert.InRange(link.Url.Length, 1, FeedbackReport.MaximumLinkLength);
        Assert.InRange(link.OmittedLogLines, 1, 199);
    }

    [Fact]
    public void OverlongDescriptionIsShortenedOnlyAfterTheLogIsGone()
    {
        var link = FeedbackReport.CreateIssueLink(Repository, new(string.Concat(Enumerable.Repeat("很长😀", 2000)), "- MuseRAM 1.0", ["entry"]), Labels);

        Assert.True(Uri.EscapeDataString(link.Url).Length <= FeedbackReport.MaximumEncodedLength);
        Assert.True(link.DescriptionTruncated);
        Assert.Equal(1, link.OmittedLogLines);
        Assert.DoesNotContain("%EF%BF%BD", link.Url);
        Assert.Contains("（已截断）", Uri.UnescapeDataString(link.Url));
    }

    [Fact]
    public void ReportContainsOnlyTheChosenParts()
    {
        Assert.Equal("### 问题描述\n\n坏了\n", FeedbackReport.Compose(new(" 坏了 ", null, null), Labels));
        Assert.EndsWith("### 日志\n\n没有记录。\n", FeedbackReport.Compose(new("坏了", null, []), Labels));
        Assert.DoesNotContain("a```", FeedbackReport.Compose(new("坏了", null, ["a```b"]), Labels));
    }

    [Fact]
    public void RecentLogKeepsBoundedWarningsWithoutWritingWhenDiagnosticsAreOff()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}-recent.log");
        var log = new DiagnosticLog(path, isEnabled: () => false);
        log.Info("not kept");
        for (var index = 0; index < DiagnosticLog.MaximumRecentEntries + 5; index++)
            log.Warning($"entry-{index} {new string('x', 1000)}", new IOException("disk"));

        var recent = log.RecentEntries();
        Assert.Equal(DiagnosticLog.MaximumRecentEntries, recent.Length);
        Assert.All(recent, entry => Assert.True(entry.Length <= DiagnosticLog.MaximumRecentEntryLength));
        Assert.Contains("[WARN] entry-5 ", recent[0]);
        Assert.False(File.Exists(path));
        log.Delete();
        Assert.Empty(log.RecentEntries());
    }
}
