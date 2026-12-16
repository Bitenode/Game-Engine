namespace Game_Engine.Core.Component;

/// <summary>
/// Marks a landmark building so its mesh colliders stay in the physics world
/// even though the building is parented under the planet.
/// </summary>
public sealed class LandmarkSolid : Behavior
{
    public static bool IsOn(GameObject? go)
    {
        for (var cur = go; cur != null; cur = cur.Parent)
        {
            var behaviors = cur.Behaviors;
            if (behaviors == null) continue;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is LandmarkSolid)
                    return true;
            }
        }
        return false;
    }
}
