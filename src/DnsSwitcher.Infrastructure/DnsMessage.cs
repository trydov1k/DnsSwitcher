using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace DnsSwitcher.Infrastructure;

internal static class DnsMessage
{
    public static byte[] Query(string name, ushort id)
    {
        using var stream = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        header.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(header, id);
        header[2] = 1; // Recursion desired.
        header[5] = 1; // One question.
        stream.Write(header);
        foreach (var label in name.Split('.'))
        {
            if (label.Length is 0 or > 63)
                throw new IOException("Некорректное имя DNS.");
            stream.WriteByte((byte)label.Length);
            stream.Write(Encoding.ASCII.GetBytes(label));
        }

        stream.Write([0, 0, 1, 0, 1]); // Root label, A record, IN class.
        return stream.ToArray();
    }

    public static bool IsTruncated(byte[] response, ushort id) =>
        response.Length >= 12 && Read16(response, 0) == id && (response[2] & 0x82) == 0x82;

    public static IPAddress[] ReadAnswers(byte[] response, ushort id, string requestedName)
    {
        if (response.Length < 12 || Read16(response, 0) != id || (response[2] & 0xf8) != 0x80 ||
            IsTruncated(response, id) || Read16(response, 4) != 1)
            throw new IOException("Некорректный DNS-ответ.");

        var offset = 12;
        var question = ReadName(response, ref offset);
        if (!SameName(question, requestedName) || Read16(response, offset) != 1 || Read16(response, offset + 2) != 1)
            throw new IOException("DNS-ответ содержит другой вопрос.");
        offset += 4;
        var code = response[3] & 15;
        if (code != 0)
            throw new IOException($"DNS вернул код {code}.");

        var addresses = new Dictionary<string, List<IPAddress>>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var count = Read16(response, 6);
        for (var index = 0; index < count; index++)
        {
            var owner = ReadName(response, ref offset);
            var type = Read16(response, offset);
            var recordClass = Read16(response, offset + 2);
            var length = Read16(response, offset + 8);
            offset += 10;
            if (offset + length > response.Length)
                throw new IOException("DNS-ответ оборван.");

            if (recordClass == 1 && type == 1 && length == 4)
            {
                if (!addresses.TryGetValue(owner, out var list))
                    addresses[owner] = list = [];
                list.Add(new IPAddress(response.AsSpan(offset, 4)));
            }

            if (recordClass == 1 && type == 5)
            {
                var aliasOffset = offset;
                var alias = ReadName(response, ref aliasOffset);
                if (aliasOffset != offset + length)
                    throw new IOException("Некорректная запись CNAME.");
                aliases.TryAdd(owner, alias);
            }

            offset += length;
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = requestedName;
        while (visited.Add(current))
        {
            if (addresses.TryGetValue(current, out var matches))
                return matches.Distinct().ToArray();
            if (!aliases.TryGetValue(current, out var next))
                return [];
            current = next;
        }

        throw new IOException("Цикл в записях CNAME.");
    }

    private static string ReadName(byte[] response, ref int offset)
    {
        var labels = new List<string>();
        var cursor = offset;
        var jumped = false;
        var length = 0;
        for (var steps = 0; steps < 128 && cursor < response.Length; steps++)
        {
            var size = response[cursor++];
            if (size == 0)
            {
                if (!jumped)
                    offset = cursor;
                return string.Join('.', labels);
            }

            if ((size & 0xc0) == 0xc0)
            {
                if (cursor >= response.Length)
                    break;
                var target = ((size & 0x3f) << 8) | response[cursor++];
                if (target >= cursor - 2)
                    break;
                if (!jumped)
                    offset = cursor;
                jumped = true;
                cursor = target;
                continue;
            }

            length += size + 1;
            if (size > 63 || length > 254 || cursor + size > response.Length)
                break;
            labels.Add(Encoding.ASCII.GetString(response, cursor, size));
            cursor += size;
        }

        throw new IOException("Некорректное имя в DNS-ответе.");
    }

    private static ushort Read16(byte[] bytes, int offset) =>
        offset >= 0 && offset + 2 <= bytes.Length
            ? BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2))
            : throw new IOException("DNS-ответ оборван.");

    private static bool SameName(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
