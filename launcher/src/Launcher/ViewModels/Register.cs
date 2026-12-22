using System;
using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Launcher.Helpers;

using NLog;

namespace Launcher.ViewModels;

public partial class Register : PasswordPopup
{
    private readonly Server _server;
    private readonly Logger _logger = LogManager.GetCurrentClassLogger();

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required(ErrorMessage = "Username is required.")]
    [StringLength(50, MinimumLength = 3, ErrorMessage = "Username must be between 3 and 50 characters long.")]
    [RegularExpression(@"^[a-zA-Z0-9_.]+$", ErrorMessage = "Username can only contain letters, numbers, underscores, and dots.")]
    private string username = string.Empty;

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required(ErrorMessage = "Password is required.")]
    [NotifyPropertyChangedFor(nameof(ConfirmPassword))]
    [StringLength(PasswordRules.MaxLength, MinimumLength = PasswordRules.MinLength, ErrorMessage = PasswordRules.LengthMessage)]
    [RegularExpression(PasswordRules.AsciiPattern, ErrorMessage = PasswordRules.AsciiMessage)]
    private string password = string.Empty;

    [Required]
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(Register), nameof(ValidateConfirmPassword))]
    private string confirmPassword = string.Empty;

    [ObservableProperty]
    private string statusMessage = string.Empty;

    // Opened from the Sign in dialog (after Play's checks), or from the sidebar.
    private readonly bool _fromSignIn;

    public override string Title => App.GetText("Text.Lodge.Register.Title");

    public override string? Subtitle => App.GetText("Text.Lodge.Register.Subtitle", Target);

    public Register(Server server, bool fromSignIn = false) : base(server.Info)
    {
        _server = server;
        _fromSignIn = fromSignIn;
    }

    /// <summary>
    /// "Already registered? Sign in". From the Sign in dialog it goes straight back there, since Play's checks already
    /// ran. From the sidebar it signs in the only way the launcher can today: through Play.
    /// </summary>
    [RelayCommand]
    private void SignIn()
    {
        if (_fromSignIn)
        {
            App.ShowPopup(new Login(_server));
            return;
        }

        App.CancelPopup();
        _server.SignInCommand.Execute(null);
    }

    public static ValidationResult? ValidateConfirmPassword(string confirmPassword, ValidationContext context)
    {
        if (context.ObjectInstance is not Register register)
            throw new InvalidOperationException();

        if (!register.Password.Equals(confirmPassword))
            return new ValidationResult(App.GetText("Text.Register.ConfirmPassword.Error"));

        return ValidationResult.Success;
    }

    public override async Task<bool> ProcessAsync()
    {
        ProgressDescription = App.GetText("Text.Register.Loading");

        using var httpClient = HttpHelper.CreateWebApiHttpClient();

        var result = await WebApiClient.RegisterAsync(httpClient, WebApiUrl, Username, Password);

        if (result.Status != WebApiStatus.Ok)
        {
            _logger.Warn("Registration failed for server '{Name}': {Status} (HTTP {HttpStatus}).", _server.Info.Name, result.Status, (int?)result.HttpStatus);

            App.AddNotification(WebApiMessages.Describe(result, isLogin: false), true);

            if (result.Status == WebApiStatus.NameTaken)
                Username = string.Empty;

            return false;
        }

        Password = string.Empty;
        ConfirmPassword = string.Empty;

        App.AddNotification(App.GetText("Text.Register.Success"));

        return true;
    }
}