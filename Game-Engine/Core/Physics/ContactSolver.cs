#nullable enable
using System;
using Game_Engine.Core.Component;
using SN = System.Numerics;

namespace Game_Engine.Core.Physics
{
    /// <summary>
    /// Narrow phase for <see cref="Rigidbody"/>: how far a body's collider, moved by <c>delta</c>, must be pushed to leave another collider.
    /// Box/sphere/capsule pairs are exact (boxes are oriented, box-vs-box uses SAT); other shapes fall back to world AABBs.
    /// </summary>
    internal static class ContactSolver
    {
        /// <param name="push">Separation to add to the moving body; its direction is the contact normal (toward the body).</param>
        public static bool TryComputePush(Collider mine, SN.Vector3 delta, Collider.AABB mineAabb, Collider other,
            out SN.Vector3 push, out SN.Vector3 contactPoint)
        {
            push = default;
            contactPoint = default;

            switch (mine)
            {
                case BoxCollider myBox:
                {
                    var a = Shift(myBox.GetWorldBox(), delta);
                    switch (other)
                    {
                        case BoxCollider ob:
                        {
                            var b = ob.GetWorldBox();
                            if (!OrientedBox.Intersect(a, b, out var n, out float depth)) return false;
                            push = n * depth;
                            contactPoint = b.ClosestPoint(a.Center);
                            return true;
                        }
                        case SphereCollider os:
                        {
                            os.GetWorldSphere(out var c, out float r);
                            if (!OrientedBox.IntersectSphere(a, c, r, out var n, out float depth)) return false;
                            push = -n * depth;
                            contactPoint = a.ClosestPoint(c);
                            return true;
                        }
                        case CapsuleCollider oc:
                        {
                            oc.GetWorldCapsule(out var p, out var q, out float r);
                            return BoxVsCapsule(a, p, q, r, boxIsMine: true, out push, out contactPoint);
                        }
                    }
                    break;
                }
                case SphereCollider mySphere:
                {
                    mySphere.GetWorldSphere(out var c, out float r);
                    c += delta;
                    switch (other)
                    {
                        case BoxCollider ob:
                        {
                            var b = ob.GetWorldBox();
                            if (!OrientedBox.IntersectSphere(b, c, r, out var n, out float depth)) return false;
                            push = n * depth;
                            contactPoint = b.ClosestPoint(c);
                            return true;
                        }
                        case SphereCollider os:
                        {
                            os.GetWorldSphere(out var oc, out float orad);
                            return SphereVsSphere(c, r, oc, orad, out push, out contactPoint);
                        }
                        case CapsuleCollider ocap:
                        {
                            ocap.GetWorldCapsule(out var p, out var q, out float orad);
                            var onSeg = ClosestOnSegment(p, q, c);
                            return SphereVsSphere(c, r, onSeg, orad, out push, out contactPoint);
                        }
                    }
                    break;
                }
                case CapsuleCollider myCap:
                {
                    myCap.GetWorldCapsule(out var ma, out var mb, out float mr);
                    ma += delta;
                    mb += delta;
                    switch (other)
                    {
                        case CapsuleCollider oc:
                        {
                            // Trunks are capsules tilted with the planet; their AABB would shove bodies from metres away.
                            oc.GetWorldCapsule(out var ta, out var tb, out float tr);
                            if (!ColliderQueries.TrySeparateCapsules(ma, mb, mr, ta, tb, tr, out push)) return false;
                            float len = push.Length();
                            var n = len > 1e-6f ? push / len : SN.Vector3.UnitY;
                            contactPoint = ClosestOnSegment(ma, mb, (ta + tb) * 0.5f) - n * mr;
                            return true;
                        }
                        case BoxCollider ob:
                            return BoxVsCapsule(ob.GetWorldBox(), ma, mb, mr, boxIsMine: false, out push, out contactPoint);
                        case SphereCollider os:
                        {
                            os.GetWorldSphere(out var c, out float r);
                            var onSeg = ClosestOnSegment(ma, mb, c);
                            return SphereVsSphere(onSeg, mr, c, r, out push, out contactPoint);
                        }
                    }
                    break;
                }
            }

            // Other shapes: push out along the smallest AABB overlap axis.
            var otherAabb = other.GetWorldAABB();
            var min = mineAabb.Min + delta;
            var max = mineAabb.Max + delta;
            if (!(min.X <= otherAabb.Max.X && max.X >= otherAabb.Min.X &&
                  min.Y <= otherAabb.Max.Y && max.Y >= otherAabb.Min.Y &&
                  min.Z <= otherAabb.Max.Z && max.Z >= otherAabb.Min.Z))
                return false;
            push = SmallestAabbOverlap(min, max, otherAabb.Min, otherAabb.Max);
            contactPoint = SN.Vector3.Clamp((min + max) * 0.5f + push, otherAabb.Min, otherAabb.Max);
            return true;
        }

        static bool SphereVsSphere(SN.Vector3 c, float r, SN.Vector3 oc, float orad, out SN.Vector3 push, out SN.Vector3 contactPoint)
        {
            push = default;
            contactPoint = default;
            var d = c - oc;
            float dist2 = d.LengthSquared();
            float sum = r + orad;
            if (dist2 > sum * sum) return false;
            float dist = MathF.Sqrt(dist2);
            var n = dist > 1e-6f ? d / dist : SN.Vector3.UnitY;
            push = n * (sum - dist);
            contactPoint = oc + n * orad;
            return true;
        }

        static bool BoxVsCapsule(in OrientedBox box, SN.Vector3 p, SN.Vector3 q, float r, bool boxIsMine,
            out SN.Vector3 push, out SN.Vector3 contactPoint)
        {
            push = default;
            float dist = box.ClosestPointsToSegment(p, q, out var onSeg, out var onBox);
            contactPoint = onBox;
            if (dist > r) return false;

            SN.Vector3 n; // from box toward capsule
            float depth;
            if (dist > 1e-5f)
            {
                n = (onSeg - onBox) / dist;
                depth = r - dist;
            }
            else
            {
                // Segment inside the box: leave through the face nearest to the segment midpoint.
                var mid = (p + q) * 0.5f;
                OrientedBox.IntersectSphere(box, mid, r, out n, out depth);
            }
            push = boxIsMine ? -n * depth : n * depth;
            return true;
        }

        internal static SN.Vector3 ClosestOnSegment(SN.Vector3 a, SN.Vector3 b, SN.Vector3 p)
        {
            var ab = b - a;
            float len2 = ab.LengthSquared();
            if (len2 < 1e-12f) return a;
            float t = Math.Clamp(SN.Vector3.Dot(p - a, ab) / len2, 0f, 1f);
            return a + ab * t;
        }

        static OrientedBox Shift(in OrientedBox b, SN.Vector3 delta)
        {
            if (delta == SN.Vector3.Zero) return b;
            var m = new SN.Matrix4x4(
                b.AxisX.X, b.AxisX.Y, b.AxisX.Z, 0,
                b.AxisY.X, b.AxisY.Y, b.AxisY.Z, 0,
                b.AxisZ.X, b.AxisZ.Y, b.AxisZ.Z, 0,
                0, 0, 0, 1);
            return new OrientedBox(b.Center + delta, b.HalfExtents, SN.Quaternion.CreateFromRotationMatrix(m));
        }

        static SN.Vector3 SmallestAabbOverlap(SN.Vector3 aMin, SN.Vector3 aMax, SN.Vector3 bMin, SN.Vector3 bMax)
        {
            float ox1 = bMax.X - aMin.X, ox2 = aMax.X - bMin.X;
            float oy1 = bMax.Y - aMin.Y, oy2 = aMax.Y - bMin.Y;
            float oz1 = bMax.Z - aMin.Z, oz2 = aMax.Z - bMin.Z;
            float minOx = MathF.Abs(ox1) < MathF.Abs(ox2) ? ox1 : -ox2;
            float minOy = MathF.Abs(oy1) < MathF.Abs(oy2) ? oy1 : -oy2;
            float minOz = MathF.Abs(oz1) < MathF.Abs(oz2) ? oz1 : -oz2;
            if (MathF.Abs(minOx) <= MathF.Abs(minOy) && MathF.Abs(minOx) <= MathF.Abs(minOz))
                return new SN.Vector3(minOx, 0, 0);
            if (MathF.Abs(minOy) <= MathF.Abs(minOz))
                return new SN.Vector3(0, minOy, 0);
            return new SN.Vector3(0, 0, minOz);
        }
    }
}
