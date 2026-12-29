using SharedLibraryCore.Dtos;

namespace WebCommon.Services;

/// <summary>Parameter contract for the <see cref="RenderSlots.ServerCardZombie"/> slot.</summary>
public sealed record ServerCardParams
{
    /// <summary>The server the card represents.</summary>
    public required ServerInfo Server { get; init; }

    /// <summary>Where in the card this instance renders.</summary>
    public ServerCardVariant Variant { get; init; } = ServerCardVariant.Desktop;

    /// <summary>Chooses who the card's player list shows. Only given to <see cref="RenderSlots.ServerCardDetails"/>.</summary>
    public PlayerFilter? Players { get; init; }
}
