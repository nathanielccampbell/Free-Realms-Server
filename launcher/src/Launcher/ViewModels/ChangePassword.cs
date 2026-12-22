using System;
using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;

using Launcher.Helpers;
using Launcher.Models;

using NLog;

namespace Launcher.ViewModels;

/// <summary>
/// The Change password dialog, opened from the sidebar's account block. The old password proves who is asking; on
/// success the server signs the account out of every PC, this one included. Nothing here keeps a password: the three
/// fields live in memory until the dialog is done with them.
/// </summary>
public partial class ChangePassword : Popup
{
    private readonly ServerInfo _info;

    // Told the account's name once its password changed: the server signed it out on every PC, this one included.
    private readonly System.Action<string>? _onChanged;
    private readonly Logger _logger = LogManager.GetCurrentClassLogger();

    [ObservableProperty]
    private string? warning;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required(ErrorMessage = "Username is required.")]
    private string username = string.Empty;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required(ErrorMessage = "Old password is required.")]
    [StringLength(PasswordRules.MaxLength, ErrorMessage = "Old password must be at most 100 characters long.")]
    private string oldPassword = string.Empty;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required(ErrorMessage = "New password is required.")]
    [NotifyPropertyChangedFor(nameof(ConfirmPassword))]
    [StringLength(PasswordRules.MaxLength, MinimumLength = PasswordRules.MinLength, ErrorMessage = PasswordRules.LengthMessage)]
    [RegularExpression(PasswordRules.AsciiPattern, ErrorMessage = PasswordRules.AsciiMessage)]
    [CustomValidation(typeof(ChangePassword), nameof(ValidateDiffersFromOldPassword))]
    private string newPassword = string.Empty;

    [Required(ErrorMessage = "Confirm the new password.")]
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(ChangePassword), nameof(ValidateConfirmPassword))]
    private string confirmPassword = string.Empty;

    public bool AutoFocusUsername => string.IsNullOrEmpty(Username);
    public bool AutoFocusOldPassword => !string.IsNullOrEmpty(Username);

    public override string Title => App.GetText("Text.Lodge.ChangePassword.Title");

    public override string? Subtitle => App.GetText("Text.Lodge.ChangePassword.Subtitle", SignInTarget.Describe(_info.Name, _info.WebApiUrl));

    public ChangePassword(ServerInfo info, string? signedInName = null, System.Action<string>? onChanged = null)
    {
        _info = info;
        _onChanged = onChanged;

        AddSecureWarning();

        // The account this PC is signed in to, else the name the Sign in dialog remembered, if any; it can be changed here.
        Username = signedInName ?? (info.RememberUsername ? info.Username ?? string.Empty : string.Empty);
    }

    public static ValidationResult? ValidateConfirmPassword(string confirmPassword, ValidationContext context)
    {
        if (context.ObjectInstance is not ChangePassword dialog)
            throw new InvalidOperationException();

        // Not through App.GetText, so this can be checked without the app running (Launcher.Tests); same wording as
        // Text.Register.ConfirmPassword.Error.
        return dialog.NewPassword.Equals(confirmPassword) ? ValidationResult.Success : new ValidationResult(PasswordsDoNotMatch);
    }

    public static ValidationResult? ValidateDiffersFromOldPassword(string newPassword, ValidationContext context)
    {
        if (context.ObjectInstance is not ChangePassword dialog)
            throw new InvalidOperationException();

        // The server refuses it too; saying so here spares the round trip.
        return dialog.OldPassword.Length > 0 && dialog.OldPassword.Equals(newPassword) ? new ValidationResult(MustDiffer) : ValidationResult.Success;
    }

    internal const string PasswordsDoNotMatch = "Passwords do not match.";
    internal const string MustDiffer = "The new password must be different from the old one.";

    public override async Task<bool> ProcessAsync()
    {
        ProgressDescription = App.GetText("Text.ChangePassword.Loading");

        using var httpClient = HttpHelper.CreateWebApiHttpClient();

        var result = await WebApiClient.ChangePasswordAsync(httpClient, _info.WebApiUrl, Username, OldPassword, NewPassword);

        if (result.Status != WebApiStatus.Ok)
        {
            // The status only, never what was typed.
            _logger.Warn("Password change failed for server '{Name}': {Status} (HTTP {HttpStatus}).", _info.Name, result.Status, (int?)result.HttpStatus);

            App.AddNotification(WebApiMessages.DescribePasswordChange(result), true);

            // A wrong old password is typed again; a new password the server refused, or a connection that dropped, is kept
            // so that it can be fixed or sent again.
            if (result.Status == WebApiStatus.WrongCredentials)
                OldPassword = string.Empty;

            return false;
        }

        _onChanged?.Invoke(Username);

        ClearPasswords();

        App.AddNotification(App.GetText("Text.ChangePassword.Success"));

        return true;
    }

    /// <summary>All three fields, once the password is changed.</summary>
    internal void ClearPasswords()
    {
        OldPassword = string.Empty;
        NewPassword = string.Empty;
        ConfirmPassword = string.Empty;
    }

    private void AddSecureWarning()
    {
        if (!TransportPolicy.IsAllowed(_info.WebApiUrl))
            Warning = App.GetText("Text.WebApi.Insecure");
        else if (Uri.TryCreate(_info.WebApiUrl, UriKind.Absolute, out var webApiUrl) && webApiUrl.Scheme != Uri.UriSchemeHttps)
            Warning = App.GetText("Text.Server.LocalHttpWarning");
    }
}