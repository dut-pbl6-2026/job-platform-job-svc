using System.Text.RegularExpressions;

namespace Job.Core.Companies;

/// <summary>
/// Work-email domain rules for company sign-up (SRS AUTH-01-11, AUTH-01-12).
/// A blocklisted free provider is never stored as <c>email_domain</c> and never matched to a Company.
/// </summary>
public static partial class WorkEmailDomain
{
    /// <summary>
    /// Free public providers (AUTH-01-11 lists the minimum). Extra entries come from configuration.
    /// Keep this list identical to auth-svc's <c>WorkEmailPolicy.DefaultFreeEmailDomains</c>
    /// (job-platform-auth-svc/src/Auth.Core/Security/WorkEmailPolicy.cs).
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultBlocklist =
    [
        "gmail.com", "googlemail.com", "gmail.com.vn",
        "yahoo.com", "yahoo.com.vn", "ymail.com", "rocketmail.com",
        "outlook.com", "outlook.com.vn", "hotmail.com", "hotmail.com.vn", "live.com", "msn.com",
        "icloud.com", "me.com", "mac.com",
        "aol.com", "proton.me", "protonmail.com", "pm.me",
        "gmx.com", "gmx.net", "mail.com", "zoho.com", "zohomail.com", "yandex.com", "yandex.ru",
        "mail.ru", "qq.com", "163.com", "126.com", "tutanota.com", "tuta.io", "fastmail.com",
    ];

    /// <summary>
    /// Trims and lower-cases a domain and checks its shape (labels of letters, digits and hyphens,
    /// at least one dot). Returns null when the value is not a plausible domain.
    /// </summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var domain = raw.Trim().TrimEnd('.').ToLowerInvariant();
        if (domain.Length > Entities.Company.EmailDomainMaxLength)
            return null;
        return DomainPattern().IsMatch(domain) ? domain : null;
    }

    /// <summary>Extracts and normalises the domain part of an email address, or null when malformed.</summary>
    public static string? FromEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
            return null;
        var at = email.LastIndexOf('@');
        return at < 0 ? null : Normalize(email[(at + 1)..]);
    }

    /// <summary>True when the domain is on the default or configured blocklist.</summary>
    public static bool IsBlocked(string normalizedDomain, IEnumerable<string>? extraBlocklist = null)
    {
        if (DefaultBlocklist.Contains(normalizedDomain, StringComparer.OrdinalIgnoreCase))
            return true;
        return extraBlocklist is not null &&
               extraBlocklist.Any(d => string.Equals(d.Trim(), normalizedDomain, StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex("^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex DomainPattern();
}
