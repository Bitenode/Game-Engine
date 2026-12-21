#nullable enable
using System;
using System.Collections.Generic;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Animation
{
    /// <summary>Type of blend tree.</summary>
    public enum BlendTreeType
    {
        /// <summary>Blend along one float parameter using child thresholds.</summary>
        Simple1D,
        /// <summary>2D blend of motions placed in different directions (optionally one at the centre).</summary>
        SimpleDirectional2D,
        /// <summary>2D gradient-band blend in polar space (several motions per direction allowed).</summary>
        FreeformDirectional2D,
        /// <summary>2D gradient-band blend in cartesian space (positions are not directions).</summary>
        FreeformCartesian2D
    }

    /// <summary>
    /// A child entry in a blend tree — one motion (bone and/or property clip) with a blend position.
    /// </summary>
    public sealed class BlendTreeChild
    {
        public BoneAnimationClip? Clip { get; set; }
        public AnimationClip? PropertyClip { get; set; }
        public float Threshold { get; set; }         // 1D position
        public SN.Vector2 Position { get; set; }     // 2D position
        public float Speed { get; set; } = 1f;

        /// <summary>Length of this child's motion in seconds (bone clip wins over property clip).</summary>
        public float Duration
        {
            get
            {
                if (Clip != null && Clip.Duration > 0f) return Clip.Duration;
                if (PropertyClip != null && PropertyClip.Duration > 0f) return PropertyClip.Duration;
                return 0f;
            }
        }

        public bool Loop => Clip?.Loop ?? PropertyClip?.Loop ?? true;

        public BlendTreeChild Clone() => new()
        {
            Clip = Clip,
            PropertyClip = PropertyClip,
            Threshold = Threshold,
            Position = Position,
            Speed = Speed
        };
    }

    /// <summary>
    /// Blend tree — blends between multiple motions based on one (1D) or two (2D) float parameters.
    /// Used as the motion of an <see cref="AnimState"/>. All children share one normalized time so
    /// walk/run cycles of different lengths stay in phase.
    /// </summary>
    public sealed class BlendTree
    {
        public string Name { get; set; } = "BlendTree";
        public BlendTreeType Type { get; set; } = BlendTreeType.Simple1D;

        /// <summary>Parameter name for 1D blending or X-axis of 2D.</summary>
        public string ParameterX { get; set; } = "Speed";

        /// <summary>Parameter name for Y-axis of 2D blending.</summary>
        public string ParameterY { get; set; } = "Direction";

        public List<BlendTreeChild> Children { get; set; } = new();

        public bool Is2D => Type != BlendTreeType.Simple1D;

        float[]? _weights;
        int[]? _order;

        public BlendTree Clone()
        {
            var bt = new BlendTree { Name = Name, Type = Type, ParameterX = ParameterX, ParameterY = ParameterY };
            foreach (var c in Children) bt.Children.Add(c.Clone());
            return bt;
        }

        /// <summary>
        /// Compute blend weights for each child given the current parameter values.
        /// Returns a new array (same length as Children) whose entries sum to 1.
        /// </summary>
        public float[] ComputeWeights(float paramX, float paramY = 0f)
        {
            var weights = new float[Children.Count];
            ComputeWeights(paramX, paramY, weights);
            return weights;
        }

        /// <summary>Non-allocating variant of <see cref="ComputeWeights(float, float)"/>.</summary>
        public void ComputeWeights(float paramX, float paramY, float[] weights)
        {
            int n = Children.Count;
            if (n == 0) return;
            Array.Clear(weights, 0, Math.Min(weights.Length, n));
            if (n == 1) { weights[0] = 1f; return; }

            switch (Type)
            {
                case BlendTreeType.Simple1D:
                    Compute1DWeights(paramX, weights);
                    break;
                case BlendTreeType.SimpleDirectional2D:
                    ComputeSimpleDirectionalWeights(new SN.Vector2(paramX, paramY), weights);
                    break;
                case BlendTreeType.FreeformDirectional2D:
                    ComputeGradientBandWeights(new SN.Vector2(paramX, paramY), weights, polar: true);
                    break;
                case BlendTreeType.FreeformCartesian2D:
                    ComputeGradientBandWeights(new SN.Vector2(paramX, paramY), weights, polar: false);
                    break;
            }
        }

        /// <summary>Weights for the current parameters, cached in a per-tree scratch array (valid until the next call).</summary>
        internal float[] WeightsScratch(float paramX, float paramY)
        {
            if (_weights == null || _weights.Length != Children.Count)
                _weights = new float[Children.Count];
            ComputeWeights(paramX, paramY, _weights);
            return _weights;
        }

        private void Compute1DWeights(float param, float[] weights)
        {
            int n = Children.Count;
            if (_order == null || _order.Length != n) _order = new int[n];
            var order = _order;
            for (int i = 0; i < n; i++) order[i] = i;
            // Insertion sort by threshold (tiny n, no allocation).
            for (int i = 1; i < n; i++)
            {
                int key = order[i];
                float kt = Children[key].Threshold;
                int j = i - 1;
                while (j >= 0 && Children[order[j]].Threshold > kt) { order[j + 1] = order[j]; j--; }
                order[j + 1] = key;
            }

            if (param <= Children[order[0]].Threshold) { weights[order[0]] = 1f; return; }
            if (param >= Children[order[n - 1]].Threshold) { weights[order[n - 1]] = 1f; return; }

            for (int i = 0; i < n - 1; i++)
            {
                int a = order[i], b = order[i + 1];
                float lo = Children[a].Threshold, hi = Children[b].Threshold;
                if (param < lo || param > hi) continue;
                float range = hi - lo;
                if (range < 1e-6f) { weights[a] = 1f; return; }
                float t = (param - lo) / range;
                weights[a] = 1f - t;
                weights[b] = t;
                return;
            }
        }

        private void ComputeSimpleDirectionalWeights(SN.Vector2 p, float[] weights)
        {
            const float eps = 1e-5f;
            int n = Children.Count;
            int center = -1;
            for (int i = 0; i < n; i++)
                if (Children[i].Position.LengthSquared() < eps) { center = i; break; }

            if (p.LengthSquared() < eps)
            {
                if (center >= 0) { weights[center] = 1f; return; }
                ComputeGradientBandWeights(p, weights, polar: false);
                return;
            }

            // Find the two directional motions whose angles bracket the input direction.
            const float angleTol = 1e-4f;
            float pa = MathF.Atan2(p.Y, p.X);
            float pm = p.Length();
            int left = -1, right = -1;
            float bestLeft = float.MaxValue, bestRight = float.MaxValue;
            int dirCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (i == center) continue;
                dirCount++;
                var c = Children[i].Position;
                float ca = MathF.Atan2(c.Y, c.X);
                float ccw = WrapAngle(ca - pa);          // [0, 2π): angle from p counter-clockwise to child
                float cw = WrapAngle(pa - ca);           // [0, 2π): angle from p clockwise to child
                if (ccw > MathF.PI * 2f - angleTol) ccw = 0f;
                if (cw > MathF.PI * 2f - angleTol) cw = 0f;
                // Several motions along one direction: prefer the one whose magnitude is closest to the input.
                if (ccw < bestLeft - angleTol
                    || (MathF.Abs(ccw - bestLeft) <= angleTol && MathF.Abs(c.Length() - pm) < MathF.Abs(Children[left].Position.Length() - pm)))
                { bestLeft = ccw; left = i; }
                if (cw < bestRight - angleTol
                    || (MathF.Abs(cw - bestRight) <= angleTol && MathF.Abs(c.Length() - pm) < MathF.Abs(Children[right].Position.Length() - pm)))
                { bestRight = cw; right = i; }
            }

            if (dirCount == 0) { if (center >= 0) weights[center] = 1f; return; }

            if (left == right || dirCount == 1 || bestLeft <= angleTol || bestRight <= angleTol)
            {
                // Input lies on a motion direction: interpolate by magnitude between the motions on that ray.
                int on = bestLeft <= angleTol ? left : bestRight <= angleTol ? right : (left >= 0 ? left : right);
                var dir = SN.Vector2.Normalize(Children[on].Position);
                float s = SN.Vector2.Dot(p, dir);
                float dirAngle = MathF.Atan2(dir.Y, dir.X);
                int below = center, above = -1;
                float belowM = 0f, aboveM = float.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    if (i == center) continue;
                    var c = Children[i].Position;
                    float ca = MathF.Atan2(c.Y, c.X);
                    float diff = WrapAngle(ca - dirAngle);
                    if (diff > angleTol && diff < MathF.PI * 2f - angleTol) continue;
                    float m = c.Length();
                    if (m <= s && (below < 0 || below == center || m >= belowM)) { below = i; belowM = m; }
                    if (m >= s && m < aboveM) { above = i; aboveM = m; }
                }
                if (below >= 0 && above >= 0 && below != above && aboveM - belowM > 1e-6f)
                {
                    float t = Math.Clamp((s - belowM) / (aboveM - belowM), 0f, 1f);
                    weights[below] = 1f - t;
                    weights[above] = t;
                }
                else if (above >= 0 && below < 0)
                {
                    weights[above] = 1f; // inside the innermost motion and no centre motion
                }
                else
                {
                    weights[below >= 0 ? below : on] = 1f;
                }
                return;
            }

            // Solve p = a*A + b*B.
            var A = Children[right].Position;
            var B = Children[left].Position;
            float det = A.X * B.Y - A.Y * B.X;
            float wa, wb;
            if (MathF.Abs(det) < 1e-6f)
            {
                // Opposite / colinear directions — fall back to angular interpolation.
                float span = bestLeft + bestRight;
                float t = span > 1e-6f ? bestRight / span : 0.5f;
                wa = 1f - t; wb = t;
            }
            else
            {
                wa = (p.X * B.Y - p.Y * B.X) / det;
                wb = (A.X * p.Y - A.Y * p.X) / det;
                wa = MathF.Max(0f, wa);
                wb = MathF.Max(0f, wb);
            }

            float sum = wa + wb;
            if (center >= 0 && sum < 1f)
            {
                weights[right] = wa;
                weights[left] = wb;
                weights[center] = 1f - sum;
            }
            else if (sum > 1e-6f)
            {
                weights[right] = wa / sum;
                weights[left] = wb / sum;
            }
            else
            {
                weights[right] = 0.5f;
                weights[left] = 0.5f;
            }
        }

        static float WrapAngle(float a)
        {
            const float twoPi = MathF.PI * 2f;
            a %= twoPi;
            if (a < 0f) a += twoPi;
            return a;
        }

        static float SignedAngle(SN.Vector2 a, SN.Vector2 b)
            => MathF.Atan2(a.X * b.Y - a.Y * b.X, a.X * b.X + a.Y * b.Y);

        /// <summary>
        /// Gradient band interpolation (Johansen 2009). Cartesian for arbitrary positions,
        /// polar (magnitude + angle) for directional motions.
        /// </summary>
        private void ComputeGradientBandWeights(SN.Vector2 p, float[] weights, bool polar)
        {
            const float eps = 1e-6f;
            const float angleWeight = 2f;
            int n = Children.Count;
            float total = 0f;

            for (int i = 0; i < n; i++)
            {
                var pi = Children[i].Position;
                float h = float.MaxValue;
                for (int j = 0; j < n; j++)
                {
                    if (j == i) continue;
                    var pj = Children[j].Position;
                    SN.Vector2 vij, vip;
                    if (!polar)
                    {
                        vij = pj - pi;
                        vip = p - pi;
                    }
                    else
                    {
                        float mi = pi.Length(), mj = pj.Length(), mp = p.Length();
                        float avg = (mi + mj) * 0.5f;
                        if (avg < eps) { vij = pj - pi; vip = p - pi; }
                        else
                        {
                            bool iZero = mi < eps, jZero = mj < eps, pZero = mp < eps;
                            float angIJ, angIP;
                            if (iZero)
                            {
                                angIJ = pZero ? 0f : SignedAngle(p, pj);
                                angIP = 0f;
                            }
                            else if (jZero)
                            {
                                angIP = pZero ? 0f : SignedAngle(pi, p);
                                angIJ = angIP;
                            }
                            else
                            {
                                angIJ = SignedAngle(pi, pj);
                                angIP = pZero ? 0f : SignedAngle(pi, p);
                            }
                            vij = new SN.Vector2((mj - mi) / avg, angIJ * angleWeight);
                            vip = new SN.Vector2((mp - mi) / avg, angIP * angleWeight);
                        }
                    }

                    float lenSq = vij.LengthSquared();
                    if (lenSq < eps) continue;
                    float hij = 1f - SN.Vector2.Dot(vip, vij) / lenSq;
                    if (hij < h) h = hij;
                }
                if (h == float.MaxValue) h = 1f;
                h = MathF.Max(0f, h);
                weights[i] = h;
                total += h;
            }

            if (total > eps)
            {
                for (int i = 0; i < n; i++) weights[i] /= total;
                return;
            }

            // Degenerate: snap to the nearest child.
            int nearest = 0;
            float best = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                weights[i] = 0f;
                float d = SN.Vector2.DistanceSquared(p, Children[i].Position);
                if (d < best) { best = d; nearest = i; }
            }
            weights[nearest] = 1f;
        }

        /// <summary>Effective cycle length in seconds: weighted average of child durations (divided by child speed).</summary>
        public float GetDuration(float[] weights)
        {
            float d = 0f, wsum = 0f;
            for (int i = 0; i < Children.Count && i < weights.Length; i++)
            {
                float w = weights[i];
                if (w <= 0f) continue;
                float cd = Children[i].Duration;
                if (cd <= 0f) continue;
                float sp = MathF.Abs(Children[i].Speed) > 1e-4f ? MathF.Abs(Children[i].Speed) : 1f;
                d += w * cd / sp;
                wsum += w;
            }
            return wsum > 1e-6f ? d / wsum : 0f;
        }

        /// <summary>True when the dominant (first non-empty) child loops.</summary>
        public bool Loops
        {
            get
            {
                foreach (var c in Children)
                    if (c.Clip != null || c.PropertyClip != null) return c.Loop;
                return true;
            }
        }

        /// <summary>Index of the child with the largest weight, or -1.</summary>
        public static int Dominant(float[] weights, int count)
        {
            int best = -1;
            float bw = 0f;
            for (int i = 0; i < count && i < weights.Length; i++)
                if (weights[i] > bw) { bw = weights[i]; best = i; }
            return best;
        }

        /// <summary>Clip time (seconds) for a child at the given shared normalized time.</summary>
        public static float ChildTime(BlendTreeChild child, float normalizedTime)
        {
            float dur = child.Duration;
            if (dur <= 0f) return 0f;
            float n = child.Loop ? normalizedTime - MathF.Floor(normalizedTime) : Math.Clamp(normalizedTime, 0f, 1f);
            return n * dur;
        }

        /// <summary>
        /// Sample all bone poses from the blend tree at the given time (seconds of the effective cycle).
        /// Kept for callers of the original API; the Animator uses the normalized-time overload.
        /// </summary>
        public BonePose[]? SampleBones(int boneCount, float time, float paramX, float paramY = 0f)
        {
            if (Children.Count == 0 || boneCount == 0) return null;
            var weights = ComputeWeights(paramX, paramY);
            float dur = GetDuration(weights);
            float norm = dur > 0f ? time / dur : 0f;
            var result = new BonePose[boneCount];
            var scratch = new BonePose[boneCount];
            var acc = new float[boneCount];
            SampleBonesInto(result, scratch, acc, boneCount, norm, weights);
            return result;
        }

        /// <summary>Weighted blend of all children's bone poses at a shared normalized time.</summary>
        public void SampleBonesInto(BonePose[] dst, BonePose[] scratch, float[] accWeights, int boneCount, float normalizedTime, float[] weights)
        {
            BonePoseBlend.BeginAccumulate(dst, accWeights, boneCount);
            for (int i = 0; i < Children.Count && i < weights.Length; i++)
            {
                var child = Children[i];
                float w = weights[i];
                if (w < 1e-4f || child.Clip == null) continue;
                child.Clip.SampleAllBonesInto(scratch, boneCount, ChildTime(child, normalizedTime));
                BonePoseBlend.Accumulate(dst, accWeights, scratch, w, boneCount);
            }
            BonePoseBlend.EndAccumulate(dst, accWeights, boneCount);
        }

        /// <summary>Weighted blend of the children's property tracks (renormalized per track). Clears <paramref name="dst"/>.</summary>
        public void SamplePropertiesInto(Dictionary<string, float> dst, Dictionary<string, float> wsum, float normalizedTime, float[] weights)
        {
            dst.Clear();
            wsum.Clear();
            for (int i = 0; i < Children.Count && i < weights.Length; i++)
            {
                var child = Children[i];
                float w = weights[i];
                if (w < 1e-4f || child.PropertyClip == null) continue;
                float t = ChildTime(child, normalizedTime);
                foreach (var (path, _) in child.PropertyClip.Tracks)
                {
                    float v = child.PropertyClip.Sample(path, t);
                    dst[path] = (dst.TryGetValue(path, out var prev) ? prev : 0f) + v * w;
                    wsum[path] = (wsum.TryGetValue(path, out var ws) ? ws : 0f) + w;
                }
            }
            foreach (var (path, ws) in wsum)
                if (ws > 1e-6f) dst[path] = dst[path] / ws;
        }
    }

    /// <summary>
    /// Root motion helpers — compute the root bone's translation delta over a frame
    /// (loop-aware) and move a Transform by it.
    /// </summary>
    public static class RootMotion
    {
        /// <summary>
        /// Extract root motion delta between two time points in an animation clip (no loop handling).
        /// </summary>
        public static (SN.Vector3 positionDelta, SN.Quaternion rotationDelta) Extract(
            BoneAnimationClip clip, int rootBoneIndex, float prevTime, float currentTime)
        {
            var track = clip.GetTrack(rootBoneIndex);
            if (track == null)
                return (SN.Vector3.Zero, SN.Quaternion.Identity);

            var prevPose = track.Sample(prevTime);
            var currPose = track.Sample(currentTime);

            var posDelta = currPose.Position - prevPose.Position;
            var rotDelta = SN.Quaternion.Inverse(prevPose.Rotation) * currPose.Rotation;
            return (posDelta, rotDelta);
        }

        /// <summary>
        /// Root translation delta between two normalized times of a clip. <paramref name="wraps"/> is the
        /// number of loop boundaries crossed this frame (negative when playing backwards).
        /// </summary>
        public static SN.Vector3 PositionDelta(BoneAnimationClip clip, int rootBoneIndex,
            float prevNormalized, float currentNormalized, int wraps, bool loop)
        {
            var track = clip.GetTrack(rootBoneIndex);
            if (track == null || track.Keyframes.Count < 2) return SN.Vector3.Zero;
            float dur = clip.Duration;
            if (dur <= 0f) return SN.Vector3.Zero;

            SN.Vector3 P(float n) => track.Sample(Math.Clamp(n, 0f, 1f) * dur).Position;

            if (!loop || wraps == 0)
                return P(currentNormalized) - P(prevNormalized);

            var cycle = P(1f) - P(0f);
            if (wraps > 0)
                return (P(1f) - P(prevNormalized)) + cycle * (wraps - 1) + (P(currentNormalized) - P(0f));

            int back = -wraps;
            return (P(0f) - P(prevNormalized)) - cycle * (back - 1) + (P(currentNormalized) - P(1f));
        }

        /// <summary>
        /// Apply root motion to a Transform — moves the character based on root bone animation.
        /// </summary>
        public static void ApplyToTransform(Transform transform, SN.Vector3 posDelta, SN.Quaternion rotDelta)
        {
            float yaw = (float)transform.Rotation.Y * MathF.PI / 180f;
            var forward = new SN.Vector3(-MathF.Sin(yaw), 0f, -MathF.Cos(yaw));
            var right = new SN.Vector3(MathF.Cos(yaw), 0f, -MathF.Sin(yaw));

            var worldDelta = right * posDelta.X + SN.Vector3.UnitY * posDelta.Y + forward * posDelta.Z;

            transform.Position = new Vector3(
                transform.Position.X + worldDelta.X,
                transform.Position.Y + worldDelta.Y,
                transform.Position.Z + worldDelta.Z);

            var euler = QuaternionToEuler(rotDelta);
            transform.Rotation = new Vector3(
                transform.Rotation.X,
                transform.Rotation.Y + euler.Y * (180f / MathF.PI),
                transform.Rotation.Z);
        }

        /// <summary>Move a Transform by a delta expressed in its local space (rotated and scaled into parent space).</summary>
        public static void Translate(Transform transform, SN.Vector3 localDelta)
        {
            var s = transform.Scale;
            var scaled = new SN.Vector3(localDelta.X * (float)s.X, localDelta.Y * (float)s.Y, localDelta.Z * (float)s.Z);
            var d = SN.Vector3.Transform(scaled, transform.GetRotationQuaternion());
            var p = transform.Position;
            transform.Position = new Vector3(p.X + d.X, p.Y + d.Y, p.Z + d.Z);
        }

        private static SN.Vector3 QuaternionToEuler(SN.Quaternion q)
        {
            float sinr_cosp = 2f * (q.W * q.X + q.Y * q.Z);
            float cosr_cosp = 1f - 2f * (q.X * q.X + q.Y * q.Y);
            float roll = MathF.Atan2(sinr_cosp, cosr_cosp);

            float sinp = 2f * (q.W * q.Y - q.Z * q.X);
            float pitch = MathF.Abs(sinp) >= 1f ? MathF.CopySign(MathF.PI / 2f, sinp) : MathF.Asin(sinp);

            float siny_cosp = 2f * (q.W * q.Z + q.X * q.Y);
            float cosy_cosp = 1f - 2f * (q.Y * q.Y + q.Z * q.Z);
            float yaw = MathF.Atan2(siny_cosp, cosy_cosp);

            return new SN.Vector3(roll, pitch, yaw);
        }
    }

    /// <summary>Helper methods for BonePose blending (blend trees, crossfades and layers).</summary>
    public static class BonePoseBlend
    {
        /// <summary>Scale all components of a pose by a scalar weight.</summary>
        public static BonePose Scale(BonePose pose, float weight)
        {
            return new BonePose
            {
                Position = pose.Position * weight,
                Rotation = SN.Quaternion.Slerp(SN.Quaternion.Identity, pose.Rotation, weight),
                Scale = SN.Vector3.Lerp(SN.Vector3.One, pose.Scale, weight),
                IsSet = pose.IsSet
            };
        }

        /// <summary>Add two weighted poses together (for accumulation during blending).</summary>
        public static BonePose Add(BonePose a, BonePose b)
        {
            return new BonePose
            {
                Position = a.Position + b.Position,
                Rotation = SN.Quaternion.Normalize(new SN.Quaternion(
                    a.Rotation.X + b.Rotation.X,
                    a.Rotation.Y + b.Rotation.Y,
                    a.Rotation.Z + b.Rotation.Z,
                    a.Rotation.W + b.Rotation.W)),
                Scale = a.Scale + b.Scale - SN.Vector3.One,
                IsSet = a.IsSet || b.IsSet
            };
        }

        /// <summary>Reset an accumulation buffer before <see cref="Accumulate"/>.</summary>
        public static void BeginAccumulate(BonePose[] acc, float[] accWeights, int boneCount)
        {
            int n = Math.Min(boneCount, Math.Min(acc.Length, accWeights.Length));
            for (int i = 0; i < n; i++)
            {
                acc[i] = default;
                accWeights[i] = 0f;
            }
        }

        /// <summary>
        /// Add <paramref name="src"/> with weight <paramref name="w"/>. Bones the source does not key
        /// are skipped, so they keep the other motions' values instead of being pulled to identity.
        /// </summary>
        public static void Accumulate(BonePose[] acc, float[] accWeights, BonePose[] src, float w, int boneCount)
        {
            int n = Math.Min(boneCount, Math.Min(Math.Min(acc.Length, accWeights.Length), src.Length));
            for (int i = 0; i < n; i++)
            {
                var s = src[i];
                if (!s.IsSet) continue;
                ref var a = ref acc[i];
                var q = s.Rotation;
                if (accWeights[i] > 0f && SN.Quaternion.Dot(a.Rotation, q) < 0f)
                    q = new SN.Quaternion(-q.X, -q.Y, -q.Z, -q.W);
                a.Position += s.Position * w;
                a.Scale += s.Scale * w;
                a.Rotation = new SN.Quaternion(a.Rotation.X + q.X * w, a.Rotation.Y + q.Y * w,
                                               a.Rotation.Z + q.Z * w, a.Rotation.W + q.W * w);
                accWeights[i] += w;
            }
        }

        /// <summary>Normalize an accumulation buffer into final poses.</summary>
        public static void EndAccumulate(BonePose[] acc, float[] accWeights, int boneCount)
        {
            int n = Math.Min(boneCount, Math.Min(acc.Length, accWeights.Length));
            for (int i = 0; i < n; i++)
            {
                float w = accWeights[i];
                if (w <= 1e-6f) { acc[i] = BonePose.Identity; continue; }
                ref var a = ref acc[i];
                a.Position /= w;
                a.Scale /= w;
                a.Rotation = a.Rotation.LengthSquared() > 1e-12f ? SN.Quaternion.Normalize(a.Rotation) : SN.Quaternion.Identity;
                a.IsSet = true;
            }
        }

        /// <summary>Override-blend <paramref name="layer"/> over <paramref name="dst"/> with weight and optional mask.</summary>
        public static void Override(BonePose[] dst, BonePose[] layer, float weight, bool[]? mask, int boneCount)
        {
            int n = Math.Min(boneCount, Math.Min(dst.Length, layer.Length));
            for (int i = 0; i < n; i++)
            {
                if (mask != null && (i >= mask.Length || !mask[i])) continue;
                if (!layer[i].IsSet) continue;
                dst[i] = dst[i].IsSet ? BonePose.Lerp(dst[i], layer[i], weight) : (weight >= 0.999f ? layer[i] : dst[i]);
            }
        }

        /// <summary>
        /// Additive blend: add (layer - reference) scaled by weight onto <paramref name="dst"/>.
        /// The reference is the layer motion's first frame.
        /// </summary>
        public static void Additive(BonePose[] dst, BonePose[] layer, BonePose[] reference, float weight, bool[]? mask, int boneCount)
        {
            int n = Math.Min(boneCount, Math.Min(dst.Length, Math.Min(layer.Length, reference.Length)));
            for (int i = 0; i < n; i++)
            {
                if (mask != null && (i >= mask.Length || !mask[i])) continue;
                if (!layer[i].IsSet || !dst[i].IsSet) continue;
                var r = reference[i].IsSet ? reference[i] : BonePose.Identity;
                ref var d = ref dst[i];
                d.Position += (layer[i].Position - r.Position) * weight;
                var deltaRot = SN.Quaternion.Normalize(SN.Quaternion.Inverse(r.Rotation) * layer[i].Rotation);
                d.Rotation = SN.Quaternion.Normalize(d.Rotation * SN.Quaternion.Slerp(SN.Quaternion.Identity, deltaRot, weight));
                var rs = r.Scale;
                var ls = layer[i].Scale;
                var ratio = new SN.Vector3(
                    MathF.Abs(rs.X) > 1e-5f ? ls.X / rs.X : 1f,
                    MathF.Abs(rs.Y) > 1e-5f ? ls.Y / rs.Y : 1f,
                    MathF.Abs(rs.Z) > 1e-5f ? ls.Z / rs.Z : 1f);
                d.Scale *= SN.Vector3.Lerp(SN.Vector3.One, ratio, weight);
            }
        }
    }
}
