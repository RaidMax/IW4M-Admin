using SharedLibraryCore.Dtos;

namespace WebfrontCore.Controllers.API.Models;

public class TopStatsRequest : PaginationRequest
{
    public string? ServerId { get; set; }

    /// <summary>
    /// Only this performance bucket. Lower case as in the database, and null for no filter
    /// </summary>
    public string? PerformanceBucketCode
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? null : value.ToLowerInvariant();
    }
}
