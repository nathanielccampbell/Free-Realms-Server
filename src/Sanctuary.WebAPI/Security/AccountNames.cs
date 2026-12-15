namespace Sanctuary.WebAPI.Security;

/// <summary>
/// What a username may be: what <c>/register</c> accepts, and so the only accounts there are (nothing else creates
/// one). <c>/login</c> checks a name against the same rule before it looks the account up, so the names it looks up and
/// the names <see cref="LoginThrottle"/> counts (case folded) are the same set.
/// </summary>
public static class AccountNames
{
    public const int MinLength = 3;
    public const int MaxLength = 50;

    /// <summary>For <see cref="System.ComponentModel.DataAnnotations.RegularExpressionAttribute"/>, which matches it against the whole name.</summary>
    public const string Pattern = @"^[a-zA-Z0-9_.]+$";

    /// <summary>The name without trailing spaces (U+0020 only: no other character was ever ignored at the end).</summary>
    public static string TrimTrailingSpaces(string name) => name.TrimEnd(' ');

    public static bool IsValid(string? name)
    {
        if (name is null || name.Length < MinLength || name.Length > MaxLength)
            return false;

        foreach (var c in name)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '.'))
                return false;
        }

        return true;
    }
}
