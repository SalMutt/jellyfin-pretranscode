using System.Reflection;

namespace Jellyfin.Plugin.PreTranscode.Tests;

/// <summary>
/// Shared test utilities for setting up Plugin.Instance and other test infrastructure.
/// </summary>
internal static class TestHelper
{
    /// <summary>
    /// Sets up Plugin.Instance with a default PluginConfiguration for test use.
    /// This is needed because many services check Plugin.Instance?.Configuration for feature flags.
    /// </summary>
    internal static void SetPluginInstance()
    {
        // Create a Plugin instance without calling the constructor (avoids needing real IApplicationPaths/IXmlSerializer)
#pragma warning disable SYSLIB0050
        Plugin plugin = (Plugin)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Plugin));
#pragma warning restore SYSLIB0050

        // Set Plugin.Instance (private set) via reflection
        PropertyInfo? instanceProp = typeof(Plugin).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
        instanceProp?.SetValue(null, plugin);

        // Set the Configuration property on BasePlugin<PluginConfiguration>
        System.Type baseType = typeof(Plugin).BaseType!;
        FieldInfo? configField = baseType.GetField("_configuration", BindingFlags.NonPublic | BindingFlags.Instance);
        if (configField != null)
        {
            configField.SetValue(plugin, new Configuration.PluginConfiguration());
        }
        else
        {
            // Try property setter directly
            PropertyInfo? configProp = baseType.GetProperty("Configuration", BindingFlags.Public | BindingFlags.Instance);
            configProp?.SetValue(plugin, new Configuration.PluginConfiguration());
        }
    }
}
