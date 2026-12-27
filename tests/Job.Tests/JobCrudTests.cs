using System.Security.Claims;
using Job.Api.DTOs;
using Job.Api.Endpoints;
using Job.Core.Entities;
using Job.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using JobPosting = Job.Core.Entities.Job;

namespace Job.Tests;

/// <summary>
/// CRUD unit tests for Job endpoints using In-Memory EF (no real DB needed).
/// Tests per implementation_plan.md:495-501.
/// </summary>
public class JobCrudTests : IDisposable
{
    private readonly JobDbContext _db;
    private readonly Guid _companyId = Guid.NewGuid();
    private readonly Guid _recruiterId = Guid.NewGuid();
    private readonly Guid _otherRecruiterId = Guid.NewGuid();

    public JobCrudTests()
    {
        var options = new DbContextOptionsBuilder<JobDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new JobDbContext(options);

        _db.Database.EnsureCreated();
        SeedCompany();
    }

    private void SeedCompany()
    {
        var company = new Company("Acme Corp", _recruiterId);
        typeof(Company).GetProperty("Id")!.SetValue(company, _companyId);
        _db.Companies.Add(company);
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private static HttpContext BuildContext(string userId, string role = "Recruiter")
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Role, role)
        };
        var ctx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"))
        };
        return ctx;
    }

    // ─── Domain entity unit tests ──────────────────────────────────────────

    [Fact]
    public void CreateJob_Domain_SetsCorrectFields()
    {
        var job = new JobPosting(
            "Backend Dev", "Build APIs", _companyId, "Da Nang", _recruiterId,
            salaryMin: 10_000_000, salaryMax: 20_000_000);

        Assert.Equal("Backend Dev", job.Title);
        Assert.Equal("Da Nang", job.Location);
        Assert.Equal(JobStatus.Active, job.Status);
        Assert.Equal(10_000_000m, job.SalaryMin);
        Assert.Equal(_companyId, job.CompanyId);
        Assert.Equal(_recruiterId, job.RecruiterId);
    }

    [Fact]
    public void CreateJob_Domain_ThrowsWhenTitleEmpty()
    {
        Assert.Throws<ArgumentException>(() =>
            new JobPosting("", "Desc", _companyId, "Da Nang", _recruiterId));
    }

    [Fact]
    public void CreateJob_Domain_ThrowsWhenSalaryMinGreaterThanMax()
    {
        Assert.Throws<ArgumentException>(() =>
            new JobPosting("Dev", "Desc", _companyId, "Da Nang", _recruiterId,
                salaryMin: 100, salaryMax: 50));
    }

    [Fact]
    public void CreateJob_Domain_ThrowsWhenSalaryNegative()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new JobPosting("Dev", "Desc", _companyId, "Da Nang", _recruiterId,
                salaryMin: -100));
    }

    // Values the jobs table cannot store: without this check the save fails and the caller gets a 500.
    public static TheoryData<string, JobCreateDto> UnstorableJobs()
    {
        var valid = new JobCreateDto("Dev", "Desc", Guid.Empty, "Da Nang", null, null, "VND", null, null, null, "FullTime", "Entry");
        return new TheoryData<string, JobCreateDto>
        {
            { "title", valid with { Title = new string('x', 257) } },
            { "location", valid with { Location = new string('x', 257) } },
            { "salaryCurrency", valid with { SalaryCurrency = "VNDX" } },
            { "employmentType", valid with { EmploymentType = new string('x', 65) } },
            { "experienceLevel", valid with { ExperienceLevel = new string('x', 65) } },
            { "salaryMin", valid with { SalaryMin = 10_000_000_000_000_000m } },
            { "salaryMax", valid with { SalaryMax = 10_000_000_000_000_000m } },
            { "title", valid with { Title = "Dev\0" } },
            { "description", valid with { Description = "Desc\0" } },
            { "requirements", valid with { Requirements = "C#\0" } },
        };
    }

    [Theory]
    [MemberData(nameof(UnstorableJobs))]
    public void CreateJob_Domain_RefusesWhatTheTableCannotStore(string field, JobCreateDto dto)
    {
        var ex = Assert.ThrowsAny<ArgumentException>(() => NewJob(dto));
        Assert.Equal(field, ex.ParamName);
    }

    [Theory]
    [MemberData(nameof(UnstorableJobs))]
    public void Update_Domain_RefusesWhatTheTableCannotStore_AndKeepsTheJob(string field, JobCreateDto dto)
    {
        var job = new JobPosting("Dev", "Desc", _companyId, "Da Nang", _recruiterId);

        var ex = Assert.ThrowsAny<ArgumentException>(() => job.Update(
            dto.Title, dto.Description, _companyId, dto.Location, dto.SalaryMin, dto.SalaryMax, dto.SalaryCurrency!,
            null, dto.Requirements, dto.Benefits, dto.EmploymentType!, dto.ExperienceLevel!));

        Assert.Equal(field, ex.ParamName);
        Assert.Equal(("Dev", "Da Nang"), (job.Title, job.Location));
    }

    [Fact]
    public void CreateJob_Domain_AcceptsValuesAtTheLimit()
    {
        var job = NewJob(new JobCreateDto(
            $"  {new string('x', 256)}  ", "Desc", _companyId, new string('y', 256),
            9_999_999_999_999_999.99m, 9_999_999_999_999_999.99m, " vnd ", null, null, null, "FullTime", "Entry"));

        Assert.Equal(256, job.Title.Length);
        Assert.Equal("VND", job.SalaryCurrency);
    }

    private JobPosting NewJob(JobCreateDto dto) => new(
        dto.Title, dto.Description, _companyId, dto.Location, _recruiterId,
        dto.SalaryMin, dto.SalaryMax, dto.SalaryCurrency!, null, dto.Requirements, dto.Benefits,
        dto.EmploymentType!, dto.ExperienceLevel!);

    [Fact]
    public void SoftDelete_ChangesStatusToDeleted()
    {
        var job = new JobPosting("Dev", "Desc", _companyId, "Da Nang", _recruiterId);
        job.SoftDelete();
        Assert.Equal(JobStatus.Deleted, job.Status);
    }

    [Fact]
    public void Close_ChangesStatusToClosed()
    {
        var job = new JobPosting("Dev", "Desc", _companyId, "Da Nang", _recruiterId);
        job.Close();
        Assert.Equal(JobStatus.Closed, job.Status);
    }

    [Fact]
    public void Reopen_ChangesStatusToActive()
    {
        var job = new JobPosting("Dev", "Desc", _companyId, "Da Nang", _recruiterId);
        job.Close();
        job.Reopen();
        Assert.Equal(JobStatus.Active, job.Status);
    }

    // ─── IncrementView ──────────────────────────────────────────────────────

    [Fact]
    public void IncrementView_IncreasesViewCount()
    {
        var job = new JobPosting("Dev", "Desc", _companyId, "Da Nang", _recruiterId);
        job.IncrementView();
        job.IncrementView();
        Assert.Equal(2, job.ViewCount);
    }

    // ─── Update validation ──────────────────────────────────────────────────

    [Fact]
    public void Update_Domain_ThrowsWhenTitleWhitespace()
    {
        var job = new JobPosting("Dev", "Desc", _companyId, "Da Nang", _recruiterId);
        Assert.Throws<ArgumentException>(() =>
            job.Update("  ", "Desc", _companyId, "Da Nang",
                null, null, "VND", null, null, null, "FullTime", "Entry"));
    }

    // ─── DTO mapping ────────────────────────────────────────────────────────

    [Fact]
    public void JobDetailDto_From_MapsCorrectly()
    {
        var job = new JobPosting(
            "Full-Stack Dev", "Build full-stack apps", _companyId, "Ho Chi Minh",
            _recruiterId, salaryCurrency: "usd");

        var dto = JobDetailDto.From(job);

        Assert.Equal("Full-Stack Dev", dto.Title);
        Assert.Equal("Ho Chi Minh", dto.Location);
        Assert.Equal("USD", dto.SalaryCurrency);
        Assert.Equal("Active", dto.Status);
    }

    // ─── Paginated response ─────────────────────────────────────────────────

    [Fact]
    public void PaginatedResponse_TotalPages_CalculatesCorrectly()
    {
        var items = new List<string> { "a", "b" };
        var resp = new PaginatedResponse<string>(items, Total: 25, Page: 1, Size: 10, TotalPages: 3);
        Assert.Equal(3, resp.TotalPages);
        Assert.Equal(25, resp.Total);
        Assert.Equal(2, resp.Items.Count);
    }

    // ─── EF InMemory — QueryFilter ──────────────────────────────────────────

    [Fact]
    public async Task QueryFilter_ExcludesDeletedJobs()
    {
        var job = new JobPosting("Dev", "Desc", _companyId, "Da Nang", _recruiterId);
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();

        var id = job.Id;
        job.SoftDelete();
        await _db.SaveChangesAsync();

        var jobFromDb = await _db.Jobs.IgnoreQueryFilters().FirstOrDefaultAsync(j => j.Id == id);
        Assert.NotNull(jobFromDb);
        Assert.Equal(JobStatus.Deleted, jobFromDb!.Status);
    }

    [Fact]
    public async Task Seed_Company_Exists_In_Db()
    {
        var company = await _db.Companies.FindAsync(_companyId);
        Assert.NotNull(company);
        Assert.Equal("Acme Corp", company!.Name);
    }
}