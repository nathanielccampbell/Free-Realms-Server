using System;
using System.Globalization;
using System.Text;

namespace Launcher.Helpers;

/// <summary>
/// How a dialog that sends a password says where it sends it: the server's name and, since the name is the server's own
/// to choose, the host of its sign-in address. A server can call itself anything; it can't choose what its address is.
/// </summary>
public static class SignInTarget
{
    /// <summary>The most of a server's name that is shown, so that it can't push the address out of sight.</summary>
    internal const int MaxNameLength = 40;

    public static string Describe(string? serverName, string? webApiUrl)
    {
        var name = ToPlainName(serverName);

        return Uri.TryCreate(webApiUrl, UriKind.Absolute, out var address) && !string.IsNullOrEmpty(address.Host)
            ? $"{name} ({address.IdnHost})"
            : name;
    }

    /// <summary>
    /// A server's name as one short line of plain text. Its owner can put anything in it, and must not be able to write
    /// something that passes for the address after it: no line breaks, no invisible characters (some turn the text around)
    /// and no brackets, so that the only ones in the line are around the real address.
    /// </summary>
    private static string ToPlainName(string? serverName)
    {
        var name = new StringBuilder();
        var length = 0;

        foreach (var rune in (serverName ?? string.Empty).EnumerateRunes())
        {
            var isSpace = false;

            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Control:
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                case UnicodeCategory.SpaceSeparator:
                    isSpace = true;
                    break;

                case UnicodeCategory.Format:
                case UnicodeCategory.OpenPunctuation:
                case UnicodeCategory.ClosePunctuation:
                    continue;
            }

            if (isSpace && (length == 0 || name[^1] == ' '))
                continue;

            if (length++ == MaxNameLength)
                return name.ToString().TrimEnd() + "\u2026";

            name.Append(isSpace ? " " : rune.ToString());
        }

        return length == 0 ? "?" : name.ToString().TrimEnd();
    }
}
