using System.Collections.Generic;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;

namespace Tests;

public class RecordingConnection : ConnectionBase
{
    public List<Packets> SentPackets { get; } = new();
    public List<ServerCommandPacket> SentCommands { get; } = new();
    public List<byte[]> RawPackets { get; } = new();

    public RecordingConnection(string username)
    {
        this.username = username;
    }

    public override int Latency { get => 0; set { } }

    protected override void SendRaw(byte[] raw, bool reliable)
    {
        if (raw.Length == 0)
            return;

        SentPackets.Add((Packets)(raw[0] & 0x3F));
        RawPackets.Add(raw);

        if ((Packets)(raw[0] & 0x3F) == Packets.Server_Command && (raw[0] & 0xC0) == 0)
        {
            var cmd = new ServerCommandPacket();
            cmd.Bind(new PacketReader(new ByteReader(raw[1..])));
            SentCommands.Add(cmd);
        }
    }

    protected override void OnClose(ServerDisconnectPacket? goodbye) { }
}