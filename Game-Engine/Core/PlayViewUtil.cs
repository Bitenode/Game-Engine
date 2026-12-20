#nullable enable
using System.Collections.Generic;
using Game_Engine.Core.Component;

namespace Game_Engine.Core
{
    /// <summary>Camera and light selection shared by Game View, Scene View, and the standalone player.</summary>
    public static class PlayViewUtil
    {
        /// <summary>Prefer an enabled <see cref="Camera.IsMain"/> camera, then the first enabled camera.</summary>
        public static Camera? ResolveCamera(IReadOnlyList<Camera>? cameras = null)
        {
            Camera? firstEnabled = null;
            if (cameras != null)
            {
                for (int i = 0; i < cameras.Count; i++)
                {
                    var c = cameras[i];
                    if (c == null || !c.Enabled) continue;
                    if (c.IsMain) return c;
                    firstEnabled ??= c;
                }
                if (firstEnabled != null) return firstEnabled;
            }

            foreach (var c in SceneQuery.FindBehaviors<Camera>())
            {
                if (c == null || !c.Enabled) continue;
                if (c.IsMain) return c;
                firstEnabled ??= c;
            }
            return firstEnabled;
        }

        /// <summary>
        /// Forward lighting uses a directional light. The first enabled light may be a spot or point
        /// (spots are deferred-only). Falls back to the first enabled light when no directional exists.
        /// </summary>
        public static Light? ResolveForwardLight()
        {
            Light? firstEnabled = null;
            foreach (var l in SceneQuery.FindBehaviors<Light>())
            {
                if (l == null || !l.Enabled) continue;
                firstEnabled ??= l;
                if (l.Type == LightType.Directional)
                    return l;
            }
            return firstEnabled;
        }
    }
}
