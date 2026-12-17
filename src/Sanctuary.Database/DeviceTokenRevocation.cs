using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.EntityFrameworkCore;

namespace Sanctuary.Database;

/// <summary>
/// Signs an account out of every PC: revokes all its device tokens (<c>docs/webapi.md</c>, "Device tokens"). Here, not in
/// WebAPI, because the game servers need it too: a ban is set in game, and a banned account's saved sign-ins must not
/// start working again when the ban ends.
/// </summary>
public static class DeviceTokenRevocation
{
    /// <param name="utcNow">Token times are UTC <see cref="DateTime"/>s (see <see cref="Entities.DbDeviceToken"/>).</param>
    /// <returns>How many tokens were revoked.</returns>
    public static int RevokeAll(DatabaseContext dbContext, ulong userId, DateTime utcNow)
    {
        return dbContext.DeviceTokens
            .Where(x => x.UserId == userId && x.RevokedAt == null)
            .ExecuteUpdate(x => x.SetProperty(t => t.RevokedAt, (DateTime?)utcNow));
    }

    /// <inheritdoc cref="RevokeAll"/>
    public static Task<int> RevokeAllAsync(DatabaseContext dbContext, ulong userId, DateTime utcNow, CancellationToken cancellationToken)
    {
        return dbContext.DeviceTokens
            .Where(x => x.UserId == userId && x.RevokedAt == null)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.RevokedAt, (DateTime?)utcNow), cancellationToken);
    }
}
