using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace DnsSwitcher.Infrastructure;

public enum UpdateEdition { WindowsDesktop, WindowsServer, LinuxDesktop, LinuxServer }

public sealed record ReleaseUpdate(Version Version, string FileName, Uri Download, long Size, string Digest);

public sealed class ReleaseUpdates
{
    private const string Repository = "trydov1k/DnsSwitcher";
    private const int MaxPackageSize = 512 * 1024 * 1024;
    private static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        DefaultRequestHeaders = { UserAgent = { new("DnsSwitcher", "1.0") } }
    };

    public static Version InstalledVersion { get; } = typeof(ReleaseUpdates).Assembly.GetName().Version!;

    public async Task<ReleaseUpdate?> CheckAsync(UpdateEdition edition, CancellationToken cancellation = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await Client.GetAsync(LatestRelease, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: deadline.Token);
        return SelectUpdate(json.RootElement, InstalledVersion, edition);
    }

    internal static ReleaseUpdate? SelectUpdate(JsonElement release, Version installed, UpdateEdition edition)
    {
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
            return null;
        var tag = release.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) ||
            version.Build < 0 || version.Revision >= 0 || installed.Build < 0 ||
            tag != $"v{version.ToString(3)}" || version.CompareTo(new Version(installed.Major, installed.Minor, installed.Build)) <= 0)
            return null;

        var name = edition switch
        {
            UpdateEdition.WindowsDesktop => "DnsSwitcher-Setup-x64.exe",
            UpdateEdition.WindowsServer => "DnsSwitcher-Server-Setup-x64.exe",
            UpdateEdition.LinuxDesktop => "DnsSwitcher-Linux-Desktop-x64.deb",
            UpdateEdition.LinuxServer => "DnsSwitcher-Linux-Server-x64.tar.gz",
            _ => throw new ArgumentOutOfRangeException(nameof(edition))
        };
        var location = new Uri($"https://github.com/{Repository}/releases/download/{tag}/{name}");
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name || asset.GetProperty("state").GetString() != "uploaded" ||
                asset.GetProperty("browser_download_url").GetString() != location.AbsoluteUri ||
                !asset.TryGetProperty("digest", out var hash))
                continue;
            var digest = hash.GetString();
            var size = asset.GetProperty("size").GetInt64();
            if (size is > 0 and <= MaxPackageSize && digest is { Length: 71 } &&
                digest.StartsWith("sha256:", StringComparison.Ordinal) && digest.AsSpan(7).ToString().All(Uri.IsHexDigit))
                return new ReleaseUpdate(version, name, location, size, digest[7..]);
        }
        return null;
    }

    public async Task<string> DownloadAsync(ReleaseUpdate update, string directory, CancellationToken cancellation = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        var uri = update.Download;
        var path = Path.Combine(directory, update.FileName);
        for (var hop = 0; hop < 6; hop++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("GitHub перенаправил загрузку обновления на неизвестный адрес.");

            using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                uri = new Uri(uri, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != update.Size)
                throw new InvalidDataException("Размер обновления не соответствует данным GitHub.");

            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            var buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                var count = await input.ReadAsync(buffer, deadline.Token);
                if (count == 0)
                    break;
                total += count;
                if (total > update.Size)
                    throw new InvalidDataException("Размер обновления превышает значение из релиза.");
                await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
            }
            output.Position = 0;
            if (!await VerifyAsync(output, update, deadline.Token))
                throw new InvalidDataException("Контрольная сумма обновления не совпадает с данными GitHub.");
            return path;
        }
        throw new InvalidDataException("GitHub слишком много раз перенаправил загрузку обновления.");
    }

    internal static async Task<bool> VerifyAsync(Stream stream, ReleaseUpdate update, CancellationToken cancellation) =>
        stream.Length == update.Size && string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)),
            update.Digest, StringComparison.OrdinalIgnoreCase);

    public async Task StartWindowsSetupAsync(ReleaseUpdate update, CancellationToken cancellation = default)
    {
        var temporary = Directory.CreateTempSubdirectory("dnsswitcher-update-");
        try
        {
            var package = await DownloadAsync(update, temporary.FullName, cancellation);
            using var verified = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!await VerifyAsync(verified, update, cancellation))
                throw new InvalidDataException("Пакет обновления изменился после скачивания.");
            var start = new ProcessStartInfo(package) { UseShellExecute = true };
            start.ArgumentList.Add("/SILENT");
            start.ArgumentList.Add("/NORESTART");
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить обновление.");
        }
        catch
        {
            temporary.Delete(recursive: true);
            throw;
        }
    }
}
