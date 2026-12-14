using System.Text;

namespace LFHub.ICloud;

/// <summary>
/// The few vCard operations the contact writer needs: reading a card's name, UID and revision,
/// telling LoopFollow's own cards from others, swapping the photo and making a new card.
/// Everything else in a card is kept as it was read.
/// </summary>
public static class VCard
{
    /// <summary>
    /// The properties a card LoopFollow or the hub made carries: the name, the photo and what
    /// iCloud adds to them. A card with any other property is someone's contact and is never removed.
    /// </summary>
    private static readonly HashSet<string> OwnProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "BEGIN", "END", "VERSION", "PRODID", "UID", "N", "FN", "REV", "PHOTO", "X-IMAGEHASH", "X-IMAGETYPE",
    };

    private const int FoldAt = 75;

    /// <summary>The card's logical lines: folded lines joined, empty lines left out.</summary>
    public static List<string> Unfold(string card)
    {
        var lines = new List<string>();
        StringBuilder? current = null;
        foreach (var raw in card.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t') && current is not null)
                current.Append(raw, 1, raw.Length - 1);
            else if (raw.Length > 0)
            {
                if (current is not null) lines.Add(current.ToString());
                current = new StringBuilder(raw);
            }
        }
        if (current is not null) lines.Add(current.ToString());
        return lines;
    }

    /// <summary>A line's property name without its group ("item1.TEL" gives "TEL").</summary>
    public static string Name(string line) => NameAndGroup(line).Name;

    private static (string? Group, string Name) NameAndGroup(string line)
    {
        var end = line.IndexOfAny([';', ':']);
        var full = end < 0 ? line : line[..end];
        var dot = full.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? (null, full) : (full[..dot], full[(dot + 1)..]);
    }

    private static string? Value(List<string> lines, string name)
    {
        foreach (var line in lines)
            if (NameAndGroup(line) is (null, var n) && n.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                line.IndexOf(':', StringComparison.Ordinal) is var colon and >= 0)
                return line[(colon + 1)..];
        return null;
    }

    public static string? Uid(string card) => Value(Unfold(card), "UID")?.Trim();

    public static string? Rev(string card) => Value(Unfold(card), "REV")?.Trim();

    public static string? FullName(string card) => Value(Unfold(card), "FN") is { } fn ? Unescape(fn) : null;

    /// <summary>The given name: the second component of N, the field LoopFollow finds its cards by.</summary>
    public static string? GivenName(string card) =>
        Value(Unfold(card), "N") is { } n && SplitComponents(n) is { Count: >= 2 } parts ? parts[1] : null;

    /// <summary>
    /// Whether the card is named exactly <paramref name="name"/> the way LoopFollow names its
    /// cards: N holds the name as given name and nothing else, and FN is the name. Names are
    /// compared character for character, case and all. A card without N goes by its FN alone.
    /// </summary>
    public static bool IsNamed(string card, string name)
    {
        var lines = Unfold(card);
        if (Value(lines, "FN") is not { } fn || !string.Equals(Unescape(fn), name, StringComparison.Ordinal))
            return false;
        if (Value(lines, "N") is not { } n) return true;
        var parts = SplitComponents(n);
        return parts.Count is >= 2 and <= 5 &&
               string.Equals(parts[1], name, StringComparison.Ordinal) &&
               parts.Where((part, i) => i != 1).All(part => part.Length == 0);
    }

    /// <summary>
    /// Whether the card is one LoopFollow or the hub made under <paramref name="name"/>: named
    /// exactly that (<see cref="IsNamed"/>) and holding nothing but the name and a photo
    /// (<see cref="OwnProperties"/>, and Apple's X-ABCROP fields for the photo), with no grouped property.
    /// </summary>
    public static bool IsOwnCard(string card, string name)
    {
        if (!IsNamed(card, name)) return false;
        var lines = Unfold(card);
        if (lines.Count == 0) return false;
        foreach (var line in lines)
        {
            var (group, property) = NameAndGroup(line);
            if (group is not null) return false;
            if (!OwnProperties.Contains(property) && !property.StartsWith("X-ABCROP", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    /// <summary>
    /// The card with <paramref name="png"/> as its photo: the photo and iCloud's fields derived from
    /// it (X-ABCROP*, X-IMAGEHASH, X-IMAGETYPE) are replaced, every other line is kept as read.
    /// </summary>
    public static string WithPhoto(string card, byte[] png)
    {
        var lines = Unfold(card).Where(line =>
        {
            var (group, name) = NameAndGroup(line);
            return group is not null || !(name.Equals("PHOTO", StringComparison.OrdinalIgnoreCase) ||
                                          name.StartsWith("X-ABCROP", StringComparison.OrdinalIgnoreCase) ||
                                          name.Equals("X-IMAGEHASH", StringComparison.OrdinalIgnoreCase) ||
                                          name.Equals("X-IMAGETYPE", StringComparison.OrdinalIgnoreCase));
        }).ToList();
        var end = lines.FindLastIndex(l => l.Equals("END:VCARD", StringComparison.OrdinalIgnoreCase));
        if (end < 0) throw new FormatException("the card has no END:VCARD");
        lines.Insert(end, Photo(png));
        return Fold(lines);
    }

    /// <summary>A vCard 3.0 with the name as given name and full name, the UID and the photo.</summary>
    public static string New(string uid, string name, byte[] png) => Fold(
    [
        "BEGIN:VCARD",
        "VERSION:3.0",
        "PRODID:-//LoopFollow Hub//EN",
        $"N:;{Escape(name)};;;",
        $"FN:{Escape(name)}",
        $"UID:{uid}",
        Photo(png),
        "END:VCARD",
    ]);

    private static string Photo(byte[] png) => "PHOTO;ENCODING=b;TYPE=PNG:" + Convert.ToBase64String(png);

    /// <summary>
    /// The lines folded at 75 octets of UTF-8 (RFC 6350 3.2, RFC 5545 3.1), never inside a character, and joined with CRLF.
    /// </summary>
    internal static string Fold(List<string> lines)
    {
        var text = new StringBuilder();
        foreach (var line in lines)
        {
            var octets = 0;
            foreach (var rune in line.EnumerateRunes())
            {
                var size = rune.Utf8SequenceLength;
                if (octets + size > FoldAt)
                {
                    text.Append("\r\n ");
                    octets = 1;
                }
                text.Append(rune.ToString());
                octets += size;
            }
            text.Append("\r\n");
        }
        return text.ToString();
    }

    internal static string Escape(string text) => text
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace(",", "\\,", StringComparison.Ordinal)
        .Replace(";", "\\;", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string Unescape(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                result.Append(text[i] is 'n' or 'N' ? '\n' : text[i]);
            }
            else result.Append(text[i]);
        }
        return result.ToString();
    }

    /// The components of a structured value split on unescaped semicolons, each unescaped.
    private static List<string> SplitComponents(string value)
    {
        var parts = new List<string>();
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\') i++;
            else if (value[i] == ';')
            {
                parts.Add(Unescape(value[start..i]));
                start = i + 1;
            }
        }
        parts.Add(Unescape(value[start..]));
        return parts;
    }
}
