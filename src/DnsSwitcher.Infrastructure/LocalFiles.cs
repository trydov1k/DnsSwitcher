using System.Text;
using System.Text.Json;

namespace DnsSwitcher.Infrastructure;

public static class LocalFiles
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    public static string UserDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DnsSwitcher");
    public static string DnsPath => Path.Combine(UserDirectory, "dns.config");
    public static string SitesPath => Path.Combine(UserDirectory, "servicesToUnblock.config");

    private static string SettingsPath => Path.Combine(UserDirectory, "settings.json");

    public static UserSettings LoadSettings() => File.Exists(SettingsPath)
        ? JsonSerializer.Deserialize<UserSettings>(ReadText(SettingsPath)) ?? new()
        : new();

    public static void SaveSettings(UserSettings settings) => Save(SettingsPath, JsonSerializer.Serialize(settings));

    public static UserSettings Initialize()
    {
        var settings = LoadSettings();
        if (settings.Initialized)
            return settings;

        Directory.CreateDirectory(UserDirectory);
        if (!File.Exists(DnsPath))
            Save(DnsPath, "// geohide.ru\n37.221.93.141 https://geohide.ru/dns-query\n45.13.237.213 null\n\n// Dagamy DNS\n48.102.213.179 null\n");
        if (!File.Exists(SitesPath))
            Save(SitesPath, "chatgpt.com\n");
        settings = settings with { Initialized = true };
        SaveSettings(settings);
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

public sealed record UserSettings(Guid? AdapterId = null, bool UseDoh = false, bool Initialized = false,
    bool AutoConnectWarp = false);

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
