using System;

namespace Sanctuary.Database.Entities;

/// <summary>How long a device token's family may live. Chosen by the launcher at login.</summary>
public enum DeviceTokenKind
{
    /// <summary>Kept in the launcher's memory only: gone when the launcher closes, and short-lived on the server.</summary>
    Memory = 0,

    /// <summary>Saved on the player's PC ("keep me signed in").</summary>
    Saved = 1
}

/// <summary>
/// A sign-in key for one PC (<c>docs/webapi.md</c>, "Device tokens"). WebAPI trades it for a game session and replaces
/// it on every use, so each row is one link in a chain (a "family") that started with one typed password.
/// The token itself is never stored: only its SHA-256.
/// <para>
/// Every time here is UTC, and a <see cref="DateTime"/> rather than the <see cref="DateTimeOffset"/> used elsewhere:
/// Sqlite can't compare <see cref="DateTimeOffset"/> columns in a query, and expiry is decided in queries.
/// </para>
/// </summary>
public sealed class DbDeviceToken
{
    public ulong Id { get; set; }

    public ulong UserId { get; set; }
    public DbUser User { get; set; } = null!;

    /// <summary>SHA-256 of the token as the launcher sends it. 32 bytes, unique.</summary>
    public required byte[] TokenHash { get; set; }

    /// <summary>Shared by every token that descends from one password login. Revoking is always by family.</summary>
    public Guid FamilyId { get; set; }

    public DeviceTokenKind Kind { get; set; }

    /// <summary>When this token was issued, by a login or by the exchange that replaced the one before it.</summary>
    public DateTime Created { get; set; }

    /// <summary>When this token was exchanged for the next one. Null while it hasn't been.</summary>
    public DateTime? LastUsed { get; set; }

    /// <summary>The token is refused from this time on unless it was exchanged before. Never later than <see cref="AbsoluteExpires"/>.</summary>
    public DateTime IdleExpires { get; set; }

    /// <summary>The whole family ends here, however often it's used. Copied unchanged to every replacement.</summary>
    public DateTime AbsoluteExpires { get; set; }

    /// <summary>
    /// Set on every token of a family at once: by a logout, a reused old token or the per-account cap. Set on every
    /// token of an account by a ban, or by a password sign-in that asks for it (<see cref="DeviceTokenRevocation"/>).
    /// </summary>
    public DateTime? RevokedAt { get; set; }

    /// <summary>
    /// The token that replaced this one. Not a foreign key: the purge can delete a current token before the
    /// ones it replaced, and a link cleared by that would make a replaced token look current again.
    /// </summary>
    public ulong? ReplacedById { get; set; }

    /// <summary>What the launcher called this PC. Display only, at most 40 characters, never trusted.</summary>
    public string? Label { get; set; }
}
