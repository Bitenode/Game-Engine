using System;
using System.Net;
using Game_Engine.Core.Networking;
using Xunit;

namespace Engine.Tests;

public sealed class NetworkDedicatedAndAdminTests : IDisposable
{
    public NetworkDedicatedAndAdminTests()
    {
        NetworkServerAdmin.ClearBans();
        NetworkServerAdmin.MaxPlayers = 0;
        if (NetworkManager.IsActive)
            NetworkManager.Stop();
    }

    public void Dispose()
    {
        NetworkServerAdmin.ClearBans();
        NetworkServerAdmin.MaxPlayers = 0;
        if (NetworkManager.IsActive)
            NetworkManager.Stop();
    }

    [Fact]
    public void TryParseArgs_RequiresDedicatedFlag()
    {
        Assert.Null(DedicatedServerHost.TryParseArgs(Array.Empty<string>()));
        Assert.Null(DedicatedServerHost.TryParseArgs(new[] { "--port", "7777" }));

        var cfg = DedicatedServerHost.TryParseArgs(new[]
        {
            "--dedicated",
            "--port", "8123",
            "--scene", "Game",
            "--secret", "s3cret",
            "--max-players", "4",
            "--ready",
            "--no-lan",
            "--grace", "15",
            "--interest", "100",
            "--migrate",
            "--lan-name", "TestLAN",
            "--tick", "30"
        });
        Assert.NotNull(cfg);
        Assert.Equal(8123, cfg!.Port);
        Assert.Equal("Game", cfg.Scene);
        Assert.Equal("s3cret", cfg.SharedSecret);
        Assert.Equal(4, cfg.MaxPlayers);
        Assert.True(cfg.RequireClientReady);
        Assert.False(cfg.AdvertiseLan);
        Assert.Equal(15f, cfg.ReconnectGraceSeconds);
        Assert.True(cfg.EnableInterestFilter);
        Assert.Equal(100f, cfg.InterestRadius);
        Assert.True(cfg.EnableHostMigration);
        Assert.Equal("TestLAN", cfg.LanGameName);
        Assert.Equal(30.0, cfg.TickHz);
    }

    [Fact]
    public void TryParseArgs_AcceptsServerAliasAndEqualsForm()
    {
        var cfg = DedicatedServerHost.TryParseArgs(new[] { "--server", "--port=9001", "--max-players=2" });
        Assert.NotNull(cfg);
        Assert.Equal(9001, cfg!.Port);
        Assert.Equal(2, cfg.MaxPlayers);
    }

    [Fact]
    public void ServerAdmin_BanHost_RoundTrip()
    {
        NetworkServerAdmin.BanHost("192.168.1.50");
        Assert.True(NetworkServerAdmin.IsBanned("192.168.1.50"));
        Assert.True(NetworkServerAdmin.IsBanned(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 7777)));
        Assert.True(NetworkServerAdmin.UnbanHost("192.168.1.50"));
        Assert.False(NetworkServerAdmin.IsBanned("192.168.1.50"));
    }

    [Fact]
    public void ServerAdmin_AttachSetsMaxPlayersAndRejectCallback()
    {
        NetworkServerAdmin.MaxPlayers = 3;
        NetworkServerAdmin.BanHost("10.0.0.9");
        using var transport = new NetworkTransport();
        NetworkServerAdmin.AttachTo(transport);
        Assert.Equal(3, transport.MaxPlayers);
        Assert.NotNull(transport.ShouldRejectConnect);
        Assert.True(transport.ShouldRejectConnect!(new IPEndPoint(IPAddress.Parse("10.0.0.9"), 1)));
        Assert.False(transport.ShouldRejectConnect(new IPEndPoint(IPAddress.Parse("10.0.0.8"), 1)));
    }
}
