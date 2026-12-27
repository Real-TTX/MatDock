using System.Globalization;
using MatDock.Core.Entities;

namespace MatDock.Core.Backups;

/// <summary>The course of a stack backup, kept with it (<see cref="StackBackup.Log"/>).</summary>
public static class BackupLog
{
    public sealed record Line(DateTime Utc, string Text);

    public static void Add(StackBackup backup, string text)
        => backup.Log += string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {text.ReplaceLineEndings(" ")}\n");

    public static IReadOnlyList<Line> Read(string? log)
    {
        var lines = new List<Line>();
        foreach (var line in (log ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var space = line.IndexOf(' ');
            if (space > 0 && DateTime.TryParse(line[..space], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
            {
                lines.Add(new Line(at, line[(space + 1)..]));
            }
        }

        return lines;
    }

    /// <summary>"8 s", "12 min", "3 h 5 min".</summary>
    public static string Span(TimeSpan time) => time.TotalSeconds < 90 ? $"{Math.Max(0, time.TotalSeconds):0} s"
        : time.TotalMinutes < 90 ? $"{time.TotalMinutes:0} min"
        : $"{(int)time.TotalHours} h {time.Minutes} min";
}
