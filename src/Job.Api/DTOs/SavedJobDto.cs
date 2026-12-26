namespace Job.Api.DTOs;

/// <summary>One row of <c>GET /api/saved-jobs</c>. <see cref="Status"/> is Active or Closed.</summary>
public record SavedJobDto(Guid JobId, DateTime SavedAt, string Status, PublicJobSummaryDto Job);
