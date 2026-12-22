using System;
using System.IO;
using System.Text.RegularExpressions;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Sanctuary.Game.Tests;

/// <summary>
/// A password change signs the account out everywhere. A game client that signed in before it keeps its connection to the
/// Login server, so the Login server asks whether the sign-in still stands (<c>LoginConnection.StillSignedIn</c>) before
/// it acts for that connection again. The handlers aren't unit-tested, so this reads their source: every handler that acts
/// for a signed-in account asks, before it reads or writes anything for it. What the question answers is tested with the
/// WebAPI's password change tests (<c>AccountSignIn</c>).
/// </summary>
[TestClass]
public class LoginSignInStillStandsTests
{
    private const string Ask = "if (!connection.StillSignedIn(dbContext))";

    private static string Read(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var file = Path.Combine(directory.FullName, Path.Combine(parts));

            if (File.Exists(file))
                return File.ReadAllText(file).Replace("\r\n", "\n");
        }

        throw new FileNotFoundException(Path.Combine(parts));
    }

    [TestMethod]
    [DataRow("CharacterLoginRequestHandler.cs", 2)]
    [DataRow("CharacterCreateRequestHandler.cs", 1)]
    [DataRow("CharacterDeleteRequestHandler.cs", 1)]
    [DataRow("CharacterSelectInfoRequestHandler.cs", 1)]
    public void EveryHandlerThatActsForASignedInAccountAsksFirst(string handler, int times)
    {
        var source = Read("Sanctuary.Login", "Handlers", handler);

        Assert.AreEqual(times, Regex.Matches(source, Regex.Escape(Ask)).Count, handler);

        // Asked as soon as the database is open, before anything is read or written for the account.
        var open = source.IndexOf("_dbContextFactory.CreateDbContext();", StringComparison.Ordinal);
        var ask = source.IndexOf(Ask, StringComparison.Ordinal);

        Assert.IsTrue(open > 0 && ask > open);
        Assert.IsFalse(source[open..ask].Contains("dbContext.", StringComparison.Ordinal), $"{handler} uses the database before it asks");
    }

    [TestMethod]
    public void SigningInKeepsThePasswordItWasMadeWith()
    {
        StringAssert.Contains(Read("Sanctuary.Login", "Handlers", "LoginRequestHandler.cs"),
            "connection.UserId = user.Id;\n        connection.PasswordAtSignIn = user.Password;");

        var connection = Read("Sanctuary.Login", "LoginConnection.cs");

        StringAssert.Contains(connection, "if (AccountSignIn.StillStands(dbContext, UserId, PasswordAtSignIn))\n            return true;");
        StringAssert.Contains(connection, "UserId = 0;\n        PasswordAtSignIn = null;\n\n        Disconnect();");
    }

    [TestMethod]
    public void NoOtherLoginHandlerActsForAnAccount()
    {
        // A new handler that uses connection.UserId must ask too: this fails until it is added to the list above.
        var folder = Path.GetDirectoryName(Path.GetFullPath(FindHandlers()))!;

        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.TopDirectoryOnly))
        {
            var source = File.ReadAllText(file);
            var name = Path.GetFileName(file);

            if (!source.Contains("connection.UserId", StringComparison.Ordinal) || name == "LoginRequestHandler.cs")
                continue;

            StringAssert.Contains(source, Ask, name);
        }
    }

    private static string FindHandlers()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var file = Path.Combine(directory.FullName, "Sanctuary.Login", "Handlers", "LoginRequestHandler.cs");

            if (File.Exists(file))
                return file;
        }

        throw new FileNotFoundException("Sanctuary.Login/Handlers");
    }
}
