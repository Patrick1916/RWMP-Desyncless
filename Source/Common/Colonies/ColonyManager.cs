using System;
using System.Collections.Generic;
using System.Linq;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common;

/// <summary>
/// Keeps the players' colonies apart when <see cref="ServerSettings.separateColonies"/> is on: commands go only to
/// the player who issued them, and players learn about each other through <see cref="ColonyState"/>, transfers and
/// notices. Anything that changes a colony is a command in its log, so that replaying the log reproduces it exactly.
/// </summary>
public class ColonyManager(MultiplayerServer server)
{
    /// Ids are split into ranges of this size, see <see cref="Colony.slot"/>
    public const int IdsPerSlot = 100_000_000;
    public const int MaxSlots = int.MaxValue / IdsPerSlot;

    private readonly Dictionary<string, Colony> colonies = new();

    // The host's client saves the colonies from its main thread
    private readonly object sync = new();

    public bool Enabled => !server.BootstrapMode && server.settings is { separateColonies: true, multifaction: true };

    public Colony? Get(string? username)
    {
        lock (sync)
            return username != null && colonies.TryGetValue(username, out var colony) ? colony : null;
    }

    public List<Colony> All
    {
        get
        {
            lock (sync)
                return colonies.Values.OrderBy(c => c.slot).ToList();
        }
    }

    public static int SlotOf(int factionId) => factionId / IdsPerSlot;

    /// The slot of the colony in the world the server was started with. Not the first one if somebody hosts a save they
    /// made while playing on another player's server.
    public int BaseSlot => SlotOf(server.worldData.hostFactionId);

    private Colony? BaseColony => colonies.Values.FirstOrDefault(c => c.slot == BaseSlot);

    /// <returns>Null when there is no room for another colony</returns>
    public Colony? GetOrCreate(string username)
    {
        lock (sync)
        {
            if (colonies.TryGetValue(username, out var existing))
                return existing;

            Colony colony;
            if (OwnsBaseColony(username))
            {
                colony = new Colony(username, BaseSlot)
                {
                    factionId = server.worldData.hostFactionId,
                    clock = server.gameTimer
                };

                // Not known yet when hosting, see SetBaseSnapshot
                if (server.worldData.savedGame is { } game)
                {
                    colony.SetSnapshot(server.gameTimer, game, server.worldData.sessionData,
                        new Dictionary<int, byte[]>(server.worldData.mapData));

                    colony.cmds.AddRange(server.worldData.mapCmds.Values
                        .SelectMany(c => c)
                        .OrderBy(c => ScheduledCommand.Deserialize(new ByteReader(c)).ticks));
                }
            }
            else
            {
                var slot = colonies.Values.Select(c => c.slot).Append(BaseSlot).Max() + 1;
                if (slot >= MaxSlots)
                    return null;

                var baseColony = BaseColony;
                var game = baseColony?.savedGame ?? server.worldData.savedGame ??
                           throw new InvalidOperationException("No world to start a new colony in");
                var tick = baseColony is { HasSnapshot: true } ? baseColony.snapshotTick : server.gameTimer;

                colony = new Colony(username, slot)
                {
                    factionId = server.worldData.spectatorFactionId,
                    clock = tick,
                    fresh = true
                };

                // Keep our own copy. The base colony moves on, but the commands we log need the world they started in.
                // Leave out the maps: they belong to somebody else.
                colony.SetSnapshot(tick, game, baseColony?.sessionData ?? server.worldData.sessionData, new());
            }

            colonies[username] = colony;
            ServerLog.Log($"New colony for {username} in slot {colony.slot}");

            return colony;
        }
    }

    private bool OwnsBaseColony(string username)
    {
        if (BaseColony != null) return false;
        if (!server.IsStandaloneServer) return username == server.hostUsername;
        return server.settings.colonyOwner.Length == 0 || server.settings.colonyOwner == username;
    }

    /// The host uploads its world only after joining
    public void SetBaseSnapshot(ServerPlayer player)
    {
        lock (sync)
            if (Get(player.Username) is { HasSnapshot: false } colony && colony.slot == BaseSlot)
                colony.SetSnapshot(server.startingTimer, server.worldData.savedGame!, server.worldData.sessionData,
                    server.worldData.mapData);
    }

    public void OnJoin(ServerPlayer player)
    {
        var colony = Get(player.Username)!;
        player.ticksBehindReceivedAt = colony.clock;

        // Bring the player's view of everybody else up to date
        foreach (var other in All)
            if (other != colony && other.publicState is { } state)
                Issue(colony, CommandType.ColonyState, ScheduledCommand.NoPlayer, state.Serialize());
    }

    public void Send(CommandType cmdType, int factionId, int mapId, byte[] data, ServerPlayer? source)
    {
        foreach (var colony in Targets(cmdType, source))
        {
            var isSource = source != null && colony.username == source.Username;
            Issue(
                colony, cmdType, source?.id ?? ScheduledCommand.NoPlayer, data,
                // Another player's faction doesn't have to exist in this colony's world
                source == null || isSource ? factionId : colony.factionId,
                mapId
            );
        }
    }

    private IEnumerable<Colony> Targets(CommandType cmdType, ServerPlayer? source)
    {
        var sharedTempo = !server.settings.asyncTime &&
                          cmdType is CommandType.GlobalTimeSpeed or CommandType.TimeSpeedVote;

        if (source != null && !sharedTempo)
            return Get(source.Username) is { } own ? [own] : [];

        return server.playerManager.Players
            .Where(p => p.hasJoined)
            .Select(p => Get(p.Username))
            .OfType<Colony>()
            .ToList();
    }

    private void Issue(Colony colony, CommandType cmdType, int playerId, byte[] data,
        int factionId = ScheduledCommand.NoFaction, int mapId = ScheduledCommand.Global)
    {
        var cmd = new ScheduledCommand(cmdType, colony.clock, factionId, mapId, playerId, data);

        lock (sync)
            colony.AddCommand(cmd);

        if (server.GetPlayer(colony.username) is { IsPlaying: true } player)
            player.SendPacket(ServerCommandPacket.From(cmd));
    }

    public void Tick(double elapsedMs)
    {
        foreach (var player in server.PlayingPlayers)
            Get(player.Username)?.Advance(elapsedMs, player);
    }

    public void SendTimeControl()
    {
        foreach (var player in server.PlayingPlayers)
            if (Get(player.Username) is { } colony)
                player.SendPacket(
                    new ServerTimeControlPacket(colony.clock, colony.sentCmdsSnapshot, Colony.TimePerTick(player)),
                    reliable: false
                );
    }

    public void HandleSnapshot(ServerPlayer player, ClientColonySnapshotPacket packet)
    {
        if (Get(player.Username) is not { } colony) return;

        bool accepted;
        lock (sync)
            accepted = colony.TryAcceptSnapshot(packet.executedCmds, packet.tick, packet.savedGame, packet.sessionData,
                packet.mapData);

        if (!accepted)
        {
            ServerLog.Error($"Rejected colony snapshot from {player.Username}: tick={packet.tick}, " +
                            $"clock={colony.clock}, cmds={packet.executedCmds}, sent={colony.SentCmds}");
            return;
        }

        ServerLog.Detail($"Accepted colony snapshot from {player.Username} at tick {packet.tick}, " +
                         $"{colony.cmds.Count} commands left");
        Persist(colony);
    }

    public void HandleState(ServerPlayer player, ColonyState state)
    {
        if (Get(player.Username) is not { } colony) return;

        // Only accept states of the player's own faction
        if (state.factionId != colony.factionId || state.factionId == server.worldData.spectatorFactionId)
            return;

        // Clients send it again after reconnecting
        var data = state.Serialize();
        if (colony.publicState?.Serialize().AsSpan().SequenceEqual(data) == true) return;
        colony.publicState = state;

        // Players who are offline get it when they join
        foreach (var other in server.playerManager.Players.Where(p => p.hasJoined && p != player))
            if (Get(other.Username) is { } otherColony)
                Issue(otherColony, CommandType.ColonyState, ScheduledCommand.NoPlayer, data);
    }

    public void HandleTransfer(ServerPlayer player, ClientColonyTransferPacket packet)
    {
        if (Get(player.Username) is not { } source) return;

        if (packet.data.Length > ClientColonyTransferPacket.MaxDataLength)
        {
            ServerLog.Error($"Transfer from {player.Username} is too big: {packet.data.Length}");
            return;
        }

        var target = All.FirstOrDefault(c => c != source && c.factionId == packet.targetFactionId);
        if (target == null)
        {
            // They're already gone from the sender's colony, so give them back
            ServerLog.Error($"{player.Username} sent things to unknown faction {packet.targetFactionId}, returning them");
            target = source;
        }

        lock (sync)
            if (!target.receivedTransfers.Add($"{source.slot}:{packet.transferId}"))
                return;

        var writer = new ByteWriter();
        writer.WriteString(player.Username);
        writer.WritePrefixedBytes(packet.data);
        Issue(target, CommandType.ColonyTransfer, ScheduledCommand.NoPlayer, writer.ToArray(), target.factionId);

        Persist(target);
        Persist(source);
    }

    public void HandleNotice(ServerPlayer player, string text)
    {
        foreach (var other in server.PlayingPlayers.Where(p => p != player))
            other.SendPacket(new ServerNotificationPacket("MpColonyNotice") { args = [player.Username, text] });
    }

    /// <returns>Whether the player may switch to the faction</returns>
    public bool TrySetFaction(ServerPlayer player, int factionId)
    {
        if (Get(player.Username) is not { } colony) return false;
        if (All.Any(c => c != colony && c.factionId == factionId && factionId != server.worldData.spectatorFactionId))
            return false;

        colony.factionId = factionId;
        return true;
    }

    public void OnDisconnect(ServerPlayer player)
    {
        if (Get(player.Username) is { } colony)
            Persist(colony);
    }

    private void Persist(Colony colony)
    {
        if (server.persistence == null || !colony.HasSnapshot) return;

        try
        {
            server.persistence.WriteColony(colony);
        }
        catch (Exception e)
        {
            ServerLog.Error($"Failed to persist the colony of {colony.username}: {e}");
        }
    }

    public void PersistAll()
    {
        if (Enabled)
            foreach (var colony in All)
                Persist(colony);
    }

    public void Add(Colony colony)
    {
        lock (sync)
        {
            if (colonies.Values.Any(c => c.slot == colony.slot && c.username != colony.username))
                throw new InvalidOperationException($"Colony slot {colony.slot} is already taken");
            colonies[colony.username] = colony;
        }
    }

    /// Everything the host has to put into its own save so that the others can continue from it
    public Dictionary<string, byte[]> SerializeAllExcept(string username)
    {
        lock (sync)
            return colonies.Values
                .Where(c => c.username != username)
                .ToDictionary(c => c.username, c => c.Serialize());
    }
}
