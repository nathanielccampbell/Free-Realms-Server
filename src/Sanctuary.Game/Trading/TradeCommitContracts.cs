using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Sanctuary.Game.Entities;
using Sanctuary.Packet.Common;

namespace Sanctuary.Game.Trading;

public interface ITradeCommitter
{
    ValueTask<TradeCommitResult> CommitAsync(
        TradeCommitRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record TradeCommitRequest(TradeCommitParty First, TradeCommitParty Second);

/// <summary>What an offered stack is. Its id alone doesn't say: a new item can get the id of one that is gone.</summary>
public readonly record struct OfferedKind(int Definition, int Tint)
{
    /// <summary>Whether every offered stack still is what it was when it was offered.</summary>
    internal static bool AllMatch(Player player, IReadOnlyDictionary<int, int> items, IReadOnlyDictionary<int, OfferedKind> kinds) =>
        items.Keys.All(id => kinds.TryGetValue(id, out var kind) && kind.Matches(player.Items.FirstOrDefault(item => item.Id == id)));

    internal bool Matches(ClientItem? item) => item is not null && item.Definition == Definition && item.Tint == Tint;
}

public sealed record TradeCommitParty(
    Player Player,
    IReadOnlyDictionary<int, int> OfferedItems,
    IReadOnlyDictionary<int, OfferedKind> OfferedKinds,
    int OfferedCoins)
{
    public ulong PlayerGuid => Player.Guid;
}

public enum TradeCommitFailureKind
{
    None,
    Disabled,
    Configuration,
    InvalidRequest,
    MutationFreezeUnavailable,
    MutationFreezeTimeout,
    ParticipantChanged,
    CharacterMissing,
    InventoryMismatch,
    CoinMismatch,
    UnknownDefinition,
    NoTrade,
    ReservedItem,
    PetProtected,
    StackOverflow,
    CoinOverflow,
    ItemIdOverflow,
    Persistence,
    CommitOutcomeUncertain,
    DurableRuntimeFailure
}

public sealed record TradeCommitResult(
    bool Succeeded,
    bool Durable,
    TradeCommitFailureKind FailureKind,
    string Message,
    ulong? ResponsiblePlayerGuid = null,
    int? ResponsibleItemGuid = null,
    int? ResponsibleDefinition = null,
    int? ResponsibleTint = null)
{
    public static TradeCommitResult Success { get; } =
        new(true, true, TradeCommitFailureKind.None, string.Empty);

    internal static TradeCommitResult Validated { get; } =
        new(true, false, TradeCommitFailureKind.None, string.Empty);

    public static TradeCommitResult Fail(
        TradeCommitFailureKind failureKind,
        string message,
        ulong? responsiblePlayerGuid = null,
        int? responsibleItemGuid = null,
        int? responsibleDefinition = null,
        int? responsibleTint = null,
        bool durable = false) =>
        new(
            false,
            durable,
            failureKind,
            message,
            responsiblePlayerGuid,
            responsibleItemGuid,
            responsibleDefinition,
            responsibleTint);
}
