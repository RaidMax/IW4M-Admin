namespace WebCommon.Services;

/// <summary>Parameter contract for the <see cref="RenderSlots.ClientAdvancedStats"/> slot.</summary>
public sealed record ClientAdvancedStatsParams
{
    /// <summary>The profile owner's client id.</summary>
    public required int ClientId { get; init; }

    /// <summary>The stats server scope (server endpoint), or null for the aggregate/all-servers view.</summary>
    public string? ServerId { get; init; }
}
