using System.Threading.Tasks;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Launcher.ViewModels;

public partial class Popup : ObservableValidator
{
    // A popup's fields and buttons come from its view, which Views/Main.axaml picks by the popup's type.

    /// <summary>The dialog's title, drawn by the shared dialog frame in Views/Main.axaml.</summary>
    public virtual string Title => string.Empty;

    /// <summary>An optional line under the title.</summary>
    public virtual string? Subtitle => null;

    public bool HasSubtitle => !string.IsNullOrEmpty(Subtitle);

    /// <summary>The dialog panel's width (HANDOFF section 2: 420, or 460 for Add a server).</summary>
    public virtual double DialogWidth => 420;

    [ObservableProperty]
    public bool inProgress;

    [ObservableProperty]
    public string? progressDescription;

    [RelayCommand]
    public void Confirm() => App.ProcessPopup();

    [RelayCommand]
    public void Cancel() => App.CancelPopup();

    public virtual bool Validate()
    {
        ValidateAllProperties();

        return !HasErrors;
    }

    public virtual Task<bool> ProcessAsync()
    {
        return Task.FromResult(true);
    }
}