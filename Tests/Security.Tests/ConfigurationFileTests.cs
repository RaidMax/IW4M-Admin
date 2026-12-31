using IW4MAdmin.Application.IO;
using SharedLibraryCore;
using WebfrontCore.Core.Services;

namespace Security.Tests;

public sealed class ConfigurationFileTests : IDisposable
{
    private readonly string _configuration = Path.Join(Utilities.OperatingDirectory, "Configuration");
    private readonly string _plugin = Path.Combine(Utilities.PluginsDirectory, "ConfigurationFileTests");

    public ConfigurationFileTests()
    {
        Directory.CreateDirectory(_configuration);
        Directory.CreateDirectory(_plugin);
    }

    public void Dispose() => Directory.Delete(_plugin, recursive: true);

    // Neither method touches the service's dependencies.
    private static readonly WebfrontDataService Service = (WebfrontDataService)
        System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebfrontDataService));

    [Fact]
    public async Task Plugin_settings_can_be_listed_and_saved_but_nothing_outside_the_list()
    {
        await File.WriteAllTextAsync(Path.Combine(_plugin, "Settings.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_plugin, "Thing.deps.json"), "{}");
        var outside = Path.Combine(Utilities.PluginsDirectory, "outside-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(outside, "{}");
        try
        {
            var names = (await Service.GetConfigurationFilesAsync()).Select(file => file.FileName).ToList();
            Assert.Contains("ConfigurationFileTests/Settings.json", names);
            Assert.DoesNotContain(names, name => name.EndsWith(".deps.json"));

            await Service.SaveConfigurationFileAsync("ConfigurationFileTests/Settings.json", "{\"a\":1}");
            Assert.Equal("{\"a\":1}", await File.ReadAllTextAsync(Path.Combine(_plugin, "Settings.json")));

            foreach (var name in new[] { $"../Plugins/{Path.GetFileName(outside)}", $"ConfigurationFileTests/../{Path.GetFileName(outside)}", outside })
            {
                await Assert.ThrowsAsync<FileNotFoundException>(() => Service.SaveConfigurationFileAsync(name, "{\"b\":2}"));
            }

            Assert.Equal("{}", await File.ReadAllTextAsync(outside));
        }
        finally { File.Delete(outside); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Settings_of_the_old_vpn_plugin_are_imported_unless_it_is_still_there(bool isStillThere)
    {
        var old = Path.Combine(Utilities.PluginsDirectory, "VPNDetection.js");
        var settings = Path.Combine(_configuration, "ScriptPluginSettings.json");
        var folder = Path.Combine(Utilities.PluginsDirectory, "VPNDetection");
        try
        {
            File.WriteAllText(settings, """{"VPN Detection Plugin":{"vpnExceptionIds":[12,"34",12],"enabled":false}}""");
            if (isStillThere) File.WriteAllText(old, "");
            typeof(IW4MAdmin.Application.Program).Assembly.GetType("IW4MAdmin.Application.Migration.ConfigurationMigration")!
                .GetMethod("ImportVpnDetectionSettings")!.Invoke(null, [Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance]);
            var imported = Path.Combine(folder, "VPNDetectionSettings.json");
            Assert.Equal(!isStillThere, File.Exists(imported));
            if (isStillThere) return;
            var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(imported)).RootElement;
            Assert.False(json.GetProperty("Enabled").GetBoolean());
            Assert.Equal([12, 34], json.GetProperty("VpnExceptionIds").EnumerateArray().Select(id => id.GetInt32()));
        }
        finally
        {
            File.Delete(old);
            File.Delete(settings);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Edits_to_a_plugins_own_folder_are_noticed()
    {
        var path = Path.Combine(_plugin, "Watched.json");
        await File.WriteAllTextAsync(path, "{}");
        using var watcher = new ConfigurationWatcher();
        watcher.Enable();
        var noticed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Register(path, name => noticed.TrySetResult(name));
        await File.WriteAllTextAsync(path, "{\"a\":1}");
        Assert.Equal(path, await noticed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
