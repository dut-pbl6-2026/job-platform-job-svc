using System.Security.Claims;
using Job.Api.Endpoints;
using Job.Core.Entities;
using Job.Infrastructure.Clients;
using Job.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Job.Tests;

/// <summary>
/// Approve and reject of the same join request racing each other (two admin tabs, or an admin and a
/// retry). The request and the auth-svc account link must never disagree: a request that ends Rejected
/// must not have linked the account, and only one decision wins.
/// </summary>
public sealed class JoinRequestConcurrencyTests
{
    private static readonly Guid Admin = Guid.NewGuid();
    private static readonly Guid Requester = Guid.NewGuid();

    private readonly InMemoryDatabaseRoot _root = new();
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly Guid _companyId;
    private readonly Guid _requestId;

    public JoinRequestConcurrencyTests()
    {
        using var db = NewContext();
        var company = new Company("Acme Corp", Admin, emailDomain: "acme.com", verified: true);
        db.Companies.Add(company);
        var request = new CompanyJoinRequest(company.Id, Requester, DateTimeOffset.UtcNow, TimeSpan.FromDays(7));
        db.CompanyJoinRequests.Add(request);
        db.SaveChanges();
        _companyId = company.Id;
        _requestId = request.Id;
    }

    [Fact]
    public async Task Reject_WhileApproveIsLinkingTheAccount_IsRefused()
    {
        IResult? reject = null;
        var linker = new CallbackLinker(async () =>
        {
            await using var other = NewContext();
            reject = await CompanyJoinRequestEndpoints.RejectJoinRequest(
                _companyId, _requestId, new CompanyJoinRequestEndpoints.RejectJoinRequestBody("no"),
                AdminContext(), other, CancellationToken.None);
        });

        await using var db = NewContext();
        var approve = await CompanyJoinRequestEndpoints.ApproveJoinRequest(
            _companyId, _requestId, AdminContext(), db, linker, CancellationToken.None);

        Assert.Equal(200, StatusOf(approve));
        Assert.Equal(409, StatusOf(reject!));
        Assert.Equal(CompanyJoinRequestStatus.Approved, await StoredStatusAsync());
    }

    [Fact]
    public async Task Approve_WhenARejectIsSavedFirst_IsRefusedWithoutLinkingTheAccount()
    {
        // The reject lands between the approve's read and its first write.
        await using var db = NewContext(new BeforeFirstSave(async () =>
        {
            await using var other = NewContext();
            var result = await CompanyJoinRequestEndpoints.RejectJoinRequest(
                _companyId, _requestId, new CompanyJoinRequestEndpoints.RejectJoinRequestBody("no"),
                AdminContext(), other, CancellationToken.None);
            Assert.Equal(200, StatusOf(result));
        }));
        var linker = new CallbackLinker(() => Task.CompletedTask);

        var approve = await CompanyJoinRequestEndpoints.ApproveJoinRequest(
            _companyId, _requestId, AdminContext(), db, linker, CancellationToken.None);

        Assert.Equal(409, StatusOf(approve));
        Assert.Equal(0, linker.Calls);
        Assert.Equal(CompanyJoinRequestStatus.Rejected, await StoredStatusAsync());
    }

    [Fact]
    public async Task Reject_WhenAnApproveIsSavedFirst_IsRefused()
    {
        await using var db = NewContext(new BeforeFirstSave(async () =>
        {
            await using var other = NewContext();
            var result = await CompanyJoinRequestEndpoints.ApproveJoinRequest(
                _companyId, _requestId, AdminContext(), other, new CallbackLinker(() => Task.CompletedTask), CancellationToken.None);
            Assert.Equal(200, StatusOf(result));
        }));

        var reject = await CompanyJoinRequestEndpoints.RejectJoinRequest(
            _companyId, _requestId, new CompanyJoinRequestEndpoints.RejectJoinRequestBody("no"),
            AdminContext(), db, CancellationToken.None);

        Assert.Equal(409, StatusOf(reject));
        Assert.Equal(CompanyJoinRequestStatus.Approved, await StoredStatusAsync());
    }

    [Theory]
    [InlineData(LinkCompanyResult.Unavailable, 503)]
    [InlineData(LinkCompanyResult.AlreadyHasCompany, 409)]
    public async Task Approve_ReturnsTheRequestToPending_WhenTheAccountIsNotLinked(LinkCompanyResult link, int status)
    {
        await using var db = NewContext();

        var approve = await CompanyJoinRequestEndpoints.ApproveJoinRequest(
            _companyId, _requestId, AdminContext(), db, new CallbackLinker(() => Task.CompletedTask, link), CancellationToken.None);

        Assert.Equal(status, StatusOf(approve));
        await using var check = NewContext();
        var stored = await check.CompanyJoinRequests.SingleAsync();
        Assert.Equal(CompanyJoinRequestStatus.Pending, stored.Status);
        Assert.Null(stored.DecidedBy);
        Assert.Null(stored.DecidedAt);
    }

    [Fact]
    public async Task SupportApprove_WhenASupportRejectIsSavedFirst_IsRefusedWithoutLinkingTheAccount()
    {
        var escalatedId = await SeedEscalatedAsync();
        await using var db = NewContext(new BeforeFirstSave(async () =>
        {
            await using var other = NewContext();
            var result = await SupportDecision(other, escalatedId, "reject", new CallbackLinker(() => Task.CompletedTask));
            Assert.Equal(200, StatusOf(result));
        }));
        var linker = new CallbackLinker(() => Task.CompletedTask);

        var approve = await SupportDecision(db, escalatedId, "approve", linker);

        Assert.Equal(409, StatusOf(approve));
        Assert.Equal(0, linker.Calls);
        await using var check = NewContext();
        Assert.Equal(CompanyJoinRequestStatus.SupportRejected, (await check.CompanyJoinRequests.SingleAsync(r => r.Id == escalatedId)).Status);
        Assert.Equal(Admin, (await check.Companies.SingleAsync()).CreatedBy);
    }

    [Fact]
    public async Task SupportApprove_StaysEscalatedAndKeepsTheAdmin_WhenTheAccountIsNotLinked()
    {
        var escalatedId = await SeedEscalatedAsync();
        await using var db = NewContext();

        var approve = await SupportDecision(db, escalatedId, "approve",
            new CallbackLinker(() => Task.CompletedTask, LinkCompanyResult.Unavailable));

        Assert.Equal(503, StatusOf(approve));
        await using var check = NewContext();
        Assert.Equal(CompanyJoinRequestStatus.Escalated, (await check.CompanyJoinRequests.SingleAsync(r => r.Id == escalatedId)).Status);
        Assert.Equal(Admin, (await check.Companies.SingleAsync()).CreatedBy);
    }

    [Fact]
    public async Task SupportApprove_TransfersTheAdmin_WhenTheAccountIsLinked()
    {
        var escalatedId = await SeedEscalatedAsync();
        await using var db = NewContext();

        var approve = await SupportDecision(db, escalatedId, "approve", new CallbackLinker(() => Task.CompletedTask));

        Assert.Equal(200, StatusOf(approve));
        await using var check = NewContext();
        Assert.Equal(CompanyJoinRequestStatus.SupportApproved, (await check.CompanyJoinRequests.SingleAsync(r => r.Id == escalatedId)).Status);
        Assert.Equal(EscalatedRequester, (await check.Companies.SingleAsync()).CreatedBy);
    }

    private static readonly Guid EscalatedRequester = Guid.NewGuid();
    private const string InternalToken = "test-auth-caller-token";

    private async Task<Guid> SeedEscalatedAsync()
    {
        await using var db = NewContext();
        var request = new CompanyJoinRequest(_companyId, EscalatedRequester, DateTimeOffset.UtcNow.AddDays(-10), TimeSpan.FromDays(7));
        request.Escalate(DateTimeOffset.UtcNow);
        db.CompanyJoinRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static Task<IResult> SupportDecision(JobDbContext db, Guid id, string decision, IAuthCompanyLinker linker)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Authorization = $"Bearer {InternalToken}";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [InternalStatsEndpoints.AuthCallerTokenKey] = InternalToken })
            .Build();
        return InternalCompanyEndpoints.SupportDecisionAsync(
            id, new InternalCompanyEndpoints.SupportDecisionRequest(decision, "checked", "support-operator"),
            ctx, db, config, linker, NullLoggerFactory.Instance, CancellationToken.None);
    }

    private JobDbContext NewContext(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<JobDbContext>().UseInMemoryDatabase(_dbName, _root);
        if (interceptor is not null)
            options.AddInterceptors(interceptor);
        return new JobDbContext(options.Options);
    }

    private async Task<CompanyJoinRequestStatus> StoredStatusAsync()
    {
        await using var db = NewContext();
        return (await db.CompanyJoinRequests.SingleAsync(r => r.Id == _requestId)).Status;
    }

    private static int StatusOf(IResult result) => ((IStatusCodeHttpResult)result).StatusCode!.Value;

    private static HttpContext AdminContext() => new DefaultHttpContext
    {
        User = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, Admin.ToString()), new Claim(ClaimTypes.Role, "Recruiter") },
            "test")),
    };

    /// <summary>Runs <paramref name="onLink"/> while auth-svc is "linking", i.e. after the approve read the request.</summary>
    private sealed class CallbackLinker(Func<Task> onLink, LinkCompanyResult result = LinkCompanyResult.Linked) : IAuthCompanyLinker
    {
        public int Calls { get; private set; }

        public async Task<LinkCompanyResult> LinkCompanyAsync(Guid userId, Guid companyId, CancellationToken ct)
        {
            Calls++;
            await onLink();
            return result;
        }
    }

    /// <summary>Runs a concurrent action once, just before this context's first SaveChanges writes.</summary>
    private sealed class BeforeFirstSave(Func<Task> action) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await action();
            }

            return result;
        }
    }
}
