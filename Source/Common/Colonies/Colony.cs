using System;
using System.Collections.Generic;
using System.Linq;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common;

/// <summary>
/// One player's own universe when <see cref="ServerSettings.separateColonies"/> is on. Only that player simulates it,
/// so there is nothing it could desync from. The server keeps the last snapshot plus every command issued since then,
/// which is enough for the player to continue where they left off.
/// </summary>
public class Colony(string username, int slot)
{
    public const int NoFaction = -1;

    /// Only changed by ColonyManager.Assign
    public string username = username;

    /// Decides the range of unique ids used by this colony, so that things from two colonies never share an id.
    public readonly int slot = slot;

    public int factionId = NoFaction;

    /// The player hasn't uploaded a snapshot of their own yet and starts from the base world, without any maps.
    public bool fresh;

    public byte[]? savedGame;
    public byte[]? sessionData;
    public int snapshotTick;
    public Dictionary<int, byte[]> mapData = new();

    // Serialized commands issued since the snapshot, in execution order
    public List<byte[]> cmds = [];

    // How many commands were issued before the first one in cmds
    public int trimmedCmds;
    public int SentCmds => trimmedCmds + cmds.Count;

    /// Only advances while the player is connected and keeping up. Commands are scheduled against this.
    public int clock;
    public int sentCmdsSnapshot;
    private double realTime;

    /// What the other players get to see. Null until the player has a faction of their own.
    public ColonyState? publicState;

    /// Ids of the transfers already received. A sender repeats a transfer when it reconnects and replays its commands.
    public HashSet<string> receivedTransfers = [];

    /// The missing players this colony was last told to wait for, separated by commas. Null when we don't know, like after
    /// a restart.
    public string? waitingFor;

    public bool HasSnapshot => savedGame != null;

    public void AddCommand(ScheduledCommand cmd) => cmds.Add(ScheduledCommand.Serialize(cmd));

    /// <summary>
    /// Replaces the stored snapshot and drops the commands which are already part of it.
    /// </summary>
    /// <param name="executedCmds">The number of commands, counted from the colony's beginning, that the snapshot includes</param>
    public bool TryAcceptSnapshot(int executedCmds, int tick, byte[] game, byte[] session, Dictionary<int, byte[]> maps)
    {
        if (game.Length == 0 || executedCmds < trimmedCmds || executedCmds > SentCmds ||
            tick < snapshotTick || tick > clock)
            return false;

        cmds.RemoveRange(0, executedCmds - trimmedCmds);
        trimmedCmds = executedCmds;

        SetSnapshot(tick, game, session, maps);
        fresh = false;

        return true;
    }

    public void SetSnapshot(int tick, byte[] game, byte[]? session, Dictionary<int, byte[]> maps)
    {
        snapshotTick = tick;
        savedGame = game;
        sessionData = session;
        mapData = maps;
    }

    public const int MaxTicksBehindWhilePlaying = 90;
    public const int MaxTicksBehindWhileSimulating = 40;

    /// Lets the colony's time pass, unless its player is paused by the game's menus or can't keep up.
    public void Advance(double elapsedMs, ServerPlayer player)
    {
        realTime += elapsedMs;

        for (int ticked = 0; realTime > 0 && ticked < 2; ticked++)
        {
            var playing = player.status == PlayerStatus.Playing;
            var maxBehind = playing ? MaxTicksBehindWhilePlaying : MaxTicksBehindWhileSimulating;

            if (!player.frozen && player.ExtrapolatedTicksBehind <= maxBehind)
            {
                clock++;
                sentCmdsSnapshot = SentCmds;
            }

            // Run up to three times slower depending on ticksBehind
            var slowdown = playing ? Math.Min(player.ticksBehind / 60f, 2f) : 0f;
            realTime -= TimePerTick(player) * (1f + slowdown);
        }

        if (realTime > 0)
            realTime = 0;
    }

    public static float TimePerTick(ServerPlayer player) =>
        player.status != PlayerStatus.Playing ?
            MultiplayerServer.StandardTimePerTick :
            Math.Clamp(
                player.frameTime,
                MultiplayerServer.StandardTimePerTick,
                MultiplayerServer.StandardTimePerTick * 4f);

    private const int FormatVersion = 1;

    public byte[] Serialize()
    {
        var writer = new ByteWriter();
        writer.WriteInt32(FormatVersion);
        writer.WriteString(username);
        writer.WriteInt32(slot);
        writer.WriteInt32(factionId);
        writer.WriteBool(fresh);
        writer.WriteInt32(clock);
        writer.WriteInt32(trimmedCmds);

        writer.WriteInt32(cmds.Count);
        foreach (var cmd in cmds)
            writer.WritePrefixedBytes(cmd);

        writer.WriteBool(savedGame != null);
        if (savedGame != null)
        {
            writer.WriteInt32(snapshotTick);
            writer.WritePrefixedBytes(savedGame);
            writer.WritePrefixedBytes(sessionData ?? []);
            writer.WriteInt32(mapData.Count);
            foreach (var (mapId, data) in mapData)
            {
                writer.WriteInt32(mapId);
                writer.WritePrefixedBytes(data);
            }
        }

        writer.WriteBool(publicState != null);
        if (publicState is { } state)
            writer.WritePrefixedBytes(state.Serialize());

        writer.WriteInt32(receivedTransfers.Count);
        foreach (var id in receivedTransfers)
            writer.WriteString(id);

        return writer.ToArray();
    }

    public static Colony Deserialize(byte[] data)
    {
        var reader = new ByteReader(data);

        var version = reader.ReadInt32();
        if (version != FormatVersion)
            throw new Exception($"Unknown colony format version {version}, expected {FormatVersion}");

        var colony = new Colony(reader.ReadString(), reader.ReadInt32())
        {
            factionId = reader.ReadInt32(),
            fresh = reader.ReadBool(),
            clock = reader.ReadInt32(),
            trimmedCmds = reader.ReadInt32()
        };

        var cmdCount = reader.ReadInt32();
        for (int i = 0; i < cmdCount; i++)
            colony.cmds.Add(reader.ReadPrefixedBytes()!);

        if (reader.ReadBool())
        {
            colony.snapshotTick = reader.ReadInt32();
            colony.savedGame = reader.ReadPrefixedBytes();
            colony.sessionData = reader.ReadPrefixedBytes();
            var mapCount = reader.ReadInt32();
            for (int i = 0; i < mapCount; i++)
            {
                var mapId = reader.ReadInt32();
                colony.mapData[mapId] = reader.ReadPrefixedBytes()!;
            }
        }

        if (reader.ReadBool())
            colony.publicState = ColonyState.Deserialize(reader.ReadPrefixedBytes()!);

        var transferCount = reader.ReadInt32();
        for (int i = 0; i < transferCount; i++)
            colony.receivedTransfers.Add(reader.ReadString());

        colony.sentCmdsSnapshot = colony.SentCmds;
        return colony;
    }
}
