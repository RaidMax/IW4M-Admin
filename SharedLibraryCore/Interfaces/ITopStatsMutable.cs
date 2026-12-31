namespace SharedLibraryCore.Interfaces;

/// <summary>
/// The figures of a top player that <see cref="ICustomStatsRegistration.TopStatsTransformers"/> can replace
/// </summary>
public interface ITopStatsMutable
{
    int ClientId { get; }
    int Kills { get; set; }
    int Deaths { get; set; }
    double KDR { get; set; }
}
