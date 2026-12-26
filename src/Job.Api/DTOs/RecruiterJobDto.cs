using JobPosting = Job.Core.Entities.Job;

namespace Job.Api.DTOs;

/// <summary>
/// One row of <c>GET /api/jobs/recruiter</c>: a job of the caller's company. <see cref="CanManage"/> says
/// whether the caller may update or delete it (posting recruiter or company owner).
/// </summary>
public record RecruiterJobDto : JobDetailDto
{
    private RecruiterJobDto(JobDetailDto job) : base(job)
    {
    }

    public bool PostedByMe { get; init; }

    public bool CanManage { get; init; }

    public static RecruiterJobDto From(JobPosting job, Guid recruiterId) => new(JobDetailDto.From(job))
    {
        PostedByMe = job.RecruiterId == recruiterId,
        CanManage = job.RecruiterId == recruiterId || job.Company?.CreatedBy == recruiterId,
    };
}
