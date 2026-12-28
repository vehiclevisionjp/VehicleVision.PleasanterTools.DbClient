using System.Text;

namespace VehicleVision.PleasanterTools.DbClient;

internal enum SavedSearchMode { FullText, PartialMatch, TitlePrefix, TitleContains }

internal sealed record SavedSearch(string Text, SavedSearchMode Mode)
{
    public bool SearchesTitle => Mode is SavedSearchMode.TitlePrefix or SavedSearchMode.TitleContains;

    public SearchPlan Compile(PleasanterDbms dbms, AttachmentSearch? attachments = null)
    {
        var alternatives = new List<string>();
        var values = new List<string>();
        foreach (var group in Text.Replace('　', ' ').Replace(" or ", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var words = group.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (Mode == SavedSearchMode.FullText)
            {
                words = words.Distinct(StringComparer.Ordinal).ToArray();
            }
            var terms = Mode switch
            {
                SavedSearchMode.FullText when dbms == PleasanterDbms.PostgreSql => words.Length == 0 ? [] : [string.Join(' ', words)],
                SavedSearchMode.FullText => string.Join(' ', words).Replace('"', ' ').Replace('\'', '’')
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).Select(FullTextTerm).ToArray(),
                _ => words.Select(word => LikeTerm(word, dbms)).ToArray()
            };
            if (terms.Length == 0)
            {
                continue;
            }

            var clauses = new List<string>(terms.Length);
            foreach (var term in terms)
            {
                if (dbms == PleasanterDbms.SqlServer && Mode == SavedSearchMode.FullText && term.Length > 4000)
                {
                    throw new ArgumentException("全文検索キーワードが SQL Server の文字数上限を超えています。");
                }
                var parameter = $"@savedSearch{values.Count}";
                var item = Comparison(dbms, parameter);
                clauses.Add(Mode == SavedSearchMode.FullText && attachments is not null
                    ? $"({item} OR {attachments.Match(parameter)})"
                    : item);
                values.Add(term);
            }
            alternatives.Add("(" + string.Join(" AND ", clauses) + ")");
        }

        return new(alternatives.Count == 0 ? "" : " AND (" + string.Join(" OR ", alternatives) + ")", values.ToArray());
    }

    private string Comparison(PleasanterDbms dbms, string parameter)
    {
        if (Mode == SavedSearchMode.FullText)
        {
            return dbms switch
            {
                PleasanterDbms.PostgreSql => $"""view_item."FullText" %> {parameter}""",
                PleasanterDbms.SqlServer => $"""CONTAINS(view_item."FullText", {parameter})""",
                PleasanterDbms.MySql => $"""MATCH(view_item."FullText") AGAINST ({parameter} IN BOOLEAN MODE)""",
                _ => throw new ArgumentOutOfRangeException(nameof(dbms))
            };
        }

        var column = SearchesTitle ? "Title" : "FullText";
        var op = dbms == PleasanterDbms.PostgreSql ? "ILIKE" : "LIKE";
        return $"""view_item."{column}" {op} {parameter} ESCAPE '!'""";
    }

    private string LikeTerm(string value, PleasanterDbms dbms)
    {
        var escaped = value.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
        if (dbms == PleasanterDbms.SqlServer)
        {
            escaped = escaped.Replace("[", "![", StringComparison.Ordinal);
        }
        return (Mode == SavedSearchMode.TitlePrefix ? "" : "%") + escaped + "%";
    }

    private static string FullTextTerm(string word)
    {
        var kana = new[] { word, ConvertKana(word, katakana: true), ConvertKana(word, katakana: false) };
        return "(" + string.Join(" or ", kana.Distinct(StringComparer.Ordinal).SelectMany(QuotedVariants)) + ")";
    }

    private static IEnumerable<string> QuotedVariants(string term)
    {
        yield return $"\"{term}\"";

        // 1 桁の数字が独立している語では、数値の前方一致を加えない。
        if (!term.Where(IsPunctuation).Distinct()
            .Append(' ')
            .Any(separator => term.Split(separator).Any(part => part.Length == 1 && char.IsAsciiDigit(part[0]))))
        {
            yield return $"\"{term}*\"";
        }
    }

    private static bool IsPunctuation(char c) => c is
        (>= '!' and <= '/' and not ('"' or '\''))
        or (>= ':' and <= '@' and not ';')
        or (>= '[' and <= '`')
        or (>= '{' and <= '~');

    private static string ConvertKana(string text, bool katakana)
    {
        var normalized = new StringBuilder(text.Length);
        for (var position = 0; position < text.Length; position++)
        {
            var character = text[position];
            if (character is >= '\uff66' and <= '\uff9f')
            {
                var end = position + 1;
                while (end < text.Length && text[end] is >= '\uff66' and <= '\uff9f')
                {
                    end++;
                }
                foreach (var kana in text[position..end].Normalize(NormalizationForm.FormKC))
                {
                    normalized.Append(ChangeScript(kana, katakana));
                }
                position = end - 1;
            }
            else
            {
                normalized.Append(ChangeScript(character, katakana));
            }
        }
        return normalized.ToString();
    }

    private static char ChangeScript(char character, bool katakana) => (katakana, character) switch
    {
        (true, >= '\u3041' and <= '\u3096' or '\u309d' or '\u309e') => (char)(character + 0x60),
        (false, >= '\u30a1' and <= '\u30f6' or '\u30fd' or '\u30fe') => (char)(character - 0x60),
        _ => character
    };

    internal sealed record SearchPlan(string Predicate, string[] Values);
}
