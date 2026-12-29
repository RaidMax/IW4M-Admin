namespace WebCommon.Services;

/// <summary>Parameter contract for the <see cref="RenderSlots.ScoreboardDetails"/> slot.</summary>
public sealed record ScoreboardParams
{
    /// <summary>The server the scoreboard is of.</summary>
    public required string ServerId { get; init; }

    /// <summary>Chooses who the scoreboard shows.</summary>
    public required PlayerFilter Players { get; init; }
}
