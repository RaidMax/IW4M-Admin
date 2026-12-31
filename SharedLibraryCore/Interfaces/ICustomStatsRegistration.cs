using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Data.Models;

namespace SharedLibraryCore.Interfaces;

/// <summary>
/// Where plugins add to the statistics that are shown for players
/// </summary>
public interface ICustomStatsRegistration
{
    /// <summary>
    /// Add to the metrics of each client id. They get the server, the performance bucket and whether it is for the top players
    /// </summary>
    IList<Func<Dictionary<int, List<EFMeta>>, long?, string, bool, Task>> Metrics { get; }

    /// <summary>
    /// Replace the kills, deaths and KDR of top players, before anything is shown or returned
    /// </summary>
    IList<Func<IList<ITopStatsMutable>, long?, string, Task>> TopStatsTransformers { get; }
}
