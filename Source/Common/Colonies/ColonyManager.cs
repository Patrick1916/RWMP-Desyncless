using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
    /// Maps which don't belong to a settlement, like camps, are published by their own id. This keeps it apart from the
    /// ids of settlements.
    public const int CampIdOffset = IdsPerSlot / 2;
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
                var slot = colonies.Values.Select(c => c.slot).Append(BaseSlot).Append(highestRemovedSlot).Max() + 1;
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

    #region Changing who plays which colony

    /// Never a valid username, so nobody gets the colony of the initial save
    public const string NoOwner = "-";

    // Others may still have things from a removed colony, so its ids must not be used again
    private int highestRemovedSlot;

    public void ReserveSlot(int slot) => highestRemovedSlot = Math.Max(highestRemovedSlot, slot);

    /// The owner of the initial save hasn't been here yet. Null if they have. Empty if it goes to whoever joins first.
    public string? UnclaimedBaseOwner
    {
        get
        {
            lock (sync)
                return server.IsStandaloneServer && BaseColony == null ? server.settings.colonyOwner : null;
        }
    }

    /// <summary>
    /// Gives a colony to another player. If they have one already, the two are swapped, so nothing gets lost. Whoever is
    /// affected and connected has to join again.
    /// </summary>
    /// <returns>False if there is no such colony</returns>
    public bool Assign(int slot, string username)
    {
        lock (sync)
        {
            var colony = colonies.Values.FirstOrDefault(c => c.slot == slot);
            var other = Get(username);

            if (colony == null)
            {
                if (slot != BaseSlot || UnclaimedBaseOwner is not { } owner) return false;

                if (other == null)
                {
                    server.settings.colonyOwner = username;
                    return true;
                }

                // Create it for its current owner first, then swap
                if (owner.Length == 0 || owner == NoOwner || owner == username)
                    owner = FreeUsername();
                server.settings.colonyOwner = owner;
                colony = GetOrCreate(owner)!;
            }

            if (colony == other) return true;

            var previous = colony.username;
            DisconnectPlayer(previous);
            DisconnectPlayer(username);

            colonies.Remove(previous);
            colonies.Remove(username);
            Rename(colony, username);
            if (other != null)
                Rename(other, previous);

            ServerLog.Log($"The colony in slot {slot} now belongs to {username} instead of {previous}");
            return true;
        }

        void Rename(Colony colony, string to)
        {
            server.persistence?.RenameColony(colony, to);
            colony.username = to;
            colonies[to] = colony;
            Persist(colony);
        }
    }

    private string FreeUsername() =>
        Enumerable.Range(1, MaxSlots + 1).Select(i => $"Frei{i}").First(name => !colonies.ContainsKey(name));

    /// <summary>
    /// Removes a player and their colony from the world. The stored colony is moved to another directory.
    /// </summary>
    /// <returns>False if there is no such colony</returns>
    public bool Remove(int slot)
    {
        lock (sync)
        {
            var colony = colonies.Values.FirstOrDefault(c => c.slot == slot);
            if (colony == null && (slot != BaseSlot || UnclaimedBaseOwner == null)) return false;

            if (slot == BaseSlot)
                server.settings.colonyOwner = NoOwner;
            if (colony == null) return true;

            DisconnectPlayer(colony.username);
            Persist(colony);
            server.persistence?.RetireColony(colony);
            colonies.Remove(colony.username);
            ReserveSlot(slot);

            // Clears the others' world maps. Players who are offline get it as part of their colony's commands.
            if (colony.publicState is { } state)
            {
                var empty = (state with { settlements = [], caravans = [], camps = [], conditionCausers = [] }).Serialize();
                foreach (var other in All)
                {
                    Issue(other, CommandType.ColonyState, ScheduledCommand.NoPlayer, empty);
                    Persist(other);
                }
            }

            ServerLog.Log($"Removed {colony.username} and their colony in slot {slot}");
            return true;
        }
    }

    private void DisconnectPlayer(string username)
    {
        foreach (var player in server.playerManager.Players.Where(p => p.Username == username).ToList())
            player.Disconnect(MpDisconnectReason.Kick);
    }

    #endregion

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
        if (source != null && mapId >= 0 && Get(source.Username) is { } own && SlotOf(mapId) != own.slot)
        {
            SendToOtherMap(cmdType, mapId, data, source, own);
            return;
        }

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

    /// Orders for the player's pawns on another player's map. Only the owner of the map executes them.
    private void SendToOtherMap(CommandType cmdType, int mapId, byte[] data, ServerPlayer source, Colony own)
    {
        // The rest, like the map's tempo, is up to its owner
        if (cmdType is not (CommandType.Sync or CommandType.Designator or CommandType.DebugTools)) return;

        var target = All.FirstOrDefault(c => c.slot == SlotOf(mapId));
        if (target != null && server.GetPlayer(target.username) is { IsPlaying: true })
            Issue(target, cmdType, source.id, data, own.factionId, mapId);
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

        UpdateWaiting();
    }

    /// Players only play together: everybody's time stands still while somebody is missing. It has to be a command,
    /// because it changes how the colony continues. The clock goes on, so that orders still work.
    private void UpdateWaiting()
    {
        foreach (var player in server.PlayingIngamePlayers)
        {
            if (Get(player.Username) is not { HasSnapshot: true } colony) continue;

            // Somebody who is still founding their colony needs their time to go on
            var waitingFor = server.settings.waitForEveryone && IsFounded(colony)
                ? string.Join(", ", MissingPlayers(colony))
                : "";

            if (colony.waitingFor == waitingFor) continue;
            colony.waitingFor = waitingFor;

            Issue(colony, CommandType.ColonyPause, ScheduledCommand.NoPlayer, new ByteWriter().WriteString(waitingFor).ToArray());
        }
    }

    private IEnumerable<string> MissingPlayers(Colony waiting)
    {
        // The owner of the initial save hasn't been here yet
        if (UnclaimedBaseOwner is { Length: > 0 } owner && owner != NoOwner)
            yield return owner;

        foreach (var colony in All)
            if (colony != waiting && IsMissing(colony))
                yield return colony.username;
    }

    public bool IsFounded(Colony colony) =>
        colony.factionId != Colony.NoFaction && colony.factionId != server.worldData.spectatorFactionId;

    /// Whoever is here has to have finished loading and founding their colony. Whoever left without one isn't missed.
    public bool IsMissing(Colony colony) =>
        server.GetPlayer(colony.username) is { hasJoined: true } player
            ? !player.IsPlaying || player.status != PlayerStatus.Playing || !IsFounded(colony)
            : IsFounded(colony);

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
        writer.WriteByte((byte)packet.kind);
        writer.WriteString(player.Username);
        writer.WriteInt32(source.factionId);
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

    // Settlements being watched, by the name of the watcher
    private readonly Dictionary<string, int> watched = new();

    private Colony? OwnerOf(int settlementId) =>
        All.FirstOrDefault(c => c.publicState is { } s && s.settlements.Concat(s.camps).Any(o => o.id == settlementId));

    private void StopWatching(string username)
    {
        if (!watched.Remove(username, out var settlementId) || watched.ContainsValue(settlementId)) return;

        if (OwnerOf(settlementId) is { } owner && server.GetPlayer(owner.username) is { IsPlaying: true } player)
            player.SendPacket(new ServerColonyWatchPacket(settlementId, false));
    }

    public void HandleWatch(ServerPlayer player, ClientColonyWatchPacket packet)
    {
        StopWatching(player.Username);
        if (!packet.watching) return;

        var owner = OwnerOf(packet.settlementId);
        if (owner == null || owner.username == player.Username)
        {
            SendView(player, new(packet.settlementId, ColonyViewKind.Unavailable, []));
            return;
        }

        if (server.GetPlayer(owner.username) is { IsPlaying: true, status: PlayerStatus.Playing } ownerPlayer)
        {
            watched[player.Username] = packet.settlementId;
            ownerPlayer.SendPacket(new ServerColonyWatchPacket(packet.settlementId, true));
        }
        else if (FindSavedMap(owner, packet.settlementId) is { } map)
            SendView(player, new(packet.settlementId, ColonyViewKind.SavedMap, map));
        else
            SendView(player, new(packet.settlementId, ColonyViewKind.Unavailable, []));
    }

    /// Maps are compressed xml and reference the settlement they belong to
    private static byte[]? FindSavedMap(Colony colony, int settlementId)
    {
        if (colony.mapData.TryGetValue(settlementId - CampIdOffset, out var camp))
            return camp;

        var marker = $"<parent>WorldObject_{settlementId}</parent>";

        foreach (var data in colony.mapData.Values)
        {
            try
            {
                using var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
                using var reader = new StreamReader(gzip);

                // It's part of the map info at the very beginning
                var start = new char[65536];
                var length = reader.ReadBlock(start, 0, start.Length);
                if (new string(start, 0, length).Contains(marker))
                    return data;
            }
            catch (InvalidDataException e)
            {
                ServerLog.Error($"Couldn't read a map of {colony.username}: {e.Message}");
            }
        }

        return colony.mapData.Count == 1 ? colony.mapData.Values.First() : null;
    }

    public void HandleView(ServerPlayer player, ClientColonyViewPacket packet)
    {
        if (OwnerOf(packet.settlementId) is not { } owner || owner.username != player.Username) return;

        foreach (var (watcher, settlementId) in watched)
            if (settlementId == packet.settlementId && server.GetPlayer(watcher) is { IsPlaying: true } watchingPlayer)
                SendView(watchingPlayer, new(packet.settlementId, packet.kind, packet.data));
    }

    private static void SendView(ServerPlayer player, ServerColonyViewPacket packet) =>
        player.conn.SendFragmented(packet.Serialize());

    public void OnDisconnect(ServerPlayer player)
    {
        StopWatching(player.Username);

        if (Get(player.Username) is not { } colony) return;
        Persist(colony);

        // Watching it again shows what was saved
        foreach (var (watcher, settlementId) in watched.ToList())
        {
            if (OwnerOf(settlementId) != colony) continue;
            watched.Remove(watcher);
            if (server.GetPlayer(watcher) is { IsPlaying: true } watchingPlayer)
                SendView(watchingPlayer, new(settlementId, ColonyViewKind.OwnerLeft, []));
        }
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
