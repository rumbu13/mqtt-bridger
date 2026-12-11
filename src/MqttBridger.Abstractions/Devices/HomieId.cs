using System.Text;
using System.Text.RegularExpressions;

namespace MqttBridger.Devices;

/// <summary>
/// Validation and normalization of Homie IDs (<c>^[a-z0-9]+(-[a-z0-9]+)*$</c>).
/// </summary>
public static partial class HomieId
{
    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex Pattern();

    public static bool IsValid(string? id) => !string.IsNullOrEmpty(id) && Pattern().IsMatch(id);

    public static string EnsureValid(string id, string what)
    {
        if (!IsValid(id))
        {
            throw new ArgumentException($"'{id}' is not a valid Homie {what} id. Use lowercase letters, digits and single hyphens.", nameof(id));
        }

        return id;
    }

    /// <summary>
    /// Turns any text (a folder name, a PascalCase identifier) into a valid Homie id.
    /// </summary>
    public static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length + 8);
        var lastWasHyphen = true;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (char.IsUpper(c) && i > 0 && char.IsLower(text[i - 1]) && !lastWasHyphen)
            {
                builder.Append('-');
            }

            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
                lastWasHyphen = false;
            }
            else if (!lastWasHyphen)
            {
                builder.Append('-');
                lastWasHyphen = true;
            }
        }

        var result = builder.ToString().Trim('-');
        return result.Length == 0 ? "unnamed" : result;
    }
}
