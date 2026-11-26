using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Sources;

namespace StatusRelay.Core;

/// <summary>
/// Loads new source types and channels from DLLs in a folder, so contributors can add them without
/// changing the core. A plugin runs with the same rights as the app, so only install ones you trust.
/// </summary>
public static class PluginLoader
{
    /// <summary>Registers everything found. Returns what happened, in plain words, for the startup log. A bad plugin doesn't stop the app.</summary>
    public static IReadOnlyList<string> LoadInto(IServiceCollection services, string folder)
    {
        var notes = new List<string>();
        if (!Directory.Exists(folder)) return notes;

        foreach (var path in Directory.EnumerateFiles(folder, "*.dll"))
        {
            var name = Path.GetFileName(path);
            try
            {
                var found = 0;
                foreach (var type in Assembly.LoadFrom(path).GetExportedTypes().Where(t => t is { IsClass: true, IsAbstract: false }))
                {
                    if (typeof(ISourceAdapter).IsAssignableFrom(type))
                    {
                        services.AddSingleton(typeof(ISourceAdapter), type);
                        found++;
                    }
                    if (typeof(INotificationChannel).IsAssignableFrom(type))
                    {
                        services.AddSingleton(typeof(INotificationChannel), type);
                        found++;
                    }
                }
                notes.Add(found == 0 ? $"Plugin {name} has no source types or channels." : $"Loaded {found} from plugin {name}.");
            }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or ReflectionTypeLoadException or TypeLoadException)
            {
                notes.Add($"Could not load plugin {name}: {ex.Message}");
            }
        }
        return notes;
    }
}
