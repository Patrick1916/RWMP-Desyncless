using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common;

/// Something in a player's world which causes a game condition in its surroundings, like a toxic spewer
public record struct ColonyConditionCauser : IPacketBufferable
{
    public int id;
    public int tile;
    public int layer;
    public int range;
    public string def;

    // What it does, depending on its kind
    public string weather;
    public byte gender;
    public byte droneLevel;
    public float temperature;

    public const int MaxCount = 50;
    public const int MaxDefNameLength = 200;

    public void Bind(PacketBuffer buf)
    {
        weather ??= "";

        buf.Bind(ref id);
        buf.Bind(ref tile);
        buf.Bind(ref layer);
        buf.Bind(ref range);
        buf.Bind(ref def, MaxDefNameLength);
        buf.Bind(ref weather, MaxDefNameLength);
        buf.Bind(ref gender);
        buf.Bind(ref droneLevel);
        buf.Bind(ref temperature);
    }
}
