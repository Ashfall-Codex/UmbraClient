using System.Globalization;
using System.Text;

namespace UmbraSync.Modules.Housing.Services;

public sealed record PlaceTitleText(bool IsTitled, string Region, string Name)
{
    public const string Separator = " · ";
    public const int MaxMarkLength = 4;
    public const int MaxTransparency = 80;
    public const int TransparencyStep = 10;
    public const int MinSeconds = 2;
    public const int MaxSeconds = 6;
    public const int DefaultSeconds = 5;
    private const char Dot = '·';
    private const char Lookalike = '•';
    private const int MaxMarksPerLetter = 2;
    private static readonly char[] RegionEdges = [' ', '\u00A0', '\u202F', Dot];

    public int Transparency { get; init; }
    public int Seconds { get; init; } = DefaultSeconds;
    public float Opacity => 1f - Transparency / 100f;
    public long DurationMs => Seconds * 1000L;

    private string Mark
    {
        get
        {
            int level = Transparency / TransparencyStep;
            if (Seconds != DefaultSeconds) return $"·{level}{Seconds} ";
            return level == 0 ? "· " : $"·{level} ";
        }
    }

    public static bool IsMarked(string? fullName) => MarkLengthOf((fullName ?? string.Empty).Trim()) > 0;

    public static string? TitleOf(string? fullName) => IsMarked(fullName) ? fullName : null;

    public static string WithoutMark(string? fullName)
    {
        string text = (fullName ?? string.Empty).Trim();
        return text[MarkLengthOf(text)..].TrimStart();
    }

    public static string Typed(string? text)
    {
        string typed = (text ?? string.Empty).Trim();
        return MarkLengthOf(typed) > 0 ? Lookalike + typed[1..] : typed;
    }

    public static PlaceTitleText Split(string? fullName)
    {
        string marked = (fullName ?? string.Empty).Trim();
        int mark = MarkLengthOf(marked);
        int transparency = mark > 1 ? Math.Min((marked[1] - '0') * TransparencyStep, MaxTransparency) : 0;
        int seconds = mark > 2 ? Math.Clamp(marked[2] - '0', MinSeconds, MaxSeconds) : DefaultSeconds;
        string text = marked[mark..].TrimStart();
        var whole = new PlaceTitleText(mark > 0, string.Empty, text) { Transparency = transparency, Seconds = seconds };
        for (int i = 1; i < text.Length; i++)
        {
            if (IsLink(text, i)) return whole with { Region = text[..i].Trim(), Name = text[(i + 1)..].Trim() };
        }
        return whole;
    }

    public PlaceTitleText Toggle(bool isTitled)
    {
        var toggled = this with { IsTitled = isTitled };
        bool hasRegion = Region.Trim().Length > 0;
        if (!isTitled) return hasRegion && Name.Trim().Length > 0 ? toggled with { Region = string.Empty, Name = toggled.Join() } : toggled;

        var split = Split(Typed(Name));
        return hasRegion || split.Region.Length == 0 ? toggled : toggled with { Region = split.Region, Name = split.Name };
    }

    public string Join()
    {
        string above = WithoutLinks(Region.Trim().Trim(RegionEdges));
        string below = Name.Trim();
        if (below.Length == 0) return string.Empty;

        string full = Typed(above.Length == 0 ? WithoutLinks(below) : above + Separator + below);
        return IsTitled ? Mark + full : full;
    }

    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var cleaned = new StringBuilder(text.Length);
        int marks = 0;
        bool spaced = false;
        foreach (var rune in Normalize(text, NormalizationForm.FormC).EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || rune.Value is '\t' or '\n' or '\r')
            {
                spaced = cleaned.Length > 0;
                continue;
            }
            if (rune == Rune.ReplacementChar || category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse) continue;

            bool isMark = IsMark(rune);
            marks = isMark ? marks + 1 : 0;
            if (marks > MaxMarksPerLetter || (isMark && (spaced || cleaned.Length == 0))) continue;

            if (spaced) cleaned.Append(' ');
            spaced = false;
            cleaned.Append(rune.ToString());
        }
        return cleaned.ToString();
    }

    public static bool IsMark(Rune rune)
        => Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    public static string Normalize(string text, NormalizationForm form)
    {
        try
        {
            return text.Normalize(form);
        }
        catch (ArgumentException)
        {
            return string.Concat(text.EnumerateRunes().Where(r => r != Rune.ReplacementChar).Select(r => r.ToString()));
        }
    }

    private static int MarkLengthOf(string text)
    {
        int length = 1;
        while (length < MaxMarkLength - 1 && length < text.Length && char.IsAsciiDigit(text[length])) length++;
        return text.Length > length && text[0] == Dot && char.IsWhiteSpace(text[length]) ? length : 0;
    }

    private static string WithoutLinks(string text) => string.Concat(text.Select((letter, i) => IsLink(text, i) ? Lookalike : letter));

    private static bool IsLink(string text, int index)
        => index < text.Length - 1 && text[index] == Dot && char.IsWhiteSpace(text[index + 1]) && (index == 0 || char.IsWhiteSpace(text[index - 1]));
}
