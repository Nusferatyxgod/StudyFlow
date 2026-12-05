using System.Globalization;
using System.Net.Mail;
using System.Text;
using System.Text.RegularExpressions;

static class StudentRegistration
{
    internal const int MaxEmailLength = 254;

    internal static string? NormalizeEmail(string? value)
    {
        var email = value?.Trim();
        if (string.IsNullOrEmpty(email) || email.Length > MaxEmailLength ||
            email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return null;

        var at = email.IndexOf('@');
        if (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1) return null;
        var local = email[..at].ToLowerInvariant();
        if (Encoding.UTF8.GetByteCount(local) > 64 || local.StartsWith('.') || local.EndsWith('.') ||
            local.Contains("..") || local.Contains('"'))
            return null;

        string domain;
        try { domain = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(email[(at + 1)..]).ToLowerInvariant(); }
        catch (ArgumentException) { return null; }
        var labels = domain.Split('.');
        if (labels.Length < 2 || labels.Any(label => !Regex.IsMatch(label, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant)))
            return null;

        var normalized = local + "@" + domain;
        return Encoding.UTF8.GetByteCount(normalized) <= MaxEmailLength &&
            MailAddress.TryCreate(normalized, out var address) && address.Address == normalized && address.DisplayName.Length == 0
            ? normalized : null;
    }

    internal static string? NormalizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 160 || value.Any(char.IsControl)) return null;
        var words = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2 || words.Any(word => !word.EnumerateRunes().Any(Rune.IsLetter))) return null;
        var name = string.Join(' ', words);
        return name.Length <= 80 ? name : null;
    }
}
