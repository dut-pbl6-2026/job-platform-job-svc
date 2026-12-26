using Job.Api.Auth;
using Job.Api.DTOs;
using Job.Core.Entities;
using Job.Infrastructure.Data;
using Job.Infrastructure.Outbox;
using Microsoft.EntityFrameworkCore;
using SharedKernel.Events;
using JobPosting = Job.Core.Entities.Job;

namespace Job.Api.Endpoints;

/// <summary>
/// Job CRUD endpoints per SRS JOB-01-01 to JOB-01-05.
/// POST   /api/jobs          — Recruiter belonging to the company (JOB-01-01, AUTH-01-09)
/// GET    /api/jobs/recruiter — the recruiter's company jobs (paginated, filterable)
/// GET    /api/jobs/{id}     — public, non-deleted only
/// PUT    /api/jobs/{id}     — posting recruiter or company owner, target company must be the caller's
/// DELETE /api/jobs/{id}     — posting recruiter or company owner, soft delete
/// POST   /api/jobs/{id}/close, /reopen — posting recruiter or company owner
/// </summary>
public static class JobEndpoints
{
    private const string NotCompanyMemberCode = "not_company_member";

    public static WebApplication MapJobEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/jobs").WithTags("Jobs");
        group.MapPost("/", CreateJob);
        group.MapGet("/recruiter", GetRecruiterJobs);
        group.MapGet("/{id:guid}", GetJobById);
        group.MapPut("/{id:guid}", UpdateJob);
        group.MapDelete("/{id:guid}", DeleteJob);
        group.MapPost("/{id:guid}/close", CloseJob);
        group.MapPost("/{id:guid}/reopen", ReopenJob);
        return app;
    }

    // Helpers to avoid Results.Forbid()/Unauthorized() which require an auth handler.
    // In Development no JWT handler is registered (DevAuthMiddleware only), so Forbid()
    // would throw InvalidOperationException. Use explicit JSON status codes instead.
    private static IResult UnauthorizedResult() =>
        Results.Json(new { message = "Unauthorized. Missing or invalid X-User-Id." }, statusCode: 401);

    private static IResult ForbiddenResult(string message = "Forbidden. Recruiter role required.", string? code = null)
    {
        var body = new Dictionary<string, string> { ["message"] = message };
        if (code is not null)
            body["code"] = code;
        return Results.Json(body, statusCode: 403);
    }

    /// <summary>
    /// Job creation requires belonging to the target company: any Recruiter the company invited may post
    /// (JOB-01-01, AUTH-01-09). The company_id claim decides membership; when it is absent (older token or
    /// dev auth without X-User-Company) the legacy creator-only check keeps existing seeds working.
    /// </summary>
    private static bool CallerBelongsToCompany(HttpContext ctx, Guid recruiterId, Company company)
    {
        var claimedCompanyId = IdentityHelper.GetCompanyId(ctx);
        return claimedCompanyId is not null
            ? claimedCompanyId.Value == company.Id
            : company.CreatedBy == recruiterId;
    }

    private static IResult NotCompanyMemberResult() =>
        ForbiddenResult("Forbidden. You do not belong to this company.", NotCompanyMemberCode);

    /// <summary>
    /// Changing a job is limited to the company owner and the recruiter who posted it while still in the
    /// company (COLLAB-06). Callers from another company are told the job does not exist.
    /// </summary>
    private static async Task<IResult?> DenyJobChangeAsync(
        JobPosting job, JobDbContext db, HttpContext ctx, Guid recruiterId, CancellationToken ct)
    {
        if (await db.Companies.AnyAsync(c => c.Id == job.CompanyId && c.CreatedBy == recruiterId, ct))
            return null;

        var claimedCompanyId = IdentityHelper.GetCompanyId(ctx);
        if (claimedCompanyId is not null && claimedCompanyId.Value != job.CompanyId)
            return Results.NotFound(new { message = "Job not found" });

        return job.RecruiterId == recruiterId ? null : ForbiddenResult("Forbidden. You do not own this job.");
    }

    private static async Task<IResult> CreateJob(
        JobCreateDto dto,
        JobDbContext db,
        HttpContext ctx,
        CancellationToken ct)
    {
        var (recruiterId, role) = IdentityHelper.GetIdentity(ctx);
        if (recruiterId is null)
            return UnauthorizedResult();
        if (role != "Recruiter")
            return ForbiddenResult();

        if (string.IsNullOrWhiteSpace(dto.Title))
            return Results.ValidationProblem(new Dictionary<string, string[]>
            { ["title"] = ["Title is required."] });

        if (string.IsNullOrWhiteSpace(dto.Description))
            return Results.ValidationProblem(new Dictionary<string, string[]>
            { ["description"] = ["Description is required."] });

        if (string.IsNullOrWhiteSpace(dto.Location))
            return Results.ValidationProblem(new Dictionary<string, string[]>
            { ["location"] = ["Location is required."] });

        // Single load upfront: reused for validation AND sync (avoids N+1 re-fetch
        // after SaveChanges and the AnyAsync->FindAsync double query).
        var company = await db.Companies.FirstOrDefaultAsync(c => c.Id == dto.CompanyId, ct);
        if (company is null)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            { ["companyId"] = ["Company not found."] });
        if (!CallerBelongsToCompany(ctx, recruiterId.Value, company))
            return NotCompanyMemberResult();

        Category? category = null;
        if (dto.CategoryId.HasValue)
        {
            category = await db.Categories.FirstOrDefaultAsync(c => c.Id == dto.CategoryId.Value, ct);
            if (category is null)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                { ["categoryId"] = ["Category not found."] });
        }

        JobPosting job;
        try
        {
            // Jobs publish instantly (owner decision): no admin pre-approval, so a new company job is
            // Active the moment it is created and is indexed by search-svc from job.created.
            job = new JobPosting(
                dto.Title, dto.Description, dto.CompanyId, dto.Location,
                recruiterId.Value,
                salaryMin: dto.SalaryMin,
                salaryMax: dto.SalaryMax,
                salaryCurrency: dto.SalaryCurrency ?? "VND",
                categoryId: dto.CategoryId,
                requirements: dto.Requirements,
                benefits: dto.Benefits,
                employmentType: dto.EmploymentType ?? "FullTime",
                experienceLevel: dto.ExperienceLevel ?? "Entry");
        }
        catch (ArgumentException ex)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            { ["request"] = [ex.Message] });
        }

        // Job row and job.created outbox row commit in one transaction; OutboxPublisherService publishes it.
        db.Jobs.Add(job);
        db.OutboxEvents.Add(JobOutboxEvents.Created(job, company.Name, category?.Name));
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/jobs/{job.Id}", new { id = job.Id, message = "Job created" });
    }

    private static async Task<IResult> GetRecruiterJobs(
        JobDbContext db, HttpContext ctx, string? status = null, int page = 1, int size = 10)
    {
        var (recruiterId, role) = IdentityHelper.GetIdentity(ctx);
        if (recruiterId is null)
            return UnauthorizedResult();
        if (role != "Recruiter")
            return ForbiddenResult();

        size = Math.Clamp(size, 1, 100);
        page = Math.Max(1, page);
        var recruitGuid = recruiterId.Value;

        // Every recruiter of a company sees all its jobs. Without a company claim (dev auth, older
        // tokens) that is the caller's own jobs and those of companies they own.
        var claimedCompanyId = IdentityHelper.GetCompanyId(ctx);
        var query = db.Jobs.IgnoreQueryFilters();
        query = claimedCompanyId is { } companyId
            ? query.Where(j => j.CompanyId == companyId)
            : query.Where(j => j.RecruiterId == recruitGuid
                               || db.Companies.Any(c => c.Id == j.CompanyId && c.CreatedBy == recruitGuid));

        if (!string.IsNullOrEmpty(status) &&
            Enum.TryParse<JobStatus>(status, ignoreCase: true, out var statusEnum))
            query = query.Where(j => j.Status == statusEnum);
        else if (string.IsNullOrEmpty(status))
            // A recruiter who removed a job should not keep seeing it in the list: there is no
            // restore action for them. Ask for status=Deleted explicitly to inspect tombstones.
            query = query.Where(j => j.Status != JobStatus.Deleted);

        var total = await query.CountAsync();
        var items = await query
            .Include(j => j.Company).Include(j => j.Category)
            .OrderByDescending(j => j.CreatedAt)
            .Skip((page - 1) * size).Take(size).ToListAsync();

        var dtos = items.Select(j => RecruiterJobDto.From(j, recruitGuid)).ToList();
        var totalPages = (int)Math.Ceiling((double)total / size);
        return Results.Ok(new PaginatedResponse<RecruiterJobDto>(dtos, total, page, size, totalPages));
    }

    private static async Task<IResult> GetJobById(Guid id, JobDbContext db)
    {
        var job = await db.Jobs
            .Include(j => j.Company).Include(j => j.Category)
            .FirstOrDefaultAsync(j => j.Id == id);

        if (job is null) return Results.NotFound(new { message = "Job not found" });

        // Atomic increment to avoid lost-update race under concurrent GETs.
        // InMemory provider (unit tests) does not support ExecuteUpdateAsync, so fallback to tracked increment.
        if (db.Database.ProviderName == "Microsoft.EntityFrameworkCore.InMemory")
        {
            job.IncrementView();
            await db.SaveChangesAsync();
            return Results.Ok(JobDetailDto.From(job));
        }
        else
        {
            await db.Jobs.Where(j => j.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.ViewCount, j => j.ViewCount + 1));
            // Return DTO with incremented count without mutating private-setter entity
            var dto = JobDetailDto.From(job) with { ViewCount = job.ViewCount + 1 };
            return Results.Ok(dto);
        }
    }

    private static async Task<IResult> UpdateJob(
        Guid id, JobUpdateDto dto, JobDbContext db, HttpContext ctx,
        CancellationToken ct)
    {
        var (recruiterId, role) = IdentityHelper.GetIdentity(ctx);
        if (recruiterId is null)
            return UnauthorizedResult();
        if (role != "Recruiter")
            return ForbiddenResult();

        var job = await db.Jobs.IgnoreQueryFilters().FirstOrDefaultAsync(j => j.Id == id);
        if (job is null) return Results.NotFound(new { message = "Job not found" });
        var denied = await DenyJobChangeAsync(job, db, ctx, recruiterId.Value, ct);
        if (denied is not null)
            return denied;

        if (string.IsNullOrWhiteSpace(dto.Title))
            return Results.ValidationProblem(new Dictionary<string, string[]>
            { ["title"] = ["Title is required."] });

        var updateCompany = await db.Companies.FirstOrDefaultAsync(c => c.Id == dto.CompanyId, ct);
        if (updateCompany is null)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            { ["companyId"] = ["Company not found."] });
        if (!CallerBelongsToCompany(ctx, recruiterId.Value, updateCompany))
            return NotCompanyMemberResult();

        Category? updateCategory = null;
        if (dto.CategoryId.HasValue)
        {
            updateCategory = await db.Categories.FirstOrDefaultAsync(c => c.Id == dto.CategoryId.Value, ct);
            if (updateCategory is null)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                { ["categoryId"] = ["Category not found."] });
        }

        try
        {
            job.Update(
                dto.Title, dto.Description, dto.CompanyId, dto.Location,
                dto.SalaryMin, dto.SalaryMax, dto.SalaryCurrency ?? "VND", dto.CategoryId,
                dto.Requirements, dto.Benefits, dto.EmploymentType ?? "FullTime", dto.ExperienceLevel ?? "Entry");
        }
        catch (ArgumentException ex)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            { ["request"] = [ex.Message] });
        }

        // The event carries the ACTUAL status: Update() never changes it, so a Closed job
        // updated here stays Closed in the index (search filters Active).
        db.OutboxEvents.Add(JobOutboxEvents.Updated(job, updateCompany.Name, updateCategory?.Name));
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { message = "Job updated" });
    }

    private static async Task<IResult> DeleteJob(
        Guid id, JobDbContext db, HttpContext ctx,
        CancellationToken ct)
    {
        var (recruiterId, role) = IdentityHelper.GetIdentity(ctx);
        if (recruiterId is null)
            return UnauthorizedResult();
        if (role != "Recruiter")
            return ForbiddenResult();

        var job = await db.Jobs.IgnoreQueryFilters().FirstOrDefaultAsync(j => j.Id == id);
        if (job is null) return Results.NotFound(new { message = "Job not found" });
        var denied = await DenyJobChangeAsync(job, db, ctx, recruiterId.Value, ct);
        if (denied is not null)
            return denied;

        job.SoftDelete();
        db.OutboxEvents.Add(JobOutboxEvents.Deleted(id));
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>The job stops taking applications but stays listed for its recruiter, with its applicants.</summary>
    private static Task<IResult> CloseJob(Guid id, JobDbContext db, HttpContext ctx, CancellationToken ct) =>
        ChangeOpenState(id, db, ctx, from: JobStatus.Active, to: JobStatus.Closed, ct);

    /// <summary>A closed job takes applications again. A deleted job (by its recruiter or an admin) cannot.</summary>
    private static Task<IResult> ReopenJob(Guid id, JobDbContext db, HttpContext ctx, CancellationToken ct) =>
        ChangeOpenState(id, db, ctx, from: JobStatus.Closed, to: JobStatus.Active, ct);

    private static async Task<IResult> ChangeOpenState(
        Guid id, JobDbContext db, HttpContext ctx, JobStatus from, JobStatus to, CancellationToken ct)
    {
        var (recruiterId, role) = IdentityHelper.GetIdentity(ctx);
        if (recruiterId is null)
            return UnauthorizedResult();
        if (role != "Recruiter")
            return ForbiddenResult();

        var job = await db.Jobs.IgnoreQueryFilters()
            .Include(j => j.Company)
            .Include(j => j.Category)
            .FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return Results.NotFound(new { message = "Job not found" });
        // Same rule as update and delete: the company owner or the posting recruiter.
        var denied = await DenyJobChangeAsync(job, db, ctx, recruiterId.Value, ct);
        if (denied is not null)
            return denied;

        // Asking for the state the job is already in changes nothing and sends nothing.
        if (job.Status == to)
            return Results.NoContent();
        if (job.Status != from)
            return Results.Json(
                new { errorCode = "JOB_STATE_INVALID", message = $"A {job.Status} job cannot be {(to == JobStatus.Closed ? "closed" : "reopened")}." },
                statusCode: StatusCodes.Status409Conflict);

        if (to == JobStatus.Closed) job.Close();
        else job.Reopen();

        // search-svc lists Active jobs only, so this event removes or restores the job in the index.
        db.OutboxEvents.Add(JobOutboxEvents.Updated(job, job.Company?.Name ?? string.Empty, job.Category?.Name));
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}