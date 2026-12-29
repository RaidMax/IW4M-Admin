#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.1.6.1

using System.IO;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Data.Abstractions;
using Microsoft.EntityFrameworkCore;
using SharedLibraryCore.Database.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;

/// <summary>
/// VPN Detection Plugin - checks connecting clients against one or more VPN/proxy lookup providers and
/// kicks anyone using a VPN unless they have been whitelisted.
/// <para>
/// Lookups are delegated to <see cref="IVpnLookupProvider" /> components, which are discovered from their
/// own plugin files (e.g. VpnProviderXdefcon.cs) and can be hot reloaded independently of this plugin.
/// The configuration selects which providers are used, in what order, and how their verdicts combine.
/// </para>
/// </summary>
public class VpnDetectionPlugin : IPluginV2
{
    private const string ConfigurationName = "VPNDetectionSettings";
    private const string LegacyScriptPluginKey = "VPN Detection Plugin";

    public static void RegisterDependencies(IServiceCollection serviceCollection)
    {
        // Same contract as AddConfiguration, except that the very first load (no settings file yet)
        // seeds from the legacy VPNDetection.js state instead of the defaults, so upgrading installs
        // keep their whitelist and their enabled/disabled choice.
        serviceCollection.AddSingleton(serviceProvider =>
        {
            var handler = serviceProvider.GetRequiredService<IConfigurationHandlerV2<VpnDetectionConfiguration>>();
            var configuration = Task.Run(() => handler.Get(ConfigurationName)).GetAwaiter().GetResult();

            if (configuration is not null)
            {
                return configuration;
            }

            // A file that exists but can't be read (a typo) must stay as the operator left it.
            var path = PluginDirectoryResolver.CombineWithinRoot(
                PluginDirectoryResolver.ResolveDirectory(typeof(VpnDetectionConfiguration).Assembly), ConfigurationName, ".json");
            if (File.Exists(path))
            {
                return new VpnDetectionConfiguration();
            }

            var logger = serviceProvider.GetRequiredService<ILogger<VpnDetectionPlugin>>();
            configuration = TryImportLegacyScriptConfiguration(logger) ?? new VpnDetectionConfiguration();
            Task.Run(() => handler.Set(configuration)).GetAwaiter().GetResult();
            return configuration;
        });
    }

    /// <summary>
    /// Reads the settings the legacy VPNDetection.js stored in Configuration/ScriptPluginSettings.json under
    /// "VPN Detection Plugin" (<c>vpnExceptionIds</c>, <c>enabled</c>). The legacy entry is left in place.
    /// </summary>
    private static VpnDetectionConfiguration TryImportLegacyScriptConfiguration(ILogger<VpnDetectionPlugin> logger)
    {
        var legacyPath = System.IO.Path.Join(Utilities.OperatingDirectory, "Configuration", "ScriptPluginSettings.json");

        if (!System.IO.File.Exists(legacyPath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(System.IO.File.ReadAllText(legacyPath));

            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(LegacyScriptPluginKey, out var legacy) ||
                legacy.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var imported = new VpnDetectionConfiguration();

            if (legacy.TryGetProperty("enabled", out var enabled) &&
                enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                imported.Enabled = enabled.GetBoolean();
            }

            if (legacy.TryGetProperty("vpnExceptionIds", out var ids) && ids.ValueKind == JsonValueKind.Array)
            {
                foreach (var id in ids.EnumerateArray())
                {
                    // JS stored ids as numbers, but older builds also persisted them as strings (parseInt on load).
                    int? clientId = id.ValueKind switch
                    {
                        JsonValueKind.Number when id.TryGetInt32(out var number) => number,
                        JsonValueKind.String when int.TryParse(id.GetString(), out var parsed) => parsed,
                        _ => null
                    };

                    if (clientId is { } value && !imported.VpnExceptionIds.Contains(value))
                    {
                        imported.VpnExceptionIds.Add(value);
                    }
                }
            }

            logger.LogInformation(
                "Imported legacy VPN Detection settings from {LegacyPath}: Enabled={Enabled}, Whitelisted={Count}",
                legacyPath, imported.Enabled, imported.VpnExceptionIds.Count);

            return imported;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not import legacy VPN Detection settings from {LegacyPath}; using defaults",
                legacyPath);
            return null;
        }
    }

    public string Name => "VPN Detection Plugin";
    public string Author => "RaidMax";
    public string Version => "3.1";

    private const string VpnWhitelistKey = "Webfront::Profile::VPNWhitelist";
    private const string VpnAllowListKey = "Webfront::Nav::Admin::VPNAllowList";

    private readonly ILogger<VpnDetectionPlugin> _logger;
    private readonly VpnDetectionConfiguration _config;
    private readonly IInteractionRegistration _interactionRegistration;
    private readonly IDatabaseContextFactory _contextFactory;
    private readonly ApplicationConfiguration _appConfig;
    private readonly INamedComponentRegistry<IVpnLookupProvider> _providers;
    private readonly ConcurrentDictionary<string, byte> _missingProviderWarnings = new(StringComparer.OrdinalIgnoreCase);

    public VpnDetectionPlugin(
        ILogger<VpnDetectionPlugin> logger,
        VpnDetectionConfiguration config,
        IInteractionRegistration interactionRegistration,
        IDatabaseContextFactory contextFactory,
        IManager manager,
        INamedComponentRegistry<IVpnLookupProvider> providers)
    {
        _logger = logger;
        _config = config;
        _interactionRegistration = interactionRegistration;
        _contextFactory = contextFactory;
        _appConfig = manager.GetApplicationSettings().Configuration();
        _providers = providers;

        IManagementEventSubscriptions.ClientStateAuthorized += OnClientAuthorized;
        IManagementEventSubscriptions.ClientMoved += OnClientMoved;

        RegisterInteractions();

        _logger.LogInformation(
            "{Name} {Version} by {Author} loaded. Enabled={Enabled}, Mode={Mode}, Providers=[{Providers}], Whitelisted={Count}",
            Name, Version, Author, _config.Enabled, _config.Mode,
            string.Join(", ", _config.Providers.Where(provider => provider.Enabled).Select(provider => provider.Name)),
            _config.VpnExceptionIds.Count);
    }

    private void RegisterInteractions()
    {
        _interactionRegistration.UnregisterInteraction(VpnWhitelistKey);
        _interactionRegistration.UnregisterInteraction(VpnAllowListKey);

        // Per-profile toggle button: whitelist a client, or disallow an already-whitelisted one.
        _interactionRegistration.RegisterInteraction(VpnWhitelistKey, (clientId, game, token) =>
        {
            var loc = Utilities.CurrentLocalization.LocalizationIndex;
            var interaction = new InteractionData
            {
                InteractionId = VpnWhitelistKey,
                ActionPath = "DynamicAction",
                EntityId = clientId,
                MinimumPermission = EFClient.Permission.Moderator,
                Source = Name,
                ActionMeta =
                {
                    ["InteractionId"] = "command",
                    ["ShouldRefresh"] = "true"
                }
            };

            if (clientId.HasValue && _config.VpnExceptionIds.Contains(clientId.Value))
            {
                interaction.Name = loc["WEBFRONT_VPN_BUTTON_DISALLOW"];
                interaction.DisplayMeta = "ph-x-circle";
                interaction.ActionMeta["Data"] = "disallowvpn";
                interaction.ActionMeta["ActionButtonLabel"] = loc["WEBFRONT_VPN_ACTION_DISALLOW_CONFIRM"];
                interaction.ActionMeta["Name"] = loc["WEBFRONT_VPN_ACTION_DISALLOW_TITLE"];
            }
            else
            {
                interaction.Name = loc["WEBFRONT_VPN_ACTION_ALLOW"];
                interaction.DisplayMeta = "ph-check-circle";
                interaction.ActionMeta["Data"] = "whitelistvpn";
                interaction.ActionMeta["ActionButtonLabel"] = loc["WEBFRONT_VPN_ACTION_ALLOW_CONFIRM"];
                interaction.ActionMeta["Name"] = loc["WEBFRONT_VPN_ACTION_ALLOW_TITLE"];
            }

            return Task.FromResult<IInteractionData>(interaction);
        });

        // Admin nav page listing whitelisted clients, each with a disallow button.
        _interactionRegistration.RegisterInteraction(VpnAllowListKey, (clientId, game, token) =>
        {
            var loc = Utilities.CurrentLocalization.LocalizationIndex;
            var interaction = new InteractionData
            {
                Name = loc["WEBFRONT_NAV_VPN_TITLE"],
                Description = loc["WEBFRONT_NAV_VPN_DESC"],
                DisplayMeta = "ph-check-circle",
                InteractionId = VpnAllowListKey,
                MinimumPermission = EFClient.Permission.Moderator,
                InteractionType = InteractionType.TemplateContent,
                Source = Name,
                Action = async (sourceId, targetId, g, meta, ct) =>
                {
                    var clients = await GetClientsDataAsync(_config.VpnExceptionIds, ct);

                    var disallowInteraction = new Dictionary<string, string>
                    {
                        ["InteractionId"] = "command",
                        ["Data"] = "disallowvpn",
                        ["ActionButtonLabel"] = loc["WEBFRONT_VPN_ACTION_DISALLOW_CONFIRM"],
                        ["Name"] = loc["WEBFRONT_VPN_ACTION_DISALLOW_TITLE"]
                    };
                    var encodedMeta = Uri.EscapeDataString(JsonSerializer.Serialize(disallowInteraction));

                    var table = "<table class=\"w-full text-left border-collapse\">";

                    if (clients.Count == 0)
                    {
                        table +=
                            "<tr><td colspan=\"2\" class=\"px-6 py-8 text-center text-muted\">No players are whitelisted.</td></tr>";
                    }
                    else
                    {
                        foreach (var client in clients)
                        {
                            table += $@"<tr class=""border-t border-line hover:bg-surface-hover/30 transition-colors"">
                                    <td class=""px-6 py-4 whitespace-nowrap"">
                                        <a href=""/Client/Profile/{client.ClientId}"" class=""text-sm font-medium hover:text-primary transition-colors"">{System.Net.WebUtility.HtmlEncode(client.Name.StripColors())}</a>
                                    </td>
                                    <td class=""px-6 py-4 text-right"">
                                        <button type=""button"" class=""profile-action cursor-pointer"" data-action=""DynamicAction"" data-action-id=""{client.ClientId}""
                                           data-action-meta=""{encodedMeta}"">
                                            <div class=""inline-flex items-center px-3 py-1.5 rounded-lg bg-red-600/20 text-red-400 border border-red-500/30 hover:bg-red-600/30 transition-colors text-sm font-medium"">
                                                <i class=""ph ph-x-circle mr-2 text-sm""></i>
                                                <span class=""truncate"">{loc["WEBFRONT_VPN_BUTTON_DISALLOW"]}</span>
                                            </div>
                                        </button>
                                    </td>
                                </tr>";
                        }
                    }

                    table += "</table>";
                    return table;
                }
            };

            return Task.FromResult<IInteractionData>(interaction);
        });
    }

    private Task OnClientAuthorized(ClientStateAuthorizeEvent clientEvent, CancellationToken token)
    {
        if (clientEvent.Client.IsBot || !_config.Enabled)
        {
            return Task.CompletedTask;
        }

        return CheckForVpnAsync(clientEvent.Client, token);
    }

    /// <summary>
    /// They were checked where they came from, unless they were moved on before the answer was there
    /// </summary>
    private Task OnClientMoved(ClientMoveEvent moveEvent, CancellationToken token)
    {
        var isPending = moveEvent.Move.PreviousClient is { IsAuthorized: true } previous &&
                        TimeProvider.System.GetUtcNow().UtcDateTime - previous.ConnectionTime < TimeSpan.FromMinutes(1);

        return isPending && _config.Enabled ? CheckForVpnAsync(moveEvent.Client, token) : Task.CompletedTask;
    }

    private async Task CheckForVpnAsync(EFClient origin, CancellationToken token)
    {
        if (_config.VpnExceptionIds.Contains(origin.ClientId))
        {
            _logger.LogInformation("{Origin} is whitelisted, so we are not checking VPN status", origin.ToString());
            return;
        }

        if (string.IsNullOrEmpty(origin.IPAddressString))
        {
            _logger.LogDebug("{Client} does not have an IP address yet, so we are not checking their VPN status",
                origin.ToString());
            return;
        }

        try
        {
            var verdict = await EvaluateAsync(origin.IPAddressString, token);

            if (verdict != VpnVerdict.Vpn)
            {
                _logger.LogDebug("{Client} is not using a VPN (verdict {Verdict})", origin.ToString(), verdict);
                return;
            }

            _logger.LogInformation("{Origin} is using a VPN ({IP})", origin.ToString(), origin.IPAddressString);

            var loc = Utilities.CurrentLocalization.LocalizationIndex;
            var additionalInfo = string.IsNullOrEmpty(_appConfig.ContactUri)
                ? string.Empty
                : loc["SERVER_KICK_VPNS_NOTALLOWED_INFO"] + " " + _appConfig.ContactUri;
            var message = (loc["SERVER_KICK_VPNS_NOTALLOWED"] + " " + additionalInfo).TrimEnd();

            origin.Kick(message, origin.CurrentServer.AsConsoleClient());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // shutting down or the client event was cancelled
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "There was a problem checking client IP ({IP}) for VPN", origin.IPAddressString);
        }
    }

    /// <summary>
    /// Consults the enabled providers in configured order and combines their verdicts according to
    /// <see cref="VpnDetectionConfiguration.Mode" />. Only <see cref="VpnVerdict.Vpn" /> results in a kick.
    /// </summary>
    private async Task<VpnVerdict> EvaluateAsync(string ipAddress, CancellationToken token)
    {
        var vpnVotes = 0;
        var cleanVotes = 0;

        foreach (var providerSettings in _config.Providers.Where(provider => provider.Enabled))
        {
            var verdict = await LookupAsync(providerSettings, ipAddress, token);

            switch (verdict)
            {
                case VpnVerdict.Vpn:
                    vpnVotes++;
                    break;
                case VpnVerdict.Clean:
                    cleanVotes++;
                    break;
                default:
                    continue;
            }

            if (_config.Mode == VpnEvaluationMode.FirstConclusive ||
                (_config.Mode == VpnEvaluationMode.AnyPositive && verdict == VpnVerdict.Vpn))
            {
                return verdict;
            }
        }

        if (vpnVotes > 0 && (_config.Mode != VpnEvaluationMode.Majority || vpnVotes > cleanVotes))
        {
            return VpnVerdict.Vpn;
        }

        return cleanVotes > 0 || vpnVotes > 0 ? VpnVerdict.Clean : VpnVerdict.Unknown;
    }

    /// <summary>
    /// Runs a single provider lookup, isolating the caller from its failures and timeouts. The provider is
    /// looked up on every call and never stored, so a reloaded provider file can unload cleanly.
    /// </summary>
    private async Task<VpnVerdict> LookupAsync(VpnProviderSettings providerSettings, string ipAddress,
        CancellationToken token)
    {
        if (!_providers.TryGet(providerSettings.Name, out var provider))
        {
            if (_missingProviderWarnings.TryAdd(providerSettings.Name, 0))
            {
                _logger.LogWarning("VPN lookup provider {Provider} is configured but not loaded; skipping it",
                    providerSettings.Name);
            }

            return VpnVerdict.Unknown;
        }

        _missingProviderWarnings.TryRemove(providerSettings.Name, out _);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _config.ProviderTimeoutSeconds)));

        try
        {
            var request = new VpnLookupRequest(ipAddress, providerSettings.Settings);
            var result = await provider.LookupAsync(request, timeout.Token);

            _logger.LogDebug("VPN lookup provider {Provider} returned {Verdict} for {IP} {Detail}",
                providerSettings.Name, result.Verdict, ipAddress, result.Detail);

            if (result.Verdict == VpnVerdict.Unknown)
            {
                _logger.LogWarning("VPN lookup provider {Provider} could not check {IP} - {Detail}",
                    providerSettings.Name, ipAddress, result.Detail);
            }

            return result.Verdict;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning("VPN lookup provider {Provider} timed out checking {IP}", providerSettings.Name,
                ipAddress);
            return VpnVerdict.Unknown;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "VPN lookup provider {Provider} failed checking {IP}", providerSettings.Name,
                ipAddress);
            return VpnVerdict.Unknown;
        }
    }

    private async Task<List<ClientWhitelistEntry>> GetClientsDataAsync(IReadOnlyCollection<int> clientIds,
        CancellationToken token)
    {
        if (clientIds.Count == 0)
        {
            return [];
        }

        var ids = clientIds.ToList();
        await using var context = _contextFactory.CreateContext(false);
        return await context.Clients
            .Where(client => ids.Contains(client.ClientId))
            .Select(client => new ClientWhitelistEntry(client.ClientId, client.CurrentAlias.Name))
            .ToListAsync(token);
    }

    public void Dispose()
    {
        IManagementEventSubscriptions.ClientStateAuthorized -= OnClientAuthorized;
        IManagementEventSubscriptions.ClientMoved -= OnClientMoved;
        _interactionRegistration.UnregisterInteraction(VpnWhitelistKey);
        _interactionRegistration.UnregisterInteraction(VpnAllowListKey);
        _logger.LogInformation("{Name} unloaded", Name);
    }

    private sealed record ClientWhitelistEntry(int ClientId, string Name);
}

/// <summary>
/// Whitelists a player's client id from VPN detection.
/// Usage: !whitelistvpn &lt;player&gt;
/// </summary>
public class WhitelistVpnCommand : Command
{
    private readonly VpnDetectionConfiguration _config;
    private readonly IConfigurationHandlerV2<VpnDetectionConfiguration> _configHandler;

    public WhitelistVpnCommand(CommandConfiguration config, ITranslationLookup translationLookup,
        VpnDetectionConfiguration scriptConfig, IConfigurationHandlerV2<VpnDetectionConfiguration> configHandler)
        : base(config, translationLookup)
    {
        Name = "whitelistvpn";
        Description = "whitelists a player's client id from VPN detection";
        Alias = "wv";
        Category = CommandCategories.Players;
        Permission = EFClient.Permission.SeniorAdmin;
        RequiresTarget = true;
        Arguments =
        [
            new CommandArgument { Name = "player", Required = true }
        ];
        _config = scriptConfig;
        _configHandler = configHandler;
    }

    public override async Task ExecuteAsync(GameEvent gameEvent)
    {
        var targetId = gameEvent.Target.ClientId;
        if (!_config.VpnExceptionIds.Contains(targetId))
        {
            _config.VpnExceptionIds.Add(targetId);
            await _configHandler.Set(_config);
        }

        gameEvent.Origin.Tell($"Successfully whitelisted {gameEvent.Target.Name}");
    }
}

/// <summary>
/// Disallows a player from connecting with a VPN (removes them from the whitelist).
/// Usage: !disallowvpn &lt;player&gt;
/// </summary>
public class DisallowVpnCommand : Command
{
    private readonly VpnDetectionConfiguration _config;
    private readonly IConfigurationHandlerV2<VpnDetectionConfiguration> _configHandler;

    public DisallowVpnCommand(CommandConfiguration config, ITranslationLookup translationLookup,
        VpnDetectionConfiguration scriptConfig, IConfigurationHandlerV2<VpnDetectionConfiguration> configHandler)
        : base(config, translationLookup)
    {
        Name = "disallowvpn";
        Description = "disallows a player from connecting with a VPN";
        Alias = "dv";
        Category = CommandCategories.Players;
        Permission = EFClient.Permission.SeniorAdmin;
        RequiresTarget = true;
        Arguments =
        [
            new CommandArgument { Name = "player", Required = true }
        ];
        _config = scriptConfig;
        _configHandler = configHandler;
    }

    public override async Task ExecuteAsync(GameEvent gameEvent)
    {
        var targetId = gameEvent.Target.ClientId;
        if (_config.VpnExceptionIds.RemoveAll(id => id == targetId) > 0)
        {
            await _configHandler.Set(_config);
        }

        gameEvent.Origin.Tell($"Successfully disallowed {gameEvent.Target.Name} from connecting with VPN");
    }
}

/// <summary>
/// Configuration for the VPN Detection plugin.
/// </summary>
public class VpnDetectionConfiguration
{
    /// <summary>
    /// Indicates whether VPN checking is enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Client ids that are exempt from VPN detection.
    /// </summary>
    public List<int> VpnExceptionIds { get; set; } = new();

    /// <summary>
    /// How the verdicts of multiple providers are combined.
    /// </summary>
    public VpnEvaluationMode Mode { get; set; } = VpnEvaluationMode.FirstConclusive;

    /// <summary>
    /// Maximum time a single provider lookup may take before it is treated as inconclusive.
    /// </summary>
    public int ProviderTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Providers to consult, in priority order. Names match each provider's <see cref="INamedComponent.Name" />.
    /// </summary>
    public List<VpnProviderSettings> Providers { get; set; } = [new() { Name = "xdefcon" }];
}

/// <summary>
/// Configuration for one VPN lookup provider.
/// </summary>
public class VpnProviderSettings
{
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Provider-specific settings, such as an API key, passed through to the provider on every lookup. Any JSON
    /// object; each provider binds it to its own settings type.
    /// </summary>
    public JsonElement Settings { get; set; } = EmptyObject();

    // an unset JsonElement cannot be serialized, so default to {} rather than leaving it undefined
    private static JsonElement EmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}

public enum VpnEvaluationMode
{
    /// <summary>
    /// Use the first provider that gives a definite answer; inconclusive providers fall through to the
    /// next one. Cheapest, and gives failover when a provider is down or out of quota.
    /// </summary>
    FirstConclusive,

    /// <summary>
    /// Kick if any provider reports a VPN. Consults providers until one does.
    /// </summary>
    AnyPositive,

    /// <summary>
    /// Consult every provider and kick only if more report a VPN than report clean (a tie is not a kick).
    /// </summary>
    Majority
}
