using System.Text;
using System.Text.RegularExpressions;

namespace SupportDesk;

public static partial class SupportText
{
    public static string Redact(string text)
    {
        try
        {
            text = PrivateKeys().Replace(text, "[REDACTED PRIVATE KEY]");
            text = SecretHeaders().Replace(text, "$1 [REDACTED]");
            text = SecretAssignments().Replace(text, "$1[REDACTED]");
            text = CredentialUrls().Replace(text, "$1[REDACTED]@");
            return StandaloneTokens().Replace(text, "[REDACTED]");
        }
        catch (RegexMatchTimeoutException)
        {
            return "[Text omitted because redaction timed out.]";
        }
    }

    public static string Limit(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        return text[..(char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength)].TrimEnd();
    }

    public static string? LogExcerpt(IReadOnlyCollection<byte[]> logs)
    {
        if (logs.Count == 0) return null;
        const int maximumExcerpt = 4096;
        var separator = "\n\n";
        var logCount = Math.Min(3, logs.Count);
        var budget = (maximumExcerpt - (logCount - 1) * separator.Length) / logCount;
        return string.Join(separator, logs.Take(logCount).Select(log =>
        {
            var text = Redact(Encoding.UTF8.GetString(log));
            if (text.Length <= budget) return text;
            var start = text.Length - budget;
            if (char.IsLowSurrogate(text[start])) start++;
            return text[start..];
        }));
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z0-9 ]*PRIVATE KEY-----|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 150)]
    private static partial Regex PrivateKeys();

    [GeneratedRegex("""(["']?\b(?:proxy-authorization|authorization|set-cookie|cookie|x-api-key)\b["']?\s*[:=])[^\r\n]*""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 150)]
    private static partial Regex SecretHeaders();

    [GeneratedRegex("""(["']?\b[\w.-]*(?:password|passwd|pwd|passphrase|secret|token|api[_-]?key|access[_-]?key(?:[_-]?id)?|private[_-]?key|accountkey|sharedaccesssignature|client[_-]?assertion|connection[_-]?string|sig)\b["']?\s*[:=]\s*)(?:"(?:[^"\\\r\n]|\\.)*"|'(?:[^'\\\r\n]|\\.)*'|[^,\s;&]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 150)]
    private static partial Regex SecretAssignments();

    [GeneratedRegex(@"(\b[a-z][a-z0-9+.-]*://)[^/\s@]+:[^/\s@]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 150)]
    private static partial Regex CredentialUrls();

    [GeneratedRegex(@"\b(?:Bearer|Basic)\s+[A-Za-z0-9._~+/=-]+|\b(?:sk-[A-Za-z0-9_-]{12,}|gh[pousr]_[A-Za-z0-9_]{12,}|github_pat_[A-Za-z0-9_]{12,}|eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 150)]
    private static partial Regex StandaloneTokens();
}
