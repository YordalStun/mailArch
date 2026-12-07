using System.Globalization;
using System.Text;

namespace MailArch.Core.Search;

/// <summary>
/// Parses the search box: free words plus filters like
/// <c>from:marta to:jonas subject:"garage key" filename:pdf has:attachment before:2025-01-01 after:2024-06-01 is:deleted</c>.
/// </summary>
public sealed class SearchQuery
{
    public string? FtsMatch { get; private set; }
    public bool HasAttachment { get; private set; }
    public bool OnlyDeletedOnServer { get; private set; }
    public DateTimeOffset? Before { get; private set; }
    public DateTimeOffset? After { get; private set; }

    public bool IsEmpty => FtsMatch == null && !HasAttachment && !OnlyDeletedOnServer && Before == null && After == null;

    public static SearchQuery Parse(string? text)
    {
        var q = new SearchQuery();
        if (string.IsNullOrWhiteSpace(text)) return q;

        var clauses = new List<string>();
        foreach (var token in Tokenize(text))
        {
            var colon = token.IndexOf(':');
            if (colon > 0 && !token.StartsWith('"'))
            {
                var key = token[..colon].ToLowerInvariant();
                var value = Unquote(token[(colon + 1)..]);
                if (value.Length == 0) continue;
                switch (key)
                {
                    case "from": clauses.Add(Column("sender", value)); continue;
                    case "to": case "cc": clauses.Add(Column("recipients", value)); continue;
                    case "subject": clauses.Add(Column("subject", value)); continue;
                    case "body": clauses.Add(Column("body", value)); continue;
                    case "filename": case "file": clauses.Add(Column("files", value)); continue;
                    case "has" when value.StartsWith("attach", StringComparison.OrdinalIgnoreCase): q.HasAttachment = true; continue;
                    case "is" when value.Equals("deleted", StringComparison.OrdinalIgnoreCase): q.OnlyDeletedOnServer = true; continue;
                    case "before" when TryDate(value, out var b): q.Before = b; continue;
                    case "after" when TryDate(value, out var a): q.After = a; continue;
                }
            }
            var word = Unquote(token);
            if (word.Length > 0) clauses.Add(Term(word));
        }
        q.FtsMatch = clauses.Count > 0 ? string.Join(" AND ", clauses) : null;
        return q;
    }

    private static bool TryDate(string s, out DateTimeOffset d)
    {
        if (DateTime.TryParseExact(s, ["yyyy-MM-dd", "yyyy-MM", "yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
        {
            d = new DateTimeOffset(dt);
            return true;
        }
        d = default;
        return false;
    }

    /// <summary>Each word becomes a quoted FTS5 string with prefix match, so user text can never inject syntax.</summary>
    private static string Term(string word)
    {
        var parts = word.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
            return "\"" + word.Replace("\"", "\"\"") + "\"";
        return "\"" + word.Replace("\"", "\"\"") + "\"*";
    }

    private static string Column(string column, string value) => column + " : " + Term(value);

    private static string Unquote(string s) =>
        s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s.Trim('"');

    private static IEnumerable<string> Tokenize(string text)
    {
        var sb = new StringBuilder();
        var quoted = false;
        foreach (var c in text)
        {
            if (c == '"') { quoted = !quoted; sb.Append(c); continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }
}
