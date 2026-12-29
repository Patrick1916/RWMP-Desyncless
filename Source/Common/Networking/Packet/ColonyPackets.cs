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

public enum ColonyTransferKind : byte
{
    /// Goods for the receiver
    Goods,

    /// The sender's pawns and vehicles come to the receiver's map. The receiver simulates them from now on.
    Visit,

    /// Pawns and vehicles which had visited the sender's map go back to their owner
    Return,

    /// A visitor won't come back
    Lost,

    /// The sender wants their visitors to come back
    Recall
}

/// Hands things over to another colony. They have already been removed from the sender's.
[PacketDefinition(Packets.Client_ColonyTransfer, allowFragmented: true)]
public record struct ClientColonyTransferPacket : IPacket
{
    public const int MaxDataLength = 60_000; // Gets forwarded as a command

    // Has to be the same when the sender replays its commands after reconnecting
    public string transferId;
    public ColonyTransferKind kind;
    public int targetFactionId;
    public byte[] data;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref transferId, maxLength: 128);
        buf.BindEnum(ref kind);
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

/// Starts or stops watching the map of another player's settlement
[PacketDefinition(Packets.Client_ColonyWatch)]
public record struct ClientColonyWatchPacket(int settlementId, bool watching) : IPacket
{
    public int settlementId = settlementId;
    public bool watching = watching;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref settlementId);
        buf.Bind(ref watching);
    }
}

/// Tells the owner of a settlement whether anybody is watching it. Sent again for every new watcher, as they need the
/// whole map first.
[PacketDefinition(Packets.Server_ColonyWatch)]
public record struct ServerColonyWatchPacket(int settlementId, bool watching) : IPacket
{
    public int settlementId = settlementId;
    public bool watching = watching;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref settlementId);
        buf.Bind(ref watching);
    }
}

public enum ColonyViewKind : byte
{
    /// The whole map as its owner has it right now
    Map,

    /// What changed on the map since the last message
    Delta,

    /// The whole map as it was last saved. Its owner is offline.
    SavedMap,

    /// There won't be any updates because the owner left
    OwnerLeft,

    /// The map can't be shown
    Unavailable
}

/// Sent by the owner of a watched map
[PacketDefinition(Packets.Client_ColonyView, allowFragmented: true)]
public record struct ClientColonyViewPacket(int settlementId, ColonyViewKind kind, byte[] data) : IPacket
{
    public int settlementId = settlementId;
    public ColonyViewKind kind = kind;
    public byte[] data = data;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref settlementId);
        buf.BindEnum(ref kind);
        buf.BindBytes(ref data, maxLength: -1);
    }
}

/// Forwarded to everybody watching the map
[PacketDefinition(Packets.Server_ColonyView, allowFragmented: true)]
public record struct ServerColonyViewPacket(int settlementId, ColonyViewKind kind, byte[] data) : IPacket
{
    public int settlementId = settlementId;
    public ColonyViewKind kind = kind;
    public byte[] data = data;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref settlementId);
        buf.BindEnum(ref kind);
        buf.BindBytes(ref data, maxLength: -1);
    }
}
