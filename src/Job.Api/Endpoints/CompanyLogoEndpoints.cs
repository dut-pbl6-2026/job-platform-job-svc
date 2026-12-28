using Job.Api.Auth;
using Job.Core.Validation;
using Job.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Job.Api.Endpoints;

/// <summary>
/// Company logo upload and delivery. POST/DELETE /api/companies/{id}/logo are Company Admin only
/// (the company creator) and store the image bytes on the company row; GET /api/companies/logos/{id}
/// serves the image publicly (LogoUrl points at it with a ?v= cache-buster).
/// </summary>
public static class CompanyLogoEndpoints
{
    public const string WebUrlKey = "WEB_URL";

    public static WebApplication MapCompanyLogoEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/companies").WithTags("Companies");

        group.MapPost("/{id:guid}/logo", UploadLogo)
            .WithName("UploadCompanyLogo")
            .WithSummary("Upload the company logo (PNG, JPEG or WebP, max 2 MB); Company Admin only")
            .Produces(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("/{id:guid}/logo", DeleteLogo)
            .WithName("DeleteCompanyLogo")
            .WithSummary("Remove the company logo; Company Admin only")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/logos/{companyId:guid}", GetLogo)
            .WithName("GetCompanyLogo")
            .WithSummary("Public company logo image; 404 when none was uploaded")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound);

        return app;
    }

    private static IResult UnauthorizedResult() =>
        Results.Json(new { message = "Unauthorized. Missing or invalid user identity." }, statusCode: 401);

    private static IResult ForbiddenResult(string message = "Forbidden. Recruiter role required.") =>
        Results.Json(new { message }, statusCode: 403);

    private static IResult FileError(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [message] });

    private static async Task<IResult> UploadLogo(
        Guid id,
        HttpContext ctx,
        JobDbContext db,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var (userId, role) = IdentityHelper.GetIdentity(ctx);
        if (userId is null)
            return UnauthorizedResult();
        if (role != "Recruiter")
            return ForbiddenResult();

        var company = await db.Companies.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (company is null)
            return Results.NotFound(new { message = "Company not found" });
        if (company.CreatedBy != userId.Value)
            return ForbiddenResult("Forbidden. You do not own this company.");

        var webUrl = configuration[WebUrlKey]?.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(webUrl))
            return Results.Problem("Logo uploads are not configured on this server.",
                statusCode: StatusCodes.Status503ServiceUnavailable);

        if (!ctx.Request.HasFormContentType)
            return FileError("Send the image as multipart/form-data in the 'file' field.");
        if (ctx.Request.ContentLength is > LogoImage.MaxBytes + 64 * 1024)
            return FileError($"Image must not exceed {LogoImage.MaxKilobytes} KB.");

        IFormCollection form;
        try
        {
            form = await ctx.Request.ReadFormAsync(cancellationToken);
        }
        catch (InvalidDataException)
        {
            return FileError("The uploaded form is not valid multipart data.");
        }

        var file = form.Files.GetFile("file");
        if (file is null || file.Length == 0)
            return FileError("Choose an image to upload.");
        if (file.Length > LogoImage.MaxBytes)
            return FileError($"Image must not exceed {LogoImage.MaxKilobytes} KB.");

        byte[] bytes;
        await using (var buffer = new MemoryStream((int)file.Length))
        {
            await file.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
        }
        if (bytes.Length == 0)
            return FileError("Choose an image to upload.");
        if (bytes.Length > LogoImage.MaxBytes)
            return FileError($"Image must not exceed {LogoImage.MaxKilobytes} KB.");
        if (!LogoImage.TryDetectContentType(bytes, out var contentType))
            return FileError("Only PNG, JPEG or WebP images are supported.");

        var version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var logoUrl = $"{webUrl}/api/companies/logos/{company.Id}?v={version}";
        company.SetLogoImage(bytes, contentType, logoUrl);
        await db.SaveChangesAsync(cancellationToken);

        return Results.Ok(new { logoUrl });
    }

    private static async Task<IResult> DeleteLogo(
        Guid id,
        HttpContext ctx,
        JobDbContext db,
        CancellationToken cancellationToken)
    {
        var (userId, role) = IdentityHelper.GetIdentity(ctx);
        if (userId is null)
            return UnauthorizedResult();
        if (role != "Recruiter")
            return ForbiddenResult();

        var company = await db.Companies.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (company is null)
            return Results.NotFound(new { message = "Company not found" });
        if (company.CreatedBy != userId.Value)
            return ForbiddenResult("Forbidden. You do not own this company.");

        if (company.LogoBytes is not null || company.LogoUrl is not null)
        {
            company.ClearLogoImage();
            await db.SaveChangesAsync(cancellationToken);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> GetLogo(
        Guid companyId,
        HttpContext ctx,
        JobDbContext db,
        CancellationToken cancellationToken)
    {
        var logo = await db.Companies.AsNoTracking()
            .Where(c => c.Id == companyId)
            .Select(c => new { c.LogoBytes, c.LogoContentType })
            .FirstOrDefaultAsync(cancellationToken);
        if (logo?.LogoBytes is null || logo.LogoBytes.Length == 0)
            return Results.NotFound();

        ctx.Response.Headers.CacheControl = "public, max-age=300";
        return Results.File(logo.LogoBytes, logo.LogoContentType ?? "application/octet-stream");
    }
}
