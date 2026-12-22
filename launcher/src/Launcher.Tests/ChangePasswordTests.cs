using System.Collections.Generic;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Launcher.Helpers;
using Launcher.Models;
using Launcher.ViewModels;

namespace Launcher.Tests;

/// <summary>
/// The Change password dialog's checks, which run before anything is sent: the same rules and messages as Create account
/// (<see cref="PasswordRules"/>), plus the confirm field and "not the old password". Built over an https server, so that
/// nothing here needs the running app (the insecure-address warning does).
/// </summary>
[TestClass]
public sealed class ChangePasswordTests
{
    private static ServerInfo Info(bool remember = true, string? username = "nate") => new()
    {
        Url = "https://play.example.com",
        Name = "Example",
        Description = string.Empty,
        WebApiUrl = "https://play.example.com",
        LoginServer = "play.example.com:20042",
        SavePath = "Servers\\Example",
        RememberUsername = remember,
        Username = username
    };

    private static ChangePassword Dialog(string old = "old-pass", string password = "new-pass", string? confirm = null)
    {
        var dialog = new ChangePassword(Info())
        {
            OldPassword = old,
            NewPassword = password
        };

        dialog.ConfirmPassword = confirm ?? password;

        return dialog;
    }

    private static string[] Errors(ChangePassword dialog, string property)
        => dialog.GetErrors(property).Select(x => x.ErrorMessage ?? string.Empty).ToArray();

    [TestMethod]
    public void Good_entries_are_valid()
    {
        var dialog = Dialog();

        Assert.IsTrue(dialog.Validate());
        Assert.IsFalse(dialog.HasErrors);
    }

    [TestMethod]
    public void An_address_that_changes_while_the_dialog_is_open_is_shown_before_anything_is_sent_to_it()
    {
        // The same for Sign in and Create an account (PasswordPopup), which need the running app.
        var info = Info();
        var dialog = new ChangePassword(info) { OldPassword = "old-pass", NewPassword = "new-pass", ConfirmPassword = "new-pass" };
        var redrawn = new List<string?>();

        Assert.AreEqual("Example (play.example.com)", dialog.Target);

        // A manifest refresh lands while the player types.
        dialog.PropertyChanged += (_, change) => redrawn.Add(change.PropertyName);
        info.WebApiUrl = "https://elsewhere.example";

        Assert.IsFalse(dialog.Validate(), "sent to an address the player never saw");
        Assert.AreEqual("Example (elsewhere.example)", dialog.Target);
        Assert.AreEqual(PasswordPopup.AddressChanged, dialog.Warning);
        CollectionAssert.Contains(redrawn, nameof(ChangePassword.Subtitle));

        Assert.IsTrue(dialog.Validate(), "the player has seen it now");
    }

    [TestMethod]
    public void The_remembered_username_is_filled_in_and_a_forgotten_one_is_not()
    {
        Assert.AreEqual("nate", new ChangePassword(Info()).Username);
        Assert.AreEqual(string.Empty, new ChangePassword(Info(remember: false)).Username);
        Assert.AreEqual(string.Empty, new ChangePassword(Info(username: null)).Username);
    }

    [TestMethod]
    public void Nothing_filled_in_is_refused_field_by_field()
    {
        var dialog = new ChangePassword(Info(remember: false));

        Assert.IsFalse(dialog.Validate());

        CollectionAssert.Contains(Errors(dialog, nameof(ChangePassword.Username)), "Username is required.");
        CollectionAssert.Contains(Errors(dialog, nameof(ChangePassword.OldPassword)), "Old password is required.");
        CollectionAssert.Contains(Errors(dialog, nameof(ChangePassword.NewPassword)), "New password is required.");
        Assert.IsNotEmpty(Errors(dialog, nameof(ChangePassword.ConfirmPassword)));
    }

    [TestMethod]
    [DataRow("short")]
    [DataRow("12345")]
    public void A_new_password_under_six_characters_gets_registrations_message(string password)
    {
        var dialog = Dialog(password: password);

        Assert.IsFalse(dialog.Validate());
        CollectionAssert.Contains(Errors(dialog, nameof(ChangePassword.NewPassword)), "Password must be between 6 and 100 characters long.");
    }

    [TestMethod]
    public void The_longest_allowed_password_is_valid_and_one_more_is_not()
    {
        Assert.IsTrue(Dialog(password: new string('a', 100)).Validate());

        var tooLong = Dialog(password: new string('a', 101));

        Assert.IsFalse(tooLong.Validate());
        CollectionAssert.Contains(Errors(tooLong, nameof(ChangePassword.NewPassword)), "Password must be between 6 and 100 characters long.");
    }

    [TestMethod]
    [DataRow("caf\u00e9-password")]
    [DataRow("pass word \u2603")]
    public void A_new_password_with_non_ascii_characters_gets_registrations_message(string password)
    {
        var dialog = Dialog(password: password);

        Assert.IsFalse(dialog.Validate());
        CollectionAssert.Contains(Errors(dialog, nameof(ChangePassword.NewPassword)), "Password can only contain ASCII characters.");
    }

    [TestMethod]
    public void The_old_password_is_not_held_to_the_new_password_rules()
    {
        // Accounts made by other tools may have shorter or accented passwords; the server accepts any old one up to 100.
        Assert.IsTrue(Dialog(old: "abc").Validate());
        Assert.IsTrue(Dialog(old: "caf\u00e9").Validate());

        var tooLong = Dialog(old: new string('a', 101));

        Assert.IsFalse(tooLong.Validate());
        Assert.IsNotEmpty(Errors(tooLong, nameof(ChangePassword.OldPassword)));
    }

    [TestMethod]
    public void The_confirmation_must_match()
    {
        var dialog = Dialog(confirm: "new-pass-typo");

        Assert.IsFalse(dialog.Validate());
        CollectionAssert.Contains(Errors(dialog, nameof(ChangePassword.ConfirmPassword)), ChangePassword.PasswordsDoNotMatch);
    }

    [TestMethod]
    public void The_confirmation_is_compared_exactly()
    {
        Assert.IsFalse(Dialog(password: "new-pass", confirm: "New-pass").Validate());
        Assert.IsFalse(Dialog(password: "new-pass", confirm: "new-pass ").Validate());
    }

    [TestMethod]
    public void The_new_password_must_differ_from_the_old_one()
    {
        var dialog = Dialog(old: "same-pass", password: "same-pass");

        Assert.IsFalse(dialog.Validate());
        CollectionAssert.Contains(Errors(dialog, nameof(ChangePassword.NewPassword)), ChangePassword.MustDiffer);
    }

    [TestMethod]
    public void Clearing_after_a_change_empties_all_three_fields()
    {
        var dialog = Dialog();

        dialog.ClearPasswords();

        Assert.AreEqual(string.Empty, dialog.OldPassword);
        Assert.AreEqual(string.Empty, dialog.NewPassword);
        Assert.AreEqual(string.Empty, dialog.ConfirmPassword);
    }
}
