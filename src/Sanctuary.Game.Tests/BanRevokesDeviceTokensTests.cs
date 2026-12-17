using System;
using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Sanctuary.Game.Tests;

/// <summary>
/// A ban signs the account out of every PC (<c>DeviceTokenRevocation</c>), so a saved sign-in doesn't work again by itself
/// when the ban ends. <c>ModChatCommand.Ban</c> needs players and a zone manager a test can't build, so this reads its
/// source; what the call does is tested with the WebAPI's device token tests.
/// </summary>
[TestClass]
public class BanRevokesDeviceTokensTests
{
    private static string ReadModCommand()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var file = Path.Combine(directory.FullName, "Sanctuary.Game", "ChatCommands", "ModChatCommand.cs");

            if (File.Exists(file))
                return File.ReadAllText(file).Replace("\r\n", "\n");
        }

        throw new FileNotFoundException("ModChatCommand.cs not found above the test output.");
    }

    [TestMethod]
    public void ABanRevokesTheAccountsDeviceTokensRightAfterItIsSet()
    {
        var source = ReadModCommand();

        var ban = source.IndexOf("private bool Ban(", StringComparison.Ordinal);
        var unban = source.IndexOf("private bool Unban(", StringComparison.Ordinal);

        Assert.IsTrue(ban > 0 && unban > ban);

        var body = source[ban..unban];
        var set = body.IndexOf(".SetProperty(u => u.LockedUntil, lockedUntil)", StringComparison.Ordinal);
        var revoke = body.IndexOf("TryRevokeDeviceTokens(dbContext, targetUserId)", StringComparison.Ordinal);
        var disconnect = body.IndexOf("targetPlayer.Disconnect()", StringComparison.Ordinal);

        Assert.IsTrue(set > 0, "the ban is set");
        Assert.IsTrue(revoke > set, "the account is signed out once the ban is set");
        Assert.IsTrue(disconnect > revoke, "and before anything else can fail");

        StringAssert.Contains(source, "DeviceTokenRevocation.RevokeAll(dbContext, userId, DateTime.UtcNow);");
    }

    [TestMethod]
    public void AFailedSignOutNeverUndoesTheBanAndIsSaid()
    {
        var source = ReadModCommand();

        // The sign-out is inside its own try, and what it returns is said, not thrown.
        var helper = source.IndexOf("private static string? TryRevokeDeviceTokens(", StringComparison.Ordinal);

        Assert.IsTrue(helper > 0);
        StringAssert.Contains(source[helper..], "catch (Exception exception)");
        StringAssert.Contains(source, "saved sign-ins NOT revoked ({signOutError})");
        StringAssert.Contains(source, "if (signOutError is not null)\n            ChatHelper.SendSystemMessage(invoker,");
    }
}
