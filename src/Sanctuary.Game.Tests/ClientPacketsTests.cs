using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Evergrove.Packets;
using Evergrove.Wire;

namespace Sanctuary.Game.Tests;

/// <summary>
/// The packets the game client sends, against their bytes. Rows marked "recorded" were captured on the original servers in
/// 2014; the others follow the client's own code. A packet is refused when its numbers are another packet's, when it is
/// cut off, and when bytes are left over.
/// </summary>
[TestClass]
public sealed class ClientPacketsTests
{
    private delegate bool Read(ReadOnlySpan<byte> data, out object? packet);

    private static Read Of<T>() where T : class, IClientPacket<T> => (ReadOnlySpan<byte> data, out object? packet) =>
    {
        var read = T.TryRead(data, out var value);

        packet = value;

        return read;
    };

    /// <summary>How many bytes the numbers at the start of a packet take. The first is always two bytes.</summary>
    private static int NumbersSize(byte first) => first switch
    {
        52 or 58 or 88 or 90 or 105 or 109 or 115 or 122 => 2,   // one number only
        39 or 47 or 53 or 98 or 168 or 194 => 3,
        49 or 152 => 6,
        _ => 4
    };

    private static readonly CharacterName Name = new(1, 2, 3, "Ann", "Lee");

    private static readonly CharacterName NoName = new(0, 0, 0, "", "");

    private const string NameHex = "01000000" + "02000000" + "03000000" + "03000000416E6E" + "030000004C6565";

    private static readonly List<(string Hex, object Packet, Read Read)> Cases =
    [
        // Inventory (42). The first two: recorded.
        ("2A0002000100000002000000", new InventoryEquippedRemove(EquipmentSlotId: 1, JobId: 2), Of<InventoryEquippedRemove>()),
        ("2A000300BE0900000200000001000000", new InventoryEquipByGuid(ItemId: 2494, JobId: 2, EquipmentSlotId: 1), Of<InventoryEquipByGuid>()),
        ("2A0006000300000007000000", new InventoryItemActionBarAssign(ActionBarSlotId: 3, ItemId: 7), Of<InventoryItemActionBarAssign>()),
        ("2A00080064000000050000000200000004000000", new InventoryEquipByItemRecord(ItemDefinitionId: 100, TintId: 5, JobId: 2, EquipmentSlotId: 4), Of<InventoryEquipByItemRecord>()),
        ("2A000A0007000000", new InventoryUseStyleCard(ItemId: 7), Of<InventoryUseStyleCard>()),
        ("2A000B0064000000", new InventoryPreviewStyleCard(ItemDefinitionId: 100), Of<InventoryPreviewStyleCard>()),
        ("2A000C0064000000", new InventoryUseStyleCardByItemRecord(ItemDefinitionId: 100), Of<InventoryUseStyleCardByItemRecord>()),

        // Command (26). InteractRequest, InteractionSelect, SetProfile, FreeInteractionNpc, FriendsPositionRequest,
        // ChatChannelOn and ChatChannelOff: recorded.
        ("1A000400", new CommandEndDialog(), Of<CommandEndDialog>()),
        ("1A00060002000000", new CommandDialogResponse(ButtonIndex: 2), Of<CommandDialogResponse>()),
        ("1A00080022000000000C000000", new CommandInteractRequest(EntityId: 0xC0000000022, Unknown1: 0), Of<CommandInteractRequest>()),
        ("1A000A002200000050140000B70E0000", new CommandInteractionSelect(EntityId: 0x145000000022, InteractionId: 3767), Of<CommandInteractionSelect>()),
        ("1A000B00", new CommandInteractionStartWheel(), Of<CommandInteractionStartWheel>()),
        ("1A000D0023000000", new CommandSetProfile(JobId: 35), Of<CommandSetProfile>()),
        ("1A000E0007000000416E6E204C6565", new CommandAddFriendRequest(Name: "Ann Lee"), Of<CommandAddFriendRequest>()),
        ("1A000F00" + NameHex, new CommandRemoveFriendRequest(Name), Of<CommandRemoveFriendRequest>()),
        ("1A001100050000000000000001000000" + NameHex, new CommandConfirmFriendResponse(EntityId: 5, Response: 1, Name), Of<CommandConfirmFriendResponse>()),
        ("1A00130005000000000000000600000000000000", new CommandSelectPlayer(OwnEntityId: 5, TargetEntityId: 6), Of<CommandSelectPlayer>()),
        ("1A001400", new CommandFreeInteractionNpc(), Of<CommandFreeInteractionNpc>()),
        ("1A001500", new CommandFriendsPositionRequest(), Of<CommandFriendsPositionRequest>()),
        ("1A00170007000000", new CommandQuestAbandon(QuestId: 7), Of<CommandQuestAbandon>()),
        ("1A001E00" + NameHex + "01", new CommandIgnoreRequest(Name, Ignore: true), Of<CommandIgnoreRequest>()),
        ("1A00200009000000576F726C6441726561", new CommandChatChannelOn(ChannelName: "WorldArea"), Of<CommandChatChannelOn>()),
        ("1A0021000A000000576F726C645472616465", new CommandChatChannelOff(ChannelName: "WorldTrade"), Of<CommandChatChannelOff>()),
        ("1A002A00", new CommandClosedMinigameEndScreen(), Of<CommandClosedMinigameEndScreen>()),

        // Mount (168). The first three: recorded.
        ("A8000122000000F0529100000000000000", new MountRequest(EntityId: 0x9152F000000022, SeatId: 0, Unknown1: false, Unknown2: false), Of<MountRequest>()),
        ("A80003", new MountDismountRequest(), Of<MountDismountRequest>()),
        ("A80006FA030000", new MountSpawn(MountId: 1018), Of<MountSpawn>()),
        ("A800086400000001", new MountSpawnByItemDefinitionId(ItemDefinitionId: 100, Unknown1: true), Of<MountSpawnByItemDefinitionId>()),

        // Guild (129).
        ("81000100040000004F616B7303000000546D7005000000656E5F5553", new GuildCreate(GuildName: "Oaks", TemporaryGuildName: "Tmp", Language: "en_US"), Of<GuildCreate>()),
        ("810003000500000000000000090000000000000007000000416E6E204C6565", new GuildInvite(TargetEntityId: 5, GuildId: 9, TargetEntityName: "Ann Lee"), Of<GuildInvite>()),
        ("8100040005000000000000000900000000000000", new GuildPromote(TargetEntityId: 5, GuildId: 9), Of<GuildPromote>()),
        ("8100050005000000000000000900000000000000", new GuildDemote(TargetEntityId: 5, GuildId: 9), Of<GuildDemote>()),
        ("8100060005000000000000000900000000000000", new GuildRemove(TargetEntityId: 5, GuildId: 9), Of<GuildRemove>()),
        ("810007000900000000000000", new GuildQuit(GuildId: 9), Of<GuildQuit>()),
        ("810008000500000000000000", new GuildInviteAccept(InviterEntityId: 5), Of<GuildInviteAccept>()),
        ("810009000500000000000000", new GuildInviteDecline(InviterEntityId: 5), Of<GuildInviteDecline>()),
        ("81000A000500000000000000", new GuildInviteTimeOut(InviterEntityId: 5), Of<GuildInviteTimeOut>()),
        ("81000D00090000000000000004000000456C6D7305000000656E5F555301", new GuildRenameGuild(GuildId: 9, NewName: "Elms", Language: "en_US", Unknown1: true), Of<GuildRenameGuild>()),
        ("81000E000900000000000000", new GuildNameRequest(GuildId: 9), Of<GuildNameRequest>()),
        ("81001000090000000000000004000000456C6D73", new GuildPaidRenameCheckRequest(GuildId: 9, NewName: "Elms"), Of<GuildPaidRenameCheckRequest>()),

        // Housing (127). PlaceFixtureRequest and LeaveHouse: recorded.
        ("7F0001001A110000FFFFFFFFFFFFFFFF00", new HousingPlaceFixtureRequest(ItemId: 4378, Unknown1: -1, Unknown2: -1, Unknown3: false), Of<HousingPlaceFixtureRequest>()),
        ("7F0003000700000000000000", new HousingPickupFixture(FixtureId: 7), Of<HousingPickupFixture>()),
        ("7F00060001", new HousingSetEditMode(EditMode: true), Of<HousingSetEditMode>()),
        ("7F000A00", new HousingLeaveHouse(), Of<HousingLeaveHouse>()),
        ("7F000B00", new HousingToggleLocked(), Of<HousingToggleLocked>()),
        ("7F000C00", new HousingToggleFloraAllowed(), Of<HousingToggleFloraAllowed>()),
        ("7F000D00", new HousingTogglePetAutospawn(), Of<HousingTogglePetAutospawn>()),
        ("7F000E00050000000000000007000000416E6E204C6565", new HousingRequestPlayerHouses(EntityId: 5, PlayerName: "Ann Lee"), Of<HousingRequestPlayerHouses>()),
        ("7F000F0005000000000000000000000000000000", new HousingInvitePlayer(InvitedEntityId: 5, Unknown1: 0), Of<HousingInvitePlayer>()),
        ("7F0010000300000000000000", new HousingDeclineInvite(HouseId: 3), Of<HousingDeclineInvite>()),
        ("7F001100050000004D616E6F72CC", new HousingRequestName(Name: "Manor", Unknown1: 0xCC), Of<HousingRequestName>()),
        ("7F00130003000000000000000100000000", new HousingEnterRequest(HouseId: 3, Unknown1: 1, Unknown2: 0), Of<HousingEnterRequest>()),
        ("7F003B00640000000500000057616C6C730100000041", new HousingApplyCustomizationToFixtureGroupAndType(ItemDefinitionId: 100, FixtureGroupName: "Walls", CustomizationType: "A"), Of<HousingApplyCustomizationToFixtureGroupAndType>()),
        ("7F003C000500000057616C6C730100000041", new HousingRemoveCustomizationFromFixtureGroupAndType(FixtureGroupName: "Walls", CustomizationType: "A"), Of<HousingRemoveCustomizationFromFixtureGroupAndType>()),

        // Pet (53).
        ("3500040200000001", new PetSummonRecall(PetId: 2, Summon: true), Of<PetSummonRecall>()),
        ("35000603000000526578", new PetRequestName(Name: "Rex"), Of<PetRequestName>()),
        ("35000708000000", new PetPerformTrick(TrickId: 8), Of<PetPerformTrick>()),
        ("3500080D000000", new PetTrickGestureResult(TrickId: 13), Of<PetTrickGestureResult>()),   // recorded
        ("35000B010400000006000000", new PetEquip(Unequip: true, EquipmentSlotId: 4, ItemId: 6), Of<PetEquip>()),
        ("35000E020000000100000008000000", new PetTrickFavoriteSet(PetId: 2, TrickSlotId: 1, TrickId: 8), Of<PetTrickFavoriteSet>()),
        ("35001000020000000400000006000000", new PetUtility(Unequip: false, PetId: 2, EquipmentSlotId: 4, ItemId: 6), Of<PetUtility>()),
        ("3500120200000003000000", new PetUtilityGroom(PetId: 2, Unknown1: 3), Of<PetUtilityGroom>()),
        ("3500130200000003000000", new PetUtilityFeed(PetId: 2, Unknown1: 3), Of<PetUtilityFeed>()),
        ("3500160200000003000000FB000000F3040000", new PetTactileNotify(Mode: 2, Unknown1: 3, DurationMs: 251, Distance: 1267), Of<PetTactileNotify>()),   // recorded
        ("35001801000000", new PetUiMode(Mode: 1), Of<PetUiMode>()),
        ("35001C01", new PetInWater(InWater: true), Of<PetInWater>()),

        // Player update (35) and ability (36). RequestAbilityDefinition: recorded.
        ("2300210007000000", new PlayerUpdateRequestStripEffect(TagId: 7), Of<PlayerUpdateRequestStripEffect>()),
        ("24000C0030120000", new AbilityRequestAbilityDefinition(AbilityId: 4656), Of<AbilityRequestAbilityDefinition>()),

        // Quests: the selected one (47), an offer's answer and a finished quest (49).
        ("2F000C030A0000", new UiSelectQuest(QuestId: 2563), Of<UiSelectQuest>()),
        ("2F000D01", new UiSelectedQuestLocked(Locked: true), Of<UiSelectedQuestLocked>()),
        ("310002000000030A000001", new QuestReply(QuestId: 2563, Accepted: true), Of<QuestReply>()),
        ("310002000000040A000000", new QuestReply(QuestId: 2564, Accepted: false), Of<QuestReply>()),
        ("31000E000000030A0000", new QuestEndReply(QuestId: 2563), Of<QuestEndReply>()),

        // In-game shop (66): all recorded.
        ("4200100005000000656E5F5553", new InGamePurchaseCurrencyCodesRequest(Language: "en_US"), Of<InGamePurchaseCurrencyCodesRequest>()),
        ("4200140005000000656E5F5553", new InGamePurchaseCountryCodesRequest(Language: "en_US"), Of<InGamePurchaseCountryCodesRequest>()),
        ("4200160005000000656E5F555303000000555344", new InGamePurchaseSubscriptionProductsRequest(Language: "en_US", CurrencyCode: "USD"), Of<InGamePurchaseSubscriptionProductsRequest>()),
        ("4200190005000000656E5F5553", new InGamePurchaseAccountInfoRequest(Language: "en_US"), Of<InGamePurchaseAccountInfoRequest>()),

        // Matchmaking (141), titles (152) and portraits (156).
        ("8D0001000500000000000000", new MatchmakingListQueuesRequest(EntityId: 5), Of<MatchmakingListQueuesRequest>()),
        ("98000400000007000000", new PlayerTitleRequestSelect(TitleId: 7), Of<PlayerTitleRequestSelect>()),
        ("9C0002000500000000000000080000004865616473686F74", new PortraitImageRequest(EntityId: 5, PictureKind: "Headshot"), Of<PortraitImageRequest>()),

        // Coin store (165): all recorded.
        ("A50004002200000050140000D40100005A0B00000000000001000000", new CoinStoreSellToClientRequest(MerchantEntityId: 0x145000000022, Unknown1: 468, ItemDefinitionId: 2906, TintId: 0, Quantity: 1), Of<CoinStoreSellToClientRequest>()),
        ("A50004000000000000000000FFFFFFFF950A0000E400000001000000", new CoinStoreSellToClientRequest(MerchantEntityId: 0, Unknown1: -1, ItemDefinitionId: 2709, TintId: 228, Quantity: 1), Of<CoinStoreSellToClientRequest>()),
        ("A500050000000000000000004A10000001000000", new CoinStoreBuyFromClientRequest(MerchantEntityId: 0, ItemId: 4170, Quantity: 1), Of<CoinStoreBuyFromClientRequest>()),
        ("A5000800", new CoinStoreItemDynamicListUpdateRequest(), Of<CoinStoreItemDynamicListUpdateRequest>()),

        // Names (192) and the log of what the player does in the windows (194; Event: recorded).
        ("C0000100030000000500000000000000" + NameHex + "00", new NameChangeCheckName(NameType: 3, TargetId: 5, Name, CheckOnly: false), Of<NameChangeCheckName>()),
        ("C0000300010000000500000000000000" + NameHex, new NameChangeChangeNameRequest(NameType: 1, TargetId: 5, Name), Of<NameChangeChangeNameRequest>()),
        ("C200040D000000536F6369616C48616E646C65720400000053686F7700000000", new UiLogEvent(InterfacePartName: "SocialHandler", FunctionName: "Show", Argument: ""), Of<UiLogEvent>()),

        // Furniture (127). PlaceFixture: recorded.
        ("7F000200A4100000FF1FDA43FFC7E2BDFFFFD5430000803F000000000000000000000000000000000000803F",
            new HousingPlaceFixture(ItemDefinitionId: 4260, new Vector4(436.24997f, -0.110733025f, 427.99997f, 1), default, Scale: 1), Of<HousingPlaceFixture>()),
        ("7F00050009000000000000000000803F00000040000040400000803F000000000000803F0000000000000000000000000200000004000000576F6F64040000005472696D05000000030000004F616B0000C03F",
            new HousingSaveFixture(FixtureId: 9, new Vector4(1, 2, 3, 1), new Quaternion(0, 1, 0, 0), Unknown1: 0, new FixtureCustomization(2, "Wood", "Trim", 5, "Oak"), Scale: 1.5f), Of<HousingSaveFixture>()),

        // A way to walk (98) and fishing (138).
        ("620001050000000000000001000000000000000000803F00000040000040400000803F000080400000A0400000C0400000803F00000000",
            new ClientPathRequest(EntityId: 5, RequestType: 1, RequestId: 0, new Vector4(1, 2, 3, 1), new Vector4(4, 5, 6, 1), Unknown1: 0), Of<ClientPathRequest>()),
        ("8A00050005000000000000000000A04100000000000000000000803F00000000", new FishingCastAnimRequest(EntityId: 5, CastDistance: 20, new Vector4(0, 0, 1, 0)), Of<FishingCastAnimRequest>()),
        ("8A00060005000000000000000080E043000082C20080B6430000803F01", new FishingCastRequest(EntityId: 5, new Vector4(449, -65, 365, 1), Unknown1: true), Of<FishingCastRequest>()),
        ("8A000700050000000000000001", new FishingReelInRequest(EntityId: 5, Unknown1: 1), Of<FishingReelInRequest>()),

        // Portrait checksum (115) and how well the client runs (105).
        ("730078563412", new PortraitChecksum(Checksum: 0x12345678), Of<PortraitChecksum>()),
        ("69000100000000000000020000000000000003000000000000000400000000000000050000000000000006000000000000000700000000000000080000000000000009000000000000000A000000000000000B000000000000000C000000000000000D0000000E000000000000000F000000000000001000000000000000110000000000000012000000000000001300000000000000", new ClientPerformance(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, GraphicsDetailLevel: 13, 14, 15, 16, 17, IdleTime: 18, IsIdle: 19), Of<ClientPerformance>()),

        // Chat (15), ready-made phrases (67) and the bubble (26). The first phrase and the bubble: recorded.
        ("0F000100000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000200000068690000000000000000000000000000803F000000000000000002000000",
            new ChatSay(Channel: 0, FromEntityId: 0, ToEntityId: 0, NoName, NoName, "hi", new Vector4(0, 0, 0, 1), GuildId: 0, LanguageId: 2, AreaNameId: null), Of<ChatSay>()),
        ("0F000100080005000000000000000600000000000000" + NameHex + "00000000000000000000000000000000000000000200000068690000803F00000040000040400000803F07000000000000000200000009000000",
            new ChatSay(Channel: 8, FromEntityId: 5, ToEntityId: 6, Name, NoName, "hi", new Vector4(1, 2, 3, 1), GuildId: 7, LanguageId: 2, AreaNameId: 9), Of<ChatSay>()),
        ("43000300A5000000010000000000000000000000000000000000000000000000000000000000000000000000000000000000", new QuickChatSendChatToChannel(PhraseId: 165, FromEntityId: 1, NoName, Channel: 0, AreaNameId: 0, GuildId: 0), Of<QuickChatSendChatToChannel>()),
        ("43000300030000000400000000000000" + NameHex + "0800050000000600000000000000", new QuickChatSendChatToChannel(PhraseId: 3, FromEntityId: 4, Name, Channel: 8, AreaNameId: 5, GuildId: 6), Of<QuickChatSendChatToChannel>()),
        ("43000200030000000400000000000000" + NameHex + "050000000000000002000000426F", new QuickChatSendTell(PhraseId: 3, FromEntityId: 4, Name, Unknown1: 5, ToName: "Bo"), Of<QuickChatSendTell>()),
        ("1A00120066330000FFFFCC00020000000000000000000000", new CommandSetChatBubbleColor(ForegroundColor: 0x3366, BackgroundColor: 0xCCFFFF, Size: 2, EntityId: 0), Of<CommandSetChatBubbleColor>()),

        // Abilities (36): aimed at somebody, and at a place.
        ("24000A000100000003000000000000000500000000000000", new AbilityStartRequest(ActionBarId: 1, ActionBarSlotId: 3, TargetType: 0, TargetEntityId: 5, TargetPosition: null), Of<AbilityStartRequest>()),
        ("24000A000200000001000000010000000000803F00000040000040400000803F", new AbilityStartRequest(ActionBarId: 2, ActionBarSlotId: 1, TargetType: 1, TargetEntityId: null, new Vector4(1, 2, 3, 1)), Of<AbilityStartRequest>()),

        // Mini games (39).
        ("27000507000000FFFFFFFFFFFFFFFF", new MiniGameStartGame(StateId: 7, GameId: -1, GroupId: -1), Of<MiniGameStartGame>()),
        ("270006070000000200000003000000", new MiniGameEndGame(StateId: 7, GameId: 2, GroupId: 3), Of<MiniGameEndGame>()),

        // Packets with one number only. ZoneTeleportRequest, SetLocale and ClientLog: recorded.
        ("3A000500000000000000", new WorldTeleportRequest(TargetEntityId: 5), Of<WorldTeleportRequest>()),
        ("340083A23153000000000000000000", new GameTimeSync(UnixTime: 1395761795, TimeScale: 0, Unknown1: 0), Of<GameTimeSync>()),   // recorded
        ("580005000000656E5F5553", new SetLocale(Language: "en_US"), Of<SetLocale>()),
        ("5A009B000000", new ZoneTeleportRequest(PointOfInterestId: 155), Of<ZoneTeleportRequest>()),
        ("6D0012000000436C69656E745A6F6E6554696D652E6C6F67080000003233353833206D73", new ClientLog(LogFileName: "ClientZoneTime.log", LogMessage: "23583 ms"), Of<ClientLog>()),
        ("7A00", new ZoneSafeTeleportRequest(), Of<ZoneSafeTeleportRequest>()),

        // Activities (167): the family, a group (1) and the packet. The second: recorded.
        ("A70001020700000068010000", new ActivityJoinRequest(ActivityId: 7, Unknown1: 360), Of<ActivityJoinRequest>()),
        ("A7000104", new ActivityListRefreshRequest(), Of<ActivityListRefreshRequest>()),
    ];

    [TestMethod]
    public void ReadsWhatTheClientSends()
    {
        foreach (var (hex, expected, read) in Cases)
        {
            Assert.IsTrue(read(Convert.FromHexString(hex), out var packet), hex);
            Assert.AreEqual(expected, packet);
        }
    }

    [TestMethod]
    public void RefusesOtherNumbersMissingBytesAndExtraBytes()
    {
        foreach (var (hex, _, read) in Cases)
        {
            var wire = Convert.FromHexString(hex);

            for (var length = 0; length < wire.Length; length++)
                Assert.IsFalse(read(wire.AsSpan(0, length), out _), $"{hex}, first {length} bytes");

            Assert.IsFalse(read([.. wire, 0], out _), $"{hex} and one byte more");

            for (var i = 0; i < NumbersSize(wire[0]); i++)
            {
                var other = (byte[])wire.Clone();

                other[i] ^= 0x40;

                Assert.IsFalse(read(other, out _), $"{hex} with byte {i} changed");
            }
        }
    }

    /// <summary>The two packets that hold a list. The merchant's may be long; a longer one, or a false length, is refused.</summary>
    [TestMethod]
    public void ReadsLists()
    {
        Assert.IsTrue(CoinStoreItemDefinitionsRequest.TryRead(Convert.FromHexString("A5000200020000006400000065000000"), out var items));
        CollectionAssert.AreEqual(new[] { 100, 101 }, items.ItemDefinitionIds.ToArray());

        byte[] Items(int length, int entries) => [0xA5, 0, 2, 0, .. BitConverter.GetBytes(length), .. new byte[entries * 4]];

        Assert.IsTrue(CoinStoreItemDefinitionsRequest.TryRead(Items(0, 0), out _));
        Assert.IsTrue(CoinStoreItemDefinitionsRequest.TryRead(Items(10_000, 10_000), out _));
        Assert.IsFalse(CoinStoreItemDefinitionsRequest.TryRead(Items(10_001, 10_001), out _));
        Assert.IsFalse(CoinStoreItemDefinitionsRequest.TryRead(Items(2, 1), out _));
        Assert.IsFalse(CoinStoreItemDefinitionsRequest.TryRead(Items(1, 2), out _));
        Assert.IsFalse(CoinStoreItemDefinitionsRequest.TryRead(Items(-1, 0), out _));

        var counters = Convert.FromHexString("8E00020000000100000001000000410200000003000000010000004204000000");

        Assert.IsTrue(ScriptCounters.TryRead(counters, out var report));
        CollectionAssert.AreEqual(new[] { new ScriptCounter(1, "A", 2), new ScriptCounter(3, "B", 4) }, report.Counters.ToArray());

        for (var length = 0; length < counters.Length; length++)
            Assert.IsFalse(ScriptCounters.TryRead(counters.AsSpan(0, length), out _), $"first {length} bytes");
    }

    /// <summary>A Station Cash order, the bundles the shop asks about, and what a mini game sends: lists in lists, and raw bytes.</summary>
    [TestMethod]
    public void ReadsOrdersBundlesAndMiniGameData()
    {
        static void CheckOrder(PurchaseOrder order)
        {
            Assert.AreEqual(("a", "b", 9, "c", "SALE", "d", "e"), (order.Unknown1, order.Unknown2, order.OrderTrackingId, order.Unknown3, order.CouponCode, order.Unknown4, order.Unknown5));
            CollectionAssert.AreEqual(new[] { new PurchaseOrderLine(StoreBundleId: 10, StoreId: 1, Quantity: 2, Tint: "5", Unknown1: "u") }, order.Lines.ToArray());
        }

        static void RefusesAnyOtherLength(string hex, Read read)
        {
            var wire = Convert.FromHexString(hex);

            for (var length = 0; length < wire.Length; length++)
                Assert.IsFalse(read(wire.AsSpan(0, length), out _), $"{hex}, first {length} bytes");

            Assert.IsFalse(read([.. wire, 0], out _), $"{hex} and one byte more");
        }

        const string orderHex = "010000006101000000620900000001000000630400000053414C4501000000640100000065010000000A000000010000000200000001000000350100000075";
        const string preview = "42000100" + orderHex + "010000007A";
        const string place = "42000300" + orderHex;
        const string bundles = "42001B0002000000010000000A000000020000006400000065000000010000000B00000000000000";
        const string payload = "27000E07000000FFFFFFFFFFFFFFFF03000000010203";

        Assert.IsTrue(InGamePurchasePreviewOrder.TryRead(Convert.FromHexString(preview), out var previewOrder));
        CheckOrder(previewOrder.Order);
        Assert.AreEqual("z", previewOrder.Unknown1);

        Assert.IsTrue(InGamePurchasePlaceOrder.TryRead(Convert.FromHexString(place), out var placeOrder));
        CheckOrder(placeOrder.Order);

        Assert.IsTrue(InGamePurchaseStoreBundleContentRequest.TryRead(Convert.FromHexString(bundles), out var request));
        CollectionAssert.AreEqual(new[] { (1, 10), (1, 11) }, request.Bundles.Select(bundle => (bundle.StoreId, bundle.StoreBundleId)).ToArray());
        CollectionAssert.AreEqual(new[] { 100, 101 }, request.Bundles[0].ItemDefinitionIds.ToArray());
        Assert.AreEqual(0, request.Bundles[1].ItemDefinitionIds.Count);

        // Recorded: the client asks for item 35853 and leaves the description empty.
        const string item = "230022000D8C000000000000";

        Assert.IsTrue(PlayerUpdateItemDefinitionRequest.TryRead(Convert.FromHexString(item), out var itemRequest));
        Assert.AreEqual(35853, itemRequest.ItemDefinitionId);
        Assert.AreEqual(0, itemRequest.ItemDescription.Length);

        RefusesAnyOtherLength(item, Of<PlayerUpdateItemDefinitionRequest>());

        Assert.IsTrue(MiniGamePayload.TryRead(Convert.FromHexString(payload), out var data));
        Assert.AreEqual((7, -1, -1), (data.StateId, data.GameId, data.GroupId));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, data.Data);

        RefusesAnyOtherLength(preview, Of<InGamePurchasePreviewOrder>());
        RefusesAnyOtherLength(place, Of<InGamePurchasePlaceOrder>());
        RefusesAnyOtherLength(bundles, Of<InGamePurchaseStoreBundleContentRequest>());
        RefusesAnyOtherLength(payload, Of<MiniGamePayload>());
    }

    private delegate bool ReadPart<T>(ref WireReader reader, out T value);

    /// <summary>
    /// The records that packets share say themselves when they are cut off. A packet that ends with one, or that has bytes
    /// left after a text with a wrong length, has no other sign that something is missing.
    /// </summary>
    [TestMethod]
    public void SharedRecordsRefuseMissingBytes()
    {
        static void Check<T>(T value, Action<T, WireWriter> write, ReadPart<T> read) where T : class
        {
            var writer = new WireWriter();
            write(value, writer);

            var wire = writer.ToArray();
            var reader = new WireReader(wire);

            Assert.IsTrue(read(ref reader, out var again), typeof(T).Name);
            Assert.IsTrue(reader.AtEnd, $"{typeof(T).Name} has bytes left");

            var rewriter = new WireWriter();
            write(again, rewriter);
            CollectionAssert.AreEqual(wire, rewriter.ToArray(), typeof(T).Name);

            for (var length = 0; length < wire.Length; length++)
            {
                var cut = new WireReader(wire.AsSpan(0, length));

                Assert.IsFalse(read(ref cut, out var nothing), $"{typeof(T).Name}, first {length} of {wire.Length} bytes");
                Assert.IsNull(nothing, $"{typeof(T).Name}, first {length} of {wire.Length} bytes");
            }
        }

        var line = new PurchaseOrderLine(StoreBundleId: 10, StoreId: 1, Quantity: 2, Tint: "5", Unknown1: "u");

        Check(Name, (value, writer) => value.WriteTo(writer), CharacterName.TryRead);
        Check(new FixtureCustomization(1, "a", "b", 2, "c"), (value, writer) => value.WriteTo(writer), FixtureCustomization.TryRead);
        Check(new StoreBundleContent(1, 10, [100, 101]), (value, writer) => value.WriteTo(writer), StoreBundleContent.TryRead);
        Check(line, (value, writer) => value.WriteTo(writer), PurchaseOrderLine.TryRead);
        Check(new PurchaseOrder("a", "b", 9, "c", "SALE", "d", "e", [line, line]), (value, writer) => value.WriteTo(writer), PurchaseOrder.TryRead);
        Check(new ScriptCounter(7, "n", 3), (value, writer) => value.WriteTo(writer), ScriptCounter.TryRead);
    }

    [TestMethod]
    public void RefusesANameWithAWrongLengthWhenBytesFollow()
    {
        // Ignore: the first name says it is 127 bytes long. What follows is long enough to look like the rest of the packet.
        const string start = "1A001E00" + "01000000" + "02000000" + "03000000";

        Assert.IsTrue(CommandIgnoreRequest.TryRead(Convert.FromHexString(start + "0000000000000000" + "01"), out _));
        Assert.IsFalse(CommandIgnoreRequest.TryRead(Convert.FromHexString(start + "7F00000000000000" + "01"), out _));
        Assert.IsFalse(CommandIgnoreRequest.TryRead(Convert.FromHexString(start + "7F000000"), out _));
        Assert.IsFalse(CommandIgnoreRequest.TryRead(Convert.FromHexString(start + "01"), out _));
    }
}
