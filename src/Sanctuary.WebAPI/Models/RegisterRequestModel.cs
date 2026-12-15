using System.ComponentModel.DataAnnotations;

using Sanctuary.WebAPI.Security;

namespace Sanctuary.WebAPI.Models;

public class RegisterRequestModel
{
    [Required(ErrorMessage = "Username is required.")]
    [StringLength(AccountNames.MaxLength, MinimumLength = AccountNames.MinLength, ErrorMessage = "Username must be between 3 and 50 characters long.")]
    [RegularExpression(AccountNames.Pattern, ErrorMessage = "Username can only contain letters, numbers, underscores, and dots.")]
    public required string Username { get; set; }

    [Required(ErrorMessage = "Password is required.")]
    [StringLength(100, MinimumLength = 6, ErrorMessage = "Password must be between 6 and 100 characters long.")]
    [RegularExpression(@"^[\x00-\x7F]+$", ErrorMessage = "Password can only contain ASCII characters.")]
    public required string Password { get; set; }
}