using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Job.Core.Entities;

namespace Job.Tests.Integration;

/// <summary>Company-wide job visibility (COLLAB-06), who may change a job, and saved jobs.</summary>
public class CompanyJobsAndSavedJobsTests
{
    private static readonly Guid CompanyAdmin = Guid.NewGuid();
    private static readonly Guid Poster = Guid.NewGuid();
    private static readonly Guid Colleague = Guid.NewGuid();
    private static readonly Guid Foreigner = Guid.NewGuid();
    private static readonly Guid Candidate = Guid.NewGuid();

    private sealed record Setup(JobApiTestHost Host, Guid CompanyId, Guid OtherCompanyId, Guid JobId);

    private static async Task<Setup> StartAsync()
    {
        var host = await JobApiTestHost.StartAsync();
        var companyId = await host.CreateCompanyAsync(CompanyAdmin, "Own Corp");
        var otherCompanyId = await host.CreateCompanyAsync(Foreigner, "Other Corp");
        var jobId = await host.SeedJobAsync(companyId, Poster, JobStatus.Active);
        return new Setup(host, companyId, otherCompanyId, jobId);
    }

    private static object Body(Guid companyId) => new
    {
        title = "Changed",
        description = "Build APIs",
        companyId,
        location = "Da Nang",
    };

    private static async Task<JsonElement> ListAsync(JobApiTestHost host, Guid userId, Guid? companyId)
    {
        using var response = await host.SendAsync(
            HttpMethod.Get, "/api/jobs/recruiter", userId, "Recruiter", companyId: companyId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task RecruiterList_ShowsEveryCompanyJob_AndSaysWhoMayManageIt()
    {
        var setup = await StartAsync();
        await using var host = setup.Host;

        foreach (var (userId, postedByMe, canManage) in new[]
                 {
                     (Poster, true, true), (Colleague, false, false), (CompanyAdmin, false, true),
                 })
        {
            var list = await ListAsync(host, userId, setup.CompanyId);
            var item = Assert.Single(list.GetProperty("items").EnumerateArray());
            Assert.Equal(setup.JobId, item.GetProperty("id").GetGuid());
            Assert.Equal(postedByMe, item.GetProperty("postedByMe").GetBoolean());
            Assert.Equal(canManage, item.GetProperty("canManage").GetBoolean());
        }

        Assert.Equal(0, (await ListAsync(host, Foreigner, setup.OtherCompanyId)).GetProperty("total").GetInt32());
        // A poster who now belongs to another company no longer sees the job.
        Assert.Equal(0, (await ListAsync(host, Poster, setup.OtherCompanyId)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task RecruiterList_WithoutACompanyClaim_CoversOwnAndOwnedCompanyJobs()
    {
        var setup = await StartAsync();
        await using var host = setup.Host;

        Assert.Equal(1, (await ListAsync(host, Poster, null)).GetProperty("total").GetInt32());
        Assert.Equal(1, (await ListAsync(host, CompanyAdmin, null)).GetProperty("total").GetInt32());
        Assert.Equal(0, (await ListAsync(host, Colleague, null)).GetProperty("total").GetInt32());
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task ColleaguesJob_IsChangedOnlyByPosterOrCompanyOwner(string method)
    {
        var setup = await StartAsync();
        await using var host = setup.Host;
        var verb = new HttpMethod(method);
        var url = $"/api/jobs/{setup.JobId}";

        Task<HttpResponseMessage> SendAsync(Guid userId, Guid companyId) => host.SendAsync(
            verb, url, userId, "Recruiter", method == "PUT" ? Body(setup.CompanyId) : null, companyId);

        using var colleague = await SendAsync(Colleague, setup.CompanyId);
        Assert.Equal(HttpStatusCode.Forbidden, colleague.StatusCode);
        using var foreigner = await SendAsync(Foreigner, setup.OtherCompanyId);
        Assert.Equal(HttpStatusCode.NotFound, foreigner.StatusCode);
        using var departedPoster = await SendAsync(Poster, setup.OtherCompanyId);
        Assert.Equal(HttpStatusCode.NotFound, departedPoster.StatusCode);
        Assert.Equal("Seeded Active", (await host.LoadJobAsync(setup.JobId))!.Title);

        using var owner = await SendAsync(CompanyAdmin, setup.CompanyId);
        Assert.True(owner.IsSuccessStatusCode);
    }

    [Fact]
    public async Task InternalLookup_ReportsPosterAndCompanyOwner()
    {
        var setup = await StartAsync();
        await using var host = setup.Host;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/internal/jobs/{setup.JobId}");
        request.Headers.Authorization = new("Bearer", JobApiTestHost.InternalToken);

        using var response = await host.Client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(Poster, json.GetProperty("recruiterId").GetGuid());
        Assert.Equal(CompanyAdmin, json.GetProperty("companyOwnerId").GetGuid());
        Assert.Equal(setup.CompanyId, json.GetProperty("companyId").GetGuid());
    }

    [Fact]
    public async Task SavedJobs_AreSavedListedAndRemovedIdempotently()
    {
        var setup = await StartAsync();
        await using var host = setup.Host;
        var closed = await host.SeedJobAsync(setup.CompanyId, Poster, JobStatus.Closed);

        async Task<HttpStatusCode> SendAsync(HttpMethod method, Guid jobId)
        {
            using var response = await host.SendAsync(method, $"/api/saved-jobs/{jobId}", Candidate, "User");
            return response.StatusCode;
        }

        async Task<JsonElement> SavedAsync(Guid userId)
        {
            using var response = await host.SendAsync(HttpMethod.Get, "/api/saved-jobs", userId, "User");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Put, setup.JobId));
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Put, setup.JobId));
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Put, closed));

        var page = await SavedAsync(Candidate);
        Assert.Equal(JobContractTests.PaginatedFields.Order(), page.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        var newest = page.GetProperty("items")[0];
        Assert.Equal(closed, newest.GetProperty("jobId").GetGuid());
        Assert.Equal("Closed", newest.GetProperty("status").GetString());
        Assert.Equal(closed, newest.GetProperty("job").GetProperty("id").GetGuid());
        Assert.Equal("Own Corp", newest.GetProperty("job").GetProperty("companyName").GetString());
        Assert.False(newest.GetProperty("job").TryGetProperty("recruiterId", out _));
        Assert.Equal(0, (await SavedAsync(Guid.NewGuid())).GetProperty("total").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Delete, closed));
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(HttpMethod.Delete, closed));
        Assert.Equal(1, (await SavedAsync(Candidate)).GetProperty("total").GetInt32());

        // A removed job leaves the list and the count.
        using (var deleted = await host.SendAsync(
                   HttpMethod.Delete, $"/api/jobs/{setup.JobId}", Poster, "Recruiter"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        var after = await SavedAsync(Candidate);
        Assert.Equal(0, after.GetProperty("total").GetInt32());
        Assert.Equal(0, after.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task SavedJobs_AreForCandidatesAndVisibleJobsOnly()
    {
        var setup = await StartAsync();
        await using var host = setup.Host;
        var pending = await host.SeedJobAsync(setup.CompanyId, Poster, JobStatus.Pending);

        async Task<HttpStatusCode> StatusAsync(HttpMethod method, string url, Guid? userId, string? role)
        {
            using var response = await host.SendAsync(method, url, userId, role);
            return response.StatusCode;
        }

        foreach (var (method, url) in new[]
                 {
                     (HttpMethod.Get, "/api/saved-jobs"),
                     (HttpMethod.Put, $"/api/saved-jobs/{setup.JobId}"),
                     (HttpMethod.Delete, $"/api/saved-jobs/{setup.JobId}"),
                 })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(method, url, null, null));
            Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(method, url, Poster, "Recruiter"));
            Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(method, url, Guid.NewGuid(), "Admin"));
        }

        Assert.Equal(HttpStatusCode.NotFound,
            await StatusAsync(HttpMethod.Put, $"/api/saved-jobs/{pending}", Candidate, "User"));
        Assert.Equal(HttpStatusCode.NotFound,
            await StatusAsync(HttpMethod.Put, $"/api/saved-jobs/{Guid.NewGuid()}", Candidate, "User"));
    }
}
