using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace DnsSwitcher.Core;

public sealed record Resolver(IPAddress Address, Uri? Template, string Group, bool Enabled = true);

public static class Configuration
{
    public static Resolver[] ReadResolvers(string text)
    {
        var result = new List<Resolver>();
        var previous = new Dictionary<IPAddress, (Resolver Resolver, int Line)>();
        var group = "";
        foreach (var (value, line) in Lines(text))
        {
            if (value.StartsWith("//", StringComparison.Ordinal))
            {
                group = value[2..].Trim();
                continue;
            }

            var fields = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var enabled = fields[0] != "disabled";
            if (!enabled)
                fields = fields[1..];

            var address = fields.Length > 0 ? ParseIPv4(fields[0]) : null;
            if (address is null || fields.Length > 2)
                throw Error("dns.config", line, "Ожидается IPv4 и необязательный HTTPS-адрес или null. Для отключения добавьте disabled перед IPv4.");

            Uri? template = null;
            if (fields.Length == 2 && fields[1] != "null")
            {
                template = ParseTemplate(fields[1]);
                if (template is null)
                    throw Error("dns.config", line, "Укажите абсолютный HTTPS-адрес DoH.");
            }

            if (previous.TryGetValue(address, out var existing))
            {
                if (existing.Resolver.Enabled != enabled ||
                    !string.Equals(existing.Resolver.Template?.AbsoluteUri, template?.AbsoluteUri, StringComparison.Ordinal))
                    throw Error("dns.config", line, $"Для {address} уже указан другой режим в строке {existing.Line}.");
                continue;
            }

            var resolver = new Resolver(address, template, group, enabled);
            previous.Add(address, (resolver, line));
            result.Add(resolver);
        }

        return result.Count > 0 ? result.ToArray() : throw Error("dns.config", null, "Добавьте DNS-сервер.");
    }

    public static string[] ReadDomains(string text)
    {
        var domains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var (value, line) in Lines(text))
        {
            var host = NormalizeDomain(value);
            if (host is null)
                throw Error("servicesToUnblock.config", line, "Укажите доменное имя без схемы, порта и пути.");
            if (domains.Add(host))
                result.Add(host);
        }

        return result.Count > 0 ? result.ToArray() : throw Error("servicesToUnblock.config", null, "Добавьте проверяемый сайт.");
    }

    public static IPAddress? ParseIPv4(string value) =>
        IPAddress.TryParse(value, out var address) && address.AddressFamily == AddressFamily.InterNetwork &&
        address.ToString() == value ? address : null;

    public static Uri? ParseTemplate(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    private static string? NormalizeDomain(string value)
    {
        var name = value.TrimEnd('.');
        try
        {
            name = new IdnMapping().GetAscii(name);
        }
        catch (ArgumentException)
        {
            return null;
        }

        return Uri.CheckHostName(name) == UriHostNameType.Dns &&
            name.Split('.').All(label => label.Length > 0 && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
                && label[0] != '-' && label[^1] != '-')
            ? name.ToLowerInvariant() : null;
    }

    private static IEnumerable<(string Value, int Line)> Lines(string text)
    {
        using var reader = new StringReader(text);
        var number = 0;
        while (reader.ReadLine() is { } line)
        {
            number++;
            var value = line.Trim();
            if (value.Length != 0)
                yield return (value, number);
        }
    }

    private static FormatException Error(string file, int? line, string reason) =>
        new(line is null ? $"{file}: {reason}" : $"{file}, строка {line}: {reason}");
}
