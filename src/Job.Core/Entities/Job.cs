using SharedKernel;

namespace Job.Core.Entities;

public class Job : Entity
{
    public const int TitleMaxLength = 256;
    public const int LocationMaxLength = 256;
    public const int SalaryCurrencyMaxLength = 3;
    public const int EmploymentTypeMaxLength = 64;
    public const int ExperienceLevelMaxLength = 64;

    /// <summary>The first amount numeric(18,2) cannot hold.</summary>
    private const decimal SalaryUpperBound = 10_000_000_000_000_000m;

    public string Title { get; private set; } = "";
    public string Description { get; private set; } = "";
    public Guid CompanyId { get; private set; }
    public Company? Company { get; private set; }
    public string Location { get; private set; } = "";
    public decimal? SalaryMin { get; private set; }
    public decimal? SalaryMax { get; private set; }
    public string SalaryCurrency { get; private set; } = "VND";
    public Guid? CategoryId { get; private set; }
    public Category? Category { get; private set; }
    public string? Requirements { get; private set; }
    public string? Benefits { get; private set; }
    public string EmploymentType { get; private set; } = "FullTime";
    public string ExperienceLevel { get; private set; } = "Entry";
    public Guid RecruiterId { get; private set; }
    public JobStatus Status { get; private set; } = JobStatus.Active;
    public int ViewCount { get; private set; }

    // ── Moderation (web admin takedown / restore) ─────────────────────────────
    /// <summary>Longest accepted takedown reason, mirrored by JobDbContext and the takedown endpoint.</summary>
    public const int ModerationReasonMaxLength = 500;

    /// <summary>Reason the admin gave when taking the job down. Null when the job was never moderated.</summary>
    public string? ModerationReason { get; private set; }
    /// <summary>Admin user id who took the job down.</summary>
    public Guid? ModeratedBy { get; private set; }
    /// <summary>UTC timestamp of the takedown.</summary>
    public DateTime? ModeratedAt { get; private set; }

    private Job() { }

    public Job(
        string title,
        string description,
        Guid companyId,
        string location,
        Guid recruiterId,
        decimal? salaryMin = null,
        decimal? salaryMax = null,
        string salaryCurrency = "VND",
        Guid? categoryId = null,
        string? requirements = null,
        string? benefits = null,
        string employmentType = "FullTime",
        string experienceLevel = "Entry")
    {
        // M1: guard against null before Trim
        ArgumentException.ThrowIfNullOrWhiteSpace(title, nameof(title));
        ArgumentException.ThrowIfNullOrWhiteSpace(description, nameof(description));
        ArgumentException.ThrowIfNullOrWhiteSpace(location, nameof(location));
        ArgumentException.ThrowIfNullOrWhiteSpace(employmentType, nameof(employmentType));
        ArgumentException.ThrowIfNullOrWhiteSpace(experienceLevel, nameof(experienceLevel));

        // M3: salary range validation
        ValidateSalaryRange(salaryMin, salaryMax);
        ValidateStorable(title, description, location, salaryMin, salaryMax, salaryCurrency,
            requirements, benefits, employmentType, experienceLevel);

        Title = title.Trim();
        Description = description.Trim();
        CompanyId = companyId;
        Location = location.Trim();
        RecruiterId = recruiterId;
        SalaryMin = salaryMin;
        SalaryMax = salaryMax;
        SalaryCurrency = NormalizeCurrency(salaryCurrency);
        CategoryId = categoryId;
        Requirements = NormalizeOptional(requirements);
        Benefits = NormalizeOptional(benefits);
        EmploymentType = employmentType.Trim();
        ExperienceLevel = experienceLevel.Trim();
    }

    /// <summary>
    /// Overload that lets the application layer pass an explicit initial status (for seeding legacy data
    /// and tests). Production creation uses the default <see cref="JobStatus.Active"/>: jobs publish
    /// instantly, with no admin pre-approval.
    /// The domain entity itself never reads configuration (MAINT-01 clean architecture).
    /// </summary>
    public Job(
        string title,
        string description,
        Guid companyId,
        string location,
        Guid recruiterId,
        JobStatus initialStatus,
        decimal? salaryMin = null,
        decimal? salaryMax = null,
        string salaryCurrency = "VND",
        Guid? categoryId = null,
        string? requirements = null,
        string? benefits = null,
        string employmentType = "FullTime",
        string experienceLevel = "Entry")
        : this(title, description, companyId, location, recruiterId,
               salaryMin, salaryMax, salaryCurrency, categoryId,
               requirements, benefits, employmentType, experienceLevel)
    {
        Status = initialStatus;
    }

    // ── Moderation domain methods ─────────────────────────────────────────────

    /// <summary>
    /// Takes a job down: status becomes <see cref="JobStatus.Deleted"/> (the same state as a recruiter
    /// soft-delete, so every public read hides it) and the moderation audit is recorded.
    /// Returns <see cref="Result.Failure"/> if the reason is missing or too long.
    /// Never throws — callers must check <see cref="Result.IsSuccess"/>.
    /// </summary>
    public Result Takedown(string reason, Guid moderatedBy)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return Result.Failure("Moderation reason is required.");

        var trimmed = reason.Trim();
        if (trimmed.Length > ModerationReasonMaxLength)
            return Result.Failure($"Moderation reason must not exceed {ModerationReasonMaxLength} characters.");

        Status = JobStatus.Deleted;
        ModerationReason = trimmed;
        ModeratedBy = moderatedBy;
        ModeratedAt = DateTime.UtcNow;
        Touch();
        return Result.Success();
    }

    /// <summary>
    /// Restores a job that was taken down by moderation: status becomes <see cref="JobStatus.Active"/>
    /// and the moderation audit is cleared. A job deleted by its recruiter (no moderation record) is
    /// not restorable. Returns <see cref="Result.Failure"/> when the job is not in that state.
    /// Never throws — callers must check <see cref="Result.IsSuccess"/>.
    /// </summary>
    public Result Restore()
    {
        if (Status != JobStatus.Deleted || ModerationReason is null)
            return Result.Failure("Only a job taken down by moderation can be restored.");

        Status = JobStatus.Active;
        ModerationReason = null;
        ModeratedBy = null;
        ModeratedAt = null;
        Touch();
        return Result.Success();
    }

    // ── Existing methods ──────────────────────────────────────────────────────

    public void Update(
        string title,
        string description,
        Guid companyId,
        string location,
        decimal? salaryMin,
        decimal? salaryMax,
        string salaryCurrency,
        Guid? categoryId,
        string? requirements,
        string? benefits,
        string employmentType,
        string experienceLevel)
    {
        // M1: guard against null before Trim
        ArgumentException.ThrowIfNullOrWhiteSpace(title, nameof(title));
        ArgumentException.ThrowIfNullOrWhiteSpace(description, nameof(description));
        ArgumentException.ThrowIfNullOrWhiteSpace(location, nameof(location));
        ArgumentException.ThrowIfNullOrWhiteSpace(employmentType, nameof(employmentType));
        ArgumentException.ThrowIfNullOrWhiteSpace(experienceLevel, nameof(experienceLevel));

        // M3: salary range validation
        ValidateSalaryRange(salaryMin, salaryMax);
        ValidateStorable(title, description, location, salaryMin, salaryMax, salaryCurrency,
            requirements, benefits, employmentType, experienceLevel);

        Title = title.Trim();
        Description = description.Trim();
        CompanyId = companyId;
        Location = location.Trim();
        SalaryMin = salaryMin;
        SalaryMax = salaryMax;
        SalaryCurrency = NormalizeCurrency(salaryCurrency);
        CategoryId = categoryId;
        Requirements = NormalizeOptional(requirements);
        Benefits = NormalizeOptional(benefits);
        EmploymentType = employmentType.Trim();
        ExperienceLevel = experienceLevel.Trim();
        Touch();
    }

    public void Close()
    {
        Status = JobStatus.Closed;
        Touch();
    }

    public void Reopen()
    {
        Status = JobStatus.Active;
        Touch();
    }

    public void SoftDelete()
    {
        Status = JobStatus.Deleted;
        Touch();
    }

    public void IncrementView()
    {
        ViewCount++;
    }

    // M2: fix NormalizeCurrency — check null/whitespace before Trim
    private static string NormalizeCurrency(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "VND";
        var trimmed = value.Trim().ToUpperInvariant();
        return string.IsNullOrWhiteSpace(trimmed) ? "VND" : trimmed;
    }

    // M3: salary range guard — both non-negative and min <= max
    private static void ValidateSalaryRange(decimal? salaryMin, decimal? salaryMax)
    {
        if (salaryMin.HasValue && salaryMin.Value < 0)
            throw new ArgumentOutOfRangeException(nameof(salaryMin), "SalaryMin must be >= 0.");
        if (salaryMax.HasValue && salaryMax.Value < 0)
            throw new ArgumentOutOfRangeException(nameof(salaryMax), "SalaryMax must be >= 0.");
        if (salaryMin.HasValue && salaryMax.HasValue && salaryMin.Value > salaryMax.Value)
            throw new ArgumentException("SalaryMin must be <= SalaryMax.", nameof(salaryMin));
    }

    /// <summary>Refuses values the database would reject on save, so the caller gets a 400 and not a 500.</summary>
    private static void ValidateStorable(
        string title, string description, string location, decimal? salaryMin, decimal? salaryMax,
        string? salaryCurrency, string? requirements, string? benefits, string employmentType, string experienceLevel)
    {
        ValidateText(title, nameof(title), TitleMaxLength);
        ValidateText(description, nameof(description));
        ValidateText(location, nameof(location), LocationMaxLength);
        ValidateText(salaryCurrency, nameof(salaryCurrency), SalaryCurrencyMaxLength);
        ValidateText(requirements, nameof(requirements));
        ValidateText(benefits, nameof(benefits));
        ValidateText(employmentType, nameof(employmentType), EmploymentTypeMaxLength);
        ValidateText(experienceLevel, nameof(experienceLevel), ExperienceLevelMaxLength);

        if (salaryMin >= SalaryUpperBound)
            throw new ArgumentOutOfRangeException(nameof(salaryMin), "SalaryMin is too large.");
        if (salaryMax >= SalaryUpperBound)
            throw new ArgumentOutOfRangeException(nameof(salaryMax), "SalaryMax is too large.");
    }

    // PostgreSQL text cannot hold the NUL character.
    private static void ValidateText(string? value, string name, int maxLength = int.MaxValue)
    {
        if (value is null) return;
        if (value.Contains('\0'))
            throw new ArgumentException("The text contains a character that cannot be saved.", name);
        if (value.Trim().Length > maxLength)
            throw new ArgumentException($"The text must not exceed {maxLength} characters.", name);
    }

    private static string? NormalizeOptional(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }
}
