using System;
using System.Buffers.Text;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using Sanctuary.Database;
using Sanctuary.Database.Entities;
using Sanctuary.WebAPI.Endpoints;
using Sanctuary.WebAPI.Options;

namespace Sanctuary.WebAPI.Security;

public enum DeviceTokenExchangeStatus
{
    /// <summary>Unknown, malformed, expired, revoked or reused. The caller is never told which.</summary>
    Refused,

    /// <summary>The token is good but the account is banned. Nothing was replaced, and the account is signed out on every PC.</summary>
    Banned,

    /// <summary>
    /// The token is good, but its sign-in has traded tokens as often as it may for now
    /// (<see cref="DeviceTokenOptions.MaxFamilyTokens"/>). Nothing was replaced: the token works again later.
    /// </summary>
    TooMany,

    Exchanged
}

/// <summary>The outcome of <see cref="DeviceTokenStore.ExchangeAsync"/>. Everything but the status is set only on success.</summary>
public sealed record DeviceTokenExchange(DeviceTokenExchangeStatus Status)
{
    public static readonly DeviceTokenExchange Refused = new(DeviceTokenExchangeStatus.Refused);
    public static readonly DeviceTokenExchange Banned = new(DeviceTokenExchangeStatus.Banned);

    /// <summary>For <see cref="DeviceTokenExchangeStatus.TooMany"/>: how long until the family has room again.</summary>
    public TimeSpan RetryAfter { get; init; }

    public ulong UserId { get; init; }
    public string Username { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;

    /// <summary>The replacement token. A credential: it goes into the JSON answer and nowhere else.</summary>
    public string DeviceToken { get; init; } = string.Empty;
}

/// <summary>
/// Device tokens: a per-PC sign-in key that <c>/login</c> issues and <c>/session</c> trades for a game session
/// (<c>docs/webapi.md</c>, "Device tokens").
/// <list type="bullet">
/// <item>A token is 32 random bytes. Only its SHA-256 is stored, and a token is found by that hash on a unique
/// index, never by comparing secrets in code.</item>
/// <item>Every exchange replaces the token. The chain of replacements from one typed password is a family, and
/// revoking is always by family.</item>
/// <item>A token that comes back after it was replaced means two parties hold the chain, so the whole family is
/// revoked. The one exception is a single retry shortly after the exchange, for a launcher whose answer got
/// lost, and only while the replacement has never been used.</item>
/// <item>A replaced token is remembered for at least <see cref="DeviceTokenOptions.ReplacedRetention"/> after it was
/// replaced, then forgotten at the next purge (<see cref="PurgeAsync"/>): from then on it is an unknown token, refused
/// without revoking anything.
/// One sign-in holds at most <see cref="DeviceTokenOptions.MaxFamilyTokens"/> tokens, so the table is bounded by
/// what the request limits let through in that time.</item>
/// </list>
/// Nothing here logs a token or its hash. Log lines carry the family id.
/// </summary>
public sealed class DeviceTokenStore
{
    /// <summary>32 bytes as base64url, with no padding.</summary>
    public const int TokenLength = 43;

    public const int MaxLabelLength = 40;

    private const int TokenBytes = 32;

    private readonly IDbContextFactory<DatabaseContext> _dbContextFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public DeviceTokenStore(IDbContextFactory<DatabaseContext> dbContextFactory, TimeProvider timeProvider, ILogger<DeviceTokenStore> logger)
    {
        _dbContextFactory = dbContextFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public static bool TryParseKind(string? device, out DeviceTokenKind kind)
    {
        switch (device)
        {
            case "memory":
                kind = DeviceTokenKind.Memory;
                return true;
            case "saved":
                kind = DeviceTokenKind.Saved;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>
    /// A new family for a login that just checked the password. The caller adds the row to its own context, so it
    /// is saved together with the session, and then calls <see cref="EnforceCapAsync"/>.
    /// </summary>
    public DbDeviceToken Create(ulong userId, DeviceTokenKind kind, string? label, DeviceTokenOptions options, out string token)
    {
        var now = UtcNow();
        var absoluteExpires = now + (kind == DeviceTokenKind.Saved ? options.SavedAbsoluteLifetime : options.MemoryLifetime);

        token = NewToken(out var hash);

        return new DbDeviceToken
        {
            UserId = userId,
            TokenHash = hash,
            FamilyId = Guid.NewGuid(),
            Kind = kind,
            Created = now,
            IdleExpires = IdleExpiry(kind, now, absoluteExpires, options),
            AbsoluteExpires = absoluteExpires,
            Label = CleanLabel(label)
        };
    }

    /// <summary>
    /// Keeps an account to <see cref="DeviceTokenOptions.MaxPerAccount"/> signed-in PCs by revoking the families
    /// that have gone unused longest. A family was last used when its current token was issued.
    /// </summary>
    public async Task EnforceCapAsync(DatabaseContext dbContext, ulong userId, DeviceTokenOptions options, CancellationToken cancellationToken)
    {
        var now = UtcNow();

        // One account's current tokens: a handful of rows. Sorted here, as Sqlite can't order by an unsigned id.
        var current = await dbContext.DeviceTokens
            .AsNoTracking()
            .Where(x => x.UserId == userId && x.RevokedAt == null && x.ReplacedById == null && x.IdleExpires > now && x.AbsoluteExpires > now)
            .Select(x => new { x.Id, x.FamilyId, x.Created })
            .ToListAsync(cancellationToken);

        var surplus = current
            .OrderByDescending(x => x.Created)
            .ThenByDescending(x => x.Id)
            .Skip(Math.Max(1, options.MaxPerAccount));

        foreach (var token in surplus)
        {
            await RevokeFamilyAsync(dbContext, token.FamilyId, now, cancellationToken);

            _logger.LogInformation("Device token family revoked, the account has more than {Max} signed-in PCs. ( Family: {FamilyId}, User: {UserId} )",
                options.MaxPerAccount, token.FamilyId, userId);
        }
    }

    /// <summary>
    /// Trades a token for a game session and its replacement. Writes <c>Users.Session</c> exactly as
    /// <c>/login</c> does, so the Login server can't tell the two apart.
    /// </summary>
    public async Task<DeviceTokenExchange> ExchangeAsync(string? token, DeviceTokenOptions options, string address, CancellationToken cancellationToken)
    {
        if (!TryHash(token, out var hash))
        {
            _logger.LogInformation("Device token refused, malformed. ( Address: {Address} )", address);

            return DeviceTokenExchange.Refused;
        }

        await using var strategyContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyContext.Database.CreateExecutionStrategy();

        // A call that loses the race to replace a token is judged again, as what it has become. It can lose twice: to the
        // exchange, and then to the one allowed retry. By then the token was replaced twice over, so the third look always
        // finds a reuse, and the family is revoked. Two looks would refuse the call and leave the family working.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var exchange = await strategy.ExecuteAsync(
                ct => ExchangeOnceAsync(hash, options, address, ct),
                cancellationToken);

            if (exchange is not null)
                return exchange;
        }

        _logger.LogWarning("Device token refused, it kept being replaced by other requests. ( Address: {Address} )", address);

        return DeviceTokenExchange.Refused;
    }

    /// <summary>One attempt, in one transaction. Null means another request replaced the token first: nothing was written.</summary>
    private async Task<DeviceTokenExchange?> ExchangeOnceAsync(byte[] hash, DeviceTokenOptions options, string address, CancellationToken cancellationToken)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var presented = await dbContext.DeviceTokens
            .Include(x => x.User)
            .FirstOrDefaultAsync(x => x.TokenHash == hash, cancellationToken);

        if (presented is null)
        {
            _logger.LogInformation("Device token refused, unknown. ( Address: {Address} )", address);

            return DeviceTokenExchange.Refused;
        }

        if (presented.RevokedAt is not null)
        {
            _logger.LogInformation("Device token refused, revoked. ( Family: {FamilyId}, User: {UserId}, Address: {Address} )",
                presented.FamilyId, presented.UserId, address);

            return DeviceTokenExchange.Refused;
        }

        var now = UtcNow();

        // The token this exchange replaces: the one presented, or, for the one allowed retry, the replacement
        // whose answer never arrived.
        var current = presented;

        if (presented.ReplacedById is { } replacedById)
        {
            var successor = await dbContext.DeviceTokens.FirstOrDefaultAsync(x => x.Id == replacedById, cancellationToken);

            if (!MayRetry(presented, successor, now, options))
            {
                await RevokeFamilyAsync(dbContext, presented.FamilyId, now, cancellationToken);

                // Two parties hold the chain, and one of them may just have been given a game session: that goes too.
                var reusedBy = presented.UserId;

                await dbContext.Users
                    .Where(x => x.Id == reusedBy)
                    .ExecuteUpdateAsync(x => x
                        .SetProperty(u => u.Session, (string?)null)
                        .SetProperty(u => u.SessionCreated, (DateTimeOffset?)null), cancellationToken);

                await transaction.CommitAsync(cancellationToken);

                _logger.LogWarning("Device token reused after it was replaced, so its whole family is revoked. ( Family: {FamilyId}, User: {UserId}, Address: {Address} )",
                    presented.FamilyId, presented.UserId, address);

                return DeviceTokenExchange.Refused;
            }

            current = successor!;
        }

        if (now >= current.IdleExpires || now >= current.AbsoluteExpires)
        {
            _logger.LogInformation("Device token refused, expired. ( Family: {FamilyId}, User: {UserId}, Address: {Address} )",
                current.FamilyId, current.UserId, address);

            return DeviceTokenExchange.Refused;
        }

        var user = presented.User;

        if (AuthEndpoints.IsBanned(user))
        {
            // A ban signs the account out of every PC, so that nothing here works again by itself when it ends. Staff
            // do this when they set the ban; this covers one set any other way.
            await DeviceTokenRevocation.RevokeAllAsync(dbContext, user.Id, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            _logger.LogWarning("Device token refused, account is banned; it is signed out on every PC. ( Family: {FamilyId}, User: {UserId} )", current.FamilyId, current.UserId);

            return DeviceTokenExchange.Banned;
        }

        // A token from before a ban ended doesn't outlive the ban. Staff sign the account out when they set one; this
        // catches a ban that was set some other way and ran out before anyone tried a token (the game servers clear
        // an expired ban at the next game login, so this is the last moment it can be seen).
        if (user.LockedUntil is { } bannedUntil && current.Created <= bannedUntil.UtcDateTime)
        {
            await DeviceTokenRevocation.RevokeAllAsync(dbContext, user.Id, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            _logger.LogWarning("Device token refused, it is from before a ban that has ended; the account is signed out on every PC. ( Family: {FamilyId}, User: {UserId} )",
                current.FamilyId, current.UserId);

            return DeviceTokenExchange.Refused;
        }

        // One sign-in holds at most so many tokens: its current one and the replaced ones still remembered. A PC that
        // has traded its token that often within ReplacedRetention waits, with its token untouched. Rows the purge
        // hasn't reached yet don't count, so this never depends on the purge having run.
        var replacedBefore = ReplacedBefore(now, options);
        var familyId = current.FamilyId;

        var remembered = await dbContext.DeviceTokens
            .AsNoTracking()
            .Where(x => x.FamilyId == familyId && x.ReplacedById != null && (x.LastUsed != null ? x.LastUsed > replacedBefore : x.Created > replacedBefore))
            .Select(x => new { x.LastUsed, x.Created })
            .Take(options.MaxFamilyTokens)
            .ToListAsync(cancellationToken);

        if (remembered.Count + 1 >= options.MaxFamilyTokens)
        {
            // Room again when the oldest of them is forgotten.
            var oldest = remembered.Min(x => x.LastUsed ?? x.Created);
            var retryAfter = oldest + options.ReplacedRetention - now;

            _logger.LogWarning("Device token not exchanged, its sign-in holds the most tokens it may ({Max}); room again in {RetryAfter}. ( Family: {FamilyId}, User: {UserId}, Address: {Address} )",
                options.MaxFamilyTokens, retryAfter, current.FamilyId, current.UserId, address);

            return new DeviceTokenExchange(DeviceTokenExchangeStatus.TooMany) { RetryAfter = retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromSeconds(1) };
        }

        var token = NewToken(out var newHash);

        var next = new DbDeviceToken
        {
            UserId = current.UserId,
            TokenHash = newHash,
            FamilyId = current.FamilyId,
            Kind = current.Kind,
            Created = now,
            IdleExpires = IdleExpiry(current.Kind, now, current.AbsoluteExpires, options),
            AbsoluteExpires = current.AbsoluteExpires,
            Label = current.Label
        };

        dbContext.DeviceTokens.Add(next);

        AuthEndpoints.StartSession(user);

        await dbContext.SaveChangesAsync(cancellationToken);

        // Conditional, so that of two requests with the same token only one can win, and a family that was revoked
        // in the meantime can't get a live token back. The loser's insert and session are rolled back.
        var currentId = current.Id;
        var nextId = next.Id;

        var claimed = ReferenceEquals(current, presented)
            ? await dbContext.DeviceTokens
                .Where(x => x.Id == currentId && x.ReplacedById == null && x.RevokedAt == null)
                .ExecuteUpdateAsync(x => x
                    .SetProperty(t => t.ReplacedById, (ulong?)nextId)
                    .SetProperty(t => t.LastUsed, (DateTime?)now), cancellationToken)
            // The retry: the lost replacement is replaced in turn and stays marked as never used. Presenting
            // either it or the retried token again is then a reuse.
            : await dbContext.DeviceTokens
                .Where(x => x.Id == currentId && x.ReplacedById == null && x.RevokedAt == null && x.LastUsed == null)
                .ExecuteUpdateAsync(x => x
                    .SetProperty(t => t.ReplacedById, (ulong?)nextId), cancellationToken);

        if (claimed != 1)
        {
            await transaction.RollbackAsync(cancellationToken);

            return null;
        }

        await transaction.CommitAsync(cancellationToken);

        _logger.LogInformation("Device token exchanged for a session. ( Family: {FamilyId}, User: {UserId}, Address: {Address} )",
            next.FamilyId, next.UserId, address);

        return new DeviceTokenExchange(DeviceTokenExchangeStatus.Exchanged)
        {
            UserId = user.Id,
            Username = user.Username,
            SessionId = user.Session!,
            DeviceToken = token
        };
    }

    /// <summary>
    /// Whether a token that was already replaced may be exchanged once more: only within the retry window of its
    /// own exchange, and only while its replacement is untouched (never exchanged, never itself replaced).
    /// </summary>
    private static bool MayRetry(DbDeviceToken presented, DbDeviceToken? successor, DateTime now, DeviceTokenOptions options)
    {
        return successor is not null
            && successor.FamilyId == presented.FamilyId
            && successor.ReplacedById is null
            && successor.RevokedAt is null
            && successor.LastUsed is null
            && presented.LastUsed is { } exchangedAt
            && options.RetryWindow > TimeSpan.Zero
            && now - exchangedAt <= options.RetryWindow;
    }

    /// <summary>
    /// Signs an account out of every PC. For a password sign-in that asks for it, and for a banned account, whose
    /// saved sign-ins must not work again by themselves when the ban ends.
    /// </summary>
    public async Task<int> RevokeAllAsync(DatabaseContext dbContext, ulong userId, string why, CancellationToken cancellationToken)
    {
        var revoked = await DeviceTokenRevocation.RevokeAllAsync(dbContext, userId, UtcNow(), cancellationToken);

        if (revoked > 0)
            _logger.LogInformation("Signed out on every PC, {Why}. ( User: {UserId}, Tokens: {Count} )", why, userId, revoked);

        return revoked;
    }

    /// <summary>
    /// Signs out. Any token of a family revokes that family, which is no more than presenting an old token to
    /// <c>/session</c> does. <paramref name="everywhere"/> revokes every family of the account, and only a token
    /// that still works may ask for that.
    /// </summary>
    public async Task RevokeAsync(string? token, bool everywhere, string address, CancellationToken cancellationToken)
    {
        if (!TryHash(token, out var hash))
            return;

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        var presented = await dbContext.DeviceTokens
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.TokenHash == hash, cancellationToken);

        if (presented is null)
            return;

        var now = UtcNow();

        var works = presented.RevokedAt is null
            && presented.ReplacedById is null
            && now < presented.IdleExpires
            && now < presented.AbsoluteExpires;

        if (everywhere && works)
        {
            var userId = presented.UserId;

            await DeviceTokenRevocation.RevokeAllAsync(dbContext, userId, now, cancellationToken);

            _logger.LogInformation("Signed out on every PC. ( Family: {FamilyId}, User: {UserId}, Address: {Address} )", presented.FamilyId, userId, address);

            return;
        }

        if (await RevokeFamilyAsync(dbContext, presented.FamilyId, now, cancellationToken) > 0)
            _logger.LogInformation("Signed out. ( Family: {FamilyId}, User: {UserId}, Address: {Address} )", presented.FamilyId, presented.UserId, address);
    }

    /// <summary>Tokens deleted by one statement of <see cref="PurgeAsync"/>.</summary>
    public const int PurgeBatchSize = 500;

    /// <summary>The most one <see cref="PurgeAsync"/> run deletes. The next run goes on from there.</summary>
    public const int PurgeMaxPerRun = 200_000;

    /// <summary>
    /// Deletes tokens that are no longer needed: revoked ones, whole families past their absolute expiry, current
    /// tokens that idled out, and replaced tokens <see cref="DeviceTokenOptions.ReplacedRetention"/> after they were
    /// replaced. Until then a replaced token is kept, so that an old stolen copy still revokes the family when it
    /// turns up.
    /// <para>
    /// In small batches: the ids are found by a plain read, which takes no locks, and each delete names its rows by
    /// primary key, so it locks only those. One statement over the whole table would hold every row it read until
    /// it finished, and every sign-in and exchange would wait for it.
    /// </para>
    /// </summary>
    public async Task<int> PurgeAsync(DeviceTokenOptions options, CancellationToken cancellationToken)
    {
        var now = UtcNow();
        var replacedBefore = ReplacedBefore(now, options);
        var deleted = 0;

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        while (deleted < PurgeMaxPerRun)
        {
            // A replaced token was replaced when it was last used. The one a retry gave up on was never used: it was
            // replaced within the retry window of being issued.
            var ids = await dbContext.DeviceTokens
                .AsNoTracking()
                .Where(x => x.RevokedAt != null
                    || x.AbsoluteExpires <= now
                    || (x.ReplacedById == null && x.IdleExpires <= now)
                    || (x.ReplacedById != null && (x.LastUsed != null ? x.LastUsed <= replacedBefore : x.Created <= replacedBefore)))
                .Select(x => x.Id)
                .Take(PurgeBatchSize)
                .ToListAsync(cancellationToken);

            if (ids.Count == 0)
                break;

            var batch = await dbContext.DeviceTokens
                .Where(x => ids.Contains(x.Id))
                .ExecuteDeleteAsync(cancellationToken);

            deleted += batch;

            // Fewer found than asked for: that was the last of them. None deleted: someone else is deleting them.
            if (ids.Count < PurgeBatchSize || batch == 0)
                break;
        }

        return deleted;
    }

    /// <summary>Revokes the one family a sign-in just made, when that sign-in turns out not to stand.</summary>
    public async Task RevokeSignInAsync(DatabaseContext dbContext, ulong userId, Guid familyId, string why, CancellationToken cancellationToken)
    {
        await RevokeFamilyAsync(dbContext, familyId, UtcNow(), cancellationToken);

        _logger.LogInformation("Device token family revoked, {Why}. ( Family: {FamilyId}, User: {UserId} )", why, familyId, userId);
    }

    private static Task<int> RevokeFamilyAsync(DatabaseContext dbContext, Guid familyId, DateTime now, CancellationToken cancellationToken)
    {
        return dbContext.DeviceTokens
            .Where(x => x.FamilyId == familyId && x.RevokedAt == null)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.RevokedAt, (DateTime?)now), cancellationToken);
    }

    /// <summary>Token times are UTC <see cref="DateTime"/>s (see <see cref="DbDeviceToken"/>).</summary>
    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    /// <summary>A token replaced at or before this time is no longer remembered.</summary>
    private static DateTime ReplacedBefore(DateTime now, DeviceTokenOptions options) =>
        options.ReplacedRetention < now - DateTime.MinValue ? now - options.ReplacedRetention : DateTime.MinValue;

    private static DateTime IdleExpiry(DeviceTokenKind kind, DateTime now, DateTime absoluteExpires, DeviceTokenOptions options)
    {
        var idleExpires = now + (kind == DeviceTokenKind.Saved ? options.SavedIdleLifetime : options.MemoryLifetime);

        return idleExpires < absoluteExpires ? idleExpires : absoluteExpires;
    }

    private static string NewToken(out byte[] hash)
    {
        Span<byte> bytes = stackalloc byte[TokenBytes];

        RandomNumberGenerator.Fill(bytes);

        var token = Base64Url.EncodeToString(bytes);

        hash = Hash(token);

        return token;
    }

    /// <summary>
    /// The hash a token is stored and looked up by. False for anything that isn't shaped like a token, which is
    /// then refused without a database query. The exact characters are hashed, so no second spelling of a token works.
    /// </summary>
    internal static bool TryHash(string? token, out byte[] hash)
    {
        hash = [];

        if (token is null || token.Length != TokenLength)
            return false;

        foreach (var character in token)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character != '-' && character != '_')
                return false;
        }

        hash = Hash(token);

        return true;
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));

    /// <summary>The label is the launcher's to choose, so it's stored without control characters, or not at all.</summary>
    private static string? CleanLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
            return null;

        var builder = new StringBuilder(label.Length);

        foreach (var character in label)
        {
            if (!char.IsControl(character))
                builder.Append(character);
        }

        var cleaned = builder.ToString().Trim();

        if (cleaned.Length > MaxLabelLength)
            cleaned = cleaned[..MaxLabelLength];

        return cleaned.Length == 0 ? null : cleaned;
    }
}
