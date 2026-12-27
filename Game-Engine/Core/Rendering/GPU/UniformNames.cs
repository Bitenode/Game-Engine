#nullable enable
using System;
using System.Collections.Generic;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>Names of shader array elements ("uDirLightDirs[2]"), built once instead of on every draw. Render thread only.</summary>
internal static class UniformNames
{
    [ThreadStatic] static Dictionary<string, string[]>? t_names;

    public static string At(string array, int index)
    {
        var names = t_names ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
        names.TryGetValue(array, out var elements);
        if (elements == null || index >= elements.Length)
        {
            int from = elements?.Length ?? 0;
            Array.Resize(ref elements, Math.Max(8, index + 1));
            for (int i = from; i < elements.Length; i++)
                elements[i] = array + "[" + i + "]";
            names[array] = elements;
        }
        return elements[index];
    }
}