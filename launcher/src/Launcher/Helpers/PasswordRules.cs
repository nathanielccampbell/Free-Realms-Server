namespace Launcher.Helpers;

/// <summary>
/// What WebAPI holds a new password to (<c>RegisterRequestModel</c> on the server, shared by registration and
/// <c>POST /password</c>). The Create account and Change password dialogs check it before sending, with the same
/// messages the server answers with.
/// </summary>
public static class PasswordRules
{
    public const int MinLength = 6;
    public const int MaxLength = 100;
    public const string AsciiPattern = @"^[\x00-\x7F]+$";
    public const string LengthMessage = "Password must be between 6 and 100 characters long.";
    public const string AsciiMessage = "Password can only contain ASCII characters.";
}