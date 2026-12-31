#nullable enable
using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.Planet;

/// <summary>
/// Waterfall geometry for a radial-heightfield planet. Finds where a stream starts to
/// drop, follows the water down from there (along the stream's own course while that goes
/// downhill, by the steepest way once it does not), then drapes a ribbon over the rock it
/// runs across, so the sheet lies on the drawn cliff instead of hanging in front of it.
/// Uses no engine types: the maths can be run against a synthetic cliff outside the editor.
/// </summary>
public static class PlanetWaterfallGeometry
{
    /// <summary>Drawn crust radius along a unit direction from the planet centre. 0 = unknown.</summary>
    public delegate float RadiusSampler(SN.Vector3 unitDir);

    /// <summary>
    /// Water surface radius along a unit direction, or 0 when the column is dry.
    /// <paramref name="afterFall"/> is true once a fall has finished and the flow is back
    /// on gentle ground; the stream the water came from should only count then.
    /// </summary>
    public delegate float WaterSampler(SN.Vector3 unitDir, float crustRadius, bool afterFall);

    /// <summary>
    /// How far inside the feeding stream a direction lies: highest on its centre line, falling
    /// evenly to 0 at the edge of a band several times the width of the water. The height on
    /// the centre line is not always 1; it varies along the stream.
    /// </summary>
    public delegate float StreamSampler(SN.Vector3 unitDir);

    public sealed class Settings
    {
        /// <summary>Distance along the flow between ribbon rows, metres.</summary>
        public float StepLength = 1.5f;
        /// <summary>Half-span of the slope samples, metres. About one terrain cell.</summary>
        public float GradientSpan = 1.5f;
        /// <summary>Longest brook allowed between the stream and the top of the fall.</summary>
        public float MaxLead = 36f;
        public float MaxLength = 240f;
        /// <summary>How far below the last fall the flow is followed in search of water.</summary>
        public float MaxTail = 180f;
        /// <summary>Run-off kept below the last fall when that search finds no water.</summary>
        public float DryTail = 72f;
        /// <summary>Rise over run above which the water counts as falling.</summary>
        public float SteepSlope = 0.75f;
        /// <summary>A fall must drop at least this far to be worth drawing.</summary>
        public float MinFallDrop = 9f;
        /// <summary>The steepest part of the fall must reach this rise over run.</summary>
        public float MinPeakSlope = 1.1f;
        /// <summary>Sea radius. 0 disables the sea test.</summary>
        public float SeaRadius;
        public float MinDropBeforeWater = 5f;
        public float WaterCheckSpacing = 6f;
        /// <summary>How far the foam runs out over the water it lands in.</summary>
        public float RunOut = 4.5f;
        /// <summary>Full width of the sheet where it is falling.</summary>
        public float Width = 9f;
        /// <summary>Full width of the brook above the fall and the run-off below it.</summary>
        public float BrookWidth = 4.5f;
    }

    public struct Node
    {
        public SN.Vector3 Dir;
        public float Radius;
        /// <summary>Unit tangent pointing straight downhill.</summary>
        public SN.Vector3 Down;
        /// <summary>Descent rate along the flow, rise over run.</summary>
        public float Slope;
        /// <summary>Steepness of the ground itself, whichever way the flow crosses it.</summary>
        public float Ground;
        /// <summary>Metres from the start, measured along the surface.</summary>
        public float Dist;
        /// <summary>Water surface radius when this node is in water, else 0.</summary>
        public float Water;
    }

    /// <summary>
    /// How a path ends: in a pool or the sea (<see cref="Water"/>), in a hollow, at the limit
    /// of its length, or where it runs into another fall (<see cref="Joins"/>).
    /// </summary>
    public enum EndKind { None, Water, Basin, Length, Joins }

    public readonly struct Run
    {
        public readonly int Start;
        public readonly int End;
        public readonly float Drop;
        public readonly float Peak;

        public Run(int start, int end, float drop, float peak)
        {
            Start = start;
            End = end;
            Drop = drop;
            Peak = peak;
        }
    }

    public sealed class FlowPath
    {
        public readonly List<Node> Nodes = new();
        public readonly List<Run> Runs = new();
        public EndKind End;
        public float Length;
        public float TotalDrop;
        /// <summary>Distance along the path where the water first starts to fall.</summary>
        public float FallStart;
        /// <summary>Node at <see cref="FallStart"/>: the lip of the fall.</summary>
        public int FallStartNode;
        /// <summary>Drop of the tallest single fall on the path.</summary>
        public float FallDrop;
        public float PeakSlope;
        /// <summary>
        /// Water-table level at each ribbon row, read once and kept. It does not depend on
        /// the drawn crust, so it holds when the path is re-draped.
        /// </summary>
        public float[]? Stand;

        public bool HasFall(Settings s)
            => Nodes.Count >= 8
               && FallDrop >= s.MinFallDrop
               && PeakSlope >= s.MinPeakSlope
               && FallStart <= s.MaxLead;
    }

    public struct Plunge
    {
        /// <summary>Where the water lands, relative to the ribbon origin.</summary>
        public SN.Vector3 Position;
        public SN.Vector3 Up;
        public SN.Vector3 Flow;
        public float Strength;
        public float HalfWidth;
        /// <summary>Height the water fell to get here. A tall fall throws a bigger cloud.</summary>
        public float Drop;
    }

    public sealed class Ribbon
    {
        public SN.Vector3[] Positions = Array.Empty<SN.Vector3>();
        public SN.Vector3[] Normals = Array.Empty<SN.Vector3>();
        /// <summary>x = across the sheet 0..1, y = seconds the water took to get here.</summary>
        public SN.Vector2[] UVs = Array.Empty<SN.Vector2>();
        /// <summary>x = foam 0..1, y = steepness 0..1, z = speed m/s, w = metres from the top.</summary>
        public SN.Vector4[] Data0 = Array.Empty<SN.Vector4>();
        /// <summary>x = half width in metres, y = cover 0..1, z = mist 0..1, w = fade at the two ends.</summary>
        public SN.Vector4[] Data1 = Array.Empty<SN.Vector4>();
        public int[] Indices = Array.Empty<int>();
        public int Rows;
        public int Columns;
        public float Length;
        public float FlowTime;
        public float FallDrop;
        public readonly List<Plunge> Plunges = new();
        /// <summary>A few points on the path with the crust radius they were built against.</summary>
        public SN.Vector3[] ProbeDirs = Array.Empty<SN.Vector3>();
        public float[] ProbeRadii = Array.Empty<float>();
    }

    public sealed class Mist
    {
        /// <summary>Base of each puff, repeated for its four corners.</summary>
        public SN.Vector3[] Positions = Array.Empty<SN.Vector3>();
        /// <summary>Planet up at the puff.</summary>
        public SN.Vector3[] Normals = Array.Empty<SN.Vector3>();
        /// <summary>Quad corner, -1..1.</summary>
        public SN.Vector2[] UVs = Array.Empty<SN.Vector2>();
        /// <summary>x = size, y = rise, z = lifetime, w = phase 0..1.</summary>
        public SN.Vector4[] Data0 = Array.Empty<SN.Vector4>();
        /// <summary>xyz = drift, w = strength.</summary>
        public SN.Vector4[] Data1 = Array.Empty<SN.Vector4>();
        public int[] Indices = Array.Empty<int>();
    }

    // ───────────────────────────── flow path ─────────────────────────────

    /// <summary>
    /// Walk downhill from <paramref name="startDir"/> the way water would. Returns null when
    /// the terrain there has no mesh yet.
    /// </summary>
    /// <remarks>
    /// With <paramref name="stream"/> given, the water keeps to that stream's course for as
    /// long as the course goes downhill: the steep stretch of a stream is the fall, and it
    /// ends back in the same stream. Without it the water takes the steepest way down.
    /// <paramref name="present"/> says whether the stream really runs at a point on its
    /// course; a band can go on past the place where the stream itself gives out.
    /// </remarks>
    public static FlowPath? Trace(RadiusSampler crust, WaterSampler? water, SN.Vector3 startDir, Settings s,
        StreamSampler? stream = null, StreamSampler? present = null)
    {
        if (startDir.LengthSquared() < 1e-12f)
            return null;
        var dir = SN.Vector3.Normalize(startDir);
        float r = crust(dir);
        if (r <= 1f)
            return null;

        var path = new FlowPath();
        var nodes = path.Nodes;
        float startR = r;
        float step = MathF.Max(0.5f, s.StepLength);
        int maxSteps = (int)(s.MaxLength / step) + 4;

        SN.Vector3 flow = default;
        SN.Vector3 forcedDir = default;
        int forced = 0;
        int escapes = 0;
        float dist = 0f;
        float lastWater = -1000f;
        float lastAlong = 0f;
        float lowestR = r;
        bool inRun = false, fell = false;
        float runTopR = 0f, gap = 0f, tail = 0f, calm = 0f;

        for (int n = 0; n < maxSteps; n++)
        {
            if (!Gradient(crust, dir, r, s.GradientSpan, out var grad))
                break;
            lowestR = MathF.Min(lowestR, r);
            float mag = grad.Length();
            SN.Vector3 down;
            if (mag > 1e-4f) down = -grad / mag;
            else if (flow.LengthSquared() > 1e-8f) down = Tangent(flow, dir);
            else Basis(dir, out down, out _);

            bool wasForced = forced > 0;
            SN.Vector3 f = default;
            SN.Vector3 streamNext = default;
            float streamNextR = 0f;
            // Once the water is falling, gravity takes over. A stream that crosses the
            // face would otherwise carry the sheet sideways instead of down the drop.
            if ((inRun || fell) && stream != null)
                stream = null;
            if (wasForced)
            {
                f = Tangent(forcedDir, dir);
                forced--;
            }
            else
            {
                if (stream != null)
                {
                    // Keep to the stream for as long as its course goes on downhill.
                    var heading = flow.LengthSquared() > 1e-8f ? Tangent(flow, dir) : default;
                    bool known = heading.LengthSquared() > 1e-8f
                                 || TryStreamHeading(crust, stream, dir, r, uphill: false, out heading);
                    float stride = step / MathF.Sqrt(1f + lastAlong * lastAlong);
                    // Asking whether the stream is still there costs far more than following
                    // its band, so it is asked every other stride.
                    if (known && StepAlongStream(stream, dir, heading, stride, r, out var onStream, out _)
                              && (present == null || (n & 1) != 0 || present(onStream) >= StreamPresent))
                    {
                        // The drawn crust barely shows a channel a couple of metres wide, so
                        // along a stream the ground can step up a little where the real bed
                        // does not. A rise of more than that means the course has turned uphill.
                        float onStreamR = crust(onStream);
                        if (onStreamR > 1f && onStreamR < lowestR + 1.2f)
                        {
                            streamNext = onStream;
                            streamNextR = onStreamR;
                            f = Tangent(onStream - dir, dir);
                        }
                    }
                    // The stream has ended, or its course turns uphill here. From this point
                    // the water finds its own way down.
                    if (streamNextR <= 0f)
                        stream = null;
                }
                if (streamNextR <= 0f)
                {
                    if (flow.LengthSquared() < 1e-8f)
                    {
                        f = down;
                    }
                    else
                    {
                        // Water mostly follows the slope. A little momentum stops it zigzagging
                        // between the triangles of a gully floor.
                        float k = Math.Clamp(0.55f + mag * 0.4f, 0.55f, 0.95f);
                        f = Tangent(flow * (1f - k) + down * k, dir);
                    }
                }
            }
            float along = MathF.Max(0f, -SN.Vector3.Dot(grad, f));
            lastAlong = along;

            nodes.Add(new Node { Dir = dir, Radius = r, Down = down, Slope = along, Ground = mag, Dist = dist });

            bool steepNow = along >= s.SteepSlope;
            if (steepNow)
            {
                if (!inRun) { inRun = true; runTopR = r; }
                gap = 0f;
                tail = 0f;
                calm = 0f;
            }
            else
            {
                if (inRun)
                {
                    gap += step;
                    if (gap > 4f)
                    {
                        inRun = false;
                        if (runTopR - r >= s.MinFallDrop) fell = true;
                    }
                }
                else if (fell)
                {
                    tail += step;
                }
                if (!fell) calm += step;
            }

            // A shelf or a stream crossing is not the foot of the fall. Keep going
            // while the ground ahead is still dropping.
            bool stillDropping = GroundStillDrops(crust, dir, r, f, 42f, 3.2f);

            // Water: the sea as soon as the ground reaches it, anything else once the
            // flow has dropped clear of the stream it started in and the face has ended.
            if (dist >= 4f)
            {
                bool nearSea = s.SeaRadius > 1f && r <= s.SeaRadius + 0.5f;
                bool descentDone = fell && !inRun && !stillDropping;
                // Before the fall, a lake or the sea can still catch the water.
                // After it, the stream at the foot counts only once the face has ended.
                bool dropped = startR - r >= s.MinDropBeforeWater && !inRun && (!fell || descentDone);
                float spacing = nearSea ? 1.5f : s.WaterCheckSpacing;
                if ((nearSea || dropped) && dist - lastWater >= spacing)
                {
                    lastWater = dist;
                    float wr = water != null
                        ? water(dir, r, descentDone)
                        : (nearSea && r <= s.SeaRadius ? s.SeaRadius : 0f);
                    if (wr > r + 0.1f)
                    {
                        var hit = nodes[^1];
                        hit.Water = wr;
                        nodes[^1] = hit;
                        AppendRunOut(crust, nodes, dir, r, f, wr, s.RunOut, step, dist);
                        path.End = EndKind.Water;
                        break;
                    }
                }
            }

            // A brook that ambles on without a real fall is not one: not before the first
            // step, and not between a small step and whatever lies far beyond it.
            if (!fell && calm > s.MaxLead)
                break;
            if (dist >= s.MaxLength || (fell && !inRun && tail > s.MaxTail && !stillDropping))
            {
                path.End = EndKind.Length;
                break;
            }
            // Below the fall, thirty metres with almost no drop means level ground. Above it
            // a stream bed is allowed to be nearly flat; MaxLead bounds that stretch instead.
            // A short bench does not count: the face may continue just beyond it.
            if (fell && !inRun && !stillDropping && nodes.Count > 20 && nodes[^20].Radius - r < 0.3f)
            {
                path.End = EndKind.Basin;
                break;
            }

            SN.Vector3 next;
            float nr;
            if (streamNextR > 0f)
            {
                // Already known to lie on the stream and below this point.
                next = streamNext;
                nr = streamNextR;
            }
            else
            {
                float run = step / MathF.Sqrt(1f + along * along);
                next = SN.Vector3.Normalize(dir + f * (run / r));
                nr = crust(next);
                if (nr <= 1f)
                    break;

                if (!wasForced && nr > r - 1e-3f)
                {
                    // Momentum carried the flow up a bank: try straight downhill instead.
                    var alt = SN.Vector3.Normalize(dir + down * (MathF.Min(run, 0.75f) / r));
                    float ar = crust(alt);
                    if (ar > 1f && ar < r - 1e-3f)
                    {
                        next = alt;
                        nr = ar;
                        f = down;
                    }
                    else if (escapes < 6 && TryEscape(crust, dir, r, f, out var toward, out float reach))
                    {
                        // A dimple in the mesh, not a basin: carry on over its rim.
                        // After the fall this must not climb the ravine wall.
                        var escapeDir = SN.Vector3.Normalize(dir + toward * (step / r));
                        float escapeR = crust(escapeDir);
                        if (fell && escapeR > r + 0.25f)
                        {
                            path.End = EndKind.Basin;
                            break;
                        }
                        escapes++;
                        forcedDir = toward;
                        forced = Math.Max(0, (int)MathF.Ceiling(reach / step) - 1);
                        f = toward;
                        next = escapeDir;
                        nr = escapeR;
                        if (nr <= 1f)
                            break;
                    }
                    else
                    {
                        path.End = EndKind.Basin;
                        break;
                    }
                }
            }

            dist += (next * nr - dir * r).Length();
            flow = f;
            dir = next;
            r = nr;
        }

        // No water within reach: the run-off soaks away once the ground has levelled,
        // instead of stopping while the slope below the fall is still dropping.
        if (path.End != EndKind.Water && fell && !inRun && tail > s.DryTail && nodes.Count > 0)
        {
            var endNode = nodes[^1];
            bool endStillDrops = GroundStillDrops(crust, endNode.Dir, endNode.Radius, endNode.Down, 42f, 3.2f);
            if (!endStillDrops)
            {
                float cut = nodes[^1].Dist - (tail - s.DryTail);
                while (nodes.Count > 8 && nodes[^1].Dist > cut)
                    nodes.RemoveAt(nodes.Count - 1);
            }
        }

        Measure(path, s);
        return path;
    }

    /// <summary>
    /// Drop the part of the path more than <paramref name="keep"/> metres above the lip, so
    /// the sheet starts at the top of the fall whichever point of the stream it was traced from.
    /// </summary>
    public static void TrimLead(FlowPath path, float keep, Settings s)
    {
        var nodes = path.Nodes;
        // With no lip on the path, FallStart is its far end and there is nothing to trim to.
        float cut = path.FallStart - MathF.Max(0f, keep);
        if (cut < 1f || nodes.Count < 12 || path.FallStart >= path.Length - 0.01f)
            return;
        int first = 0;
        while (first < nodes.Count - 8 && nodes[first + 1].Dist <= cut)
            first++;
        if (first == 0)
            return;
        nodes.RemoveRange(0, first);
        path.Stand = null;
        float d0 = nodes[0].Dist;
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            node.Dist -= d0;
            nodes[i] = node;
        }
        Measure(path, s);
    }

    /// <summary>
    /// Start the path further back, at <paramref name="fromDir"/>: the stream a spill comes
    /// from. The water is then drawn leaving the stream and going over its bank, instead of
    /// appearing on the rock below it.
    /// </summary>
    public static void PrependLead(FlowPath path, RadiusSampler crust, SN.Vector3 fromDir, Settings s)
    {
        var nodes = path.Nodes;
        if (nodes.Count == 0 || fromDir.LengthSquared() < 1e-12f)
            return;
        var from = SN.Vector3.Normalize(fromDir);
        var to = nodes[0].Dir;
        float step = MathF.Max(0.5f, s.StepLength);
        int count = (int)MathF.Floor((to - from).Length() * nodes[0].Radius / step);
        if (count < 1 || count > 16)
            return;

        var heading = Tangent(to - from, from);
        var lead = new List<Node>(count);
        float dist = 0f;
        SN.Vector3 last = default;
        for (int i = 0; i < count; i++)
        {
            var d = SN.Vector3.Normalize(SN.Vector3.Lerp(from, to, i / (float)count));
            float r = crust(d);
            if (r <= 1f)
                return;
            var p = d * r;
            if (i > 0) dist += (p - last).Length();
            last = p;
            float ground = Gradient(crust, d, r, s.GradientSpan, out var grad) ? grad.Length() : 0f;
            lead.Add(new Node { Dir = d, Radius = r, Down = heading, Ground = ground, Dist = dist });
        }
        dist += (to * nodes[0].Radius - last).Length();

        // How fast each of the new rows drops to the next.
        for (int i = 0; i < count; i++)
        {
            var node = lead[i];
            float nextR = i + 1 < count ? lead[i + 1].Radius : nodes[0].Radius;
            float nextDist = i + 1 < count ? lead[i + 1].Dist : dist;
            float run = MathF.Max(0.05f, nextDist - node.Dist);
            float drop = node.Radius - nextR;
            node.Slope = drop > 0f ? drop / MathF.Sqrt(MathF.Max(run * run - drop * drop, 0.01f)) : 0f;
            lead[i] = node;
        }
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            node.Dist += dist;
            nodes[i] = node;
        }
        nodes.InsertRange(0, lead);
        path.Stand = null;
        Measure(path, s);
    }

    /// <summary>End the path at <paramref name="lastNode"/>, for the reason given.</summary>
    public static void EndAt(FlowPath path, int lastNode, EndKind end, Settings s)
    {
        var nodes = path.Nodes;
        lastNode = Math.Clamp(lastNode, 0, nodes.Count - 1);
        if (lastNode < nodes.Count - 1)
        {
            nodes.RemoveRange(lastNode + 1, nodes.Count - lastNode - 1);
            path.Stand = null;
        }
        path.End = end;
        Measure(path, s);
    }

    /// <summary>
    /// True when the ground a short way along the flow is still clearly lower.
    /// Used so a ledge, a stream crossing, or a bench does not end the fall.
    /// </summary>
    static bool GroundStillDrops(RadiusSampler crust, SN.Vector3 dir, float r, SN.Vector3 flow, float lookMeters, float minDrop)
    {
        if (r <= 1f)
            return false;
        // Judge the face itself, not only the direction the last step happened to take.
        // A shelf can flatten the local flow while the drop continues straight down.
        SN.Vector3 heading = flow;
        if (Gradient(crust, dir, r, MathF.Max(1.5f, lookMeters * 0.25f), out var grad) && grad.LengthSquared() > 1e-6f)
            heading = -grad;
        else if (heading.LengthSquared() < 1e-8f)
            return false;

        if (DropsAlong(crust, dir, r, heading, lookMeters, minDrop))
            return true;
        if (flow.LengthSquared() > 1e-8f && DropsAlong(crust, dir, r, flow, lookMeters, minDrop))
            return true;
        return false;
    }

    static bool DropsAlong(RadiusSampler crust, SN.Vector3 dir, float r, SN.Vector3 heading, float lookMeters, float minDrop)
    {
        var tangent = Tangent(heading, dir);
        var ahead = SN.Vector3.Normalize(dir + tangent * (lookMeters / r));
        float ar = crust(ahead);
        if (ar > 1f && r - ar >= minDrop)
            return true;
        var side = SN.Vector3.Cross(dir, tangent);
        if (side.LengthSquared() < 1e-8f)
            return false;
        side = SN.Vector3.Normalize(side);
        for (int s = -1; s <= 1; s += 2)
        {
            var probe = SN.Vector3.Normalize(ahead + side * (s * 8f / r));
            float pr = crust(probe);
            if (pr > 1f && r - pr >= minDrop)
                return true;
        }
        return false;
    }

    static void AppendRunOut(RadiusSampler crust, List<Node> nodes, SN.Vector3 dir, float r, SN.Vector3 f,
        float waterR, float runOut, float step, float dist)
    {
        int count = Math.Max(1, (int)MathF.Round(runOut / step));
        for (int i = 0; i < count; i++)
        {
            f = Tangent(f, dir);
            dir = SN.Vector3.Normalize(dir + f * (step / MathF.Max(1f, waterR)));
            float nr = crust(dir);
            if (nr > 1f) r = nr;
            dist += step;
            nodes.Add(new Node { Dir = dir, Radius = r, Down = f, Slope = 0f, Dist = dist, Water = waterR });
        }
    }

    static readonly float[] s_escapeRings = { 3f, 6f, 10f, 16f, 24f };

    /// <summary>
    /// The flow has reached a hollow. Water would fill it and spill over the lowest part of
    /// the rim, so look for lower ground a short way on that it can reach without climbing far.
    /// </summary>
    static bool TryEscape(RadiusSampler crust, SN.Vector3 dir, float r, SN.Vector3 heading,
        out SN.Vector3 toward, out float reach)
    {
        Basis(dir, out var e1, out var e2);
        toward = default;
        reach = 0f;
        float best = r - 0.05f;
        for (int ring = 0; ring < s_escapeRings.Length; ring++)
        {
            float radius = s_escapeRings[ring];
            for (int i = 0; i < 16; i++)
            {
                float a = i * (MathF.PI / 8f);
                var t = e1 * MathF.Cos(a) + e2 * MathF.Sin(a);
                // Never double back up the way the water came.
                if (heading.LengthSquared() > 1e-8f && SN.Vector3.Dot(t, heading) < -0.35f)
                    continue;
                float pr = crust(SN.Vector3.Normalize(dir + t * (radius / r)));
                if (pr <= 1f || pr >= best)
                    continue;
                // A rim much higher than the hollow is a bank, not a spillway.
                float rim = crust(SN.Vector3.Normalize(dir + t * (radius * 0.5f / r)));
                if (rim <= 1f || rim > r + 1.5f)
                    continue;
                best = pr;
                toward = t;
                reach = radius;
            }
            if (reach > 0f)
                return true;
        }
        return false;
    }

    static void Measure(FlowPath path, Settings s)
    {
        var nodes = path.Nodes;
        int n = nodes.Count;
        path.Runs.Clear();
        path.FallDrop = 0f;
        path.FallStart = 0f;
        path.FallStartNode = 0;
        path.PeakSlope = 0f;
        if (n == 0)
            return;

        var slope = new float[n];
        var dist = new float[n];
        var radius = new float[n];
        float lowest = nodes[0].Radius;
        for (int i = 0; i < n; i++)
        {
            slope[i] = nodes[i].Slope;
            dist[i] = nodes[i].Dist;
            radius[i] = nodes[i].Radius;
            lowest = MathF.Min(lowest, radius[i]);
        }
        path.Length = dist[n - 1];
        path.TotalDrop = radius[0] - lowest;

        FindRuns(slope, dist, radius, s.SteepSlope, 4f, path.Runs);
        bool leadSet = false;
        path.FallStart = path.Length;
        for (int i = 0; i < path.Runs.Count; i++)
        {
            var run = path.Runs[i];
            // The brook ends where the water first drops in earnest, even when a taller
            // tier comes later.
            if (!leadSet && run.Drop >= MathF.Min(4f, s.MinFallDrop))
            {
                leadSet = true;
                path.FallStart = dist[run.Start];
                path.FallStartNode = run.Start;
            }
            if (run.Drop <= path.FallDrop)
                continue;
            path.FallDrop = run.Drop;
            path.PeakSlope = run.Peak;
        }
    }

    /// <summary>Stretches where the water is falling. Short breathers between steps are bridged.</summary>
    static void FindRuns(float[] slope, float[] dist, float[] radius, float steepSlope, float maxGap, List<Run> runs)
    {
        int n = slope.Length;
        int start = -1, last = -1;
        float peak = 0f;
        for (int i = 0; i < n; i++)
        {
            if (slope[i] >= steepSlope)
            {
                if (start < 0) { start = i; peak = 0f; }
                last = i;
                peak = MathF.Max(peak, slope[i]);
            }
            else if (start >= 0 && dist[i] - dist[last] > maxGap)
            {
                Close(start, last, peak);
                start = -1;
            }
        }
        if (start >= 0)
            Close(start, last, peak);

        void Close(int a, int b, float pk)
        {
            // Slope at a row describes the step to the next one, so the fall ends a row later.
            int end = Math.Min(n - 1, b + 1);
            float drop = radius[a] - radius[end];
            if (drop > 0.5f)
                runs.Add(new Run(a, end, drop, pk));
        }
    }

    // ───────────────────────────── ribbon ─────────────────────────────

    /// <summary>Deepest a stream's water is taken to stand over its bed, metres.</summary>
    const float MaxStreamDepth = 2.5f;

    /// <summary>
    /// Drape the sheet over the ground the flow path crosses. Positions come back relative to
    /// <paramref name="origin"/> so the mesh stays small in float terms. Where
    /// <paramref name="standingWater"/> reports water over the path (the stream itself, a pool
    /// on a ledge), the sheet rides on that surface instead of lying on the bed beneath it.
    /// </summary>
    public static Ribbon? BuildRibbon(FlowPath path, RadiusSampler crust, SN.Vector3 origin, Settings s,
        WaterSampler? standingWater = null)
    {
        var nodes = path.Nodes;
        int n = nodes.Count;
        if (n < 4)
            return null;

        var dirs = new SN.Vector3[n];
        var rad = new float[n];
        var wat = new float[n];
        for (int i = 0; i < n; i++)
        {
            dirs[i] = nodes[i].Dir;
            rad[i] = nodes[i].Radius;
            wat[i] = nodes[i].Water;
        }

        // Take the kinks out of the centre line, then put it back on the ground.
        var scratch = new SN.Vector3[n];
        for (int pass = 0; pass < 2; pass++)
        {
            scratch[0] = dirs[0];
            scratch[n - 1] = dirs[n - 1];
            for (int i = 1; i < n - 1; i++)
                scratch[i] = SN.Vector3.Normalize(dirs[i - 1] + dirs[i] * 2f + dirs[i + 1]);
            Array.Copy(scratch, dirs, n);
        }
        for (int i = 1; i < n - 1; i++)
        {
            float t = crust(dirs[i]);
            if (t > 1f) rad[i] = t;
        }

        // Rows near the water also need its level, so an edge hanging over the pool lies on it.
        int firstWater = -1;
        for (int i = 0; i < n; i++)
        {
            if (wat[i] > 0f) { firstWater = i; break; }
        }
        if (firstWater > 0)
        {
            for (int i = Math.Max(0, firstWater - 3); i < firstWater; i++)
                wat[i] = wat[firstWater];
        }
        // The stream's own water stands well above its bed. A sheet on the bed would be drawn
        // underneath it. Unlike the pool at the bottom, this level only holds at the centre
        // line: on a slope the ground beside the stream is far below it.
        var stand = new float[n];
        if ((path.Stand == null || path.Stand.Length != n) && standingWater != null)
        {
            // Asked with no crust in the way, so the answer is the water table alone and
            // stays good when the rock under the path is drawn at another level of detail.
            // The table is costly to read and changes slowly along a course: it is read at
            // every third row, and the rows between take the nearer reading.
            var levels = new float[n];
            for (int i = 0; i < n; i += 3)
                levels[i] = standingWater(dirs[i], 0f, true);
            for (int i = 0; i < n; i++)
            {
                if (i % 3 == 1) levels[i] = levels[i - 1];
                else if (i % 3 == 2) levels[i] = levels[i + 1 < n ? i + 1 : i - 2];
            }
            path.Stand = levels;
        }
        if (path.Stand != null && path.Stand.Length == n)
        {
            for (int i = 0; i < n; i++)
            {
                // A stream is a couple of metres deep at most. Where the water table reads
                // further above the drawn rock than that, the rock is a coarse stand-in for
                // the real bed, and the sheet belongs on what is drawn.
                if (wat[i] <= 0f && path.Stand[i] > rad[i] + 0.05f)
                    stand[i] = MathF.Min(path.Stand[i], rad[i] + MaxStreamDepth);
            }
        }

        var surfR = new float[n];
        var centre = new SN.Vector3[n];
        var dist = new float[n];
        for (int i = 0; i < n; i++)
        {
            surfR[i] = MathF.Max(rad[i], MathF.Max(wat[i], stand[i]));
            centre[i] = dirs[i] * surfR[i];
            dist[i] = i == 0 ? 0f : dist[i - 1] + (centre[i] - centre[i - 1]).Length();
        }
        float length = dist[n - 1];
        if (length < 2f)
            return null;

        var slope = new float[n];
        var steep = new float[n];
        for (int i = 0; i < n; i++)
        {
            int a = Math.Max(0, i - 1), b = Math.Min(n - 1, i + 1);
            float dh = surfR[a] - surfR[b];
            float chord = (centre[b] - centre[a]).Length();
            float run = MathF.Sqrt(MathF.Max(chord * chord - dh * dh, 1e-4f));
            slope[i] = Math.Clamp(MathF.Max(0f, dh) / run, 0f, 40f);
            steep[i] = Smooth01(0.35f, 1.25f, slope[i]);
        }
        Blur(steep, 1);

        // Speed, travel time and foam. Travel time is what the shader scrolls, so streaks
        // stretch and quicken exactly where the water does.
        var speed = new float[n];
        var time = new float[n];
        var foam = new float[n];
        speed[0] = 1.8f;
        for (int i = 0; i < n - 1; i++)
        {
            float ds = dist[i + 1] - dist[i];
            float dh = MathF.Max(0f, surfR[i] - surfR[i + 1]);
            float drag = Lerp(0.30f, 0.035f, steep[i]);
            float v2 = speed[i] * speed[i] * (1f - MathF.Min(0.9f, drag * ds)) + 2f * 9.81f * dh;
            speed[i + 1] = Math.Clamp(MathF.Sqrt(MathF.Max(v2, 0f)), 1.5f, 16f);
            time[i + 1] = time[i] + ds / (0.5f * (speed[i] + speed[i + 1]));
            float gain = steep[i] * 0.30f + Smooth01(3.5f, 9f, speed[i]) * 0.10f;
            float loss = (1f - steep[i]) * 0.035f;
            foam[i + 1] = Math.Clamp(foam[i] + ds * (gain - loss), 0f, 1f);
        }
        for (int i = 0; i < n; i++)
            foam[i] = MathF.Max(foam[i], Smooth01(4f, 10f, speed[i]) * 0.8f);

        // Falling water leaves the rock in an arc, and throws mist where it lands.
        var runs = new List<Run>();
        FindRuns(slope, dist, surfR, s.SteepSlope, 4f, runs);
        var arc = new float[n];
        var open = new float[n];
        Array.Fill(open, 1f);
        var mist = new float[n];
        var plungeRows = new List<(int Row, float Strength, float Drop)>();
        float fallDrop = 0f;
        bool firstFall = true;
        for (int q = 0; q < runs.Count; q++)
        {
            var run = runs[q];
            fallDrop = MathF.Max(fallDrop, run.Drop);
            if (run.Drop < 4f)
                continue;
            float amp = MathF.Min(2.2f, 0.5f + 0.07f * run.Drop);
            float span = MathF.Max(0.5f, dist[run.End] - dist[run.Start]);
            // A stream is narrow where it goes over the edge and fans out on the way down.
            // Lower tiers start from a ledge the water has already spread across.
            float lip = firstFall ? 0.42f : 0.72f;
            firstFall = false;
            for (int i = run.Start; i <= run.End; i++)
            {
                float tau = Math.Clamp((dist[i] - dist[run.Start]) / span, 0f, 1f);
                // sin(pi) lands a hair below zero in float, and a negative base is NaN.
                float hump = MathF.Max(0f, MathF.Sin(MathF.PI * tau));
                arc[i] = MathF.Max(arc[i], amp * MathF.Pow(hump, 0.8f));
                open[i] = MathF.Min(open[i], Lerp(lip, 1f, Smooth01(0f, 0.5f, tau)));
            }
            // The water gathering above the edge is no wider than the edge itself.
            for (int i = run.Start - 1; i >= 0 && dist[run.Start] - dist[i] < 14f; i--)
                open[i] = MathF.Min(open[i], lip);
            if (run.Drop >= 5f)
                plungeRows.Add((run.End, Math.Clamp(0.35f + run.Drop / 30f, 0.35f, 1f), run.Drop));
        }
        if (firstWater >= 0)
        {
            float entry = Smooth01(3f, 10f, speed[firstWater]);
            bool merged = false;
            for (int q = 0; q < plungeRows.Count; q++)
            {
                if (dist[firstWater] - dist[plungeRows[q].Row] > 8f)
                    continue;
                // The fall lands straight in the water: one splash, at the waterline.
                plungeRows[q] = (firstWater, MathF.Max(plungeRows[q].Strength, entry), plungeRows[q].Drop);
                merged = true;
            }
            if (!merged && entry >= 0.25f)
                plungeRows.Add((firstWater, entry, 0f));
        }
        Blur(arc, 1);
        BoxBlur(open, 3);
        for (int q = 0; q < plungeRows.Count; q++)
        {
            var (row, strength, _) = plungeRows[q];
            for (int i = 0; i < n; i++)
            {
                float d = dist[i] - dist[row];
                float falloff = d < 0f ? Smooth01(-5f, 0f, d) : 1f - Smooth01(0f, 9f, d);
                mist[i] = MathF.Max(mist[i], strength * falloff);
            }
        }
        for (int i = 0; i < n; i++)
            foam[i] = MathF.Max(foam[i], mist[i] * 0.9f);

        // Frame per row: the sheet lies level across the flow.
        var flowH = new SN.Vector3[n];
        var across = new SN.Vector3[n];
        for (int i = 0; i < n; i++)
        {
            int a = Math.Max(0, i - 3), b = Math.Min(n - 1, i + 3);
            var chord = centre[b] - centre[a];
            chord -= dirs[i] * SN.Vector3.Dot(chord, dirs[i]);
            float run = chord.Length();
            SN.Vector3 h;
            if (run > 0.05f && nodes[i].Down.LengthSquared() > 1e-8f)
            {
                var course = chord / run;
                // Water going straight down a face lies level across it, so the slope is the
                // guide there. A stream crossing the face at an angle keeps its rows square to
                // its own course, or they would shear into slivers.
                float w = Smooth01(0.3f, 1f, slope[i]) * Smooth01(0.5f, 0.9f, SN.Vector3.Dot(course, nodes[i].Down));
                // On a near-vertical face the horizontal run is too short to give a direction at all.
                w = Lerp(1f, w, Smooth01(0.6f, 2f, run));
                h = course * (1f - w) + nodes[i].Down * w;
            }
            else
            {
                h = run > 0.05f ? chord / run : nodes[i].Down;
            }
            flowH[i] = Tangent(h, dirs[i]);
            across[i] = SN.Vector3.Normalize(SN.Vector3.Cross(dirs[i], flowH[i]));
            if (i > 0 && SN.Vector3.Dot(across[i], across[i - 1]) < 0f)
                across[i] = -across[i];
        }
        for (int pass = 0; pass < 3; pass++)
        {
            scratch[0] = across[0];
            scratch[n - 1] = across[n - 1];
            for (int i = 1; i < n - 1; i++)
                scratch[i] = across[i - 1] + across[i] * 2f + across[i + 1];
            for (int i = 0; i < n; i++)
                across[i] = Tangent(scratch[i], dirs[i]);
        }

        // Width: a narrow brook that spreads as it goes over the edge and where it lands.
        var wide = (float[])steep.Clone();
        BoxBlur(wide, 4);
        BoxBlur(wide, 4);
        var half = new float[n];
        float brook = MathF.Min(s.BrookWidth, s.Width);
        for (int i = 0; i < n; i++)
        {
            float spread = MathF.Max(MathF.Max(wide[i], steep[i]), mist[i]);
            // Narrowest at the lip, full width part-way down the drop.
            float hw = 0.5f * Lerp(brook, MathF.Max(brook, s.Width * open[i]), spread);
            // No two stretches are quite the same width, so the outline is never a ruled strip.
            hw *= 1f + 0.09f * MathF.Sin(dist[i] * 0.23f + 1.7f) + 0.05f * MathF.Sin(dist[i] * 0.61f + 0.4f);
            hw *= Lerp(0.55f, 1f, Smooth01(0f, 6f, dist[i]));
            float toEnd = length - dist[i];
            // Spreads where it lands in a pool, thins away where it soaks into dry ground,
            // and keeps its width where it runs into another fall.
            if (path.End == EndKind.Water)
                hw *= Lerp(1.3f, 1f, Smooth01(0f, 7f, toEnd));
            else if (path.End != EndKind.Joins)
                hw *= Lerp(0.45f, 1f, Smooth01(0f, 14f, toEnd));
            half[i] = hw;
        }
        BoxBlur(half, 2);

        int cols = Math.Clamp((int)MathF.Round(s.Width / 1.1f) | 1, 7, 13);
        int count = n * cols;
        var surf = new SN.Vector3[count];
        var cover = new float[count];
        var floorR = new float[count];

        // The ground under every vertex, and how each row leans. On a steep face a row is
        // rarely dead level, and a small lean is metres of height by the time it reaches the
        // edge. That lean is the lie of the rock: the sheet follows it. What is left over
        // after it is taken out is what makes a bank or a drop: the walls of a gully still
        // stand above the water, however the gully itself leans.
        var vertDir = new SN.Vector3[count];
        var vertGround = new float[count];
        var lean = new float[n];
        for (int i = 0; i < n; i++)
        {
            float sumXT = 0f, sumXX = 0f;
            for (int j = 0; j < cols; j++)
            {
                float x = (j / (float)(cols - 1) * 2f - 1f) * half[i];
                var d = SN.Vector3.Normalize(dirs[i] + across[i] * (x / rad[i]));
                float t = crust(d);
                if (t <= 1f) t = rad[i];
                int k = i * cols + j;
                vertDir[k] = d;
                vertGround[k] = t;
                sumXT += x * (t - rad[i]);
                sumXX += x * x;
            }
            float steepest = MathF.Min(nodes[i].Ground, 6f);
            lean[i] = sumXX > 1e-4f ? Math.Clamp(sumXT / sumXX, -steepest, steepest) : 0f;
        }
        BoxBlur(lean, 2);

        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < cols; j++)
            {
                int k = i * cols + j;
                float x = (j / (float)(cols - 1) * 2f - 1f) * half[i];
                var d = vertDir[k];
                float t = vertGround[k];
                float ground = t;

                // Water finds its level across the flow. A bank that rises above it hides
                // the edge; ground that falls away takes the edge down with it, up to a point.
                float ax = MathF.Abs(x);
                float level = rad[i] + lean[i] * x;
                float hi = level + 0.5f + 0.30f * ax;
                float lo = level - (1.2f + 0.75f * ax);
                float c = 1f;
                if (t > hi)
                {
                    t = hi;
                }
                else if (t < lo)
                {
                    c = 1f - Smooth01(0.35f, 1.8f, lo - t);
                    // Never cantilever ribbon wings 10-20 m out into thin air above a steep 10x slope:
                    // drape dropped edges back onto the actual rock while fading them out cleanly.
                    t = MathF.Min(lo, ground + 0.45f);
                }

                float floor = 0f;
                if (wat[i] > 0f)
                {
                    // A pool is level right across.
                    if (t < wat[i])
                    {
                        t = wat[i];
                        c = 1f;
                    }
                    floor = wat[i] + 0.3f;
                }
                else if (stand[i] > 0f)
                {
                    // A stream is as deep as it is at its centre line and no deeper: beside
                    // it the sheet goes back to the ground rather than standing out level
                    // from the hillside.
                    float top = MathF.Min(stand[i], ground + (stand[i] - rad[i]));
                    if (t < top)
                    {
                        t = top;
                        c = 1f;
                    }
                    floor = top + 0.3f;
                }

                surf[k] = d * t;
                cover[k] = c;
                floorR[k] = floor;
            }
        }

        // Normals of the draped surface, steadied along each row so the lift below
        // cannot fan the vertices apart on rough rock.
        var nrm = new SN.Vector3[count];
        for (int i = 0; i < n; i++)
        {
            int iu = Math.Max(0, i - 1), id = Math.Min(n - 1, i + 1);
            var rowSum = SN.Vector3.Zero;
            for (int j = 0; j < cols; j++)
            {
                int jl = Math.Max(0, j - 1), jr = Math.Min(cols - 1, j + 1);
                var du = surf[i * cols + jr] - surf[i * cols + jl];
                var dv = surf[id * cols + j] - surf[iu * cols + j];
                var nn = SN.Vector3.Cross(du, dv);
                nn = nn.LengthSquared() > 1e-10f ? SN.Vector3.Normalize(nn) : dirs[i];
                if (SN.Vector3.Dot(nn, dirs[i]) < 0f) nn = -nn;
                nrm[i * cols + j] = nn;
                rowSum += nn;
            }
            var rowN = rowSum.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(rowSum) : dirs[i];
            for (int j = 0; j < cols; j++)
            {
                var blended = nrm[i * cols + j] + rowN;
                nrm[i * cols + j] = blended.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(blended) : rowN;
            }
        }

        var ribbon = new Ribbon
        {
            Rows = n,
            Columns = cols,
            Length = length,
            FlowTime = time[n - 1],
            FallDrop = fallDrop
        };
        ribbon.Positions = new SN.Vector3[count];
        ribbon.Normals = new SN.Vector3[count];
        ribbon.UVs = new SN.Vector2[count];
        ribbon.Data0 = new SN.Vector4[count];
        ribbon.Data1 = new SN.Vector4[count];
        for (int i = 0; i < n; i++)
        {
            float toEnd = length - dist[i];
            float fadeOut = path.End switch
            {
                EndKind.Water => Smooth01(0.2f, 3f, toEnd),
                EndKind.Joins => Smooth01(0f, 6f, toEnd),
                _ => Smooth01(0f, 12f, toEnd)
            };
            float fade = Smooth01(0f, 3f, dist[i]) * fadeOut;
            for (int j = 0; j < cols; j++)
            {
                int k = i * cols + j;
                float u = j / (float)(cols - 1);
                float bow = 1f - (u * 2f - 1f) * (u * 2f - 1f);
                float lift = Lerp(0.35f, 0.80f, steep[i])
                             + bow * Lerp(0.12f, 0.85f, steep[i])
                             + arc[i] * (0.55f + 0.45f * bow);
                var p = surf[k] + nrm[k] * lift;
                if (wat[i] <= 0f)
                {
                    // Cap non-pool vertices above the true ground beneath this column so a wide
                    // sheet on a steep 10x ridge can never float tens of metres above the hillside.
                    float streamHead = stand[i] > rad[i] ? (stand[i] - rad[i]) : 0f;
                    float maxR = vertGround[k] + streamHead + 1.15f + arc[i];
                    float prNow = p.Length();
                    if (prNow > maxR && prNow > 1e-4f)
                        p *= maxR / prNow;
                }
                if (floorR[k] > 0f)
                {
                    // Foam rides on the water, clear of its waves.
                    float pr = p.Length();
                    if (pr < floorR[k]) p *= floorR[k] / pr;
                }
                ribbon.Positions[k] = p - origin;
                ribbon.Normals[k] = nrm[k];
                ribbon.UVs[k] = new SN.Vector2(u, time[i]);
                ribbon.Data0[k] = new SN.Vector4(foam[i], steep[i], speed[i], dist[i]);
                ribbon.Data1[k] = new SN.Vector4(half[i], cover[k], mist[i], fade);
            }
        }

        var tris = new int[(n - 1) * (cols - 1) * 6];
        int ti = 0;
        for (int i = 0; i < n - 1; i++)
        {
            for (int j = 0; j < cols - 1; j++)
            {
                int a = i * cols + j, b = a + 1, c = a + cols, d = c + 1;
                tris[ti++] = a; tris[ti++] = c; tris[ti++] = b;
                tris[ti++] = b; tris[ti++] = c; tris[ti++] = d;
            }
        }
        ribbon.Indices = tris;

        int mid = cols / 2;
        for (int q = 0; q < plungeRows.Count; q++)
        {
            var (row, strength, drop) = plungeRows[q];
            ribbon.Plunges.Add(new Plunge
            {
                Position = ribbon.Positions[row * cols + mid],
                Up = dirs[row],
                Flow = flowH[row],
                Strength = strength,
                HalfWidth = half[row],
                Drop = drop
            });
        }

        const int probes = 6;
        ribbon.ProbeDirs = new SN.Vector3[probes];
        ribbon.ProbeRadii = new float[probes];
        for (int q = 0; q < probes; q++)
        {
            int i = Math.Clamp((int)MathF.Round(q * (n - 1) / (float)(probes - 1)), 0, n - 1);
            ribbon.ProbeDirs[q] = dirs[i];
            ribbon.ProbeRadii[q] = rad[i];
        }
        return ribbon;
    }

    // ───────────────────────────── mist ─────────────────────────────

    /// <summary>
    /// Camera-facing puffs for every place the water lands. The shader animates them, so
    /// this mesh never changes.
    /// </summary>
    public static Mist? BuildMist(Ribbon ribbon, int seed)
    {
        int total = 0;
        for (int i = 0; i < ribbon.Plunges.Count; i++)
            total += PuffCount(ribbon.Plunges[i].Strength);
        if (total == 0)
            return null;

        var mist = new Mist
        {
            Positions = new SN.Vector3[total * 4],
            Normals = new SN.Vector3[total * 4],
            UVs = new SN.Vector2[total * 4],
            Data0 = new SN.Vector4[total * 4],
            Data1 = new SN.Vector4[total * 4],
            Indices = new int[total * 6]
        };

        int puff = 0;
        for (int i = 0; i < ribbon.Plunges.Count; i++)
        {
            var p = ribbon.Plunges[i];
            var side = SN.Vector3.Cross(p.Up, p.Flow);
            side = side.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(side) : SN.Vector3.UnitX;
            int count = PuffCount(p.Strength);
            // The cloud at the foot of a tall fall stands a good part of its height.
            float reach = Math.Clamp(MathF.Sqrt(MathF.Max(p.Drop, 1f) / 22f), 0.85f, 1.9f);
            for (int k = 0; k < count; k++, puff++)
            {
                uint h = unchecked((uint)(seed * 73856093) ^ (uint)(i * 19349663) ^ (uint)(k * 83492791));
                // A bank of spray lying along the foot of the fall and rolling out to
                // either side, wider than it is tall, not a ball sitting at one point.
                float sideways = Hash01(ref h) * 2f - 1f;
                float lateral = sideways * (p.HalfWidth * 1.5f + 2f * reach);
                // Mostly downstream of the impact, a little way back up the fall.
                float along = Lerp(-3f, 6f, Hash01(ref h)) * reach;
                var basePos = p.Position + side * lateral + p.Flow * along + p.Up * Lerp(0.2f, 2f, Hash01(ref h));
                float size = Lerp(2.4f, 6.5f, p.Strength) * Lerp(0.6f, 1.25f, Hash01(ref h)) * reach;
                float rise = Lerp(2.5f, 9f, p.Strength) * Lerp(0.5f, 1.2f, Hash01(ref h)) * reach;
                float life = Lerp(2.6f, 4.8f, Hash01(ref h));
                float phase = Hash01(ref h);
                var drift = p.Flow * Lerp(0.5f, 2.2f, Hash01(ref h))
                            + side * ((sideways * 0.7f + (Hash01(ref h) * 2f - 1f) * 0.3f) * 2.4f * reach);

                int v = puff * 4;
                for (int c = 0; c < 4; c++)
                {
                    mist.Positions[v + c] = basePos;
                    mist.Normals[v + c] = p.Up;
                    mist.UVs[v + c] = new SN.Vector2(c == 0 || c == 3 ? -1f : 1f, c < 2 ? -1f : 1f);
                    mist.Data0[v + c] = new SN.Vector4(size, rise, life, phase);
                    mist.Data1[v + c] = new SN.Vector4(drift, p.Strength);
                }
                int t = puff * 6;
                mist.Indices[t] = v; mist.Indices[t + 1] = v + 1; mist.Indices[t + 2] = v + 2;
                mist.Indices[t + 3] = v; mist.Indices[t + 4] = v + 2; mist.Indices[t + 5] = v + 3;
            }
        }
        return mist;
    }

    static int PuffCount(float strength)
        => strength <= 0.01f ? 0 : (int)MathF.Round(Lerp(12f, 32f, Math.Clamp(strength, 0f, 1f)));

    static float Hash01(ref uint h)
    {
        h ^= h >> 16;
        h *= 0x7feb352du;
        h ^= h >> 15;
        h *= 0x846ca68bu;
        h ^= h >> 16;
        h += 0x9e3779b9u;
        return (h >> 8) * (1f / 16777216f);
    }

    // ───────────────────────────── following a stream ─────────────────────────────

    /// <summary>Lowest reading of a presence sampler at which the stream counts as running.</summary>
    public const float StreamPresent = 0.1f;

    /// <summary>
    /// Move <paramref name="dir"/> onto the centre line of the stream band it lies in.
    /// The band is a ridge in the mask, and how high that ridge stands changes along the
    /// stream (biome weights, the ends of its altitude range). So this climbs it a stride
    /// at a time and then places the crest from the readings either side of it, rather than
    /// aiming for a height of one. False when the point is not in a band at all.
    /// </summary>
    public static bool SnapToStream(StreamSampler stream, float radius, ref SN.Vector3 dir, out float crest)
    {
        crest = stream(dir);
        if (crest < 0.05f)
            return false;

        const float stride = 2f;
        float ang = stride / MathF.Max(1f, radius);
        for (int it = 0; it < 5; it++)
        {
            Basis(dir, out var e1, out var e2);
            float gx = stream(SN.Vector3.Normalize(dir + e1 * ang)) - stream(SN.Vector3.Normalize(dir - e1 * ang));
            float gy = stream(SN.Vector3.Normalize(dir + e2 * ang)) - stream(SN.Vector3.Normalize(dir - e2 * ang));
            var g = e1 * gx + e2 * gy;
            float gl = g.Length();
            if (gl < 1e-4f)
                break; // level: this is the crest
            if (!ClimbAcross(stream, radius, ref dir, g / gl, stride, ref crest))
                break;
        }
        return crest >= 0.05f;
    }

    /// <summary>
    /// One move toward the crest of the band along <paramref name="axis"/>. True when the
    /// crest is still more than a stride away and the caller should go again.
    /// </summary>
    static bool ClimbAcross(StreamSampler stream, float radius, ref SN.Vector3 dir, SN.Vector3 axis, float stride,
        ref float here)
    {
        float ang = stride / MathF.Max(1f, radius);
        var fwd = SN.Vector3.Normalize(dir + axis * ang);
        var back = SN.Vector3.Normalize(dir - axis * ang);
        float mf = stream(fwd), mb = stream(back);
        if (mf > here && mf >= mb)
        {
            dir = fwd;
            here = mf;
            return true;
        }
        if (mb > here)
        {
            dir = back;
            here = mb;
            return true;
        }

        // The crest lies within a stride. Both flanks of the band fall away at the same
        // rate, so the two readings give that rate and how far off-centre this point is.
        float rate = (here - MathF.Min(mf, mb)) / stride;
        if (rate > 1e-4f)
        {
            float offset = Math.Clamp((mf - mb) / (2f * rate), -stride, stride);
            if (MathF.Abs(offset) > 0.05f)
            {
                dir = SN.Vector3.Normalize(dir + axis * (offset / MathF.Max(1f, radius)));
                here += rate * MathF.Abs(offset);
            }
        }
        return false;
    }

    /// <summary>
    /// One stride along a stream: step from <paramref name="from"/> on <paramref name="heading"/>,
    /// then slide sideways back onto the centre line. False where the band has run out.
    /// </summary>
    public static bool StepAlongStream(StreamSampler stream, SN.Vector3 from, SN.Vector3 heading, float stride,
        float radius, out SN.Vector3 next, out float crest)
    {
        next = SN.Vector3.Normalize(from + heading * (stride / MathF.Max(1f, radius)));
        crest = stream(next);
        var across = SN.Vector3.Cross(next, heading);
        if (across.LengthSquared() > 1e-10f)
        {
            across = SN.Vector3.Normalize(across);
            for (int it = 0; it < 3; it++)
            {
                if (!ClimbAcross(stream, radius, ref next, across, 1.5f, ref crest))
                    break;
            }
        }
        return crest >= 0.05f;
    }

    /// <summary>
    /// Which way the stream leaves <paramref name="dir"/>, uphill or downhill. The band crosses
    /// a ring around the point twice; this is the crossing on the side asked for.
    /// </summary>
    public static bool TryStreamHeading(RadiusSampler crust, StreamSampler stream, SN.Vector3 dir, float r, bool uphill,
        out SN.Vector3 heading)
    {
        heading = default;
        float here = stream(dir);
        if (here < 0.05f)
            return false;

        const float ring = 6f;
        Basis(dir, out var e1, out var e2);
        // The crossing itself reads highest. Points up the bank beside it are in the band
        // too, on whichever side the hill rises, but read lower.
        float best = here * 0.5f;
        for (int i = 0; i < 16; i++)
        {
            float a = i * (MathF.PI / 8f);
            var t = e1 * MathF.Cos(a) + e2 * MathF.Sin(a);
            var c = SN.Vector3.Normalize(dir + t * (ring / MathF.Max(1f, r)));
            float m = stream(c);
            if (m <= best)
                continue;
            float rc = crust(c);
            if (rc <= 1f || (uphill ? rc - r : r - rc) <= 0.05f)
                continue;
            best = m;
            heading = t;
        }
        return heading.LengthSquared() > 1e-8f;
    }

    /// <summary>
    /// From a point where a stream is dropping steeply, follow it uphill to where that steep
    /// stretch begins, and a stride or two beyond onto the gentler water above. Every point
    /// of the stretch leads to the same place, which is where its fall should start.
    /// False when the stream is not steep at <paramref name="startDir"/>, or does not climb from it.
    /// </summary>
    public static bool FindStreamLip(RadiusSampler crust, StreamSampler stream, StreamSampler? present,
        SN.Vector3 startDir, float steepSlope, float stride, float reach, Action<SN.Vector3>? visit, out SN.Vector3 lip)
    {
        lip = startDir;
        float r = crust(startDir);
        if (r <= 1f || !TryStreamHeading(crust, stream, startDir, r, uphill: true, out var heading))
            return false;

        float steep = steepSlope * 0.8f;
        var p = startDir;
        var top = startDir;
        int gentle = 0;
        bool moved = false;
        for (float walked = 0f; walked < reach; walked += stride)
        {
            if (!StepAlongStream(stream, p, heading, stride, r, out var c, out _)
                || (present != null && present(c) < StreamPresent))
                break; // the stream starts here
            float rc = crust(c);
            // No mesh, or the stream has come over a crest and this is its far side.
            if (rc <= 1f || rc <= r + 0.05f)
                break;
            var move = c - p;
            move -= c * SN.Vector3.Dot(move, c);
            float run = move.Length() * r;
            if (run < stride * 0.4f)
                break;
            bool steepStride = (rc - r) / run >= steep;
            if (!moved && !steepStride)
                return false; // not on a steep stretch: this point is already at or above the lip

            heading = move / move.Length();
            visit?.Invoke(c);
            p = c;
            r = rc;
            moved = true;
            if (steepStride)
            {
                top = c;
                gentle = 0;
            }
            else if (++gentle >= 2)
            {
                break;
            }
        }
        // On gentler water the last stride or two are the brook that feeds the fall.
        lip = gentle > 0 ? p : top;
        return moved;
    }

    /// <summary>
    /// Put a path back on the ground after the drawn crust under it has changed. The course
    /// stays where it was traced, so the fall does not jump from one line to another every
    /// time a chunk swaps its level of detail; only its heights and slopes are read again.
    /// False when part of it has no mesh.
    /// </summary>
    public static bool Redrape(FlowPath path, RadiusSampler crust, Settings s)
    {
        var nodes = path.Nodes;
        int n = nodes.Count;
        if (n < 4)
            return false;

        var radius = new float[n];
        for (int i = 0; i < n; i++)
        {
            radius[i] = crust(nodes[i].Dir);
            if (radius[i] <= 1f)
                return false;
        }

        float dist = 0f;
        for (int i = 0; i < n; i++)
        {
            var node = nodes[i];
            if (i > 0)
                dist += (node.Dir * radius[i] - nodes[i - 1].Dir * radius[i - 1]).Length();
            node.Radius = radius[i];
            node.Dist = dist;
            if (Gradient(crust, node.Dir, radius[i], s.GradientSpan, out var grad))
            {
                float mag = grad.Length();
                node.Ground = mag;
                if (mag > 1e-4f) node.Down = -grad / mag;
            }
            node.Slope = 0f;
            // Rows lying on the pool at the bottom are level whatever the bed under them does.
            if (i < n - 1 && node.Water <= 0f)
            {
                var step = nodes[i + 1].Dir - node.Dir;
                step -= node.Dir * SN.Vector3.Dot(step, node.Dir);
                float run = step.Length() * radius[i];
                if (run > 0.05f)
                    node.Slope = MathF.Max(0f, (radius[i] - radius[i + 1]) / run);
            }
            nodes[i] = node;
        }
        Measure(path, s);
        return true;
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>Uphill gradient of the crust at <paramref name="dir"/>, as rise over run.</summary>
    public static bool Gradient(RadiusSampler crust, SN.Vector3 dir, float r, float span, out SN.Vector3 grad)
    {
        Basis(dir, out var e1, out var e2);
        float ang = span / MathF.Max(1f, r);
        float rE = crust(SN.Vector3.Normalize(dir + e1 * ang));
        float rW = crust(SN.Vector3.Normalize(dir - e1 * ang));
        float rN = crust(SN.Vector3.Normalize(dir + e2 * ang));
        float rS = crust(SN.Vector3.Normalize(dir - e2 * ang));
        if (rE <= 1f || rW <= 1f || rN <= 1f || rS <= 1f)
        {
            grad = default;
            return false;
        }
        float inv = 1f / (2f * span);
        grad = e1 * ((rE - rW) * inv) + e2 * ((rN - rS) * inv);
        return true;
    }

    public static void Basis(SN.Vector3 dir, out SN.Vector3 e1, out SN.Vector3 e2)
    {
        var seed = MathF.Abs(dir.Y) < 0.9f ? SN.Vector3.UnitY : SN.Vector3.UnitX;
        e1 = SN.Vector3.Normalize(SN.Vector3.Cross(seed, dir));
        e2 = SN.Vector3.Cross(dir, e1);
    }

    /// <summary>Unit vector along <paramref name="v"/> with the part along <paramref name="up"/> removed.</summary>
    static SN.Vector3 Tangent(SN.Vector3 v, SN.Vector3 up)
    {
        v -= up * SN.Vector3.Dot(v, up);
        if (v.LengthSquared() > 1e-12f)
            return SN.Vector3.Normalize(v);
        Basis(up, out var e1, out _);
        return e1;
    }

    static float Lerp(float a, float b, float t) => a + (b - a) * t;

    static float Smooth01(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    static void Blur(float[] a, int passes)
    {
        int n = a.Length;
        if (n < 3) return;
        var tmp = new float[n];
        for (int p = 0; p < passes; p++)
        {
            for (int i = 0; i < n; i++)
                tmp[i] = (a[Math.Max(0, i - 1)] + a[i] * 2f + a[Math.Min(n - 1, i + 1)]) * 0.25f;
            Array.Copy(tmp, a, n);
        }
    }

    static void BoxBlur(float[] a, int radius)
    {
        int n = a.Length;
        if (n < 2 || radius < 1) return;
        var tmp = new float[n];
        for (int i = 0; i < n; i++)
        {
            float sum = 0f;
            int lo = Math.Max(0, i - radius), hi = Math.Min(n - 1, i + radius);
            for (int k = lo; k <= hi; k++) sum += a[k];
            tmp[i] = sum / (hi - lo + 1);
        }
        Array.Copy(tmp, a, n);
    }
}
