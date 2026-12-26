using System.Text.Json;

namespace TaskForge.Minecraft.Api.Services.Chat;

internal static class AdvancementCatalog
{
    internal sealed record Entry(string Title, string Description, string Frame);
    private static readonly Dictionary<string, Entry> Entries = Load();

    private static Dictionary<string, Entry> Load()
    {
        using var stream = typeof(AdvancementCatalog).Assembly.GetManifestResourceStream("TaskForge.Advancements")
            ?? throw new InvalidOperationException("Missing advancement catalog");
        return JsonSerializer.Deserialize<Dictionary<string, Entry>>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("Empty advancement catalog");
    }

    public static bool Contains(string? key) => key != null && Entries.ContainsKey(key);

    public static (string Text, object? Advancement) Describe(string author, string message)
    {
        // Folia 1.9 and 1.10 persisted a sentence containing the resource path.
        const string separator = " получил достижение: ";
        var index = message.LastIndexOf(separator, StringComparison.Ordinal);
        var key = index < 0 ? message : message[(index + separator.Length)..].Trim();
        if (key.StartsWith("minecraft:", StringComparison.Ordinal)) key = key["minecraft:".Length..];
        if (!Entries.TryGetValue(key, out var item))
            return (index < 0 ? message : $"{author} получил новое достижение", null);

        var verb = item.Frame switch
        {
            "challenge" => "прошёлъ испытаніе",
            "goal" => "достигъ цѣли",
            _ => "получилъ достиженіе"
        };
        return ($"{author} {verb} «{item.Title}»", new
        {
            key, title = item.Title, description = item.Description, frame = item.Frame
        });
    }
}
