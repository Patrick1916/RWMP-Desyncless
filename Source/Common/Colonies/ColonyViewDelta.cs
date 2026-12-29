using System.Collections.Generic;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common;

/// <summary>
/// What changed on a watched map since the last update. The watchers don't simulate anything, they only apply these.
/// </summary>
public record struct ColonyViewDelta : IPacketBufferable
{
    public int mapTicks;
    public byte timeSpeed;
    public string weather;

    public List<int> removed;
    public List<ViewedThing> changed;

    /// Things which are new or changed too much for <see cref="changed"/>, as saved by the game. They replace the ones
    /// with the same id.
    public List<byte[]> added;

    public List<ViewedPawn> pawns;
    public List<ViewedCell> terrain;
    public List<ViewedCell> roofs;
    public List<int> unfogged;
    public List<ViewedShot> shots;

    public static ColonyViewDelta Empty => new()
    {
        weather = "", removed = [], changed = [], added = [], pawns = [], terrain = [], roofs = [], unfogged = [],
        shots = []
    };

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref mapTicks);
        buf.Bind(ref timeSpeed);
        buf.Bind(ref weather);
        buf.Bind(ref removed, BinderOf.Int(), maxLength: int.MaxValue);
        buf.Bind(ref changed, BinderOf.Identity<ViewedThing>(), maxLength: int.MaxValue);
        buf.Bind(ref added, (PacketBuffer b, ref byte[] data) => b.BindBytes(ref data, maxLength: -1), maxLength: int.MaxValue);
        buf.Bind(ref pawns, BinderOf.Identity<ViewedPawn>(), maxLength: int.MaxValue);
        buf.Bind(ref terrain, BinderOf.Identity<ViewedCell>(), maxLength: int.MaxValue);
        buf.Bind(ref roofs, BinderOf.Identity<ViewedCell>(), maxLength: int.MaxValue);
        buf.Bind(ref unfogged, BinderOf.Int(), maxLength: int.MaxValue);
        buf.Bind(ref shots, BinderOf.Identity<ViewedShot>(), maxLength: int.MaxValue);
    }

    public byte[] Serialize()
    {
        var writer = new ByteWriter();
        Bind(new PacketWriter(writer));
        return writer.ToArray();
    }

    public static ColonyViewDelta Deserialize(byte[] data)
    {
        var delta = new ColonyViewDelta();
        delta.Bind(new PacketReader(new ByteReader(data)));
        return delta;
    }
}

/// The state of a thing that can change without having to send all of it again
public record struct ViewedThing : IPacketBufferable
{
    public int id;
    public short x, z;
    public byte rotation;
    public int stackCount;
    public int hitPoints;
    /// Growth of a plant, whether a door is open
    public byte extra;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref id);
        buf.Bind(ref x);
        buf.Bind(ref z);
        buf.Bind(ref rotation);
        buf.Bind(ref stackCount);
        buf.Bind(ref hitPoints);
        buf.Bind(ref extra);
    }
}

public record struct ViewedPawn : IPacketBufferable
{
    public int id;
    public short x, z;
    public byte rotation;
    public bool drafted;
    public byte posture;

    /// What the pawn is aiming at, if anything
    public bool aiming;
    public short aimX, aimZ;

    /// Shown when the pawn is selected
    public string activity;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref id);
        buf.Bind(ref x);
        buf.Bind(ref z);
        buf.Bind(ref rotation);
        buf.Bind(ref drafted);
        buf.Bind(ref posture);
        buf.Bind(ref aiming);
        buf.Bind(ref aimX);
        buf.Bind(ref aimZ);
        buf.Bind(ref activity);
    }
}

public record struct ViewedCell(int index, string def) : IPacketBufferable
{
    public int index = index;

    /// Empty for none
    public string def = def;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref index);
        buf.Bind(ref def);
    }
}

public record struct ViewedShot : IPacketBufferable
{
    public string projectile;
    public float fromX, fromZ, toX, toZ;
    public float seconds;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref projectile);
        buf.Bind(ref fromX);
        buf.Bind(ref fromZ);
        buf.Bind(ref toX);
        buf.Bind(ref toZ);
        buf.Bind(ref seconds);
    }
}
