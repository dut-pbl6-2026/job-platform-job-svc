using Job.Api.Auth;
using Job.Api.DTOs;
using Job.Core.Entities;
using Job.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Job.Api.Endpoints;

/// <summary>
/// A candidate's saved jobs. Not under <c>/api/jobs</c>, whose GET routes the gateway leaves anonymous.
/// </summary>
public static class SavedJobEndpoints
{
    private const string CandidateRole = "User";

    public static WebApplication MapSavedJobEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/saved-jobs").WithTags("Saved jobs");
        group.MapGet("/", ListSavedJobs);
        group.MapPut("/{jobId:guid}", SaveJob);
        group.MapDelete("/{jobId:guid}", UnsaveJob);
        return app;
    }

    private static (IResult? Denied, Guid UserId) RequireCandidate(HttpContext ctx)
    {
        var (userId, role) = IdentityHelper.GetIdentity(ctx);
        if (userId is null)
        {
            return (Results.Json(
                new { message = "Unauthorized. Missing or invalid X-User-Id." }, statusCode: 401), Guid.Empty);
        }

        return role == CandidateRole
            ? (null, userId.Value)
            : (Results.Json(new { message = "Forbidden. Candidate role required." }, statusCode: 403), userId.Value);
    }

    private static async Task<IResult> ListSavedJobs(
        JobDbContext db, HttpContext ctx, CancellationToken ct, int page = 1, int size = 10)
    {
        var (denied, userId) = RequireCandidate(ctx);
        if (denied is not null)
            return denied;

        size = Math.Clamp(size, 1, 100);
        page = Math.Clamp(page, 1, 1_000_000);

        // db.Jobs carries the visibility filter, so removed jobs drop out of the list and the total.
        var query = db.SavedJobs.AsNoTracking()
            .Where(saved => saved.UserId == userId && db.Jobs.Any(job => job.Id == saved.JobId));

        var total = await query.CountAsync(ct);
        var saved = await query
            .OrderByDescending(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .Skip((page - 1) * size)
            .Take(size)
            .ToListAsync(ct);

        var jobIds = saved.Select(item => item.JobId).ToList();
        var jobs = await db.Jobs.AsNoTracking()
            .Include(job => job.Company)
            .Include(job => job.Category)
            .Where(job => jobIds.Contains(job.Id))
            .ToDictionaryAsync(job => job.Id, ct);

        var items = saved
            .Where(item => jobs.ContainsKey(item.JobId))
            .Select(item => new SavedJobDto(
                item.JobId,
                item.SavedAt,
                jobs[item.JobId].Status.ToString(),
                PublicJobSummaryDto.From(jobs[item.JobId])))
            .ToList();

        var totalPages = (int)Math.Ceiling((double)total / size);
        return Results.Ok(new PaginatedResponse<SavedJobDto>(items, total, page, size, totalPages));
    }

    private static async Task<IResult> SaveJob(Guid jobId, JobDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var (denied, userId) = RequireCandidate(ctx);
        if (denied is not null)
            return denied;

        if (!await db.Jobs.AnyAsync(job => job.Id == jobId, ct))
            return Results.NotFound(new { message = "Job not found" });

        if (await IsSavedAsync(db, userId, jobId, ct))
            return Results.NoContent();

        db.SavedJobs.Add(new SavedJob(userId, jobId));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A concurrent save won the unique index: the job is saved, which is what was asked.
            db.ChangeTracker.Clear();
            if (!await IsSavedAsync(db, userId, jobId, ct))
                throw;
        }

        return Results.NoContent();
    }

    private static async Task<IResult> UnsaveJob(Guid jobId, JobDbContext db, HttpContext ctx, CancellationToken ct)
    {
        var (denied, userId) = RequireCandidate(ctx);
        if (denied is not null)
            return denied;

        var saved = await db.SavedJobs
            .Where(item => item.UserId == userId && item.JobId == jobId)
            .ToListAsync(ct);
        db.SavedJobs.RemoveRange(saved);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Removed by a concurrent request.
        }

        return Results.NoContent();
    }

    private static Task<bool> IsSavedAsync(JobDbContext db, Guid userId, Guid jobId, CancellationToken ct) =>
        db.SavedJobs.AnyAsync(item => item.UserId == userId && item.JobId == jobId, ct);
}
