using System.Collections.Generic;
using System.Threading.Tasks;
using Multiplayer.Common.Networking.Packet;

namespace Multiplayer.Common;

public class ServerLoadingState : AsyncConnectionState
{
    public ServerLoadingState(ConnectionBase connection) : base(connection)
    {
    }

    [TypedPacketHandler]
    public void HandleClientKeepAlive(ClientKeepAlivePacket packet)
    {
        Player.ticksBehind = packet.ticksBehind;
        Player.ticksBehindReceivedAt = Player.Timer;
        Player.simulating = packet.simulating;
        Player.keepAliveAt = Server.NetTimer;

        if (Player.IsHost)
            Server.workTicks = packet.workTicks;

        var idMatched = Player.keepAliveId == packet.id;
        connection.OnKeepAliveArrived(idMatched);
        if (idMatched)
            Player.keepAliveId++;
    }

    protected override async Task RunState()
    {
        await Server.worldData.WaitJoinPoint();
        await EndIfDead();

        SendWorldData();

        Player.SendPlayerList();
        connection.ChangeState(ConnectionStateEnum.ServerPlaying);
    }

    public void SendWorldData()
    {
        if (Server.colonies.Enabled)
        {
            SendColony(Server.colonies.Get(Player.Username)!);
            return;
        }

        connection.Send(Packets.Server_WorldDataStart);

        ByteWriter writer = new ByteWriter();

        writer.WriteInt32(Player.FactionId);
        writer.WriteInt32(Server.gameTimer);
        writer.WriteInt32(Server.commands.SentCmds);
        writer.WriteBool(Server.freezeManager.Frozen);
        writer.WriteBool(false); // Separate colonies
        writer.WritePrefixedBytes(Server.worldData.savedGame);
        writer.WritePrefixedBytes(Server.worldData.sessionData);

        writer.WriteInt32(Server.worldData.mapCmds.Count);

        foreach (var kv in Server.worldData.mapCmds)
        {
            int mapId = kv.Key;

            //MultiplayerServer.instance.SendCommand(CommandType.CreateMapFactionData, ScheduledCommand.NoFaction, mapId, ByteWriter.GetBytes(factionId));

            List<byte[]> mapCmds = kv.Value;

            writer.WriteInt32(mapId);

            writer.WriteInt32(mapCmds.Count);
            foreach (var arr in mapCmds)
                writer.WritePrefixedBytes(arr);
        }

        writer.WriteInt32(Server.worldData.mapData.Count);

        foreach (var kv in Server.worldData.mapData)
        {
            int mapId = kv.Key;
            byte[] mapData = kv.Value;

            writer.WriteInt32(mapId);
            writer.WritePrefixedBytes(mapData);
        }

        writer.WriteInt32(Server.worldData.syncInfos.Count);
        foreach (var syncInfo in Server.worldData.syncInfos)
            writer.WritePrefixedBytes(syncInfo);

        byte[] packetData = writer.ToArray();
        connection.SendFragmented(Packets.Server_WorldData, packetData);

        ServerLog.Log("World response sent: " + packetData.Length);
    }

    // Has to match the format above
    private void SendColony(Colony colony)
    {
        connection.Send(Packets.Server_WorldDataStart);

        var writer = new ByteWriter();

        writer.WriteInt32(colony.factionId);
        writer.WriteInt32(colony.clock);
        writer.WriteInt32(colony.SentCmds);
        writer.WriteBool(false); // Frozen
        writer.WriteBool(true); // Separate colonies
        writer.WriteBool(Server.settings.debugMode);
        writer.WriteInt32(colony.slot);
        writer.WriteBool(colony.fresh);
        writer.WritePrefixedBytes(colony.savedGame);
        writer.WritePrefixedBytes(colony.sessionData);

        // The client dispatches the commands of the global queue by their map id, which keeps them in order
        writer.WriteInt32(1);
        writer.WriteInt32(ScheduledCommand.Global);
        writer.WriteInt32(colony.cmds.Count);
        foreach (var cmd in colony.cmds)
            writer.WritePrefixedBytes(cmd);

        writer.WriteInt32(colony.mapData.Count);
        foreach (var (mapId, mapData) in colony.mapData)
        {
            writer.WriteInt32(mapId);
            writer.WritePrefixedBytes(mapData);
        }

        writer.WriteInt32(0); // Sync infos

        var packetData = writer.ToArray();
        connection.SendFragmented(Packets.Server_WorldData, packetData);

        ServerLog.Log($"Colony of {colony.username} sent: {packetData.Length}");
    }
}
