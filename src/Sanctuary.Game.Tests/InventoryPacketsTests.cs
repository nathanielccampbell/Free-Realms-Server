using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Evergrove.Packets;

namespace Sanctuary.Game.Tests;

/// <summary>
/// The inventory packets, against bytes the game client sends. The first two were recorded on the original servers in
/// 2014; the others follow the client's own code. A packet is refused when its numbers are another packet's, when it is
/// cut off, and when bytes are left over.
/// </summary>
[TestClass]
public sealed class InventoryPacketsTests
{
    private delegate bool Read(ReadOnlySpan<byte> data, out object? packet);

    private static Read Of<T>() where T : class, IClientPacket<T> => (ReadOnlySpan<byte> data, out object? packet) =>
    {
        var read = T.TryRead(data, out var value);

        packet = value;

        return read;
    };

    private static readonly List<(string Hex, object Packet, Read Read)> Cases =
    [
        ("2A0002000100000002000000", new InventoryEquippedRemove(EquipmentSlotId: 1, JobId: 2), Of<InventoryEquippedRemove>()),
        ("2A000300BE0900000200000001000000", new InventoryEquipByGuid(ItemId: 2494, JobId: 2, EquipmentSlotId: 1), Of<InventoryEquipByGuid>()),
        ("2A0006000300000007000000", new InventoryItemActionBarAssign(ActionBarSlotId: 3, ItemId: 7), Of<InventoryItemActionBarAssign>()),
        ("2A00080064000000050000000200000004000000", new InventoryEquipByItemRecord(ItemDefinitionId: 100, TintId: 5, JobId: 2, EquipmentSlotId: 4), Of<InventoryEquipByItemRecord>()),
        ("2A000A0007000000", new InventoryUseStyleCard(ItemId: 7), Of<InventoryUseStyleCard>()),
        ("2A000B0064000000", new InventoryPreviewStyleCard(ItemDefinitionId: 100), Of<InventoryPreviewStyleCard>()),
        ("2A000C0064000000", new InventoryUseStyleCardByItemRecord(ItemDefinitionId: 100), Of<InventoryUseStyleCardByItemRecord>()),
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

            for (var i = 0; i < 4; i++)
            {
                var other = (byte[])wire.Clone();

                other[i] ^= 0x40;

                Assert.IsFalse(read(other, out _), $"{hex} with byte {i} changed");
            }
        }
    }
}
