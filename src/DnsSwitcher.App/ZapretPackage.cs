using System.IO.Compression;
using System.Security.Cryptography;

namespace DnsSwitcher.App;

internal static class ZapretPackage
{
    public const string Version = "2.0.0";
    public const string LegacyVersion = "1.10.4";
    private const int SizeLimit = 8 * 1024 * 1024;
    private const string Digest = "D684DD566FF286A4C4FC5615E06455058859F01E98142E2853468A9509AC3D70";
    private const string FolderName = $"zapret-discord-youtube-{Version}";
    private static readonly Uri Source = new(
        $"https://github.com/Flowseal/zapret-discord-youtube/releases/download/{Version}/{FolderName}.zip");

    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "DnsSwitcher Components");

    public static async Task<ZapretInstallation> InstallAsync(CancellationToken cancellation)
    {
        var destination = Path.Combine(Root, FolderName);
        if (Directory.Exists(destination))
            return new ZapretInstallation(destination);

        var temporary = Directory.CreateTempSubdirectory("dnsswitcher-zapret-");
        try
        {
            var archive = Path.Combine(temporary.FullName, FolderName + ".zip");
            await DependencyDownload.SaveAsync(Source, archive, SizeLimit, cancellation);
            await ZapretInstallation.RunAsAdministratorAsync("--install-zapret", archive);
            return new ZapretInstallation(destination);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    public static void InstallElevated(string archive)
    {
        using var file = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        Verify(file);
        var root = Directory.CreateDirectory(Root);
        if (root.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Папка компонентов DnsSwitcher является ссылкой.");

        var destination = Path.Combine(root.FullName, FolderName);
        if (Directory.Exists(destination))
        {
            _ = new ZapretInstallation(destination);
            return;
        }

        var staging = Directory.CreateDirectory(Path.Combine(root.FullName, ".zapret-" + Guid.NewGuid().ToString("N")));
        try
        {
            ZipFile.ExtractToDirectory(file, staging.FullName);
            var installation = new ZapretInstallation(Path.Combine(staging.FullName, FolderName));
            Directory.Move(installation.DirectoryPath, destination);
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    internal static void Verify(Stream archive)
    {
        if (archive.Length > SizeLimit || Convert.ToHexString(SHA256.HashData(archive)) != Digest)
            throw new InvalidDataException("Контрольная сумма архива Zapret не совпадает с официальной.");
        archive.Position = 0;
    }
}
