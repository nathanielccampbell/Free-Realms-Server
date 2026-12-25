using System;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Sanctuary.Core.IO;
using Sanctuary.Packet;

namespace Sanctuary.Game.Tests;

[TestClass]
public sealed class QuestPacketTests
{
    [TestMethod]
    public void QuestAbandoned_ReadsBackTheQuestId()
    {
        using var writer = new PacketWriter();

        writer.Write(BaseQuestPacket.OpCode);
        writer.Write(QuestAbandonedPacket.OpCode);
        writer.Write(2563);

        Assert.IsTrue(QuestAbandonedPacket.TryDeserialize(writer.Buffer, out var packet));
        Assert.AreEqual(2563, packet.QuestId);
    }

    /// <summary>
    /// Upstream OSFR names each sub-opcode <c>new const OpCode</c>, hiding the quest family's opcode in the class.
    /// Writing them must still lead with the family (49), then the sub-opcode.
    /// </summary>
    [TestMethod]
    public void QuestAbandoned_WritesItsFamilyAndSubOpCodeFirst()
    {
        var reader = new PacketReader(new QuestAbandonedPacket { QuestId = 2563 }.Serialize());

        Assert.IsTrue(reader.TryRead(out short opCode));
        Assert.AreEqual(BaseQuestPacket.OpCode, opCode);

        Assert.IsTrue(reader.TryRead(out int subOpCode));
        Assert.AreEqual(QuestAbandonedPacket.OpCode, subOpCode);

        Assert.IsTrue(reader.TryRead(out int questId));
        Assert.AreEqual(2563, questId);
    }

    [TestMethod]
    public void QuestComplete_WritesItsFamilyAndSubOpCodeFirst()
    {
        var reader = new PacketReader(new QuestCompletePacket { QuestId = 2563 }.Serialize());

        Assert.IsTrue(reader.TryRead(out short opCode));
        Assert.AreEqual(BaseQuestPacket.OpCode, opCode);

        Assert.IsTrue(reader.TryRead(out int subOpCode));
        Assert.AreEqual(QuestCompletePacket.OpCode, subOpCode);

        Assert.IsTrue(reader.TryRead(out int questId));
        Assert.AreEqual(2563, questId);
    }
}
