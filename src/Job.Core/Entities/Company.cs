using SharedKernel;

namespace Job.Core.Entities;

public class Company : Entity
{
    // Column length limits — mirror JobDbContext fluent config and guard POST/PUT DTOs
    // against Npgsql 22001 (value too long) → 500 (returns 400 ValidationProblem instead).
    public const int NameMaxLength = 256;
    public const int TaxCodeMaxLength = 20;
    public const int LogoUrlMaxLength = 2048;
    public const int WebsiteMaxLength = 2048;
    public const int AddressMaxLength = 512;
    public const int IndustryMaxLength = 128;
    public const int SizeMaxLength = 64;
    public const int EmailDomainMaxLength = 253;

    public string Name { get; private set; } = "";
    public string? TaxCode { get; private set; }
    public bool Verified { get; private set; }
    public string? LogoUrl { get; private set; }

    /// <summary>Uploaded logo image (PNG/JPEG/WebP, max 2 MB), served at /api/companies/logos/{id}.</summary>
    public byte[]? LogoBytes { get; private set; }

    /// <summary>Content type of the uploaded logo image.</summary>
    public string? LogoContentType { get; private set; }
    public string? Website { get; private set; }
    public string? Description { get; private set; }
    public string? Address { get; private set; }
    public string? Industry { get; private set; }
    public string? Size { get; private set; }

    /// <summary>
    /// Work-email domain of the founding admin (SRS AUTH-01-12). Lower-case, unique among
    /// Companies, never a blocklisted free provider. Null for legacy rows.
    /// </summary>
    public string? EmailDomain { get; private set; }

    /// <summary>
    /// The Recruiter who created this company profile (set once at creation, immutable).
    /// SRS extension: Company in 3-must-have-fr.md:87 / 10-appendices.md:269 is declared with
    /// `created_by FK → users.id` to support owner-only PUT /api/companies/{id} (US-07b).
    /// </summary>
    public Guid CreatedBy { get; private set; }

    /// <summary>
    /// EF Core parameterless constructor — used only during materialization from the DB.
    /// Does NOT call <see cref="ArgumentException.ThrowIfNullOrWhiteSpace"/> or the
    /// <c>createdBy == Guid.Empty</c> guard; those invariants are enforced by the public
    /// constructor at creation time. Any row in the DB with <c>CreatedBy == Guid.Empty</c>
    /// is a migration artefact (see <c>AddCompanyCreatedBy</c> migration comment) and cannot
    /// pass the PUT /api/companies/{id} ownership check by design.
    /// </summary>
    private Company() { }

    public Company(
        string name,
        Guid createdBy,
        string? taxCode = null,
        string? logoUrl = null,
        string? website = null,
        string? description = null,
        string? address = null,
        string? industry = null,
        string? size = null,
        string? emailDomain = null,
        bool verified = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
        if (createdBy == Guid.Empty)
            throw new ArgumentException("CreatedBy cannot be empty.", nameof(createdBy));
        Name = CheckLength(name.Trim(), NameMaxLength, nameof(name));
        CreatedBy = createdBy;
        TaxCode = NormalizeOptional(taxCode, TaxCodeMaxLength, nameof(taxCode));
        LogoUrl = NormalizeOptional(logoUrl, LogoUrlMaxLength, nameof(logoUrl));
        Website = NormalizeOptional(website, WebsiteMaxLength, nameof(website));
        Description = NormalizeOptional(description, maxLength: null, nameof(description));
        Address = NormalizeOptional(address, AddressMaxLength, nameof(address));
        Industry = NormalizeOptional(industry, IndustryMaxLength, nameof(industry));
        Size = NormalizeOptional(size, SizeMaxLength, nameof(size));
        EmailDomain = NormalizeOptional(emailDomain, EmailDomainMaxLength, nameof(emailDomain))?.ToLowerInvariant();
        Verified = verified;
    }

    /// <summary>
    /// Hands the admin role to another Recruiter (support approval, SRS AUTH-01-14).
    /// The previous admin keeps the Recruiter role and the Company membership.
    /// </summary>
    public void TransferAdmin(Guid newAdmin)
    {
        if (newAdmin == Guid.Empty)
            throw new ArgumentException("New admin cannot be empty.", nameof(newAdmin));
        CreatedBy = newAdmin;
        Touch();
    }

    public void Update(
        string name,
        string? taxCode,
        string? logoUrl,
        string? website,
        string? description,
        string? address,
        string? industry,
        string? size)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(name));
        var previousLogoUrl = LogoUrl;
        Name = CheckLength(name.Trim(), NameMaxLength, nameof(name));
        TaxCode = NormalizeOptional(taxCode, TaxCodeMaxLength, nameof(taxCode));
        LogoUrl = NormalizeOptional(logoUrl, LogoUrlMaxLength, nameof(logoUrl));
        // A different URL (or clearing it) drops the uploaded logo it pointed at; saving the same
        // URL keeps the uploaded bytes so editing another field never removes the logo.
        if (!string.Equals(previousLogoUrl, LogoUrl, StringComparison.Ordinal))
        {
            LogoBytes = null;
            LogoContentType = null;
        }
        Website = NormalizeOptional(website, WebsiteMaxLength, nameof(website));
        Description = NormalizeOptional(description, maxLength: null, nameof(description));
        Address = NormalizeOptional(address, AddressMaxLength, nameof(address));
        Industry = NormalizeOptional(industry, IndustryMaxLength, nameof(industry));
        Size = NormalizeOptional(size, SizeMaxLength, nameof(size));
        Touch();
    }

    /// <summary>Stores an uploaded logo image and points LogoUrl at the serving endpoint.</summary>
    public void SetLogoImage(byte[] bytes, string contentType, string logoUrl)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentException.ThrowIfNullOrWhiteSpace(logoUrl);
        LogoBytes = bytes;
        LogoContentType = contentType.Trim();
        LogoUrl = NormalizeOptional(logoUrl, LogoUrlMaxLength, nameof(logoUrl));
        Touch();
    }

    /// <summary>Removes the uploaded logo image and its URL.</summary>
    public void ClearLogoImage()
    {
        LogoBytes = null;
        LogoContentType = null;
        LogoUrl = null;
        Touch();
    }

    public void Verify()
    {
        Verified = true;
        Touch();
    }

    public void Unverify()
    {
        Verified = false;
        Touch();
    }

    private static string CheckLength(string value, int maxLength, string paramName) =>
        value.Length > maxLength
            ? throw new ArgumentException($"{paramName} must not exceed {maxLength} characters.", paramName)
            : value;

    private static string? NormalizeOptional(string? value, int? maxLength, string paramName)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return null;
        // maxLength: null = unlimited (e.g. Description maps to Postgres text, no limit).
        if (maxLength.HasValue && trimmed.Length > maxLength.Value)
            throw new ArgumentException($"{paramName} must not exceed {maxLength.Value} characters.", paramName);
        return trimmed;
    }
}
