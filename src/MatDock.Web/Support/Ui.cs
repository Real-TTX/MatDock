using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Html;

namespace MatDock.Web.Support;

/// <summary>Small helpers for the markup of the MatUi toolkit: icons from the sprite, initials, how the registry knows MatDock.</summary>
public static partial class Ui
{
    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex NameRegex();

    /// <summary>An icon from the page's inline sprite. The name must exist in <c>matui-icons.svg</c> (a test checks the pages).</summary>
    public static IHtmlContent Icon(string name, string? extraClass = null)
    {
        if (!NameRegex().IsMatch(name))
        {
            throw new ArgumentException($"'{name}' is not an icon name.", nameof(name));
        }

        var cls = string.IsNullOrEmpty(extraClass) ? "mat-icon" : $"mat-icon {extraClass}";
        return new HtmlString($"<svg class=\"{cls}\" aria-hidden=\"true\" focusable=\"false\"><use href=\"#mat-i-{name}\"></use></svg>");
    }

    /// <summary>The logo tile of the toolkit with MatDock's logo in it (the file brings its own dark tile).</summary>
    public static IHtmlContent Logo(string size = "md")
        => new HtmlString($"<span class=\"mat-logo mat-logo--{size}\" role=\"img\" aria-label=\"{App.Name}\"><img src=\"/img/logo.svg\" alt=\"\" /></span>");

    /// <summary>The first letters of a name, for an avatar.</summary>
    public static string Initials(string name)
        => string.Concat(name.Split([' ', '-', '_', '.', '@'], StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));

    public static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    /// <summary>The title of an edit page: the name of the thing, or what it is while a refused form has none.</summary>
    public static string NameOr(string? name, string noun) => string.IsNullOrWhiteSpace(name) ? noun : name;

    /// <summary>"1 backup", "2 backups".</summary>
    public static string Count(long n, string one, string? many = null)
        => string.Create(CultureInfo.InvariantCulture, $"{n} {(n == 1 ? one : many ?? one + "s")}");

    /// <summary>Bytes to read: base 1024 with a space, "812 B", "23 MiB", "1.4 GiB"; "–" when not known.</summary>
    public static string Size(long? bytes)
    {
        if (bytes is not { } b)
        {
            return "–";
        }

        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        var value = (double)b;
        var unit = 0;
        // Rounded first, so that it never says "1024 MiB".
        while (Math.Abs(Math.Round(value)) >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        // A decimal where it says something: 1.4 MiB, but 23 MiB; every GiB counts.
        var decimals = unit < 2 || (unit == 2 && Math.Abs(value) >= 10) ? "0" : "0.#";
        return $"{value.ToString(decimals, CultureInfo.InvariantCulture)} {units[unit]}";
    }

    /// <summary>A share to read: "0.4%", "23%"; "–" when not known.</summary>
    public static string Percent(double? percent)
        => percent is { } p ? p.ToString(Math.Abs(p) < 10 ? "0.#" : "0", CultureInfo.InvariantCulture) + "%" : "–";

    /// <summary>
    /// A text of Docker with sizes in it ("187MB", "23.4MiB / 7.6GiB", "1.2GB (40%)") with every size written like <see cref="Size"/>: the list and the detail
    /// page then say the same.
    /// </summary>
    public static string DockerSize(string? text)
        => string.IsNullOrWhiteSpace(text) ? "–" : DockerSizeRegex().Replace(text, m =>
        {
            var power = "KMGTP".IndexOf(char.ToUpperInvariant(m.Groups[2].Value.PadRight(1)[0])) + 1;
            var factor = Math.Pow(m.Groups[3].Length > 0 ? 1024 : 1000, m.Groups[2].Length == 0 ? 0 : power);
            return double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n * factor < long.MaxValue
                ? Size((long)Math.Round(n * factor))
                : m.Value;
        });

    [GeneratedRegex(@"(?<![\w.])(\d+(?:\.\d+)?)\s?([kKMGTP]?)(i?)B\b")]
    private static partial Regex DockerSizeRegex();

    /// <summary>Docker's words for a span ("About an hour ago", "3 days ago", "Less than a second") in ours: "1 h ago", "3 d ago", "1 s".</summary>
    public static string DockerAge(string? text)
        => string.IsNullOrWhiteSpace(text) ? "–" : DockerAgeRegex().Replace(text, m =>
        {
            var amount = m.Groups[1].Value is "a" or "an" ? "1" : m.Groups[1].Value;
            return m.Groups[2].Value switch
            {
                "second" => amount + " s",
                "minute" => amount + " min",
                "hour" => amount + " h",
                "day" => amount + " d",
                var unit => Count(int.Parse(amount, CultureInfo.InvariantCulture), unit),
            };
        });

    [GeneratedRegex(@"(?:About |Less than )?\b(\d{1,6}|an?) (second|minute|hour|day|week|month|year)s?\b")]
    private static partial Regex DockerAgeRegex();

    /// <summary>
    /// A time in a list: how long ago it was ("4 min ago"), or in how long it is ("in 2 h"), with the exact time as tooltip; further away than a week the date.
    /// </summary>
    public static IHtmlContent Ago(DateTime? utc)
        => utc is not { } t
            ? new HtmlString("–")
            : new HtmlString(string.Create(CultureInfo.InvariantCulture,
                $"<time datetime=\"{t:yyyy-MM-dd'T'HH:mm:ss}Z\" title=\"{t.ToUserStamp()}\">{AgoText(t, DateTime.UtcNow)}</time>"));

    /// <summary>When something is planned ("in 2 h", like <see cref="Ago"/>); "now" when it is due.</summary>
    public static IHtmlContent Next(DateTime? utc)
        => utc is { } t && t <= DateTime.UtcNow
            ? new HtmlString(string.Create(CultureInfo.InvariantCulture, $"<time datetime=\"{t:yyyy-MM-dd'T'HH:mm:ss}Z\" title=\"{t.ToUserStamp()}\">now</time>"))
            : Ago(utc);

    /// <summary>The words of <see cref="Ago"/>.</summary>
    public static string AgoText(DateTime utc, DateTime nowUtc)
    {
        var d = nowUtc - utc;
        var a = d.Duration();
        if (a.TotalDays >= 7)
        {
            return utc.ToUserDate();
        }

        if (a.TotalMinutes < 1)
        {
            return d < TimeSpan.Zero ? "in 1 min" : "just now";
        }

        var text = a.TotalHours < 1 ? $"{(int)a.TotalMinutes} min" : a.TotalDays < 1 ? $"{(int)a.TotalHours} h" : $"{(int)a.TotalDays} d";
        return d < TimeSpan.Zero ? "in " + text : text + " ago";
    }

    /// <summary>How the toolkit's registry (MatDesign AppRegistry) knows MatDock; the accent itself comes from <c>data-app</c> in <c>matui.css</c>.</summary>
    public static class App
    {
        public const string Id = "matdock";
        public const string Name = "MatDock";
        public const string Tagline = "Docker management";

        /// <summary>The accent of the registry; it colours the bar of the browser. A test compares it with <c>matui.css</c>.</summary>
        public const string Accent = "#1d78be";
    }
}
