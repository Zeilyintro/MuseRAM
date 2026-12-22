using System.Text;
using System.Text.RegularExpressions;

namespace MuseRAM.App;

/// <summary>
/// Builds the text of a user-submitted problem report and the prefilled GitHub issue link.
/// Nothing is sent from here: the user reviews the issue in the browser and submits it there.
/// </summary>
public static class FeedbackReport
{
    /// <summary>
    /// Measured 2026-12-22: a signed-out user is sent to the sign-in page with this link encoded a second
    /// time, and GitHub silently drops the prefilled text when that exceeds about 7680 characters.
    /// </summary>
    public const int MaximumEncodedLength = 7600;
    /// <summary>GitHub refuses the link itself from about 6930 characters.</summary>
    public const int MaximumLinkLength = 6800;
    public const int MaximumTitleLength = 60;

    public sealed record Labels(string Description, string System, string Log, string NoLog, string OmittedFormat, string Truncated);
    public sealed record Content(string Description, string? SystemInfo, IReadOnlyList<string>? Log);
    public sealed record Link(string Url, int OmittedLogLines, bool DescriptionTruncated);

    /// <summary>The complete report as Markdown, optionally without the oldest log lines.</summary>
    public static string Compose(Content content, Labels labels, int omittedLogLines = 0)
    {
        var text = new StringBuilder();
        text.Append("### ").Append(labels.Description).Append("\n\n").Append(content.Description.Trim()).Append('\n');
        if (content.SystemInfo is { } system)
            text.Append("\n### ").Append(labels.System).Append("\n\n").Append(system.Trim()).Append('\n');
        if (content.Log is { } log)
        {
            text.Append("\n### ").Append(labels.Log).Append("\n\n");
            if (log.Count == 0) text.Append(labels.NoLog).Append('\n');
            else
            {
                if (omittedLogLines > 0) text.Append(string.Format(labels.OmittedFormat, omittedLogLines)).Append("\n\n");
                if (omittedLogLines < log.Count)
                {
                    text.Append("```text\n");
                    // A log line must not be able to close the code block.
                    foreach (var line in log.Skip(omittedLogLines)) text.Append(line.Replace("```", "'''")).Append('\n');
                    text.Append("```\n");
                }
            }
        }
        return text.ToString();
    }

    /// <summary>Drops the oldest log lines first, and shortens the description only when that is not enough.</summary>
    public static Link CreateIssueLink(string repositoryUrl, Content content, Labels labels)
    {
        var title = Title(content.Description);
        string Url(Content value, int omitted) =>
            $"{repositoryUrl}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(Compose(value, labels, omitted))}";
        static bool Fits(string url) => url.Length <= MaximumLinkLength && Uri.EscapeDataString(url).Length <= MaximumEncodedLength;

        var lines = content.Log?.Count ?? 0;
        var omitted = Smallest(0, lines, count => Fits(Url(content, count)));
        var link = Url(content, omitted);
        if (Fits(link)) return new(link, omitted, false);

        var description = content.Description.Trim();
        Content Shortened(int removed) => content with { Description = Head(description, description.Length - removed) + "\n\n" + labels.Truncated };
        var cut = Smallest(0, description.Length, count => Fits(Url(Shortened(count), lines)));
        return new(Url(Shortened(cut), lines), lines, true);
    }

    public static string Title(string description)
    {
        var first = description.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return first.Length <= MaximumTitleLength ? first : Head(first, MaximumTitleLength) + "…";
    }

    /// <summary>
    /// Always hides the user and computer name. Unless <paramref name="keepApplications"/> is set it also
    /// hides paths, executable names and the application names the window knows about.
    /// </summary>
    public static string Redact(string line, bool keepApplications, IEnumerable<string> applicationNames, string userName, string machineName)
    {
        if (!keepApplications)
        {
            // Quoted paths end at their quote. An unquoted path may contain spaces, so everything up to the
            // next character no path can contain goes: losing some words is better than leaking half a path.
            line = Regex.Replace(line, """(['"])(?:[A-Za-z]:[\\/]|\\\\).*?\1(?=[\s.,;:)|]|$)""", "<path>");
            line = Regex.Replace(line, """(?:(?<![A-Za-z])[A-Za-z]:[\\/]|\\\\)[^|"<>*?:]*""", "<path> ");
            line = ReplaceNames(line, applicationNames, "<app>");
            line = Regex.Replace(line, """[^\s|"'<>:\\/()]+\.exe\b""",
                match => match.Value.StartsWith("MuseRAM", StringComparison.OrdinalIgnoreCase) ? match.Value : "<app>.exe", RegexOptions.IgnoreCase);
            line = Regex.Replace(line, @"(?<=\bservice )[^:|]+(?=:)", "<service>", RegexOptions.IgnoreCase);
        }
        line = ReplaceNames(line, [userName], "<user>");
        line = ReplaceNames(line, [machineName], "<pc>");
        return line.TrimEnd();
    }

    private static string ReplaceNames(string line, IEnumerable<string> names, string replacement)
    {
        var known = names.Where(name => name.Trim().Length >= 2 && !name.StartsWith("MuseRAM", StringComparison.OrdinalIgnoreCase))
            .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => line.Contains(name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(name => name.Length).Select(Regex.Escape).ToArray();
        return known.Length == 0 ? line : Regex.Replace(line,
            $"(?<![A-Za-z0-9_<])(?:{string.Join('|', known)})(?![A-Za-z0-9_>])", replacement.Replace("$", "$$"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string Head(string value, int length)
    {
        length = Math.Clamp(length, 0, value.Length);
        if (length > 0 && length < value.Length && char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length];
    }

    /// <summary>Smallest value in the range that fits; the end of the range when none does.</summary>
    private static int Smallest(int low, int high, Func<int, bool> fits)
    {
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (fits(middle)) high = middle;
            else low = middle + 1;
        }
        return low;
    }
}
