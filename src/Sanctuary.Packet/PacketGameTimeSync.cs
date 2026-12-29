using System;

using Sanctuary.Core.IO;

namespace Sanctuary.Packet;

public class PacketGameTimeSync : ISerializablePacket
{
    public const short OpCode = 52;

    public long Time;

    public int ServerRate;

    public bool UseClientTime;

    public byte[] Serialize()
    {
        using var writer = new PacketWriter();

        writer.Write(OpCode);

        writer.Write(Time);
        writer.Write(ServerRate);
        writer.Write(UseClientTime);

        return writer.Buffer;
    }

    public override string ToString()
    {
        return $"{nameof(Time)}: {Time}, {nameof(ServerRate)}: {ServerRate}, {nameof(UseClientTime)}: {UseClientTime}";
    }
}