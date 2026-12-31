using Humanizer;
using Microsoft.AspNetCore.Components;
using SharedLibraryCore;
using WebfrontCore.Core.Services;

namespace WebfrontCore.Components.UI.Display;

public partial class ActivitySparklineGraph
{
    private const int MaxHeight = 32;
    private const int MinHeight = 4;
    private const int EmptyHeight = 2;

    [Inject] public required AppState AppState { get; set; }
    [Inject] public required TimeProvider TimeProvider { get; set; }

    /// <summary>
    /// The playtime of each day, the oldest first and today (UTC) last
    /// </summary>
    [Parameter] public required IReadOnlyList<TimeSpan> DailyPlaytime { get; set; }

    private IEnumerable<(DateTime Date, TimeSpan Playtime, int Height)> GetBars()
    {
        var oldestDay = TimeProvider.GetUtcNow().UtcDateTime.Date.AddDays(1 - DailyPlaytime.Count);
        var longest = DailyPlaytime.DefaultIfEmpty().Max();

        return DailyPlaytime.Select((playtime, day) => (oldestDay.AddDays(day), playtime, playtime > TimeSpan.Zero
            ? Math.Max(MinHeight, (int)(playtime / longest * MaxHeight))
            : EmptyHeight));
    }

    private string FormatPlaytime(TimeSpan playtime) => playtime > TimeSpan.Zero
        ? playtime.HumanizeForCurrentCulture(maxUnit: TimeUnit.Hour)
        : AppState.Loc("WEBFRONT_PROFILE_NO_PLAYTIME");
}
