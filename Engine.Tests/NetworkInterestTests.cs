using System.Linq;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using Game_Engine.Core.Networking;
using Game_Engine.Core.Physics;
using Xunit;

namespace Engine.Tests;

[Collection("EngineStaticState")]
public sealed class NetworkInterestTests : IDisposable
{
    public NetworkInterestTests()
    {
        SceneService.Clear();
        NetworkInterest.Clear();
        NetworkManager.ShouldReplicateToPeer = null;
    }

    public void Dispose()
    {
        foreach (var ni in NetworkManager.NetworkedObjects.Values.ToArray())
            NetworkManager.UnregisterObject(ni);
        NetworkInterest.Clear();
        NetworkManager.ShouldReplicateToPeer = null;
        SceneService.Clear();
    }

    [Fact]
    public void DistanceFilter_IncludesNearExcludesFar()
    {
        var observer = new GameObject("Observer");
        observer.Transform.Position = new Vector3(0, 0, 0);
        var obsNi = new NetworkIdentity { NetworkId = 1, OwnerPeerId = 7, IsLocalPlayer = true };
        observer.AddBehavior(obsNi);
        SceneService.Add(observer);

        var near = new GameObject("Near");
        near.Transform.Position = new Vector3(10, 0, 0);
        var nearNi = new NetworkIdentity { NetworkId = 2, OwnerPeerId = -1 };
        near.AddBehavior(nearNi);
        SceneService.Add(near);

        var far = new GameObject("Far");
        far.Transform.Position = new Vector3(500, 0, 0);
        var farNi = new NetworkIdentity { NetworkId = 3, OwnerPeerId = -1 };
        far.AddBehavior(farNi);
        SceneService.Add(far);

        // Register without starting transport — NetworkInterest reads NetworkedObjects.
        NetworkManager.RegisterObject(obsNi);
        NetworkManager.RegisterObject(nearNi);
        NetworkManager.RegisterObject(farNi);

        NetworkInterest.EnableDistanceFilter(50f);
        Assert.NotNull(NetworkManager.ShouldReplicateToPeer);
        Assert.True(NetworkManager.ShouldReplicateToPeer!(2, 7));
        Assert.False(NetworkManager.ShouldReplicateToPeer!(3, 7));

        farNi.AlwaysReplicate = true;
        Assert.True(NetworkManager.ShouldReplicateToPeer!(3, 7));

        NetworkInterest.Disable();
        Assert.Null(NetworkManager.ShouldReplicateToPeer);
    }

    [Fact]
    public void LayerFilter_RespectsMask()
    {
        var go = new GameObject("Prop") { Layer = 8 };
        var ni = new NetworkIdentity { NetworkId = 11 };
        go.AddBehavior(ni);
        SceneService.Add(go);
        NetworkManager.RegisterObject(ni);

        NetworkInterest.EnableLayerFilter(PhysicsLayers.GetMask("Enemy"));
        Assert.True(NetworkManager.ShouldReplicateToPeer!(11, 1));

        NetworkInterest.EnableLayerFilter(PhysicsLayers.GetMask("Player"));
        Assert.False(NetworkManager.ShouldReplicateToPeer!(11, 1));
    }
}
