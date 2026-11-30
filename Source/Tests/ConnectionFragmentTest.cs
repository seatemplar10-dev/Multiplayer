using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;

namespace Tests;

[NonParallelizable]
public class ConnectionFragmentTest
{
    private class TestFragmentConn : ConnectionBase
    {
        public readonly List<byte[]> Outgoing = [];

        public TestFragmentConn(string username)
        {
            this.username = username;
        }

        public override int Latency { get => 0; set { } }

        protected override void SendRaw(byte[] raw, bool reliable)
        {
            Outgoing.Add(raw);
        }

        protected override void OnClose(ServerDisconnectPacket? goodbye) { }
    }

    private class StreamingTestConn : ConnectionBase
    {
        private readonly ConnectionBase target;

        public StreamingTestConn(ConnectionBase target)
        {
            this.target = target;
        }

        public override int Latency { get => 0; set { } }

        protected override void SendRaw(byte[] raw, bool reliable)
        {
            target.HandleReceiveRaw(new ByteReader(raw), reliable);
        }

        protected override void OnClose(ServerDisconnectPacket? goodbye) { }
    }

    private class TestFragmentState(ConnectionBase connection) : MpConnectionState(connection)
    {
        public readonly List<(Packets id, byte[] payload)> Received = [];

        [PacketHandler(Packets.Client_SyncInfo, allowFragmented: true)]
        public void HandleSyncInfo(ByteReader data)
        {
            Received.Add((Packets.Client_SyncInfo, data.ReadRaw(data.Left)));
        }

        [PacketHandler(Packets.Server_WorldData, allowFragmented: true)]
        public void HandleWorldData(ByteReader data)
        {
            Received.Add((Packets.Server_WorldData, data.ReadRaw(data.Left)));
        }
    }

    [OneTimeSetUp]
    public void RegisterState()
    {
        MpConnectionState.SetImplementation(ConnectionStateEnum.ClientBootstrap, typeof(TestFragmentState));
    }

    [Test]
    public void FragmentLimits_Are256MiBAnd16ConcurrentStreams()
    {
        Assert.That(ConnectionBase.MaxFragmentPacketTotalSize, Is.EqualTo(268_435_456));
        Assert.That(ConnectionBase.MaxFragmentedPackets, Is.EqualTo(16));
    }

    [Test]
    public void ConcurrentInterleavedStreams_UpTo16_AndSameFragIdDifferentPacketType_RoundTrip()
    {
        var sender = new TestFragmentConn("sender");
        sender.ChangeState(ConnectionStateEnum.ClientBootstrap);

        var receiver = new TestFragmentConn("receiver");
        receiver.ChangeState(ConnectionStateEnum.ClientBootstrap);
        var state = (TestFragmentState)receiver.StateObj!;

        // 16 distinct fragmented streams (first 15 Client_SyncInfo, 16th Server_WorldData;
        // also force same fragId=0 on different packet types after 256 would wrap or via separate senders)
        var payloads = new List<(Packets id, byte[] data, List<byte[]> parts)>();
        for (int i = 0; i < 16; i++)
        {
            var packetId = i % 2 == 0 ? Packets.Client_SyncInfo : Packets.Server_WorldData;
            var data = new byte[2500 + i * 17];
            new Random(i + 1).NextBytes(data);
            sender.Outgoing.Clear();
            sender.SendFragmented(packetId, data);
            Assert.That(sender.Outgoing.Count, Is.GreaterThanOrEqualTo(2));
            payloads.Add((packetId, data, sender.Outgoing.ToList()));
        }

        // Send first fragment of all 16 streams concurrently before completing any of them
        foreach (var (_, _, parts) in payloads)
            receiver.HandleReceiveRaw(new ByteReader(parts[0]), true);

        Assert.That(state.Received, Is.Empty);

        // Complete all remaining fragments
        foreach (var (_, _, parts) in payloads)
        {
            for (int p = 1; p < parts.Count; p++)
                receiver.HandleReceiveRaw(new ByteReader(parts[p]), true);
        }

        Assert.That(state.Received, Has.Count.EqualTo(16));
        for (int i = 0; i < 16; i++)
        {
            Assert.That(state.Received[i].id, Is.EqualTo(payloads[i].id));
            Assert.That(state.Received[i].payload, Is.EqualTo(payloads[i].data));
        }
    }

    [Test]
    public void DifferentPacketTypesWithIdenticalFragId_DoNotCollide()
    {
        var senderA = new TestFragmentConn("a");
        senderA.ChangeState(ConnectionStateEnum.ClientBootstrap);
        var senderB = new TestFragmentConn("b");
        senderB.ChangeState(ConnectionStateEnum.ClientBootstrap);

        var dataA = Enumerable.Repeat((byte)0xAA, 2500).ToArray();
        var dataB = Enumerable.Repeat((byte)0xBB, 2500).ToArray();

        // Both senders allocate fragId = 0
        senderA.SendFragmented(Packets.Client_SyncInfo, dataA);
        senderB.SendFragmented(Packets.Server_WorldData, dataB);

        var receiver = new TestFragmentConn("receiver");
        receiver.ChangeState(ConnectionStateEnum.ClientBootstrap);
        var state = (TestFragmentState)receiver.StateObj!;

        // Interleave fragId=0 across two different packet types
        receiver.HandleReceiveRaw(new ByteReader(senderA.Outgoing[0]), true);
        receiver.HandleReceiveRaw(new ByteReader(senderB.Outgoing[0]), true);
        for (int i = 1; i < senderA.Outgoing.Count; i++)
            receiver.HandleReceiveRaw(new ByteReader(senderA.Outgoing[i]), true);
        for (int i = 1; i < senderB.Outgoing.Count; i++)
            receiver.HandleReceiveRaw(new ByteReader(senderB.Outgoing[i]), true);

        Assert.That(state.Received, Has.Count.EqualTo(2));
        Assert.That(state.Received[0].payload, Is.EqualTo(dataA));
        Assert.That(state.Received[1].payload, Is.EqualTo(dataB));
    }

    [Test]
    public void Stream17_While16Active_ThrowsPacketReadException()
    {
        var sender = new TestFragmentConn("sender");
        sender.ChangeState(ConnectionStateEnum.ClientBootstrap);

        var receiver = new TestFragmentConn("receiver");
        receiver.ChangeState(ConnectionStateEnum.ClientBootstrap);

        for (int i = 0; i < 16; i++)
        {
            sender.Outgoing.Clear();
            sender.SendFragmented(Packets.Client_SyncInfo, new byte[2500]);
            receiver.HandleReceiveRaw(new ByteReader(sender.Outgoing[0]), true);
        }

        sender.Outgoing.Clear();
        sender.SendFragmented(Packets.Client_SyncInfo, new byte[2500]);
        var ex = Assert.Throws<PacketReadException>(() =>
            receiver.HandleReceiveRaw(new ByteReader(sender.Outgoing[0]), true));
        Assert.That(ex!.Message, Does.Contain("16/16"));
    }

    [Test]
    public void PayloadOver64MiB_MoreThan65535Fragments_RoundTrips()
    {
        // > 65535 * 1022 (~66.98 MB) previously overflowed Convert.ToUInt16(fragParts)
        var receiver = new TestFragmentConn("receiver");
        receiver.ChangeState(ConnectionStateEnum.ClientBootstrap);
        var state = (TestFragmentState)receiver.StateObj!;

        var sender = new StreamingTestConn(receiver);
        sender.ChangeState(ConnectionStateEnum.ClientBootstrap);

        var payload = new byte[70 * 1024 * 1024];
        payload[0] = 0x12;
        payload[payload.Length / 2] = 0x34;
        payload[^1] = 0x56;

        sender.SendFragmented(Packets.Server_WorldData, payload);

        Assert.That(state.Received, Has.Count.EqualTo(1));
        Assert.That(state.Received[0].payload.Length, Is.EqualTo(payload.Length));
        Assert.That(state.Received[0].payload[0], Is.EqualTo(0x12));
        Assert.That(state.Received[0].payload[payload.Length / 2], Is.EqualTo(0x34));
        Assert.That(state.Received[0].payload[^1], Is.EqualTo(0x56));
    }
}
