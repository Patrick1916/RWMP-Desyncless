using System.IO.Compression;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using Multiplayer.Common.Util;

namespace Tests;

[TestFixture]
public class SeparateColoniesTest
{
    private const int HostFaction = 10;
    private const int SpectatorFaction = 11;
    private const int FriendFaction = 100_000_012;

    private MultiplayerServer server = null!;
    private int nextPlayerId;

    [SetUp]
    public void SetUp()
    {
        server = CreateServer();
        server.hostUsername = "host";
        nextPlayerId = 0;
    }

    [TearDown]
    public void TearDown() => MultiplayerServer.instance = null;

    private static MultiplayerServer CreateServer(bool standalone = false)
    {
        var server = MultiplayerServer.instance = new MultiplayerServer(new ServerSettings
        {
            gameName = "Test",
            lan = false,
            multifaction = true,
            separateColonies = true,
            asyncTime = true
        })
        {
            IsStandaloneServer = standalone,
            gameTimer = 500,
            startingTimer = 500
        };
        server.worldData.hostFactionId = HostFaction;
        server.worldData.spectatorFactionId = SpectatorFaction;
        server.StartInitData().SetResult(new ServerInitData([], false, "", [], [], default, new()));
        return server;
    }

    private (ServerPlayer player, RecordingConnection conn, Colony colony) Join(string username)
    {
        var conn = new RecordingConnection(username);
        var player = new ServerPlayer(nextPlayerId++, conn);
        conn.serverPlayer = player;
        server.playerManager.Players.Add(player);
        var colony = server.colonies.GetOrCreate(username)!;
        conn.ChangeState(ConnectionStateEnum.ServerPlaying);
        server.playerManager.OnJoin(player);
        player.UpdateStatus(PlayerStatus.Playing);
        return (player, conn, colony);
    }

    private (ServerPlayer player, RecordingConnection conn, Colony colony) JoinHost()
    {
        var host = Join("host");
        server.worldData.savedGame = [1];
        server.worldData.sessionData = [2];
        server.worldData.mapData = new() { [0] = [3] };
        server.colonies.SetBaseSnapshot(host.player);
        return host;
    }

    private (ServerPlayer player, RecordingConnection conn, Colony colony) JoinFriend()
    {
        var friend = Join("friend");
        friend.conn.GetState<ServerPlayingState>()!.HandleSetFaction(new ClientSetFactionPacket(friend.player.id, FriendFaction));
        return friend;
    }

    private static ColonyState State(int factionId, string name = "Colony") => new()
    {
        factionId = factionId,
        factionName = name,
        settlements = [new ColonyWorldObject(5, 42, 0, "Home")],
        caravans = []
    };

    private static ClientColonySnapshotPacket Snapshot(int tick, int executedCmds) => new()
    {
        tick = tick,
        executedCmds = executedCmds,
        savedGame = [7],
        sessionData = [8],
        mapData = new() { [100_000_000] = [9] }
    };

    [TestCase(CommandType.Sync)]
    [TestCase(CommandType.Designator)]
    [TestCase(CommandType.MapTimeSpeed)]
    [TestCase(CommandType.GlobalTimeSpeed)]
    [TestCase(CommandType.PlayerCount)]
    public void CommandsOnlyReachTheirIssuer(CommandType type)
    {
        var host = JoinHost();
        var friend = JoinFriend();
        var hostCmds = host.colony.SentCmds;
        friend.conn.SentCommands.Clear();
        host.conn.SentCommands.Clear();

        server.commands.Send(type, FriendFaction, 3, [0, 0, 0, 0], friend.player);

        Assert.That(friend.conn.SentCommands.Select(c => (c.type, c.mapId, c.playerId)),
            Is.EqualTo(new[] { (type, 3, friend.player.id) }));
        Assert.That(host.conn.SentCommands, Is.Empty);
        Assert.That(host.colony.SentCmds, Is.EqualTo(hostCmds));
    }

    [Test]
    public void TempoIsSharedWithoutAsyncTime()
    {
        server.settings.asyncTime = false;
        var host = JoinHost();
        var friend = JoinFriend();
        host.conn.SentCommands.Clear();

        server.commands.Send(CommandType.GlobalTimeSpeed, FriendFaction, ScheduledCommand.Global, [0], friend.player);

        // The friend's faction might not exist in the host's world
        Assert.That(host.conn.SentCommands.Single().factionId, Is.EqualTo(HostFaction));
        Assert.That(friend.conn.SentCommands.Last().factionId, Is.EqualTo(FriendFaction));
    }

    [Test]
    public void NewPlayerStartsInBaseWorldWithoutMaps()
    {
        var host = JoinHost();
        var friend = Join("friend");

        Assert.That(host.colony.slot, Is.EqualTo(0));
        Assert.That(host.colony.fresh, Is.False);
        Assert.That(host.colony.mapData, Has.Count.EqualTo(1));

        Assert.That(friend.colony.slot, Is.EqualTo(1));
        Assert.That(friend.colony.fresh, Is.True);
        Assert.That(friend.colony.savedGame, Is.EqualTo(new byte[] { 1 }));
        Assert.That(friend.colony.mapData, Is.Empty);
        Assert.That(friend.player.FactionId, Is.EqualTo(SpectatorFaction));
        Assert.That(friend.colony.clock, Is.EqualTo(500));
    }

    [Test]
    public void ClocksAreIndependent()
    {
        var host = JoinHost();
        var friend = JoinFriend();

        host.player.frozen = true;
        for (int i = 0; i < 10; i++)
            server.colonies.Tick(MultiplayerServer.StandardTimePerTick);

        Assert.That(host.colony.clock, Is.EqualTo(500));
        Assert.That(friend.colony.clock, Is.EqualTo(510));

        server.commands.Send(CommandType.Sync, HostFaction, 0, [0, 0, 0, 0], host.player);
        server.commands.Send(CommandType.Sync, FriendFaction, 0, [0, 0, 0, 0], friend.player);
        Assert.That(host.conn.SentCommands.Last().ticks, Is.EqualTo(500));
        Assert.That(friend.conn.SentCommands.Last().ticks, Is.EqualTo(510));
    }

    [Test]
    public void ClockWaitsForSlowPlayerOnly()
    {
        var host = JoinHost();
        var friend = JoinFriend();
        friend.player.ticksBehind = 200;
        friend.player.ticksBehindReceivedAt = friend.player.Timer;

        for (int i = 0; i < 10; i++)
            server.colonies.Tick(MultiplayerServer.StandardTimePerTick);

        Assert.That(friend.colony.clock, Is.EqualTo(500));
        Assert.That(host.colony.clock, Is.EqualTo(510));
    }

    [Test]
    public void SnapshotTrimsExecutedCommands()
    {
        var host = JoinHost();
        for (byte i = 0; i < 3; i++)
            server.commands.Send(CommandType.Sync, HostFaction, 0, [i, 0, 0, 0], host.player);

        var sent = host.colony.SentCmds;
        server.colonies.HandleSnapshot(host.player, Snapshot(500, sent - 1));

        Assert.That(host.colony.SentCmds, Is.EqualTo(sent));
        Assert.That(host.colony.cmds, Has.Count.EqualTo(1));
        Assert.That(ScheduledCommand.Deserialize(new ByteReader(host.colony.cmds[0])).data[0], Is.EqualTo(2));
        Assert.That(host.colony.savedGame, Is.EqualTo(new byte[] { 7 }));
    }

    [TestCase(499, 0)] // Older than the one we have
    [TestCase(501, 0)] // From the future
    [TestCase(500, 1000)] // Commands we never sent
    public void ImpossibleSnapshotsAreRejected(int tick, int extraCmds)
    {
        var host = JoinHost();
        server.colonies.HandleSnapshot(host.player, Snapshot(tick, host.colony.SentCmds + extraCmds));
        Assert.That(host.colony.savedGame, Is.EqualTo(new byte[] { 1 }));
    }

    [Test]
    public void FreshColonyKeepsItsStartingWorldUntilItsFirstSnapshot()
    {
        var host = JoinHost();
        var friend = JoinFriend();

        host.colony.clock = 900;
        server.colonies.HandleSnapshot(host.player, Snapshot(900, host.colony.SentCmds));
        Assert.That(friend.colony.savedGame, Is.EqualTo(new byte[] { 1 }));
        Assert.That(friend.colony.fresh, Is.True);

        server.colonies.HandleSnapshot(friend.player, Snapshot(500, friend.colony.SentCmds));
        Assert.That(friend.colony.fresh, Is.False);
    }

    [Test]
    public void StatesReachOnlinePlayersAndLaterJoiners()
    {
        var host = JoinHost();
        var friend = JoinFriend();

        server.colonies.HandleState(friend.player, State(FriendFaction));
        Assert.That(host.conn.SentCommands.Last().type, Is.EqualTo(CommandType.ColonyState));
        Assert.That(ColonyState.Deserialize(host.conn.SentCommands.Last().data).factionId, Is.EqualTo(FriendFaction));
        Assert.That(friend.conn.SentCommands.Any(c => c.type == CommandType.ColonyState), Is.False);

        var third = Join("third");
        Assert.That(third.conn.SentCommands.Single(c => c.type == CommandType.ColonyState).data,
            Is.EqualTo(host.conn.SentCommands.Last(c => c.type == CommandType.ColonyState).data));
    }

    [Test]
    public void StateOfSomebodyElsesFactionIsIgnored()
    {
        JoinHost();
        var friend = JoinFriend();
        server.colonies.HandleState(friend.player, State(HostFaction));
        Assert.That(friend.colony.publicState, Is.Null);
    }

    [Test]
    public void PlayersCannotTakeOverOtherColonies()
    {
        var host = JoinHost();
        var friend = JoinFriend();
        var state = friend.conn.GetState<ServerPlayingState>()!;

        state.HandleSetFaction(new ClientSetFactionPacket(friend.player.id, HostFaction));
        state.HandleSetFaction(new ClientSetFactionPacket(host.player.id, FriendFaction));

        Assert.That(friend.player.FactionId, Is.EqualTo(FriendFaction));
        Assert.That(host.player.FactionId, Is.EqualTo(HostFaction));
    }

    [Test]
    public void TransferIsDeliveredOnceEvenToOfflinePlayers()
    {
        var host = JoinHost();
        var friend = JoinFriend();
        server.playerManager.SetDisconnected(friend.conn, MpDisconnectReason.ClientLeft);
        var before = friend.colony.SentCmds;

        var transfer = new ClientColonyTransferPacket
            { transferId = "1", targetFactionId = FriendFaction, data = [1, 2, 3] };
        server.colonies.HandleTransfer(host.player, transfer);
        server.colonies.HandleTransfer(host.player, transfer);

        Assert.That(friend.colony.SentCmds, Is.EqualTo(before + 1));
        var cmd = ScheduledCommand.Deserialize(new ByteReader(friend.colony.cmds.Last()));
        Assert.That(cmd.type, Is.EqualTo(CommandType.ColonyTransfer));
        Assert.That(cmd.factionId, Is.EqualTo(FriendFaction));
        var reader = new ByteReader(cmd.data);
        Assert.That(reader.ReadString(), Is.EqualTo("host"));
        Assert.That(reader.ReadPrefixedBytes(), Is.EqualTo(new byte[] { 1, 2, 3 }));
    }

    [Test]
    public void TransferToUnknownFactionIsReturned()
    {
        var host = JoinHost();
        server.colonies.HandleTransfer(host.player,
            new ClientColonyTransferPacket { transferId = "1", targetFactionId = 999, data = [1] });
        Assert.That(host.conn.SentCommands.Last().type, Is.EqualTo(CommandType.ColonyTransfer));
    }

    [Test]
    public void DisconnectDoesNotDisturbOthers()
    {
        var host = JoinHost();
        var friend = JoinFriend();
        friend.player.currentMapId = 100_000_000;
        host.conn.SentCommands.Clear();

        server.playerManager.SetDisconnected(friend.conn, MpDisconnectReason.ClientLeft);

        Assert.That(host.conn.SentCommands, Is.Empty);

        // The map viewer count is part of the friend's own simulation
        Assert.That(friend.colony.cmds.Select(c => ScheduledCommand.Deserialize(new ByteReader(c)).type),
            Does.Contain(CommandType.PlayerCount));

        server.colonies.Tick(1000);
        Assert.That(friend.colony.clock, Is.EqualTo(500));
    }

    [Test]
    public void LoadingSendsOwnColony()
    {
        JoinHost();
        var friend = JoinFriend();
        friend.conn.RawPackets.Clear();

        friend.conn.GetState<ServerPlayingState>()!.HandleRejoin(new ByteReader([]));

        // Small enough to not be fragmented
        var raw = friend.conn.RawPackets.Single(p => (Packets)(p[0] & 0x3F) == Packets.Server_WorldData);
        var reader = new ByteReader(raw[1..]);
        Assert.That(reader.ReadInt32(), Is.EqualTo(FriendFaction));
        Assert.That(reader.ReadInt32(), Is.EqualTo(500)); // Clock
        var sentCmds = reader.ReadInt32();
        Assert.That(reader.ReadBool(), Is.False); // Frozen
        Assert.That(reader.ReadBool(), Is.True); // Separate colonies
        Assert.That(reader.ReadInt32(), Is.EqualTo(1)); // Slot
        Assert.That(reader.ReadBool(), Is.True); // Fresh
        Assert.That(reader.ReadPrefixedBytes(), Is.EqualTo(new byte[] { 1 }));
        Assert.That(reader.ReadPrefixedBytes(), Is.EqualTo(new byte[] { 2 }));
        Assert.That(reader.ReadInt32(), Is.EqualTo(1));
        Assert.That(reader.ReadInt32(), Is.EqualTo(ScheduledCommand.Global));
        var cmdCount = reader.ReadInt32();
        Assert.That(cmdCount, Is.EqualTo(sentCmds));
        for (int i = 0; i < cmdCount; i++)
            reader.ReadPrefixedBytes();
        Assert.That(reader.ReadInt32(), Is.EqualTo(0)); // Maps
        Assert.That(reader.ReadInt32(), Is.EqualTo(0)); // Sync infos
        Assert.That(reader.Left, Is.EqualTo(0));
    }

    [Test]
    public void ColoniesSurviveSerialization()
    {
        JoinHost();
        var friend = JoinFriend();
        server.colonies.HandleState(friend.player, State(FriendFaction, "Friends"));
        server.playerManager.SendInitDataCommand(friend.player);
        server.colonies.HandleSnapshot(friend.player, Snapshot(500, 1));
        friend.colony.receivedTransfers.Add("0:1");

        var saved = server.colonies.SerializeAllExcept("host");
        Assert.That(saved.Keys, Is.EqualTo(new[] { "friend" }));

        var loaded = Colony.Deserialize(saved["friend"]);
        Assert.That(loaded.username, Is.EqualTo("friend"));
        Assert.That(loaded.slot, Is.EqualTo(1));
        Assert.That(loaded.factionId, Is.EqualTo(FriendFaction));
        Assert.That(loaded.fresh, Is.False);
        Assert.That(loaded.clock, Is.EqualTo(500));
        Assert.That(loaded.SentCmds, Is.EqualTo(friend.colony.SentCmds));
        Assert.That(loaded.trimmedCmds, Is.EqualTo(1));
        Assert.That(loaded.mapData[100_000_000], Is.EqualTo(new byte[] { 9 }));
        Assert.That(loaded.publicState!.Value.factionName, Is.EqualTo("Friends"));
        Assert.That(loaded.receivedTransfers, Is.EquivalentTo(new[] { "0:1" }));

        // Returning to a restarted server continues the same colony
        server = CreateServer();
        server.hostUsername = "host";
        server.colonies.Add(loaded);
        JoinHost();
        Assert.That(Join("friend").colony, Is.SameAs(loaded));
        Assert.That(Join("third").colony.slot, Is.EqualTo(2));
    }

    [Test]
    public void StandaloneServerPersistsColonies()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            server = CreateServer(standalone: true);
            server.settings.colonyOwner = "owner";
            server.persistence = new StandalonePersistence(dir);
            server.worldData.savedGame = [1];
            server.worldData.mapData = new() { [0] = [3] };

            // Joining first doesn't matter if the owner is known
            var friend = Join("friend");
            var owner = Join("owner");
            Assert.That((friend.colony.slot, owner.colony.slot), Is.EqualTo((1, 0)));
            Assert.That((friend.player.FactionId, owner.player.FactionId), Is.EqualTo((SpectatorFaction, HostFaction)));

            server.colonies.HandleSnapshot(owner.player, Snapshot(500, 0));
            server.playerManager.SetDisconnected(friend.conn, MpDisconnectReason.ClientLeft);

            var restarted = CreateServer(standalone: true);
            new StandalonePersistence(dir).LoadColonies(restarted);
            Assert.That(restarted.colonies.All.Select(c => (c.username, c.slot)),
                Is.EqualTo(new[] { ("owner", 0), ("friend", 1) }));
            Assert.That(restarted.colonies.Get("owner")!.savedGame, Is.EqualTo(new byte[] { 7 }));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public void HostedSaveCanMoveToStandaloneServer()
    {
        JoinHost();
        JoinFriend();
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var savePath = Path.Combine(dir, "save.zip");
            using (var zip = ZipFile.Open(savePath, ZipArchiveMode.Create))
            {
                var info = new ReplayInfo
                {
                    name = "Moved", playerFaction = HostFaction, spectatorFaction = SpectatorFaction,
                    multifaction = true, separateColonies = true, sections = [new ReplaySection(0, 700)]
                };
                zip.AddEntry("world/000_save", new byte[] { 1 });
                zip.AddEntry("maps/000_0_save", new byte[] { 3 });
                zip.AddEntry("info", ReplayInfo.Write(info));
                foreach (var (username, data) in server.colonies.SerializeAllExcept("host"))
                    zip.AddEntry($"{StandalonePersistence.ReplayColoniesDir}/{username}", data);
            }

            server = CreateServer(standalone: true);
            server.settings.separateColonies = false;
            var persistence = server.persistence = new StandalonePersistence(dir);
            Assert.That(persistence.TryLoadWorld(server, savePath), Is.True);

            Assert.That(server.colonies.Enabled, Is.True);
            Assert.That(Join("friend").player.FactionId, Is.EqualTo(FriendFaction));
            var host = Join("host");
            Assert.That(host.player.FactionId, Is.EqualTo(HostFaction));
            Assert.That(host.colony.clock, Is.EqualTo(700));
            Assert.That(host.colony.mapData.Keys, Is.EqualTo(new[] { 0 }));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public void HostingSaveOfAnotherSlotKeepsIdsApart()
    {
        server.worldData.hostFactionId = FriendFaction;
        Assert.That(JoinHost().colony.slot, Is.EqualTo(1));
        Assert.That(Join("friend").colony.slot, Is.EqualTo(2));
    }

    [Test]
    public void DisabledWithoutMultifaction()
    {
        server.settings.multifaction = false;
        Assert.That(server.colonies.Enabled, Is.False);
    }
}
