#:package RaidMax.IW4MAdmin.SharedLibraryCore@2026.12.31.1-preview

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Data.Models;
using Data.Models.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Events.Management;
using SharedLibraryCore.Helpers;
using SharedLibraryCore.Interfaces;
using SharedLibraryCore.Interfaces.Events;

/// <summary>
/// Subnet Banlist Plugin - Bans clients based on IP subnet ranges (CIDR notation).
/// Allows banning entire subnets and checks clients on authorization.
/// </summary>
public class SubnetBanPlugin : IPluginV2
{
    public static void RegisterDependencies(IServiceCollection serviceCollection)
    {
        serviceCollection.AddConfiguration<SubnetBanConfiguration>(
            "SubnetBanSettings",
            new SubnetBanConfiguration());
    }

    public string Name => "Subnet Banlist Plugin";
    public string Author => "RaidMax";
    public string Version => "2.0";

    private const string SubnetBanlistKey = "Webfront::Nav::Admin::SubnetBanlist";
    private static readonly Regex CidrRegex = new(@"^([0-9]{1,3}\.){3}[0-9]{1,3}(\/([0-9]|[1-2][0-9]|3[0-2]))?$", RegexOptions.Compiled);

    private readonly ILogger<SubnetBanPlugin> _logger;
    private readonly SubnetBanConfiguration _config;
    private readonly IInteractionRegistration _interactionRegistration;

    public SubnetBanPlugin(
        ILogger<SubnetBanPlugin> logger,
        SubnetBanConfiguration config,
        IInteractionRegistration interactionRegistration)
    {
        _logger = logger;
        _config = config;
        _interactionRegistration = interactionRegistration;

        // Subscribe to client authorization events
        IManagementEventSubscriptions.ClientStateAuthorized += OnClientAuthorized;
        IManagementEventSubscriptions.ClientMoved += OnClientAuthorized; // it can be banned since

        // Register webfront interaction
        RegisterInteraction();

        _logger.LogInformation("Subnet Ban loaded");
    }


    private void RegisterInteraction()
    {
        // Unregister existing interaction first
        _interactionRegistration.UnregisterInteraction(SubnetBanlistKey);

        // Register new interaction
        _interactionRegistration.RegisterInteraction(SubnetBanlistKey, async (clientId, game, token) =>
        {
            var interaction = new InteractionData
            {
                Name = Utilities.CurrentLocalization.LocalizationIndex["PLUGINS_SUBNETBAN_INTERACTION_TITLE"],
                Description = Utilities.CurrentLocalization.LocalizationIndex["PLUGINS_SUBNETBAN_INTERACTION_DESC"]
                    .FormatExt(_config.SubnetBanList.Count),
                DisplayMeta = "ph-x-circle",
                InteractionId = SubnetBanlistKey,
                MinimumPermission = EFClient.Permission.Moderator,
                InteractionType = InteractionType.TemplateContent,
                Source = Name
            };

            interaction.Action = async (sourceId, targetId, g, meta, ct) =>
            {
                var table = "<table class=\"w-full text-left border-collapse\">";

                var unbanSubnetInteraction = new Dictionary<string, string>
                {
                    { "InteractionId", "command" },
                    { "Data", "unbansubnet" },
                    { "ActionButtonLabel", Utilities.CurrentLocalization.LocalizationIndex["PLUGINS_SUBNETBAN_UNBAN_BUTTON"] },
                    { "Name", Utilities.CurrentLocalization.LocalizationIndex["PLUGINS_SUBNETBAN_UNBAN_LABEL"] }
                };

                if (_config.SubnetBanList.Count == 0)
                {
                    table += $"<tr><td colspan=\"2\" class=\"px-6 py-8 text-center text-muted\">{Utilities.CurrentLocalization.LocalizationIndex["PLUGINS_SUBNETBAN_EMPTY_TABLE"]}</td></tr>";
                }
                else
                {
                    foreach (var subnet in _config.SubnetBanList)
                    {
                        unbanSubnetInteraction["Data"] = "unbansubnet " + subnet;
                        var encodedMeta = Uri.EscapeDataString(System.Text.Json.JsonSerializer.Serialize(unbanSubnetInteraction));
                        
                        var unbanSubnetLabel = Utilities.CurrentLocalization.LocalizationIndex["PLUGINS_SUBNETBAN_UNBAN_LABEL"];
                        table += $@"<tr class=""border-t border-line hover:bg-surface-hover/30 transition-colors"">
                                    <td class=""px-6 py-4 whitespace-nowrap"">
                                        <span class=""font-mono text-sm text-foreground"">{subnet}</span>
                                    </td>
                                    <td class=""px-6 py-4 text-right"">
                                        <button type=""button"" class=""profile-action cursor-pointer"" data-action=""DynamicAction""
                                           data-action-meta=""{encodedMeta}"">
                                            <div class=""inline-flex items-center px-3 py-1.5 rounded-lg bg-red-600/20 text-red-400 border border-red-500/30 hover:bg-red-600/30 transition-colors text-sm font-medium"">
                                                <i class=""ph ph-x-circle mr-2 text-sm""></i>
                                                <span class=""truncate"">{unbanSubnetLabel}</span>
                                            </div>
                                        </button>
                                    </td>
                                </tr>";
                    }
                }

                table += "</table>";
                return table;
            };

            return interaction;
        });
    }

    private Task OnClientAuthorized(ClientStateEvent clientEvent, CancellationToken token)
    {
        if (!IsSubnetBanned(clientEvent.Client.IPAddressString, _config.SubnetBanList))
        {
            return Task.CompletedTask;
        }

        _logger.LogInformation("Kicking {Client} because they are subnet banned.", clientEvent.Client);
        clientEvent.Client.Kick(_config.BanMessage, clientEvent.Client.CurrentServer.AsConsoleClient());
        
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        IManagementEventSubscriptions.ClientStateAuthorized -= OnClientAuthorized;
        IManagementEventSubscriptions.ClientMoved -= OnClientAuthorized;
        _interactionRegistration.UnregisterInteraction(SubnetBanlistKey);
        _logger.LogInformation("Subnet Ban unloaded");
    }

    private static bool ValidCidr(string input)
    {
        return !string.IsNullOrWhiteSpace(input) && CidrRegex.IsMatch(input);
    }

    private static long ConvertIpToLong(string ip)
    {
        if (IPAddress.TryParse(ip, out var ipAddress))
        {
            var bytes = ipAddress.GetAddressBytes();
            return ((long)bytes[0] << 24) + (bytes[1] << 16) + (bytes[2] << 8) + bytes[3];
        }
        return -1;
    }

    private static bool IsInSubnet(string ip, string subnet)
    {
        var parts = subnet.Split('/');
        if (parts.Length != 2)
        {
            return false;
        }

        var baseIp = ConvertIpToLong(parts[0]);
        var longIp = ConvertIpToLong(ip);

        if (baseIp < 0 || longIp < 0)
        {
            return false;
        }

        if (!int.TryParse(parts[1], out var prefixLength) || prefixLength < 0 || prefixLength > 32)
        {
            return false;
        }

        var freedom = (long)Math.Pow(2, 32 - prefixLength);
        return longIp >= baseIp && longIp < baseIp + freedom;
    }

    private static bool IsSubnetBanned(string ip, IReadOnlyList<string> list)
    {
        return list.Any(subnet => IsInSubnet(ip, subnet));
    }
}

/// <summary>
/// Command to ban an IPv4 subnet in CIDR notation.
/// Usage: !bansubnet 192.168.1.0/24
/// </summary>
public class BanSubnetCommand : Command
{
    private readonly SubnetBanConfiguration _config;
    private readonly IConfigurationHandlerV2<SubnetBanConfiguration> _configHandler;

    public BanSubnetCommand(CommandConfiguration config, ITranslationLookup translationLookup, SubnetBanConfiguration scriptConfig, IConfigurationHandlerV2<SubnetBanConfiguration> configHandler)
        : base(config, translationLookup)
    {
        Name = "bansubnet";
        Description = translationLookup["PLUGINS_SUBNETBAN_COMMANDS_BAN_DESC"];
        Alias = "bs";
        Category = CommandCategories.Punish;
        Permission = EFClient.Permission.SeniorAdmin;
        RequiresTarget = false;
        _config = scriptConfig;
        _configHandler = configHandler;
    }

    public override async Task ExecuteAsync(GameEvent gameEvent)
    {
        var input = gameEvent.Data?.Trim() ?? string.Empty;

        if (!IsValidCidr(input))
        {
            gameEvent.Origin.Tell(_translationLookup["PLUGINS_SUBNETBAN_COMMANDS_INVALID_CIDR"]);
            return;
        }

        // Check if already banned
        if (_config.SubnetBanList.Contains(input))
        {
            gameEvent.Origin.Tell(_translationLookup["PLUGINS_SUBNETBAN_COMMANDS_ALREADY_BANNED"].FormatExt(input));
            return;
        }

        // Add to list
        _config.SubnetBanList.Add(input);

        // Save configuration to disk
        await _configHandler.Set(_config);

        gameEvent.Origin.Tell(_translationLookup["PLUGINS_SUBNETBAN_COMMANDS_BAN_SUCCESS"].FormatExt(input));
    }

    private static bool IsValidCidr(string input)
    {
        return !string.IsNullOrWhiteSpace(input) && 
               System.Text.RegularExpressions.Regex.IsMatch(input, @"^([0-9]{1,3}\.){3}[0-9]{1,3}(\/([0-9]|[1-2][0-9]|3[0-2]))?$");
    }
}

/// <summary>
/// Command to unban an IPv4 subnet in CIDR notation.
/// Usage: !unbansubnet 192.168.1.0/24
/// </summary>
public class UnbanSubnetCommand : Command
{
    private readonly SubnetBanConfiguration _config;
    private readonly IConfigurationHandlerV2<SubnetBanConfiguration> _configHandler;

    public UnbanSubnetCommand(CommandConfiguration config, ITranslationLookup translationLookup, SubnetBanConfiguration scriptConfig, IConfigurationHandlerV2<SubnetBanConfiguration> configHandler)
        : base(config, translationLookup)
    {
        Name = "unbansubnet";
        Description = translationLookup["PLUGINS_SUBNETBAN_COMMANDS_UNBAN_DESC"];
        Alias = "ubs";
        Category = CommandCategories.Punish;
        Permission = EFClient.Permission.SeniorAdmin;
        RequiresTarget = false;
        _config = scriptConfig;
        _configHandler = configHandler;
    }

    public override async Task ExecuteAsync(GameEvent gameEvent)
    {
        var input = gameEvent.Data?.Trim() ?? string.Empty;

        if (!IsValidCidr(input))
        {
            gameEvent.Origin.Tell(_translationLookup["PLUGINS_SUBNETBAN_COMMANDS_INVALID_CIDR"]);
            return;
        }

        if (!_config.SubnetBanList.Contains(input))
        {
            gameEvent.Origin.Tell(_translationLookup["PLUGINS_SUBNETBAN_COMMANDS_NOT_BANNED"]);
            return;
        }

        // Remove from list
        _config.SubnetBanList.Remove(input);

        // Save configuration to disk
        await _configHandler.Set(_config);

        gameEvent.Origin.Tell(_translationLookup["PLUGINS_SUBNETBAN_COMMANDS_UNBAN_SUCCESS"].FormatExt(input));
    }

    private static bool IsValidCidr(string input)
    {
        return !string.IsNullOrWhiteSpace(input) && 
               Regex.IsMatch(input, @"^([0-9]{1,3}\.){3}[0-9]{1,3}(\/([0-9]|[1-2][0-9]|3[0-2]))?$");
    }
}

/// <summary>
/// Configuration class for SubnetBan plugin.
/// </summary>
public class SubnetBanConfiguration
{
    /// <summary>
    /// List of banned IPv4 subnets in CIDR notation.
    /// </summary>
    public List<string> SubnetBanList { get; set; } = new();

    /// <summary>
    /// Message to display to kicked clients.
    /// </summary>
    public string BanMessage { get; set; } = "You are not allowed to join this server.";
}
