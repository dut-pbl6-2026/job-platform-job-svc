using Job.Core.Entities;
using Job.Core.InviteCodes;
using Microsoft.EntityFrameworkCore;
using JobPosting = Job.Core.Entities.Job;

namespace Job.Infrastructure.Data;

public class JobDbContext : DbContext
{
    public JobDbContext(DbContextOptions<JobDbContext> options) : base(options) { }

    public DbSet<JobPosting> Jobs => Set<JobPosting>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Company> Companies => Set<Company>();
    public DbSet<SavedJob> SavedJobs => Set<SavedJob>();

    public DbSet<OutboxEvent> OutboxEvents => Set<OutboxEvent>();

    // PBL6-10: recommendation read model fed by app-svc application events + backfill.
    public DbSet<JobInteraction> JobInteractions => Set<JobInteraction>();

    // SRS AUTH-01-09: recruiter invite codes (hashed, single use, 7-day expiry).
    public DbSet<InviteCode> InviteCodes => Set<InviteCode>();

    // SRS AUTH-01-12: work-email sign-up whose domain belongs to a verified Company.
    public DbSet<CompanyJoinRequest> CompanyJoinRequests => Set<CompanyJoinRequest>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<Category>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
        });

        b.Entity<Company>(e =>
        {
            e.HasKey(x => x.Id);
            // INTENTIONAL TECH DEBT — model/DB index drift on Company.Name:
            // The real unique index is functional — lower("Name") — created by the
            // ReplaceCompanyNameIndexWithFunctionalLower migration using raw SQL DDL
            // (EF Core fluent API cannot express expression-based indexes).
            // The HasIndex(x => x.Name) declaration below exists only so the model
            // snapshot tracks the index NAME and EF doesn't try to recreate a plain
            // IX_Companies_Name on top of it. Consequence: the snapshot describes a
            // column index while the DB has an expression index, so
            // `mise run ef-check` (has-pending-model-changes) CANNOT detect drift here
            // and a future migration touching this index may generate spurious
            // DropIndex/CreateIndex — review such diffs manually before applying.
            e.HasIndex(x => x.Name)
                .IsUnique()
                .HasDatabaseName("IX_Companies_Name_Lower");
            e.HasIndex(x => x.TaxCode).IsUnique().HasFilter("\"TaxCode\" IS NOT NULL");
            e.Property(x => x.Name).HasMaxLength(Company.NameMaxLength).IsRequired();
            e.Property(x => x.TaxCode).HasMaxLength(Company.TaxCodeMaxLength);
            e.Property(x => x.Verified).HasDefaultValue(false);
            e.Property(x => x.LogoUrl).HasMaxLength(Company.LogoUrlMaxLength);
            e.Property(x => x.LogoBytes).HasColumnType("bytea");
            e.Property(x => x.LogoContentType).HasMaxLength(64);
            e.Property(x => x.Website).HasMaxLength(Company.WebsiteMaxLength);
            e.Property(x => x.Address).HasMaxLength(Company.AddressMaxLength);
            e.Property(x => x.Industry).HasMaxLength(Company.IndustryMaxLength);
            e.Property(x => x.Size).HasMaxLength(Company.SizeMaxLength);
            // SRS AUTH-01-12: at most one Company per work-email domain. Stored lower-case.
            e.Property(x => x.EmailDomain).HasMaxLength(Company.EmailDomainMaxLength);
            e.HasIndex(x => x.EmailDomain)
                .IsUnique()
                .HasFilter("\"EmailDomain\" IS NOT NULL");
            // Ownership tracking — set at creation, used for PUT authorization
            e.Property(x => x.CreatedBy).IsRequired();
            e.HasIndex(x => x.CreatedBy);
        });

        b.Entity<JobPosting>(e =>
        {
            e.HasKey(x => x.Id);

            // M6: use enum stored as string (readable in DB), max 32 chars
            e.Property(x => x.Status)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(JobStatus.Active);

            // Jobs publish instantly: only a soft delete (recruiter DELETE or admin takedown) hides one
            // from public reads. Pending/Rejected are legacy approval-flow values that the migration
            // converts away; they stay hidden until then. Admin endpoints use .IgnoreQueryFilters().
            e.HasQueryFilter(x => x.Status != JobStatus.Deleted
                                  && x.Status != JobStatus.Pending
                                  && x.Status != JobStatus.Rejected);

            e.Property(x => x.Title).HasMaxLength(JobPosting.TitleMaxLength).IsRequired();
            e.Property(x => x.Description).IsRequired();
            e.Property(x => x.Location).HasMaxLength(JobPosting.LocationMaxLength);
            e.Property(x => x.SalaryMin).HasPrecision(18, 2);
            e.Property(x => x.SalaryMax).HasPrecision(18, 2);
            e.Property(x => x.SalaryCurrency).HasMaxLength(JobPosting.SalaryCurrencyMaxLength).HasDefaultValue("VND");
            e.Property(x => x.EmploymentType).HasMaxLength(JobPosting.EmploymentTypeMaxLength).HasDefaultValue("FullTime");
            e.Property(x => x.ExperienceLevel).HasMaxLength(JobPosting.ExperienceLevelMaxLength).HasDefaultValue("Entry");
            e.Property(x => x.ViewCount).HasDefaultValue(0);

            // Web admin moderation (takedown/restore) audit: reason, actor and time.
            e.Property(x => x.ModerationReason).HasMaxLength(JobPosting.ModerationReasonMaxLength);

            e.HasOne(x => x.Company)
                .WithMany()
                .HasForeignKey(x => x.CompanyId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Category)
                .WithMany()
                .HasForeignKey(x => x.CategoryId)
                .OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.RecruiterId);
            e.HasIndex(x => x.Status);
        });

        b.Entity<SavedJob>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.UserId, x.JobId }).IsUnique();
            e.HasOne(x => x.Job)
                .WithMany()
                .HasForeignKey(x => x.JobId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // OutboxEvent table — transactional outbox pattern for every job event
        b.Entity<OutboxEvent>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.EventType).HasMaxLength(128).IsRequired();
            e.Property(x => x.Payload).IsRequired();
            e.Property(x => x.AggregateId).HasMaxLength(36);
            e.Property(x => x.IsPublished).HasDefaultValue(false);
            // Index for the publisher poll: WHERE IsPublished = false ORDER BY CreatedAt
            e.HasIndex(x => new { x.IsPublished, x.CreatedAt });
            // Partial index for the per-job ordering check (earlier unpublished row of the same AggregateId).
            e.HasIndex(x => new { x.AggregateId, x.CreatedAt })
                .HasFilter("NOT \"IsPublished\"");
        });

        // PBL6-10: no FK to Jobs on purpose — rows come from another service's events and
        // may arrive before/after the job changes; readers filter on Active jobs.
        b.Entity<JobInteraction>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(32);
            // Idempotency: InteractionWriter relies on this index (ON CONFLICT DO NOTHING).
            // Also serves per-user lookups (UserId is the leading column).
            e.HasIndex(x => new { x.UserId, x.JobId, x.Type }).IsUnique();
            e.HasIndex(x => x.JobId);
        });

        // SRS AUTH-01-09: only the SHA-256 hash is stored. Unique hash makes lookups exact and
        // stops two codes with the same digest from coexisting. Partial index not used: the
        // lookup filters on used_at/expires_at after the hash match.
        b.Entity<InviteCode>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.CodeHash).HasMaxLength(64).IsRequired();
            e.HasIndex(x => x.CodeHash).IsUnique();
            e.Property(x => x.Email).HasMaxLength(InviteCodeFormat.EmailMaxLength).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).HasDefaultValue(InviteCodeStatus.Active);
            e.Property(x => x.RevokeReason).HasMaxLength(64);
            e.HasIndex(x => x.CompanyId);
            e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
        });

        // SRS AUTH-01-12: one join request per account (UserId unique); expiry scanned by the daily job.
        b.Entity<CompanyJoinRequest>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            e.Property(x => x.DecisionReason).HasMaxLength(CompanyJoinRequest.DecisionReasonMaxLength);
            e.Property(x => x.RequesterEmail).HasMaxLength(CompanyJoinRequest.RequesterEmailMaxLength);
            e.Property(x => x.RequesterName).HasMaxLength(CompanyJoinRequest.RequesterNameMaxLength);
            // Concurrent approve/reject: a save from a stale read fails instead of overwriting the other decision.
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => x.UserId).IsUnique();
            e.HasIndex(x => x.CompanyId);
            e.HasIndex(x => x.ExpiresAt);
            e.HasOne<Company>().WithMany().HasForeignKey(x => x.CompanyId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
