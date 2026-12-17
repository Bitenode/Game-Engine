using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Networking;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class NetworkSessionAndLagTests : IDisposable
{
    public NetworkSessionAndLagTests()
    {
        SceneService.Clear();
        NetworkLagCompensation.Clear();
        NetworkLagCompensation.Enabled = false;
        NetworkInterest.Clear();
        foreach (var ni in NetworkManager.NetworkedObjects.Values.ToArray())
            NetworkManager.UnregisterObject(ni);
    }

    public void Dispose()
    {
        foreach (var ni in NetworkManager.NetworkedObjects.Values.ToArray())
            NetworkManager.UnregisterObject(ni);
        NetworkLagCompensation.Clear();
        NetworkLagCompensation.Enabled = false;
        NetworkInterest.Clear();
        SceneService.Clear();
    }

    [Fact]
    public void LagCompensation_InterpolatesBetweenSamples()
    {
        var go = new GameObject("Target");
        go.Transform.Position = new Vector3(0, 0, 0);
        var ni = new NetworkIdentity { NetworkId = 42 };
        go.AddBehavior(ni);
        SceneService.Add(go);
        NetworkManager.RegisterObject(ni);

        NetworkLagCompensation.Record(1.0);
        go.Transform.Position = new Vector3(10, 0, 0);
        NetworkLagCompensation.Record(2.0);

        Assert.True(NetworkLagCompensation.TryGetPosition(42, 1.5, out var mid));
        Assert.Equal(5.0, mid.X, 3);
        Assert.Equal(0.0, mid.Y, 3);

        double t0 = NetworkLagCompensation.EstimateClientTime(10.0, 200.0, 50.0);
        Assert.Equal(10.0 - 0.15, t0, 5);
    }

    [Fact]
    public void SyncVars_SetAndGetRoundTripLocally()
    {
        var go = new GameObject("Bag");
        var ni = new NetworkIdentity { NetworkId = 9 };
        go.AddBehavior(ni);
        var bag = new NetworkSyncVars();
        go.AddBehavior(bag);
        SceneService.Add(go);

        bag.SetInt("hp", 100);
        bag.SetFloat("speed", 3.5f);
        bag.SetBool("alive", true);
        bag.SetString("name", "Ace");

        Assert.True(bag.TryGetInt("hp", out int hp));
        Assert.Equal(100, hp);
        Assert.True(bag.TryGetFloat("speed", out float speed));
        Assert.Equal(3.5f, speed);
        Assert.True(bag.TryGetBool("alive", out bool alive));
        Assert.True(alive);
        Assert.True(bag.TryGetString("name", out string name));
        Assert.Equal("Ace", name);
        Assert.True(bag.HasDirty);
    }

    [Fact]
    public void ClientVisibility_HidesNonVisibleProxies()
    {
        var local = new GameObject("Local");
        var localNi = new NetworkIdentity { NetworkId = 1, IsLocalPlayer = true, OwnerPeerId = 2 };
        local.AddBehavior(localNi);
        SceneService.Add(local);
        NetworkManager.RegisterObject(localNi);

        var proxy = new GameObject("Proxy");
        var proxyNi = new NetworkIdentity { NetworkId = 2, OwnerPeerId = -1 };
        proxy.AddBehavior(proxyNi);
        SceneService.Add(proxy);
        NetworkManager.RegisterObject(proxyNi);

        NetworkInterest.EnableClientVisibility();
        NetworkInterest.ApplyClientVisibility(new uint[] { 1 });

        Assert.True(local.Enabled);
        Assert.False(proxy.Enabled);

        NetworkInterest.ApplyClientVisibility(new uint[] { 1, 2 });
        Assert.True(proxy.Enabled);

        NetworkInterest.DisableClientVisibility();
        Assert.True(proxy.Enabled);
    }
}
