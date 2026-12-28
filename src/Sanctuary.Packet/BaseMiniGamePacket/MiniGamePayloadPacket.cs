using System;

using Sanctuary.Core.IO;

namespace Sanctuary.Packet;

public class MiniGamePayloadPacket : BaseMiniGamePacket, ISerializablePacket
{
    public new const byte OpCode = 14;

    public byte[] Payload = [];

    public MiniGamePayloadPacket() : base(OpCode, 0, -1, -1)
    {
    }

    public byte[] Serialize()
    {
        using var writer = new PacketWriter();

        Write(writer);

        writer.WritePayload(Payload);

        return writer.Buffer;
    }
}