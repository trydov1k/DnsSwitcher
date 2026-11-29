namespace DnsSwitcher.Infrastructure;

public sealed record ZapretReport(DateTimeOffset Time, string Text, string? Strategy)
{
    public bool IsStale(DateTimeOffset now) => now - Time > TimeSpan.FromDays(1);

    public static string? ReadStrategy(string text, IEnumerable<string> configurations)
    {
        const string label = "Best strategy:";
        var line = text.Split('\n').LastOrDefault(line => line.StartsWith(label, StringComparison.Ordinal));
        if (line is null)
            return null;

        var name = line[label.Length..].Trim();
        return configurations.FirstOrDefault(file => string.Equals(file, name, StringComparison.OrdinalIgnoreCase));
    }
}
