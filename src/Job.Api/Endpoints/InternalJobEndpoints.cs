using Job.Core.Entities;
using Job.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Job.Api.Endpoints;

/// <summary>
/// Service-to-service job lookup for app-svc (recruiter ownership checks and application intake).
/// Returns the job regardless of status, including Pending and Rejected jobs that public queries hide.
/// Not exposed through the gateway: callers must present <c>Authorization: Bearer &lt;JOB_INTERNAL_TOKEN_FOR_APP&gt;</c> (app-svc is the only caller).
/// Fails closed: an unconfigured or wrong token gets 401.
/// </summary>
public static class InternalJobEndpoints
{
    /// <summary>Configuration/env key holding the token app-svc presents on this endpoint.</summary>
    public const string AppCallerTokenKey = "JOB_INTERNAL_TOKEN_FOR_APP";

    public static WebApplication MapInternalJobEndpoints(this WebApplication app)
    {
        app.MapGet("/api/internal/jobs/{id:guid}", GetJobAsync)
            .WithTags("Internal")
            .ExcludeFromDescription();
        return app;
    }

    /// <summary>
    /// <c>Status</c> is the <c>JobStatus</c> enum name (Active, Pending, Rejected, Closed, Deleted).
    /// <c>RecruiterId</c> posted the job; <c>CompanyOwnerId</c> is <c>Company.CreatedBy</c>.
    /// <c>CompanyName</c> and <c>Location</c> are what app-svc snapshots onto an application;
    /// <c>CompanyName</c> is null only if the company row is missing.
    /// <c>TakenDown</c> is true for a Deleted job an admin took down: it can still be restored, so app-svc
    /// keeps its applications open. A job its recruiter deleted is Deleted with <c>TakenDown</c> false.
    /// </summary>
    public sealed record InternalJobResponse(
        Guid CompanyId,
        string Status,
        string Title,
        Guid RecruiterId,
        Guid CompanyOwnerId,
        string? CompanyName = null,
        string? Location = null,
        bool TakenDown = false);

    public static async Task<IResult> GetJobAsync(
        Guid id,
        HttpContext ctx,
        JobDbContext db,
        IConfiguration config,
        CancellationToken ct = default)
    {
        var expected = config[AppCallerTokenKey];
        if (string.IsNullOrWhiteSpace(expected) ||
            !InternalStatsEndpoints.IsAuthorized(ctx.Request.Headers.Authorization.ToString(), expected))
        {
            return Results.Json(new { message = "Unauthorized" }, statusCode: 401);
        }

        // IgnoreQueryFilters: app-svc must see Pending/Rejected/Deleted jobs too, to refuse them explicitly.
        var job = await db.Jobs.IgnoreQueryFilters()
            .AsNoTracking()
            .Where(j => j.Id == id)
            .Select(j => new
            {
                j.CompanyId,
                j.Status,
                j.Title,
                j.RecruiterId,
                CompanyOwnerId = db.Companies
                    .Where(c => c.Id == j.CompanyId)
                    .Select(c => c.CreatedBy)
                    .FirstOrDefault(),
                // Subquery, not the navigation: a required navigation becomes an inner join,
                // which would turn a job without its company row into a 404.
                CompanyName = db.Companies.Where(c => c.Id == j.CompanyId).Select(c => c.Name).FirstOrDefault(),
                j.Location,
                TakenDown = j.ModerationReason != null,
            })
            .FirstOrDefaultAsync(ct);

        return job is null
            ? Results.NotFound(new { message = "Job not found" })
            : Results.Ok(new InternalJobResponse(
                job.CompanyId, job.Status.ToString(), job.Title, job.RecruiterId, job.CompanyOwnerId,
                job.CompanyName, job.Location,
                job.Status == JobStatus.Deleted && job.TakenDown));
    }
}
