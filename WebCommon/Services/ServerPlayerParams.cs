namespace WebCommon.Services;

/// <summary>Parameter contract for the <see cref="RenderSlots.ServerPlayer"/> slot.</summary>
public sealed record ServerPlayerParams
{
    /// <summary>The server the player is on.</summary>
    public required string ServerId { get; init; }

    /// <summary>The player's client id.</summary>
    public required int ClientId { get; init; }
}
