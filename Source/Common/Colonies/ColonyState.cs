using System.Collections.Generic;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common;

/// <summary>
/// The parts of a colony other players see on their own world map.
/// </summary>
public record struct ColonyState : IPacketBufferable
{
    public int factionId;
    public string factionName;
    public byte r, g, b;
    public List<ColonyWorldObject> settlements;
    public List<ColonyWorldObject> caravans;

    /// Factions of the players this one considers an enemy
    public List<int> hostileTo;

    /// Maps other than settlements, see <see cref="ColonyManager.CampIdOffset"/>
    public List<ColonyWorldObject> camps;

    /// What changes the weather and the like around it, also for the others
    public List<ColonyConditionCauser> conditionCausers;

    // Has to fit into a command
    public const int MaxWorldObjects = 200;
    public const int MaxNameLength = 64;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref factionId);
        buf.Bind(ref factionName, MaxNameLength);
        buf.Bind(ref r);
        buf.Bind(ref g);
        buf.Bind(ref b);
        buf.Bind(ref settlements, BinderOf.Identity<ColonyWorldObject>(), MaxWorldObjects);
        buf.Bind(ref caravans, BinderOf.Identity<ColonyWorldObject>(), MaxWorldObjects);

        // Missing in worlds from before protocol 1059
        hostileTo ??= [];
        camps ??= [];
        if (buf is not PacketReader || buf.DataRemaining)
        {
            buf.Bind(ref hostileTo, BinderOf.Int(), ColonyManager.MaxSlots);
            buf.Bind(ref camps, BinderOf.Identity<ColonyWorldObject>(), MaxWorldObjects);
        }

        // Missing in worlds from before protocol 1063
        conditionCausers ??= [];
        if (buf is not PacketReader || buf.DataRemaining)
            buf.Bind(ref conditionCausers, BinderOf.Identity<ColonyConditionCauser>(), ColonyConditionCauser.MaxCount);
    }

    public byte[] Serialize()
    {
        var writer = new ByteWriter();
        Bind(new PacketWriter(writer));
        return writer.ToArray();
    }

    public static ColonyState Deserialize(byte[] data)
    {
        var state = new ColonyState();
        state.Bind(new PacketReader(new ByteReader(data)));
        return state;
    }
}

public record struct ColonyWorldObject(int id, int tile, int layer, string name) : IPacketBufferable
{
    public int id = id;
    public int tile = tile;
    public int layer = layer;
    public string name = name;

    public void Bind(PacketBuffer buf)
    {
        buf.Bind(ref id);
        buf.Bind(ref tile);
        buf.Bind(ref layer);
        buf.Bind(ref name, ColonyState.MaxNameLength);
    }
}
