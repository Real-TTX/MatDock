using System.Text.RegularExpressions;
using Xunit;

namespace MatDock.Tests;

/// <summary>Rules for the markup of the pages, checked on the sources.</summary>
public partial class PageMarkupTests
{
    private static string PagesDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MatDock.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("MatDock.slnx not found"), "src", "MatDock.Web", "Pages");
    }

    [GeneratedRegex(@"\son[a-z]+\s*=\s*""", RegexOptions.IgnoreCase)]
    private static partial Regex InlineHandler();

    /// <summary>No inline event handlers: a value written into one (a file name with a quote) would run as script, because
    /// the browser decodes the HTML encoding of an attribute before it runs the handler. Behaviour lives in matdock.js.</summary>
    [Fact]
    public void Pages_have_no_inline_event_handlers()
    {
        var offenders = Directory.EnumerateFiles(PagesDirectory(), "*.cshtml", SearchOption.AllDirectories)
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (f, i, line)))
            .Where(x => InlineHandler().IsMatch(x.line))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}")
            .ToList();
        Assert.Empty(offenders);
    }

    [GeneratedRegex(@"@section Actions\s*\{(.*?)^\}", RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex HeadActions();

    /// <summary>The head of a page has icons at most: buttons with words stand with what they work on, below the list or the form.</summary>
    [Fact]
    public void The_head_of_a_page_has_no_buttons_with_words()
    {
        var offenders = Directory.EnumerateFiles(PagesDirectory(), "*.cshtml", SearchOption.AllDirectories)
            .Where(f => HeadActions().Matches(File.ReadAllText(f)).Any(m => m.Groups[1].Value.Contains("<span>", StringComparison.Ordinal)))
            .Select(Path.GetFileName)
            .ToList();
        Assert.Empty(offenders);
    }

    [GeneratedRegex(@"\w\(s\)|dd\.MM|<span>Cancel</span></a>|\.FormatBytes\(")]
    private static partial Regex OldWords();

    /// <summary>One spelling in the whole app: "2 stacks" (Ui.Count), 2026-12-25 14:03 (ToUserStamp), 23 MiB (Ui.Size), and Back leads out of a form.</summary>
    [Fact]
    public void Counts_times_sizes_and_the_way_back_have_one_spelling()
    {
        var offenders = Directory.EnumerateFiles(PagesDirectory(), "*.cshtml", SearchOption.AllDirectories)
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (f, i, line)))
            .Where(x => OldWords().IsMatch(x.line))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}: {x.line.Trim()}")
            .ToList();
        Assert.Empty(offenders);
    }

    /// <summary>What takes something away is asked in red: the answer that does it is a danger button.</summary>
    [Fact]
    public void A_question_before_something_is_taken_away_is_a_danger()
    {
        var offenders = Directory.EnumerateFiles(PagesDirectory(), "*.cshtml", SearchOption.AllDirectories)
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (f, i, line)))
            .Where(x => DestructiveOk().IsMatch(x.line) && !x.line.Contains("data-confirm-danger", StringComparison.Ordinal) && !x.line.Contains("mat-btn--danger", StringComparison.Ordinal))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}")
            .ToList();
        Assert.Empty(offenders);
    }

    [GeneratedRegex("data-confirm-ok=\"(Stop|Down|Kill|Remove|Delete|Prune|Restore|Clean up|Disconnect)\"")]
    private static partial Regex DestructiveOk();
}
