using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MiniValidation;

using Sanctuary.Core.Helpers;
using Sanctuary.Database;
using Sanctuary.Database.Entities;
using Sanctuary.WebAPI.Models;
using Sanctuary.WebAPI.Options;
using Sanctuary.WebAPI.Security;

using BC = BCrypt.Net.BCrypt;

namespace Sanctuary.WebAPI.Endpoints;

public static class AuthEndpoints
{
    /// <summary>How much of a password bcrypt reads. Passwords are ASCII (registration's rule), so characters are bytes.</summary>
    private const int BcryptLength = 72;

    /// <summary>Login and register bodies are two short strings; nothing legitimate comes close.</summary>
    private const long MaxRequestBytes = 4 * 1024;

    private static ILogger _logger = null!;

    /// <summary>Checked when the username doesn't exist, so a missing account takes as long as a wrong password.</summary>
    private static readonly Lazy<string> _dummyPasswordHash = new(() => BC.HashPassword(Guid.NewGuid().ToString("N"), BC.GenerateSalt()));

    public static void MapAuthEndpoints(this WebApplication app)
    {
        var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();

        _logger = loggerFactory.CreateLogger(nameof(AuthEndpoints));

        app.MapPost("/login", LoginHandlerAsync)
            .RequireRateLimiting(RateLimiting.LoginPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));

        app.MapPost("/register", RegisterHandlerAsync)
            .RequireRateLimiting(RateLimiting.RegisterPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));

        // /login's own limit, not one beside it: both check a password, so together they get what /login gets.
        app.MapPost("/password", PasswordHandlerAsync)
            .RequireRateLimiting(RateLimiting.LoginPolicy)
            .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes));
    }

    private static async Task<IResult> LoginHandlerAsync(
        HttpContext context,
        LoginRequestModel request,
        CancellationToken cancellationToken,
        IOptionsSnapshot<WebAPIOptions> webAPIOptions,
        IDbContextFactory<DatabaseContext> dbContextFactory,
        LoginThrottle loginThrottle,
        PortraitUploadTokens portraitUploadTokens,
        DeviceTokenStore deviceTokens)
    {
        if (!MiniValidator.TryValidate(request, out var errors))
            return Results.ValidationProblem(errors);

        // Trailing spaces have always found the account (the database ignores them when it compares), and launchers
        // don't trim what was typed or remembered, so they are dropped here, once: the check, the lockout and the
        // lookup all see the same name.
        request.Username = AccountNames.TrimTrailingSpaces(request.Username);

        // Only a name registration accepts can be an account (AccountNames), so any other name is answered like an
        // unknown one, after as long, without looking it up.
        if (!AccountNames.IsValid(request.Username))
        {
            BC.Verify(request.Password, _dummyPasswordHash.Value);

            _logger.LogWarning("Login failed, not a name registration accepts: {Username}", PacketLog.Text(request.Username, 64));

            return Results.Unauthorized();
        }

        var options = webAPIOptions.Value;

        // A request with no "device" (every launcher before device tokens) takes none of the device token paths
        // below, and its answer is unchanged. With device tokens turned off, "device" and "label" are ignored.
        DeviceTokenKind? deviceKind = null;

        if (options.DeviceTokens.Enabled && request.Device is not null)
        {
            if (!DeviceTokenStore.TryParseKind(request.Device, out var kind))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["Device"] = ["Device must be \"memory\" or \"saved\"."] });

            if (request.Label?.Length > DeviceTokenStore.MaxLabelLength)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["Label"] = [$"Label must be at most {DeviceTokenStore.MaxLabelLength} characters long."] });

            deviceKind = kind;
        }

        var address = ClientAddress.GetKey(context);

        // Checked before the password, so a locked-out attacker learns nothing from further guesses.
        if (loginThrottle.GetRetryAfter(request.Username, address) is { } retryAfter)
        {
            _logger.LogWarning("Login refused, locked out for {RetryAfter}. ( Username: {Username}, Address: {Address} )", retryAfter, PacketLog.Text(request.Username, 64), address);

            context.Response.Headers.RetryAfter = RateLimiting.RetryAfterSeconds(retryAfter);

            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var dbUser = await dbContext.Users.FirstOrDefaultAsync(x => x.Username == request.Username, cancellationToken);

        if (dbUser is null)
        {
            BC.Verify(request.Password, _dummyPasswordHash.Value);

            loginThrottle.RecordFailure(request.Username, address);

            _logger.LogWarning("Login failed, user not found for username: {Username}", PacketLog.Text(request.Username, 64));

            return Results.Unauthorized();
        }

        if (!BC.Verify(request.Password, dbUser.Password))
        {
            loginThrottle.RecordFailure(request.Username, address);

            _logger.LogWarning("Login failed, invalid password for username: {Username}", PacketLog.Text(request.Username, 64));

            return Results.Unauthorized();
        }

        loginThrottle.RecordSuccess(request.Username, address);

        if (IsBanned(dbUser))
        {
            _logger.LogWarning("Login failed, account is banned for username: {Username}", PacketLog.Text(request.Username, 64));

            // A ban signs the account out of every PC, so no saved sign-in works again by itself when it ends.
            await deviceTokens.RevokeAllAsync(dbContext, dbUser.Id, "the account is banned", cancellationToken);

            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        // Asked for by whoever just typed the right password: every other PC's sign-in ends here, before this
        // login's own token (if it asks for one) is made.
        if (request.SignOutOthers)
        {
            // Not on the word of a password that was changed while it was being checked (the full check is below).
            if (!await dbContext.Users.AsNoTracking().AnyAsync(x => x.Id == dbUser.Id && x.Password == dbUser.Password, cancellationToken))
                return Results.Unauthorized();

            await deviceTokens.RevokeAllAsync(dbContext, dbUser.Id, "asked for at a password sign-in", cancellationToken);
        }

        // The hash the password was just checked against, to see below that it is still the account's.
        var checkedPassword = dbUser.Password;

        StartSession(dbUser);

        // Saved with the session, so a login never hands out a token that isn't stored.
        string? deviceToken = null;
        Guid? deviceFamily = null;

        if (deviceKind is not null)
        {
            var created = deviceTokens.Create(dbUser.Id, deviceKind.Value, request.Label, options.DeviceTokens, out deviceToken);

            deviceFamily = created.FamilyId;
            dbContext.DeviceTokens.Add(created);
        }

        if (await dbContext.SaveChangesAsync(cancellationToken) <= 0)
        {
            _logger.LogError("Failed to update session info for username: {Username}", dbUser.Username);

            return Results.InternalServerError();
        }

        // The account as it is now that the session and token are stored. A password change or a ban that landed
        // while this login was being answered signed the account out before they existed, so they are checked again:
        // what was just made must not outlive either. (Both write the account's row, as the save above did, so one of
        // the two always sees the other.)
        var now = await dbContext.Users
            .AsNoTracking()
            .Where(x => x.Id == dbUser.Id)
            .Select(x => new { x.Password, x.LockedUntil })
            .FirstOrDefaultAsync(cancellationToken);

        if (now is null || !string.Equals(now.Password, checkedPassword, StringComparison.Ordinal))
        {
            // Only the session this login stored: the account's owner may have signed in again since.
            var session = dbUser.Session;

            await dbContext.Users
                .Where(x => x.Id == dbUser.Id && x.Session == session)
                .ExecuteUpdateAsync(x => x
                    .SetProperty(u => u.Session, (string?)null)
                    .SetProperty(u => u.SessionCreated, (DateTimeOffset?)null), cancellationToken);

            if (deviceFamily is not null)
                await deviceTokens.RevokeSignInAsync(dbContext, dbUser.Id, deviceFamily.Value, "its password was changed during the sign-in", cancellationToken);

            _logger.LogWarning("Login failed, the password was changed meanwhile for username: {Username}", PacketLog.Text(request.Username, 64));

            return Results.Unauthorized();
        }

        if (deviceToken is not null)
        {
            if (now.LockedUntil > DateTimeOffset.UtcNow)
            {
                await deviceTokens.RevokeAllAsync(dbContext, dbUser.Id, "the account was banned during a sign-in", cancellationToken);

                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            await deviceTokens.EnforceCapAsync(dbContext, dbUser.Id, options.DeviceTokens, cancellationToken);

            // Only on an answer that carries a token, so a login with no "device" is answered as it always was.
            context.Response.Headers.CacheControl = "no-store";
        }

        return Results.Ok(new LoginResponseModel
        {
            SessionId = dbUser.Session!,
            LaunchArguments = BuildLaunchArguments(options, portraitUploadTokens.Create(dbUser.Id, options.PortraitUploadTokenLifetime)),
            DeviceToken = deviceToken,
            Username = deviceToken is null ? null : dbUser.Username
        });
    }

    /// <summary>
    /// <c>POST /password</c>: the old password proves who is asking, exactly as at <c>/login</c> (same name checks, same
    /// lockout, same answers), then the new one replaces it and the account is signed out everywhere: every device token
    /// is revoked and a game session already handed out is cleared, so whoever held the old password (or one of those
    /// keys) is out. Neither password is ever logged.
    /// </summary>
    private static async Task<IResult> PasswordHandlerAsync(
        HttpContext context,
        PasswordChangeRequestModel request,
        CancellationToken cancellationToken,
        IDbContextFactory<DatabaseContext> dbContextFactory,
        LoginThrottle loginThrottle,
        DeviceTokenStore deviceTokens,
        ILoggerFactory loggerFactory)
    {
        // Not the static _logger: that one belongs to whichever host mapped the endpoints last.
        var logger = loggerFactory.CreateLogger(nameof(AuthEndpoints));

        if (!MiniValidator.TryValidate(request, out var errors))
            return Results.ValidationProblem(errors);

        // Said before anything is looked up: it tells whoever sent it nothing about the account.
        if (string.Equals(request.OldPassword, request.NewPassword, StringComparison.Ordinal))
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.NewPassword)] = ["The new password must be different from the old one."] });

        // Only the first 72 characters of a password count (bcrypt reads no more), so a new one that starts like the
        // old one for that long would be stored as the same password, and the old one would go on working.
        if (request.OldPassword.Length >= BcryptLength && request.NewPassword.Length >= BcryptLength
            && string.CompareOrdinal(request.OldPassword, 0, request.NewPassword, 0, BcryptLength) == 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.NewPassword)] = ["The new password must differ from the old one within its first 72 characters."] });
        }

        // Everything up to the password check is /login's, step for step (see there for why).
        request.Username = AccountNames.TrimTrailingSpaces(request.Username);

        if (!AccountNames.IsValid(request.Username))
        {
            BC.Verify(request.OldPassword, _dummyPasswordHash.Value);

            logger.LogWarning("Password change failed, not a name registration accepts: {Username}", PacketLog.Text(request.Username, 64));

            return Results.Unauthorized();
        }

        var address = ClientAddress.GetKey(context);

        // The same lockout as /login: a wrong old password is a failed login, so this can't be used to guess a
        // password that /login's lockout would have stopped.
        if (loginThrottle.GetRetryAfter(request.Username, address) is { } retryAfter)
        {
            logger.LogWarning("Password change refused, locked out for {RetryAfter}. ( Username: {Username}, Address: {Address} )", retryAfter, PacketLog.Text(request.Username, 64), address);

            context.Response.Headers.RetryAfter = RateLimiting.RetryAfterSeconds(retryAfter);

            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var dbUser = await dbContext.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Username == request.Username, cancellationToken);

        if (dbUser is null)
        {
            BC.Verify(request.OldPassword, _dummyPasswordHash.Value);

            loginThrottle.RecordFailure(request.Username, address);

            logger.LogWarning("Password change failed, user not found for username: {Username}", PacketLog.Text(request.Username, 64));

            return Results.Unauthorized();
        }

        if (!BC.Verify(request.OldPassword, dbUser.Password))
        {
            loginThrottle.RecordFailure(request.Username, address);

            logger.LogWarning("Password change failed, invalid old password for username: {Username}", PacketLog.Text(request.Username, 64));

            return Results.Unauthorized();
        }

        loginThrottle.RecordSuccess(request.Username, address);

        if (IsBanned(dbUser))
        {
            logger.LogWarning("Password change failed, account is banned for username: {Username}", PacketLog.Text(request.Username, 64));

            await deviceTokens.RevokeAllAsync(dbContext, dbUser.Id, "the account is banned", cancellationToken);

            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        // As registration hashes it.
        var newHash = BC.HashPassword(request.NewPassword, BC.GenerateSalt());
        var oldHash = dbUser.Password;

        // One transaction: the new password never exists while an old key still works, or the other way round. The
        // execution strategy opens it: the live database setup retries, and with one that does, EF refuses to run
        // anything in a transaction opened any other way.
        var changed = await dbContext.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(
            async ct =>
            {
                // Conditional on the hash that was just checked, so two changes made with the same old password at once
                // can't both win: the second finds the password already replaced and is refused like a wrong one.
                var updated = await dbContext.Users
                    .Where(x => x.Id == dbUser.Id && x.Password == oldHash)
                    .ExecuteUpdateAsync(x => x
                        .SetProperty(u => u.Password, newHash)
                        .SetProperty(u => u.Session, (string?)null)
                        .SetProperty(u => u.SessionCreated, (DateTimeOffset?)null), ct);

                if (updated == 0)
                    return false;

                await deviceTokens.RevokeAllAsync(dbContext, dbUser.Id, "the password was changed", ct);

                return true;
            },
            // Asked before a failed commit is tried again. If the new hash is there, the change was saved after all, and
            // trying again would find the old one gone and call a change that worked a wrong password. (A connection that
            // drops during the commit isn't tried again: that is a 500, for which the launcher says to try the new
            // password first.)
            ct => dbContext.Users.AnyAsync(x => x.Id == dbUser.Id && x.Password == newHash, ct),
            cancellationToken);

        if (!changed)
        {
            logger.LogWarning("Password change failed, the password was changed meanwhile for username: {Username}", PacketLog.Text(request.Username, 64));

            return Results.Unauthorized();
        }

        logger.LogInformation("Password changed. ( User: {UserId}, Address: {Address} )", dbUser.Id, address);

        return Results.NoContent();
    }

    /// <summary>A banned account gets no session, from a password or from a device token.</summary>
    internal static bool IsBanned(DbUser dbUser)
    {
        return dbUser.LockedUntil > DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// The one place a game session is made: 5 minutes, single use, replacing the account's previous one. The Login
    /// server reads these two columns and nothing else, so <c>/login</c> and <c>/session</c> look the same to it.
    /// </summary>
    internal static void StartSession(DbUser dbUser)
    {
        dbUser.Session = Guid.NewGuid().ToString("N");
        dbUser.SessionCreated = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Empties the client's <c>[WebResources] GameCrashUrl</c>. When the game can't start (G25, "failed
    /// ConstructDisplay3D", when another program holds the graphics card), it opens the player's browser at that URL
    /// plus the error code: SOE's long-gone http://freerealms.station.sony.com knowledge base, which today's browsers warn
    /// about. With the URL empty the client skips the browser and nothing else (FreeRealms.exe 0x008efad0 tests its
    /// length before building the URL and calling ShellExecute; Nate's playtest, 2026-12-15). The launcher says what
    /// went wrong instead.
    /// </summary>
    /// <remarks>
    /// It must be the last argument. The client reads an argument's value up to the next space but skips spaces before
    /// it, so an empty value anywhere else would take the next argument as its value (its command-line parser,
    /// 0x006fe840 and 0x006fba40). Launchers put the server's arguments after their own, unchanged.
    /// </remarks>
    internal const string NoCrashPage = "WebResources:GameCrashUrl=";

    /// <summary>
    /// The configured arguments, this login's own portrait upload URL and, last, <see cref="NoCrashPage"/>. The client
    /// sends portraits with no credentials, so the signed token in the URL is what ties an upload to this user.
    /// </summary>
    internal static string BuildLaunchArguments(WebAPIOptions options, string portraitUploadToken)
    {
        var arguments = new List<string>();

        if (!string.IsNullOrWhiteSpace(options.LaunchArguments))
            arguments.Add(options.LaunchArguments.Trim());

        if (!string.IsNullOrWhiteSpace(options.PortraitUploadUrl))
            arguments.Add($"Portrait:UploadUrl={options.PortraitUploadUrl.TrimEnd('/')}/{portraitUploadToken}");

        arguments.Add(NoCrashPage);

        return string.Join(' ', arguments);
    }

    private static async Task<IResult> RegisterHandlerAsync(
        RegisterRequestModel request,
        CancellationToken cancellationToken,
        IDbContextFactory<DatabaseContext> dbContextFactory,
        TimeProvider timeProvider)
    {
        if (!MiniValidator.TryValidate(request, out var errors))
            return Results.ValidationProblem(errors);

        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        var usernameTaken = await dbContext.Users.AnyAsync(x => x.Username == request.Username, cancellationToken);

        if (usernameTaken)
        {
            _logger.LogWarning("Registration failed, username already taken {Username}", PacketLog.Text(request.Username, 64));

            return Results.Conflict();
        }

        var salt = BC.GenerateSalt();
        var hashedPassword = BC.HashPassword(request.Password, salt);

        var dbUser = new DbUser
        {
            Username = request.Username,
            Password = hashedPassword,
            // Not read: everyone is a member (Sanctuary.Game.Membership). Recorded so the row says so too.
            IsMember = true,
            // Set here, not left to the database default: SQLite's DATE() drops the time and MariaDB's NOW() is in the
            // server's time zone, and the account's age decides when it may vote in the ranked-plot competition.
            Created = timeProvider.GetUtcNow(),
        };

        await dbContext.Users.AddAsync(dbUser, cancellationToken);

        if (await dbContext.SaveChangesAsync(cancellationToken) <= 0)
        {
            _logger.LogError("Failed to add new user: {Username}", PacketLog.Text(request.Username, 64));

            return Results.InternalServerError();
        }

        return Results.Ok();
    }
}