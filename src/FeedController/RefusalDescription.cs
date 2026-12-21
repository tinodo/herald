using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Herald.FeedController;

// What the feed says about a change it refused: the reason, the kind of event,
// the operation and the shape of the resource ID with every name left out. The
// log then shows what Azure sent without showing whose resource it was, and no
// text a sender chose can bend a log line.
internal static partial class RefusalDescription
{
    private const int MaximumShape = 200;

    // A fixed word, a provider or a type as Azure writes it. Anything else
    // is not shown.
    [GeneratedRegex(
        "^[A-Za-z][A-Za-z0-9.-]{0,63}$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    public static string Text(string? value, int maximum)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "none";
        }

        StringBuilder text = new(Math.Min(value.Length, maximum));
        foreach (char character in value)
        {
            if (text.Length == maximum)
            {
                break;
            }

            // The brackets and the comma belong to the log line itself, so
            // nothing a sender wrote can add a field to it.
            text.Append(
                character switch
                {
                    '(' or ')' or ',' => '_',
                    >= ' ' and <= '~' => character,
                    _ => '?',
                });
        }

        return text.ToString();
    }

    public static string Operation(JsonElement data)
    {
        return data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("operationName", out JsonElement name) &&
            name.ValueKind == JsonValueKind.String
            ? Text(name.GetString(), 128)
            : "none";
    }

    // "/subscriptions/{subscription}/resourcegroups/{group}/providers/
    // Microsoft.Web/serverfarms/{name}": the fixed words are shown as Azure
    // wrote them, because their casing is often the reason for a refusal. An
    // ID that does not have the fixed words where they belong is not shown at
    // all, because then no position says what a part is.
    public static string Shape(string? subject)
    {
        if (string.IsNullOrEmpty(subject))
        {
            return "none";
        }

        string[] parts = subject.Split('/');
        if (
            parts[0].Length != 0 ||
            !IsWord(parts, 1, "subscriptions") ||
            !IsWord(parts, 3, "resourceGroups") ||
            !IsWord(parts, 5, "providers"))
        {
            return "unrecognized";
        }

        List<string> shown = [];
        for (int index = 0; index < parts.Length; index++)
        {
            shown.Add(
                index switch
                {
                    0 => string.Empty,
                    2 => "{subscription}",
                    4 => "{group}",
                    >= 8 when index % 2 == 0 => "{name}",
                    _ => Word().IsMatch(parts[index])
                        ? parts[index]
                        : "{?}",
                });
            if (string.Join('/', shown).Length >= MaximumShape)
            {
                break;
            }
        }

        return Text(string.Join('/', shown), MaximumShape);
    }

    // The word is where it belongs, or the ID is too short to reach it.
    private static bool IsWord(string[] parts, int index, string word)
    {
        return index >= parts.Length ||
            parts[index].Equals(word, StringComparison.OrdinalIgnoreCase);
    }
}
