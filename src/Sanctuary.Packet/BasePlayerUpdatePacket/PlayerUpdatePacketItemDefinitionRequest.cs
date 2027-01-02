using System;

using Sanctuary.Core.IO;

namespace Sanctuary.Packet;

public class PlayerUpdatePacketItemDefinitionRequest : BasePlayerUpdatePacket, ISerializablePacket
{
    public new const short OpCode = 34;

    public int Id;

    /// <summary>
    /// This is a server-side only field.
    /// </summary>
    public byte[] Payload = Array.Empty<byte>();

    public PlayerUpdatePacketItemDefinitionRequest() : base(OpCode)
    {
    }

    public byte[] Serialize()
    {
        using var writer = new PacketWriter();

        base.Write(writer);

        writer.Write(Id);

        writer.WritePayload(Payload);

        return writer.Buffer;
    }
}