using System;

using Sanctuary.Core.IO;

namespace Sanctuary.Packet;

public class QuestAbandonedPacket : BaseQuestPacket, ISerializablePacket
{
    public new const int OpCode = 6;

    public int QuestId;

    public QuestAbandonedPacket() : base(OpCode)
    {
    }

    public byte[] Serialize()
    {
        using var writer = new PacketWriter();

        Write(writer);

        writer.Write(QuestId);
        writer.Write(false);

        return writer.Buffer;
    }
}
