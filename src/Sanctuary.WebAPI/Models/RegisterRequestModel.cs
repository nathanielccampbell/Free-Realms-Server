using System.ComponentModel.DataAnnotations;

using Sanctuary.WebAPI.Security;

namespace Sanctuary.WebAPI.Models;

public class RegisterRequestModel
{
    /// <summary>
    /// What a password must be. Registration and <c>POST /password</c> (<see cref="PasswordChangeRequestModel"/>) both use these, so
    /// a password that can be changed to can also be registered with, and the other way round.
    /// </summary>
    public const int PasswordMinLength = 6;
    public const int PasswordMaxLength = 100;
    public const string PasswordPattern = @"^[\x00-\x7F]+$";
    public const string PasswordLengthMessage = "Password must be between 6 and 100 characters long.";
    public const string PasswordPatternMessage = "Password can only contain ASCII characters.";

    [Required(ErrorMessage = "Username is required.")]
    [StringLength(AccountNames.MaxLength, MinimumLength = AccountNames.MinLength, ErrorMessage = "Username must be between 3 and 50 characters long.")]
    [RegularExpression(AccountNames.Pattern, ErrorMessage = "Username can only contain letters, numbers, underscores, and dots.")]
    public required string Username { get; set; }

    [Required(ErrorMessage = "Password is required.")]
    [StringLength(PasswordMaxLength, MinimumLength = PasswordMinLength, ErrorMessage = PasswordLengthMessage)]
    [RegularExpression(PasswordPattern, ErrorMessage = PasswordPatternMessage)]
    public required string Password { get; set; }
}