using Data.Models;
using Microsoft.AspNetCore.Components;
using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Dtos;
using WebfrontCore.Components.Features.Servers.Components;
using WebfrontCore.Core.Services;

namespace WebfrontCore.Components.Features.Home.Pages;

public partial class Home
{
    [Inject] public required IWebfrontDataService DataService { get; set; }
    [Inject] public required AppState AppState { get; set; }
    [Inject] public required NavigationManager NavManager { get; set; }
    [SupplyParameterFromQuery] public string? Game { get; set; }

    private IW4MAdminInfo? Model;
    private ServerList? _serverList;

    private Reference.Game? SelectedGame =>
        !string.IsNullOrEmpty(Game) && Enum.TryParse<Reference.Game>(Game, out var game) ? game : null;

    protected override async Task OnParametersSetAsync()
    {
        Model = await DataService.GetStatusAsync(SelectedGame);
    }

    private async Task RefreshAsync()
    {
        var game = SelectedGame;
        var status = await DataService.GetStatusAsync(game);

        // another game was picked in the meantime
        if (game != SelectedGame)
        {
            return;
        }

        status.ActiveServerGames = status.ActiveServerGames
            .InOrderOf(Model?.ActiveServerGames ?? [], activeGame => activeGame).ToArray();
        Model = status;
        StateHasChanged();

        if (_serverList is not null)
        {
            await _serverList.RefreshAsync();
        }
    }

    private string FormatTranslation(string translationKey, params object[] values)
    {
        var translation = AppState.Loc(translationKey);
        if (translation == translationKey) return translationKey;

        var split = translation.Split("::");
        return split.Length == 2
            ? $"<span class='font-weight-bold text-primary'>{split[0].FormatExt(values)}</span><span>{split[1]}</span>"
            : translation;
    }

    /// <summary>
    /// Safe localization that returns a fallback if AppState isn't ready.
    /// </summary>
    private string GetLocalizedString(string key)
    {
        try
        {
            var result = AppState?.Loc(key);
            return string.IsNullOrEmpty(result) || result == key ? "Server Overview" : result;
        }
        catch
        {
            return "Server Overview";
        }
    }

    /// <summary>
    /// Gets OpenGraph description with real data when available.
    /// </summary>
    private string GetOpenGraphDescription()
    {
        if (Model == null)
            return "View server status and player information";

        var total = Model.TotalClientCount.ToString("#,##0");
        var recent = Model.RecentClientCount.ToString("#,##0");
        return $"{total} total players • {recent} recently active";
    }
}
