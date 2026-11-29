using System.Text;
using System.Text.Json;

namespace DnsSwitcher.Infrastructure;

public static class LocalFiles
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    public static string UserDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DnsSwitcher");
    private const string DnsFileName = "dns.config";
    private const string SitesFileName = "servicesToUnblock.config";
    private const string SettingsFileName = "settings.json";

    public static string DnsPath => Path.Combine(UserDirectory, DnsFileName);
    public static string SitesPath => Path.Combine(UserDirectory, SitesFileName);

    public static void SaveSettings(UserSettings settings) =>
        Save(Path.Combine(UserDirectory, SettingsFileName), JsonSerializer.Serialize(settings));

    public static UserSettings Initialize() => Initialize(UserDirectory);

    internal static UserSettings Initialize(string userDirectory)
    {
        var settingsPath = Path.Combine(userDirectory, SettingsFileName);
        var settings = File.Exists(settingsPath)
            ? JsonSerializer.Deserialize<UserSettings>(ReadText(settingsPath)) ?? new()
            : new();
        if (settings.Initialized)
            return settings;

        Directory.CreateDirectory(userDirectory);
        foreach (var fileName in new[] { DnsFileName, SitesFileName })
        {
            var path = Path.Combine(userDirectory, fileName);
            if (!File.Exists(path))
                Save(path, ReadText(Path.Combine(AppContext.BaseDirectory, "defaults", fileName)));
        }

        settings = settings with { Initialized = true };
        Save(settingsPath, JsonSerializer.Serialize(settings));
        return settings;
    }

    public static string ReadText(string path)
    {
        try
        {
            var content = File.ReadAllText(path, Utf8);
            return content.TrimStart('\uFEFF');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new IOException($"{Path.GetFileName(path)}: {error.Message}", error);
        }
    }

    public static void Save(string path, string content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Utf8.GetBytes(content);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}

public sealed record UserSettings(Guid? AdapterId = null, bool Initialized = false,
    bool AutoConnectWarp = true, string? ZapretDirectory = null);

public sealed record Assignment(Guid Adapter, DnsState State);
public sealed record PendingChange(Guid Adapter, DnsState Before, DnsState Requested);
public sealed record TrialChange(Guid Adapter, DnsState Before, Assignment? PreviousAssignment,
    DnsState? LastCandidate = null);
public sealed record SwitchJournal(Assignment? Applied = null, PendingChange? Pending = null,
    TrialChange? Trial = null)
{
    private static string PathToFile => Path.Combine(AppContext.BaseDirectory, "state", "switch.json");

    public bool IsAppliedTo(Guid adapter, DnsState current) =>
        Pending is null && Trial is null && current.Servers.Length > 0 &&
        Applied is { } assignment && assignment.Adapter == adapter && current.Matches(assignment.State);

    public static SwitchJournal Read() => File.Exists(PathToFile)
        ? JsonSerializer.Deserialize<SwitchJournal>(LocalFiles.ReadText(PathToFile)) ?? new()
        : new();

    public void Write()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathToFile)!);
        LocalFiles.Save(PathToFile, JsonSerializer.Serialize(this));
    }
}
