using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Game_Engine.Core.Networking;
using Xunit;

namespace Engine.Tests;

public sealed class NetworkTransportTests
{
    [Fact]
    public void TryParseDataPacket_ValidPackets_RoundTrip()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hello-network");
        byte[] packet = NetworkTransport.BuildDataPacket(channel: 3, DeliveryMode.ReliableOrdered, seq: 42, payload);

        bool ok = NetworkTransport.TryParseDataPacket(packet, out byte ch, out var mode, out uint seq, out var parsed);
        Assert.True(ok);
        Assert.Equal((byte)3, ch);
        Assert.Equal(DeliveryMode.ReliableOrdered, mode);
        Assert.Equal(42u, seq);
        Assert.Equal(payload, parsed);

        // Empty payload
        byte[] emptyPacket = NetworkTransport.BuildDataPacket(channel: 0, DeliveryMode.Unreliable, seq: 0, Array.Empty<byte>());
        Assert.True(NetworkTransport.TryParseDataPacket(emptyPacket, out _, out var mode2, out _, out var emptyParsed));
        Assert.Equal(DeliveryMode.Unreliable, mode2);
        Assert.Empty(emptyParsed);
    }

    [Fact]
    public void TryParseDataPacket_MalformedLengthsAndHeaders_RejectedWithoutThrowing()
    {
        // Null and truncated buffers
        Assert.False(NetworkTransport.TryParseDataPacket(null, out _, out _, out _, out _));
        Assert.False(NetworkTransport.TryParseDataPacket(Array.Empty<byte>(), out _, out _, out _, out _));
        Assert.False(NetworkTransport.TryParseDataPacket(new byte[10], out _, out _, out _, out _));

        // Wrong message type
        byte[] wrongType = NetworkTransport.BuildDataPacket(0, DeliveryMode.Unreliable, 1, new byte[] { 1, 2 });
        wrongType[0] = 0x99;
        Assert.False(NetworkTransport.TryParseDataPacket(wrongType, out _, out _, out _, out _));

        // Invalid DeliveryMode
        byte[] badMode = NetworkTransport.BuildDataPacket(0, DeliveryMode.Unreliable, 1, new byte[] { 1, 2 });
        badMode[2] = 0xFF;
        Assert.False(NetworkTransport.TryParseDataPacket(badMode, out _, out _, out _, out _));

        // Negative length prefix (-1)
        byte[] negLen = NetworkTransport.BuildDataPacket(0, DeliveryMode.ReliableOrdered, 1, new byte[] { 1, 2, 3, 4 });
        BitConverter.TryWriteBytes(negLen.AsSpan(7, 4), -1);
        Assert.False(NetworkTransport.TryParseDataPacket(negLen, out _, out _, out _, out _));

        // Length prefix larger than remaining buffer
        byte[] overLen = NetworkTransport.BuildDataPacket(0, DeliveryMode.ReliableOrdered, 1, new byte[] { 1, 2, 3, 4 });
        BitConverter.TryWriteBytes(overLen.AsSpan(7, 4), 5000);
        Assert.False(NetworkTransport.TryParseDataPacket(overLen, out _, out _, out _, out _));

        // int.MaxValue length prefix (must not attempt huge allocation)
        byte[] maxLen = NetworkTransport.BuildDataPacket(0, DeliveryMode.ReliableOrdered, 1, new byte[] { 1 });
        BitConverter.TryWriteBytes(maxLen.AsSpan(7, 4), int.MaxValue);
        Assert.False(NetworkTransport.TryParseDataPacket(maxLen, out _, out _, out _, out _));
    }

    [Fact]
    public void Loopback_ReliableOrderedDelivery_DeliversMessagesInOrder()
    {
        // Pick an ephemeral free UDP port
        int port;
        using (var probe = new UdpClient(0))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        using var server = new NetworkTransport();
        using var client = new NetworkTransport();

        int serverPeerId = -1;
        bool clientConnected = false;
        var received = new List<string>();

        server.OnPeerConnected += p => serverPeerId = p.PeerId;
        server.OnDataReceived += (_, data, _) => received.Add(Encoding.UTF8.GetString(data));
        client.OnPeerConnected += _ => clientConnected = true;

        server.StartServer(port);
        client.StartClient("127.0.0.1", port);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while ((!clientConnected || serverPeerId < 0) && DateTime.UtcNow < deadline)
        {
            server.Poll();
            client.Poll();
            Thread.Sleep(10);
        }

        Assert.True(clientConnected, "Client did not connect within timeout.");
        Assert.True(serverPeerId > 0, "Server did not assign peer id.");

        client.Send(0, Encoding.UTF8.GetBytes("msg-0"), channel: 0, DeliveryMode.ReliableOrdered);
        client.Send(0, Encoding.UTF8.GetBytes("msg-1"), channel: 0, DeliveryMode.ReliableOrdered);
        client.Send(0, Encoding.UTF8.GetBytes("msg-2"), channel: 0, DeliveryMode.ReliableOrdered);

        deadline = DateTime.UtcNow.AddSeconds(3);
        while (received.Count < 3 && DateTime.UtcNow < deadline)
        {
            server.Poll();
            client.Poll();
            Thread.Sleep(10);
        }

        Assert.Equal(new[] { "msg-0", "msg-1", "msg-2" }, received);
    }
}
