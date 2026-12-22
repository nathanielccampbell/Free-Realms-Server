using System.Linq;

namespace Sanctuary.Database;

/// <summary>
/// Whether a sign-in made earlier still stands. A password change (or a staff reset) signs the account out everywhere, and
/// a game client that signed in before it holds no token or session to revoke: its connection to the Login server just
/// stays open. So the Login server keeps the password hash the account had at sign-in and asks this before it acts for
/// that connection again.
/// </summary>
public static class AccountSignIn
{
    /// <param name="passwordAtSignIn">The account's stored password hash when the connection signed in.</param>
    public static bool StillStands(DatabaseContext dbContext, ulong userId, string? passwordAtSignIn)
    {
        if (userId == 0 || passwordAtSignIn is null)
            return false;

        // Read and compared here, exactly: the database would compare the hashes loosely (its collation ignores case).
        var password = dbContext.Users
            .Where(x => x.Id == userId)
            .Select(x => x.Password)
            .FirstOrDefault();

        return string.Equals(password, passwordAtSignIn, System.StringComparison.Ordinal);
    }
}
