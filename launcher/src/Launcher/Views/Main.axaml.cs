using System;
using System.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Launcher.Views;

public partial class Main : Window
{
    public readonly ViewModels.Main ViewModel = new();

    public Main()
    {
        DataContext = ViewModel;

        InitializeComponent();

        // No hover fades, progress easing or dialog fades when the player turned animations off (Resources/Lodge.axaml).
        if (Helpers.ReducedMotion.IsRequested())
            Classes.Add("reduce-motion");

        // Clicking the server that is already selected checks its status again (there is no separate refresh button).
        // Tunnel, so this runs before the ListBox handles the press, while the old selection is still known.
        Realms.AddHandler(PointerPressedEvent, OnRealmPointerPressed, RoutingStrategies.Tunnel);
        Realms.AddHandler(KeyDownEvent, OnRealmKeyDown, RoutingStrategies.Tunnel);

        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ViewModels.Main.Popup))
                OnPopupChanged();
        };
    }

    // Dialogs (HANDOFF section 5): focus goes into the dialog when it opens, Tab stays inside it (the panel's
    // KeyboardNavigation.TabNavigation="Cycle"), and focus returns to whatever opened it when it closes. A dialog that
    // replaces another (Sign in to Register) keeps the original opener.
    private IInputElement? _focusBeforeDialog;
    private bool _dialogOpen;

    private void OnPopupChanged()
    {
        if (ViewModel.Popup is null)
        {
            _dialogOpen = false;

            if (_focusBeforeDialog is Control opener && opener.IsAttachedToVisualTree() && opener.IsEffectivelyEnabled && opener.IsEffectivelyVisible)
                opener.Focus(NavigationMethod.Tab);

            _focusBeforeDialog = null;
            return;
        }

        if (!_dialogOpen)
        {
            _focusBeforeDialog = FocusManager?.GetFocusedElement();
            _dialogOpen = true;
        }

        // After the dialog is laid out, and after any field's own autofocus has run.
        Dispatcher.UIThread.Post(FocusIntoDialog, DispatcherPriority.Loaded);
    }

    private void FocusIntoDialog()
    {
        var panel = this.GetVisualDescendants().OfType<Border>().FirstOrDefault(border => border.Name == "DialogPanel");
        if (panel is null)
            return;

        if (FocusManager?.GetFocusedElement() is Visual focused && panel.IsVisualAncestorOf(focused))
            return;

        panel.GetVisualDescendants()
            .OfType<InputElement>()
            .FirstOrDefault(element => element.Focusable && element.IsEffectivelyEnabled && element.IsEffectivelyVisible)
            ?.Focus(NavigationMethod.Tab);
    }

    private void OnRealmPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(Realms).Properties.IsLeftButtonPressed)
            RefreshIfAlreadySelected(e.Source);
    }

    private void OnRealmKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
            RefreshIfAlreadySelected(e.Source);
    }

    private void RefreshIfAlreadySelected(object? source)
    {
        var item = (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);

        if (item?.DataContext is ViewModels.Server server
            && ReferenceEquals(server, ViewModel.ActiveServer)
            && server.RefreshCommand.CanExecute(null))
        {
            server.RefreshCommand.Execute(null);
        }
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        ViewModel.OnLoad();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (ViewModel.Servers.Any(s => s.IsDownloading))
        {
            e.Cancel = true;
            App.AddNotification(App.GetText("Text.Downloading.OnClose"), true);
        }
        else
        {
            // Cancels the sign-ins this launcher holds in memory, so they don't count towards the server's limit of PCs
            // until they expire. Waits a few seconds at most.
            ViewModel.SignOutAllOnExit(TimeSpan.FromSeconds(3));

            base.OnClosing(e);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            App.CancelPopup();
            e.Handled = true;

            return;
        }

        if (e.Key == Key.Enter && ViewModel.Popup is { InProgress: false } popup)
        {
            OnDialogEnter(popup, e);

            if (e.Handled)
                return;
        }

        base.OnKeyDown(e);
    }

    // Enter in a dialog: on a button (Cancel, Close, Create an account...) it presses that button; anywhere else, a
    // field or the Remember checkbox, it submits the dialog. The submit buttons used to carry HotKey="Enter", which
    // fired from anywhere in the window, so Enter on Cancel or Close submitted instead (Nate's check of #153, 2026-12-14).
    // Only Enter that nothing inside the dialog handled gets here.
    private void OnDialogEnter(ViewModels.Popup popup, KeyEventArgs e)
    {
        if (e.Source is not Visual source
            || this.GetVisualDescendants().OfType<Border>().FirstOrDefault(border => border.Name == "DialogPanel") is not { } panel
            || !panel.IsVisualAncestorOf(source))
        {
            return;
        }

        // A checkbox is a button too (ToggleButton), but Enter on Remember should sign in, not do nothing.
        if (source.FindAncestorOfType<Button>(includeSelf: true) is { } button and not ToggleButton)
        {
            if (button.IsEffectivelyEnabled && button.Command?.CanExecute(button.CommandParameter) == true)
                button.Command.Execute(button.CommandParameter);
        }
        else if (popup.ConfirmCommand.CanExecute(null))
        {
            popup.ConfirmCommand.Execute(null);
        }

        e.Handled = true;
    }
}
