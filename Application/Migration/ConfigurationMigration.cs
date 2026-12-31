using SharedLibraryCore;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Plugins;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using static SharedLibraryCore.Server;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace IW4MAdmin.Application.Migration
{
    /// <summary>
    /// helps facilitate the migration of configs from one version and or location
    /// to another
    /// </summary>
    class ConfigurationMigration
    {
        /// <summary>
        /// ensures required directories are created
        /// </summary>
        public static void CheckDirectories()
        {
            if (!Directory.Exists(Path.Join(Utilities.OperatingDirectory, "Plugins")))
            {
                Directory.CreateDirectory(Path.Join(Utilities.OperatingDirectory, "Plugins"));
            }

            if (!Directory.Exists(Path.Join(Utilities.OperatingDirectory, "Database")))
            {
                Directory.CreateDirectory(Path.Join(Utilities.OperatingDirectory, "Database"));
            }

            if (!Directory.Exists(Path.Join(Utilities.OperatingDirectory, "Log")))
            {
                Directory.CreateDirectory(Path.Join(Utilities.OperatingDirectory, "Log"));
            }

            if (!Directory.Exists(Path.Join(Utilities.OperatingDirectory, "Localization")))
            {
                Directory.CreateDirectory(Path.Join(Utilities.OperatingDirectory, "Localization"));
            }
        }

        public static void ModifyLogPath020919(SharedLibraryCore.Configuration.ServerConfiguration config)
        {
            if (config.ManualLogPath.IsRemoteLog())
            {
                config.GameLogServerUrl = new Uri(config.ManualLogPath);
                config.ManualLogPath = null;
            }
        }

        public static void UpdatePlutoniumT6Parser(SharedLibraryCore.Configuration.ServerConfiguration config)
        {
            if (config.RConParserVersion != "Plutonium T6 Parser")
            {
                return;
            }

            if (!"Plutonium T6 parser requires an update. Would you like to automatically update now".PromptBool())
            {
                return;
            }

            config.RConParserVersion = "Plutonium T6 Parser (2024)";
            config.EventParserVersion = "Plutonium T6 Parser (2024)";
        }

        /// <summary>
        /// The games of each game interface command were saved when it was first used, which would keep it from the games it
        /// has been added to since. Clears those lists once, when updating from a version that had only the commands below.
        /// A list that the owner has changed stays
        /// </summary>
        public static void ClearGameInterfaceGames20261229(CommandConfiguration config)
        {
            // came with the version that supports the other games
            if (config is null || config.Commands.ContainsKey("HealCommand"))
            {
                return;
            }

            string[] commands =
            [
                "GiveWeaponCommand", "TakeWeaponsCommand", "SwitchTeamCommand", "LockControlsCommand", "NoClipCommand",
                "HideCommand", "AlertCommand", "GotoPlayerCommand", "PlayerToMeCommand", "GotoCommand",
                "KillPlayerCommand", "SetSpectatorCommand"
            ];

            Game[][] formerGames =
            [
                [Game.IW4, Game.IW5, Game.T5, Game.T6], [Game.IW4, Game.IW5, Game.T4, Game.T5, Game.T6]
            ];

            Game[][] formerNoClipGames = [[Game.IW4, Game.IW5]];

            foreach (var name in commands)
            {
                if (config.Commands.TryGetValue(name, out var command) &&
                    (name == "NoClipCommand" ? formerNoClipGames : formerGames).Any(games => games.ToHashSet().SetEquals(command.SupportedGames ?? [])))
                {
                    command.SupportedGames = [];
                }
            }
        }

        /// <summary>
        /// disables .js script plugins that have been replaced by .cs versions
        /// </summary>
        public static void MigrateJsToCsPlugins()
        {
            var pluginsDir = Path.Join(Utilities.OperatingDirectory, "Plugins");

            if (!Directory.Exists(pluginsDir))
            {
                return;
            }

            var csFiles = Directory.GetFiles(pluginsDir, "*.cs");

            foreach (var csFile in csFiles)
            {
                var jsFile = Path.ChangeExtension(csFile, ".js");

                if (!File.Exists(jsFile))
                {
                    continue;
                }

                try
                {
                    File.Move(jsFile, jsFile + ".disabled", overwrite: true);
                    Console.WriteLine($"Migrated plugin: {Path.GetFileNameWithoutExtension(jsFile)}.js → .cs");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // best effort — file may be locked or owned by another user
                }
            }
        }

        /// <summary>
        /// disables loose plugin .dll files that a .zip bundle replaces, as both would be loaded otherwise.
        /// the manifest of the bundle says which .dll that is
        /// </summary>
        public static void MigrateDllToBundlePlugins()
        {
            var pluginsDir = Path.Join(Utilities.OperatingDirectory, "Plugins");

            if (!Directory.Exists(pluginsDir))
            {
                return;
            }

            foreach (var zipFile in Directory.GetFiles(pluginsDir, "*.zip"))
            {
                string? entryAssemblyFile;

                try
                {
                    using var archive = ZipFile.OpenRead(zipFile);
                    var manifestEntry = archive.GetEntry("manifest.json");

                    if (manifestEntry is null)
                    {
                        continue;
                    }

                    byte[] manifestBytes;
                    using (var entryStream = manifestEntry.Open())
                    using (var buffer = new MemoryStream())
                    {
                        entryStream.CopyTo(buffer);
                        manifestBytes = buffer.ToArray();
                    }

                    var manifest = JsonSerializer.Deserialize<BundleManifest>(manifestBytes,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    if (string.IsNullOrWhiteSpace(manifest?.EntryAssembly))
                    {
                        continue;
                    }

                    // entryAssembly is a bundle-relative path like "lib/LiveRadar.dll" — take just the file name.
                    entryAssemblyFile = Path.GetFileName(manifest.EntryAssembly.Replace('\\', '/'));
                }
                catch (Exception)
                {
                    // unreadable / corrupt bundle — leave any loose dll untouched
                    continue;
                }

                if (string.IsNullOrWhiteSpace(entryAssemblyFile))
                {
                    continue;
                }

                var looseDll = Path.Join(pluginsDir, entryAssemblyFile);

                if (!File.Exists(looseDll))
                {
                    continue;
                }

                try
                {
                    File.Move(looseDll, looseDll + ".disabled", overwrite: true);
                    Console.WriteLine($"Migrated plugin: {entryAssemblyFile} → bundle ({Path.GetFileName(zipFile)})");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // best effort — file may be locked or owned by another user
                }
            }
        }

        /// <summary>
        /// moves the configuration of a plugin from Configuration/ to the plugin's own folder.
        /// which file belongs to which plugin is only known once the plugin asks for it
        /// </summary>
        public static void MovePluginConfiguration(string configurationName, string targetPath, ILogger logger)
        {
            var flatName = configurationName.Replace("\\", string.Empty).Replace("/", string.Empty);
            var legacyPath = Path.Join(Utilities.OperatingDirectory, "Configuration", $"{flatName}.json");

            if (File.Exists(targetPath) || !File.Exists(legacyPath))
            {
                return;
            }

            try
            {
                File.Move(legacyPath, targetPath);
                logger.LogInformation("Migrated plugin configuration {Name} from {OldPath} to {NewPath}", flatName,
                    legacyPath, targetPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not migrate legacy configuration {Name} to {NewPath}", flatName, targetPath);
            }
        }

        /// <summary>
        /// keeps the whitelist and the enabled state of VPNDetection.js for the .cs version
        /// </summary>
        public static void ImportVpnDetectionSettings(ILogger logger)
        {
            var scriptSettingsPath = Path.Join(Utilities.OperatingDirectory, "Configuration", "ScriptPluginSettings.json");
            var targetPath = Path.Join(Utilities.PluginsDirectory, "VPNDetection", "VPNDetectionSettings.json");

            if (!File.Exists(scriptSettingsPath) || File.Exists(targetPath) ||
                File.Exists(Path.Join(Utilities.OperatingDirectory, "Configuration", "VPNDetectionSettings.json")) ||
                !File.Exists(Path.Join(Utilities.PluginsDirectory, "VPNDetection.cs")))
            {
                return;
            }

            try
            {
                if (JsonNode.Parse(File.ReadAllText(scriptSettingsPath))?["VPN Detection Plugin"] is not JsonObject settings)
                {
                    return;
                }

                // some versions saved the ids as text
                var exceptionIds = (settings["vpnExceptionIds"] as JsonArray ?? [])
                    .Select(id => int.TryParse(id?.ToString(), out var clientId) ? clientId : 0)
                    .Where(clientId => clientId > 0)
                    .Distinct()
                    .ToList();
                var enabled = settings["enabled"]?.GetValueKind() is not JsonValueKind.False;

                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                File.WriteAllText(targetPath, JsonSerializer.Serialize(new { Enabled = enabled, VpnExceptionIds = exceptionIds },
                    new JsonSerializerOptions { WriteIndented = true }));
                logger.LogInformation("Imported VPN detection settings from {Path}. Enabled={Enabled}, Whitelisted={Count}",
                    scriptSettingsPath, enabled, exceptionIds.Count);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not import VPN detection settings from {Path}", scriptSettingsPath);
            }
        }

        public static void RemoveObsoletePlugins20210322()
        {
            var files = new[] {"StatsWeb.dll", "StatsWeb.Views.dll", "IW4ScriptCommands.dll"};

            foreach (var file in files)
            {
                var path = Path.Join(Utilities.OperatingDirectory, "Plugins", file);
                
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }
}
