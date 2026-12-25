using System.Collections.Generic;

namespace Multiplayer.Common.Networking.Packet;

/// A client's own world and maps, replacing the previous snapshot of its colony on the server
[PacketDefinition(Packets.Client_ColonySnapshot, allowFragmented: true)]
public record struct ClientColonySnapshotPacket : IPacket
{
    public int tick;
    public int executedCmds;
    public byte[] savedGame;
    public byte[] sessionData;
    public Dictionary<int, byte[]> mapData;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref tick);
        buf.Bind(ref executedCmds);
        buf.BindBytes(ref savedGame, maxLength: -1);
        buf.BindBytes(ref sessionData, maxLength: -1);
        buf.Bind(ref mapData, BinderOf.Int(), (PacketBuffer b, ref byte[] data) => b.BindBytes(ref data, maxLength: -1));
    }
}

/// Sent by a client whenever the publicly visible parts of its colony change
[PacketDefinition(Packets.Client_ColonyState, allowFragmented: true)]
public record struct ClientColonyStatePacket(ColonyState state) : IPacket
{
    public ColonyState state = state;

    public void Bind(PacketBuffer buf) => buf.Bind(ref state);
}

/// Hands things over to another colony. They have already been removed from the sender's.
[PacketDefinition(Packets.Client_ColonyTransfer, allowFragmented: true)]
public record struct ClientColonyTransferPacket : IPacket
{
    public const int MaxDataLength = 60_000; // Gets forwarded as a command;

    // Has to be the same when the sender replays its commands after reconnecting
    public string transferId;
    public int targetFactionId;
    public byte[] data;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref transferId, maxLength: 128);
        buf.Bind(ref targetFactionId);
        buf.BindBytes(ref data, maxLength: MaxDataLength);
    }
}

/// Something happened in the sender's colony which the other players should hear about
[PacketDefinition(Packets.Client_ColonyNotice)]
public record struct ClientColonyNoticePacket(string text) : IPacket
{
    public const int MaxTextLength = 256;

    public string text = text;

    public void Bind(PacketBuffer buf) => buf.Bind(ref text, MaxTextLength);
}
