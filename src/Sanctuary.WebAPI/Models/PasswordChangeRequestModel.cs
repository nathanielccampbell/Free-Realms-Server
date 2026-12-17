using System.ComponentModel.DataAnnotations;

namespace Sanctuary.WebAPI.Models;

/// <summary>Body of <c>POST /password</c>.</summary>
public class PasswordChangeRequestModel
{
    [Required(ErrorMessage = "Username is required.")]
    [StringLength(50, ErrorMessage = "Username must be at most 50 characters long.")]
    public required string Username { get; set; }

    /// <summary>Checked as <c>/login</c> checks a password, so it has the same limits as there, not registration's.</summary>
    [Required(ErrorMessage = "Old password is required.")]
    [StringLength(100, ErrorMessage = "Old password must be at most 100 characters long.")]
    public required string OldPassword { get; set; }

    /// <summary>Held to what registration holds a password to.</summary>
    [Required(ErrorMessage = "New password is required.")]
    [StringLength(RegisterRequestModel.PasswordMaxLength, MinimumLength = RegisterRequestModel.PasswordMinLength, ErrorMessage = RegisterRequestModel.PasswordLengthMessage)]
    [RegularExpression(RegisterRequestModel.PasswordPattern, ErrorMessage = RegisterRequestModel.PasswordPatternMessage)]
    public required string NewPassword { get; set; }
}
