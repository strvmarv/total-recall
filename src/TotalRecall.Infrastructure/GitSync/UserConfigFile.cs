using Tomlyn;
using TotalRecall.Infrastructure.Config;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// The user's <c>config.toml</c> as the setup commands see it: render the text a set of keys would produce (no side
/// effect), and set them. Rendering alone lets a value the writer cannot write fail before any network call; setting
/// is one locked read and write, so a change made meanwhile is kept. An interface so tests can fail the write without
/// file permissions.
/// </summary>
public interface IUserConfigFile
{
    /// <summary>The file's text after setting each key in order. Writes nothing and creates nothing.</summary>
    string Render(IReadOnlyList<(string Key, object Value)> keys);

    /// <summary>The <c>storage.mode</c> the file holds now; null when it holds none or there is no file.</summary>
    string? StorageMode();

    /// <summary>Sets each key in order in the file as it is now, creating the parent directory first.</summary>
    void Set(IReadOnlyList<(string Key, object Value)> keys);
}

/// <summary>The production <see cref="IUserConfigFile"/> over one file path (the file is rewritten without comments, as <c>config set</c> does).</summary>
public sealed class UserConfigFile(string path) : IUserConfigFile
{
    public string Render(IReadOnlyList<(string Key, object Value)> keys) => ConfigWriter.RenderUserOverrides(path, keys);

    public string? StorageMode() => ReadStorageMode(path);

    public void Set(IReadOnlyList<(string Key, object Value)> keys) => ConfigWriter.SaveUserOverrides(path, keys);

    internal static string? ReadStorageMode(string path) =>
        ConfigWriter.GetNestedValue(Toml.Parse(ConfigWriter.RenderUserOverrides(path, [])).ToModel(), "storage.mode") as string;
}
