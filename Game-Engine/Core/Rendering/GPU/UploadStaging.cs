#nullable enable
using System;

namespace Game_Engine.Core.Rendering.GPU;

/// <summary>
/// One reusable array for interleaving vertices before <c>glBufferData</c>, which copies them before it
/// returns, so the next upload may overwrite the array. A new array per mesh went to the large object heap,
/// and only a full collection gives that memory back.
/// </summary>
internal static class UploadStaging
{
    /// <summary>Arrays above this many floats (16 MB) are not kept.</summary>
    internal const int MaxKeptFloats = 4 * 1024 * 1024;

    [ThreadStatic] static float[]? t_floats;

    /// <summary>
    /// A zeroed array of at least <paramref name="count"/> floats. It is valid until the next call on this
    /// thread, and may be longer than asked for: upload <paramref name="count"/> floats, not its length.
    /// </summary>
    public static float[] Floats(int count)
    {
        if (count > MaxKeptFloats)
            return new float[count];
        var buffer = t_floats;
        if (buffer == null || buffer.Length < count)
        {
            int size = (int)Math.Min(MaxKeptFloats, System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(count, 4096)));
            return t_floats = new float[size];
        }
        Array.Clear(buffer, 0, count);
        return buffer;
    }
}