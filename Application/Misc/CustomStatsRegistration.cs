using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Data.Models;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Application.Misc;

/// <inheritdoc/>
public class CustomStatsRegistration : ICustomStatsRegistration
{
    public IList<Func<Dictionary<int, List<EFMeta>>, long?, string, bool, Task>> Metrics { get; } =
        new List<Func<Dictionary<int, List<EFMeta>>, long?, string, bool, Task>>();

    public IList<Func<IList<ITopStatsMutable>, long?, string, Task>> TopStatsTransformers { get; } =
        new List<Func<IList<ITopStatsMutable>, long?, string, Task>>();
}
