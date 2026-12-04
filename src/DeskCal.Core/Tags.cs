using System.Text;
using System.Text.RegularExpressions;

namespace DeskCal.Core;

public enum TagGoalKind { None = 0, Count = 1, Minutes = 2 }
public enum TagGoalPeriod { Week = 0, Month = 1 }

public sealed record TagGoal(TagGoalKind Kind, int Target, TagGoalPeriod Per = TagGoalPeriod.Week)
{
    public bool IsActive => Kind != TagGoalKind.None && Target > 0;
}

public sealed record TagJournalConfig(
    bool PromptOnComplete = false,
    string? Prompt = null,
    string? Unit = null,
    bool UseRating = false,
    bool DefaultJournal = false);

public sealed record TagRules(IReadOnlyList<string> Keywords);

/// <summary>How a day cell indicates an item's or event's primary topic tag.</summary>
public enum TagCellDisplay { ColorDot = 0, Icon = 1, Chip = 2, None = 3 }

/// <summary>What happens when the user types an unregistered #tag in an editor.</summary>
public enum UnknownTagPolicy { Ask = 0, AutoCreate = 1, Ignore = 2 }

/// <summary>
/// A topic tag ("주제") shared by both events and day-cell items. Stored by stable ID so renaming or merging
/// updates every linked entry without rewriting text.
/// </summary>
public sealed record Tag(
    string Id,
    string Name,
    string Color,
    string? Icon = null,
    int Sort = 0,
    bool Archived = false,
    bool IsPrivate = false,
    TagGoal? Goal = null,
    TagJournalConfig? Journal = null,
    TagRules? Rules = null,
    long UpdatedAt = 0,
    bool Deleted = false);

/// <summary>Parsed result of inline #tag extraction from user text.</summary>
public sealed record TagParseResult(string CleanText, IReadOnlyList<string> TagNames);

/// <summary>Preset topic templates and default palette for new tags.</summary>
public static class TagPresets
{
    public sealed record PresetTag(string Name, string Color, string Icon, string[] Keywords, TagJournalConfig? Journal = null);

    public static readonly string[] Palette =
    [
        "#4C8DFF", "#34C759", "#FF9500", "#AF52DE", "#FF3B30",
        "#00B8D9", "#FF6B9D", "#7A869A", "#EAB308", "#14B8A6",
    ];

    public static string ColorForIndex(int index) => Palette[Math.Abs(index) % Palette.Length];

    public static readonly IReadOnlyList<PresetTag> Worker =
    [
        new("업무", "#4C8DFF", "💼", ["업무", "보고", "기획", "개발", "문서", "마감"]),
        new("회의", "#AF52DE", "🤝", ["회의", "미팅", "면담", "싱크", "스크럼"]),
        new("개인", "#00B8D9", "🌿", ["개인", "은행", "병원", "장보기", "정리"]),
        new("건강", "#34C759", "🏃", ["운동", "헬스", "러닝", "달리기", "치과", "검진"], new TagJournalConfig(Unit: "분")),
        new("가족", "#FF9500", "🏠", ["가족", "부모님", "아이", "기념일", "외식"]),
        new("독서", "#EAB308", "📚", ["독서", "책", "리딩"], new TagJournalConfig(Unit: "쪽", UseRating: true, DefaultJournal: true)),
    ];

    public static readonly IReadOnlyList<PresetTag> Student =
    [
        new("수업", "#4C8DFF", "📖", ["수업", "강의", "세미나", "실습"]),
        new("과제", "#FF9500", "📝", ["과제", "레포트", "제출", "발표"]),
        new("시험", "#FF3B30", "🎯", ["시험", "중간고사", "기말고사", "퀴즈", "모의고사"]),
        new("동아리", "#AF52DE", "🎸", ["동아리", "모임", "스터디", "학회"]),
        new("개인", "#34C759", "🌿", ["운동", "알바", "약속", "개인"]),
    ];
}

/// <summary>
/// Pure parsing, normalization, and formatting rules for inline <c>#tag</c> syntax.
/// Rules:
/// - Tags start with <c>#</c> at string start or after whitespace/opening punctuation (not inside URLs or words).
/// - Tag name cannot start with a decimal digit (so <c>#3층</c>, <c>#2026</c>, <c>#1</c> are ignored), <c>#</c>, or <c>/</c>.
/// - Allowed characters: letters, digits, symbols, emojis, and special characters — excluding whitespace, control chars,
///   <c>,</c>, <c>;</c>, and consecutive <c>//</c>; max 32 chars.
/// - Escaped <c>\#word</c> stays literal <c>#word</c> in cleaned text.
/// </summary>
public static partial class TagSyntax
{
    public const int MaxNameLength = 32;

    // Matches URLs first (to skip them), then escaped \#, then candidate #tag preceded by start or whitespace/open-bracket/separator.
    [GeneratedRegex(@"(?:https?://\S+|www\.\S+)|(?<esc>\\#)|(?<=^|[\s(\[\{,;/])#(?<tag>[^\s\p{Cc},;#/\p{Nd}][^\s\p{Cc},;]*)", RegexOptions.Compiled)]
    private static partial Regex TokenRx();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRx();

    /// <summary>Normalize a raw tag name (strips leading '#', NFC, trims). Returns null if invalid.</summary>
    public static string? NormalizeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim().TrimStart('#').Normalize(NormalizationForm.FormC);
        s = s.Trim('/');
        if (s.Length == 0 || s.Length > MaxNameLength) return null;
        if (s[0] == '#' || char.IsDigit(s[0])) return null;
        if (s.Contains("//", StringComparison.Ordinal)) return null;
        foreach (char c in s)
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is ',' or ';') return null;
        return s;
    }

    public static bool IsValidName(string? raw) => NormalizeName(raw) is not null;

    /// <summary>Case-insensitive canonical lookup key for a normalized tag name.</summary>
    public static string CanonicalKey(string name) =>
        (NormalizeName(name) ?? name.Trim().TrimStart('#').Normalize(NormalizationForm.FormC)).ToLowerInvariant();

    /// <summary>Parent segment of a hierarchical tag (e.g. "업무/A" -> "업무"), or the name itself.</summary>
    public static string RootGroup(string name)
    {
        int slash = name.IndexOf('/');
        return slash > 0 ? name[..slash] : name;
    }

    /// <summary>Extract inline #tags from <paramref name="text"/>, returning cleaned text and ordered unique tag names.</summary>
    public static TagParseResult Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new("", []);

        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder(text.Length);
        int last = 0;

        foreach (Match m in TokenRx().Matches(text))
        {
            if (m.Groups["esc"].Success)
            {
                sb.Append(text, last, m.Index - last);
                sb.Append('#');
                last = m.Index + m.Length;
                continue;
            }
            if (!m.Groups["tag"].Success)
            {
                // URL match: keep verbatim
                continue;
            }
            string rawTag = TrimUnmatchedClosingBrackets(text, m.Index, m.Groups["tag"].Value);
            string? norm = NormalizeName(rawTag);
            if (norm is null) continue;

            if (seen.Add(CanonicalKey(norm))) tags.Add(norm);
            sb.Append(text, last, m.Index - last);
            last = m.Index + 1 + rawTag.Length;
        }
        sb.Append(text, last, text.Length - last);

        // Collapse duplicate spaces left behind where tags were stripped, preserving intentional newlines.
        string cleaned = MultiSpaceRx().Replace(sb.ToString(), " ").Trim();
        return new TagParseResult(cleaned, tags);
    }

    private static string TrimUnmatchedClosingBrackets(string fullText, int hashIndex, string rawTag)
    {
        int len = rawTag.Length;
        while (len > 0)
        {
            char close = rawTag[len - 1];
            char open = close switch { ')' => '(', ']' => '[', '}' => '{', _ => '\0' };
            if (open == '\0') break;
            if (!HasExcessClosing(rawTag.AsSpan(0, len), open, close)) break;
            if (!HasUnclosedOpening(fullText.AsSpan(0, hashIndex), open, close)) break;
            len--;
        }
        return len == rawTag.Length ? rawTag : rawTag[..len];
    }

    private static bool HasExcessClosing(ReadOnlySpan<char> span, char open, char close)
    {
        int balance = 0;
        foreach (char c in span)
        {
            if (c == open) balance++;
            else if (c == close) balance--;
        }
        return balance < 0;
    }

    private static bool HasUnclosedOpening(ReadOnlySpan<char> before, char open, char close)
    {
        int balance = 0;
        foreach (char c in before)
        {
            if (c == open) balance++;
            else if (c == close && balance > 0) balance--;
        }
        return balance > 0;
    }

    /// <summary>Append #tag tokens to content for inline editing (e.g. "아침 달리기 #운동 #건강").</summary>
    public static string FormatInline(string content, IEnumerable<string> tagNames)
    {
        var tokens = tagNames
            .Select(NormalizeName)
            .Where(n => n is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => "#" + n)
            .ToList();
        if (tokens.Count == 0) return content;
        string trimmed = content.TrimEnd();
        return trimmed.Length == 0 ? string.Join(" ", tokens) : trimmed + " " + string.Join(" ", tokens);
    }

    /// <summary>
    /// Find an active #prefix right before <paramref name="caretIndex"/> for autocomplete.
    /// Returns the start index of '#' and the typed prefix (may be empty right after '#'), or null.
    /// </summary>
    public static (int HashIndex, string Prefix)? FindActiveHashToken(string text, int caretIndex)
    {
        if (string.IsNullOrEmpty(text) || caretIndex <= 0) return null;
        int pos = Math.Min(caretIndex, text.Length);
        int i = pos - 1;
        while (i >= 0 && !char.IsWhiteSpace(text[i]) && !char.IsControl(text[i]) && text[i] is not (',' or ';'))
        {
            if (text[i] == '#')
            {
                // Must not be escaped
                if (i > 0 && text[i - 1] == '\\') return null;
                // Preceded by start or token boundary -> this '#' starts the tag (otherwise it's an internal '#' like #C#)
                if (i == 0 || char.IsWhiteSpace(text[i - 1]) || text[i - 1] is '(' or '[' or '{' or ',' or ';')
                {
                    string prefix = text[(i + 1)..pos];
                    if (prefix.Length > 0 && (char.IsDigit(prefix[0]) || prefix[0] is '#' or '/')) return null;
                    return (i, prefix);
                }
            }
            i--;
        }
        return null;
    }
}
