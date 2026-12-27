#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    // ────────────────────────────────────────────────────────────────
    //  NavMeshAgentStatus — easy-to-check status enum
    // ────────────────────────────────────────────────────────────────

    public enum NavMeshAgentStatus
    {
        Idle,           // No destination set
        Moving,         // Actively following a path
        Reached,        // Arrived at the destination
        PathNotFound    // Destination was set but no path exists
    }

    // ────────────────────────────────────────────────────────────────
    //  NavMeshAgent — attach to any GameObject to navigate
    // ────────────────────────────────────────────────────────────────

    /// <summary>
    /// NavMesh agent component — automatically navigates toward a destination
    /// using A* pathfinding on the baked navigation mesh.
    /// <para>
    /// <b>Quick-start:</b><br/>
    /// 1. Call <c>NavMesh.Bake()</c> once after your scene is loaded.<br/>
    /// 2. Add <c>NavMeshAgent</c> to a GameObject.<br/>
    /// 3. Call <c>agent.SetDestination(worldPos)</c> or <c>agent.MoveTo(targetGO)</c>.<br/>
    /// 4. (Optional) subscribe to <c>agent.OnPathComplete</c>.
    /// </para>
    /// </summary>
    [ComponentCategory("Navigation")]
    public sealed class NavMeshAgent : Behavior
    {
        // ═══════════════════════════════════════════════════════════
        //  Inspector-visible properties
        // ═══════════════════════════════════════════════════════════

        [Persist] public float Speed            { get; set; } = 3.5f;
        [Persist] public float AngularSpeed     { get; set; } = 360f;     // deg/s
        [Persist] public float Acceleration     { get; set; } = 8f;
        [Persist] public float StoppingDistance  { get; set; } = 0.5f;
        [Persist] public float Height           { get; set; } = 2f;
        [Persist] public float Radius           { get; set; } = 0.5f;
        [Persist] public float AvoidanceRadius  { get; set; } = 1f;
        [Persist] public bool  AutoBraking      { get; set; } = true;
        [Persist] public bool  SnapToNavMesh    { get; set; } = true;     // follow navmesh height
        [Persist] public bool  AutoRepath        { get; set; } = true;     // repath when straying
        [Persist] public float RepathInterval   { get; set; } = 1f;       // seconds between auto-repaths
        [Persist] public int   AreaMask         { get; set; } = -1;       // all areas

        // ═══════════════════════════════════════════════════════════
        //  Runtime state (read-only for scripts)
        // ═══════════════════════════════════════════════════════════

        /// <summary>Current destination in world space.</summary>
        public SN.Vector3 Destination { get; private set; }

        /// <summary>Whether the agent currently has a valid path.</summary>
        public bool HasPath { get; private set; }

        /// <summary>True while <see cref="SetDestination"/> is searching. Cleared before the call returns.</summary>
        public bool PathPending { get; private set; }

        /// <summary>Total remaining distance along the path to the destination.</summary>
        public float RemainingDistance { get; private set; }

        /// <summary>Current movement velocity in world space.</summary>
        public SN.Vector3 Velocity { get; private set; }

        /// <summary>Current speed magnitude.</summary>
        public float CurrentSpeed => _currentSpeed;

        /// <summary>High-level status of the agent.</summary>
        public NavMeshAgentStatus Status { get; private set; } = NavMeshAgentStatus.Idle;

        /// <summary>Stop/resume the agent without clearing its path.</summary>
        public bool IsStopped { get; set; }

        /// <summary>The current smoothed path waypoints (read-only, useful for debug drawing).</summary>
        public IReadOnlyList<SN.Vector3>? Path => _path;

        /// <summary>Current waypoint index along the path.</summary>
        public int PathIndex => _pathIndex;

        /// <summary>True while the agent is moving along an <see cref="OffMeshLink"/> segment of its path.</summary>
        public bool IsOnOffMeshLink => HasPath && _path != null && _pathIndex > 0 && _linkSegments.Contains(_pathIndex - 1);

        // ═══════════════════════════════════════════════════════════
        //  Events
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// Fired when the agent reaches the destination (within StoppingDistance),
        /// or when pathfinding fails. Check <see cref="Status"/> to know which.
        /// </summary>
        public event Action<NavMeshAgent>? OnPathComplete;

        // ═══════════════════════════════════════════════════════════
        //  Private state
        // ═══════════════════════════════════════════════════════════

        const float NavChangeRepathDelay = 0.2f;

        private List<SN.Vector3>? _path;
        private readonly List<int> _linkSegments = new();
        private int   _pathIndex;
        private float _currentSpeed;
        private float _repathTimer;
        private float _stuckTimer;
        private float _sinceNavChange;
        private int   _pathCarvingVersion;
        private int   _pathDataVersion;
        private SN.Vector3 _lastPos;
        private bool  _destinationReachedFired;

        // ═══════════════════════════════════════════════════════════
        //  Public API
        // ═══════════════════════════════════════════════════════════

        /// <summary>Navigate to a world-space destination.</summary>
        public bool SetDestination(SN.Vector3 destination)
        {
            Destination = destination;
            _destinationReachedFired = false;
            _repathTimer = 0f;
            _stuckTimer = 0f;
            _sinceNavChange = 0f;

            PathPending = true;
            try
            {
                _path = NavMesh.FindPathInternal(GetWorldPos(), destination, _linkSegments);
                _pathCarvingVersion = NavMesh.CarvingVersion;
                _pathDataVersion = NavMesh.DataVersion;
            }
            finally
            {
                PathPending = false;
            }
            HasPath = _path != null && _path.Count > 1;
            _pathIndex = HasPath ? 1 : 0;   // index 0 is the start point

            if (HasPath)
            {
                Status = NavMeshAgentStatus.Moving;
                RemainingDistance = ComputeRemainingDistance();
            }
            else
            {
                Status = NavMeshAgentStatus.PathNotFound;
                OnPathComplete?.Invoke(this);
            }
            return HasPath;
        }

        /// <summary>Navigate to a world-space destination (engine Vector3 overload).</summary>
        public bool SetDestination(Vector3 destination)
            => SetDestination(new SN.Vector3((float)destination.X, (float)destination.Y, (float)destination.Z));

        /// <summary>Navigate toward another GameObject's position.</summary>
        public bool MoveTo(GameObject target)
        {
            if (target == null) return false;
            return SetDestination(target.Transform.WorldPosition);
        }

        /// <summary>Warp the agent to a position (snaps to NavMesh if possible).</summary>
        public void Warp(SN.Vector3 position)
        {
            if (NavMesh.SamplePosition(position, out var snapped))
                position = snapped;
            Transform.WorldPosition = position;
            ClearPath();
        }

        /// <summary>Warp overload for engine Vector3.</summary>
        public void Warp(Vector3 position)
            => Warp(new SN.Vector3((float)position.X, (float)position.Y, (float)position.Z));

        /// <summary>Stop movement and clear the path.</summary>
        public void ClearPath()
        {
            _path = null;
            _linkSegments.Clear();
            HasPath = false;
            _pathIndex = 0;
            Velocity = SN.Vector3.Zero;
            _currentSpeed = 0f;
            Status = NavMeshAgentStatus.Idle;
        }

        /// <summary>Pause the agent (keeps its path).</summary>
        public void Stop()  => IsStopped = true;

        /// <summary>Resume a paused agent.</summary>
        public void Resume() => IsStopped = false;

        // ═══════════════════════════════════════════════════════════
        //  Update loop
        // ═══════════════════════════════════════════════════════════

        public override void Update()
        {
            if (IsStopped || !HasPath || _path == null || _path.Count < 2)
            {
                if (HasPath && IsStopped) Velocity = SN.Vector3.Zero;
                return;
            }

            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            // ── Repath when obstacles moved or the mesh was re-baked ──
            if (AutoRepath)
            {
                _sinceNavChange += dt;
                NavMesh.UpdateCarving();
                if ((NavMesh.CarvingVersion != _pathCarvingVersion || NavMesh.DataVersion != _pathDataVersion)
                    && _sinceNavChange >= NavChangeRepathDelay && !IsOnOffMeshLink)
                {
                    if (!SetDestination(Destination)) return;
                }
            }

            var pos = GetWorldPos();

            // ── Advance through waypoints ──
            while (_pathIndex < _path.Count - 1)
            {
                float d = SN.Vector3.Distance(pos, _path[_pathIndex]);
                if (d > StoppingDistance * 0.5f) break;
                _pathIndex++;
            }

            var target = _path[_pathIndex];
            var toTarget = target - pos;
            float distToWaypoint = toTarget.Length();
            RemainingDistance = ComputeRemainingDistance(pos);

            // ── Reached destination? ──
            if (_pathIndex >= _path.Count - 1 && RemainingDistance <= StoppingDistance)
            {
                Velocity = SN.Vector3.Zero;
                _currentSpeed = 0f;
                HasPath = false;
                Status = NavMeshAgentStatus.Reached;
                if (!_destinationReachedFired)
                {
                    _destinationReachedFired = true;
                    OnPathComplete?.Invoke(this);
                }
                return;
            }

            // ── Compute desired direction ──
            if (distToWaypoint > 0.001f)
            {
                var dir = SN.Vector3.Normalize(toTarget);

                // ── Speed with auto-braking ──
                float targetSpeed = Speed;
                if (AutoBraking)
                {
                    float brakeDist = Speed * Speed / (2f * Math.Max(Acceleration, 0.01f));
                    if (RemainingDistance < brakeDist)
                        targetSpeed = Speed * Math.Max(RemainingDistance / brakeDist, 0.1f);
                }

                // ── Smooth acceleration / deceleration ──
                if (_currentSpeed < targetSpeed)
                    _currentSpeed = Math.Min(_currentSpeed + Acceleration * dt, targetSpeed);
                else
                    _currentSpeed = Math.Max(_currentSpeed - Acceleration * dt, targetSpeed);

                Velocity = dir * _currentSpeed;

                // ── Move ──
                var newPos = pos + Velocity * dt;

                // ── Obstacle avoidance ──
                newPos = ApplyAvoidance(newPos, dir, dt);

                // ── Snap to NavMesh height (not while crossing an off-mesh link) ──
                if (SnapToNavMesh && !IsOnOffMeshLink && NavMesh.SampleHeight(newPos, out float navY))
                    newPos.Y = navY;

                Transform.WorldPosition = newPos;

                // ── Rotate to face movement direction ──
                if (AngularSpeed > 0f && (dir.X * dir.X + dir.Z * dir.Z) > 0.0001f)
                {
                    float targetYaw = MathF.Atan2(dir.X, dir.Z) * (180f / MathF.PI);
                    float currentYaw = (float)Transform.Rotation.Y;
                    float diff = NormalizeAngle(targetYaw - currentYaw);

                    float maxTurn = AngularSpeed * dt;
                    float turn = Math.Clamp(diff, -maxTurn, maxTurn);
                    Transform.Rotation = new Vector3(
                        Transform.Rotation.X,
                        currentYaw + turn,
                        Transform.Rotation.Z);
                }
            }

            // ── Auto-repath when stuck ──
            if (AutoRepath)
            {
                _repathTimer += dt;

                // Check if stuck (hasn't moved much)
                float moved = SN.Vector3.Distance(pos, _lastPos);
                if (moved < _currentSpeed * dt * 0.1f && _currentSpeed > 0.01f)
                    _stuckTimer += dt;
                else
                    _stuckTimer = 0f;

                if ((_repathTimer >= RepathInterval && moved < 0.01f) || _stuckTimer > 1f)
                {
                    _repathTimer = 0f;
                    _stuckTimer = 0f;
                    SetDestination(Destination);   // repath
                }
            }
            _lastPos = pos;
        }

        // ═══════════════════════════════════════════════════════════
        //  Avoidance
        // ═══════════════════════════════════════════════════════════

        private SN.Vector3 ApplyAvoidance(SN.Vector3 pos, SN.Vector3 dir, float dt)
        {
            foreach (var other in NavMesh.Agents)
            {
                if (ReferenceEquals(other, this) || !other.IsActiveAndEnabled) continue;

                var otherPos = other.GetWorldPos();
                var toOther = otherPos - pos;
                float dist = toOther.Length();
                float minDist = AvoidanceRadius + other.AvoidanceRadius;

                if (dist < minDist && dist > 0.001f)
                {
                    var pushDir = SN.Vector3.Normalize(pos - otherPos);
                    float pushForce = (minDist - dist) / minDist;
                    pos += pushDir * pushForce * Speed * dt;
                }
            }
            return pos;
        }

        // ═══════════════════════════════════════════════════════════
        //  Helpers
        // ═══════════════════════════════════════════════════════════

        private SN.Vector3 GetWorldPos() => Transform.WorldPosition;

        /// <summary>Total remaining distance from current position through all remaining waypoints.</summary>
        private float ComputeRemainingDistance(SN.Vector3? from = null)
        {
            if (_path == null || _pathIndex >= _path.Count) return 0f;

            var pos = from ?? GetWorldPos();
            float total = SN.Vector3.Distance(pos, _path[_pathIndex]);
            for (int i = _pathIndex; i < _path.Count - 1; i++)
                total += SN.Vector3.Distance(_path[i], _path[i + 1]);
            return total;
        }

        private static float NormalizeAngle(float angle)
        {
            while (angle > 180f) angle -= 360f;
            while (angle < -180f) angle += 360f;
            return angle;
        }

        // ═══════════════════════════════════════════════════════════
        //  Registry
        // ═══════════════════════════════════════════════════════════

        public override void OnEnable()
        {
            base.OnEnable();
            NavMesh.RegisterAgent(this);
        }

        public override void OnDisable()
        {
            NavMesh.UnregisterAgent(this);
            base.OnDisable();
        }
    }

    // ════════════════════════════════════════════════════════════════
    //  NavMesh — static navigation mesh system
    // ════════════════════════════════════════════════════════════════

    /// <summary>
    /// Static NavMesh system — bake walkable geometry and query paths.
    /// <para>
    /// <b>Usage:</b><br/>
    /// <c>NavMesh.Bake();</c> — Bake from all scene terrain and mesh colliders.<br/>
    /// <c>await NavMesh.BakeAsync();</c> — Same bake; heavy processing runs on a worker task.<br/>
    /// <c>NavMesh.FindPath(a, b);</c> — A* over cached adjacency + funnel string-pulling.<br/>
    /// <c>NavMesh.SamplePosition(p, out hit);</c> — Find closest point on NavMesh.<br/>
    /// <c>NavMesh.SampleHeight(p, out y);</c> — Get NavMesh surface height at XZ.<br/>
    /// <c>NavMesh.Raycast(o, d, max, out hit);</c> — Raycast against the mesh.
    /// </para>
    /// </summary>
    public static partial class NavMesh
    {
        // ── Data (immutable snapshot, replaced atomically) ──
        private static volatile NavMeshData? _data;
        private static readonly object _swapLock = new();
        private static int _bakeGeneration;
        private static int _asyncBakes;

        // ── Agent registry ──
        private static readonly List<NavMeshAgent> _agents = new(16);
        public static IReadOnlyList<NavMeshAgent> Agents => _agents;

        internal static void RegisterAgent(NavMeshAgent a)
        {
            if (!_agents.Contains(a)) _agents.Add(a);
            if (_playBakeDeferred && RuntimeLifecycle.IsPlaying && _data == null)
            {
                _playBakeDeferred = false;
                BakeFromScene();
            }
        }

        internal static void UnregisterAgent(NavMeshAgent a) => _agents.Remove(a);

        internal static NavMeshData? Data => _data;

        /// <summary>Whether a navigation mesh has been baked.</summary>
        public static bool IsBaked => _data != null;

        /// <summary>True while a <see cref="BakeAsync"/> is processing on a worker task.</summary>
        public static bool IsBaking => Volatile.Read(ref _asyncBakes) > 0;

        /// <summary>Incremented each time baked data is replaced or cleared.</summary>
        public static int DataVersion { get; private set; }

        /// <summary>Baked vertices (for debug visualization).</summary>
        public static SN.Vector3[]? Vertices => _data?.Vertices;

        /// <summary>Baked triangle indices (for debug visualization).</summary>
        public static int[]? Triangles => _data?.Triangles;

        /// <summary>Vertices closer than this (world units) are merged at bake time so separate meshes connect.</summary>
        public static float WeldEpsilon { get; set; } = 0.01f;

        // ─────────────────────────────────────────────────────────
        //  Bake
        // ─────────────────────────────────────────────────────────

        public static float LastAgentHeight { get; private set; } = 2f;
        public static float LastAgentRadius { get; private set; } = 0.5f;

        /// <summary>Bake using the first enabled NavMeshAgent's height/radius when present.</summary>
        public static void BakeFromScene(float maxSlope = 45f)
        {
            GetSceneAgentSize(out float h, out float r);
            Bake(h, r, maxSlope);
        }

        /// <summary>Async variant of <see cref="BakeFromScene"/>.</summary>
        public static Task<bool> BakeFromSceneAsync(float maxSlope = 45f, CancellationToken cancellationToken = default)
        {
            GetSceneAgentSize(out float h, out float r);
            return BakeAsync(h, r, maxSlope, cancellationToken);
        }

        static void GetSceneAgentSize(out float h, out float r)
        {
            h = 2f; r = 0.5f;
            foreach (var a in _agents)
            {
                if (a == null || !a.IsActiveAndEnabled) continue;
                h = a.Height;
                r = a.Radius;
                break;
            }
        }

        /// <summary>Bake if no mesh exists yet.</summary>
        public static void EnsureBaked()
        {
            if (_data == null) BakeFromScene();
        }

        private static bool _playBakeDeferred;

        /// <summary>
        /// Play enter: bakes only when the scene contains a NavMeshAgent. Baking a large scene that never uses
        /// navigation can block the main thread for minutes. If an agent is enabled later in the session, it bakes then.
        /// </summary>
        internal static void EnsureBakedForPlay()
        {
            _playBakeDeferred = false;
            if (_data != null) return;
            if (!SceneHasAgent())
            {
                _playBakeDeferred = true;
                Log.Info("[NavMesh] No NavMeshAgent in the scene; skipping the automatic bake on Play. Call NavMesh.Bake() to bake from a script.");
                return;
            }
            BakeFromScene();
        }

        static bool SceneHasAgent()
        {
            foreach (var a in _agents)
                if (a != null) return true;
            foreach (var root in SceneService.Root)
                if (HasAgent(root)) return true;
            return false;
        }

        static bool HasAgent(GameObject go)
        {
            foreach (var b in go.Behaviors)
                if (b is NavMeshAgent) return true;
            foreach (var child in go.Children)
                if (HasAgent(child)) return true;
            return false;
        }

        /// <summary>
        /// Bake the navigation mesh from scene geometry (terrain + mesh colliders / mesh filters).
        /// Walkable triangles need <paramref name="agentHeight"/> of ceiling clearance (physics raycasts) and are
        /// eroded by roughly <paramref name="agentRadius"/> from open edges and steep geometry.
        /// Call once after the scene is loaded or geometry changes.
        /// </summary>
        public static void Bake(float agentHeight = 2f, float agentRadius = 0.5f, float maxSlope = 45f)
        {
            int generation = Interlocked.Increment(ref _bakeGeneration);
            var input = NavMeshBuilder.Gather(agentHeight, agentRadius, maxSlope);
            if (input.RawTriangleCount == 0)
            {
                ApplyEmpty(generation, agentHeight, agentRadius);
                return;
            }
            Apply(NavMeshBuilder.Build(input), generation);
        }

        /// <summary>
        /// Bake without blocking the caller for the heavy part. Scene geometry and clearance raycasts are gathered
        /// synchronously on the calling (main) thread; welding, adjacency, erosion and the spatial grid run on a
        /// worker task. The finished mesh replaces the current one atomically; queries keep using the old mesh until then.
        /// A later <see cref="Bake"/>, <see cref="BakeAsync"/> or <see cref="Clear"/> supersedes a pending result
        /// (the task then returns false).
        /// </summary>
        public static async Task<bool> BakeAsync(float agentHeight = 2f, float agentRadius = 0.5f, float maxSlope = 45f,
            CancellationToken cancellationToken = default)
        {
            int generation = Interlocked.Increment(ref _bakeGeneration);
            var input = NavMeshBuilder.Gather(agentHeight, agentRadius, maxSlope);
            if (input.RawTriangleCount == 0)
            {
                ApplyEmpty(generation, agentHeight, agentRadius);
                return false;
            }

            Interlocked.Increment(ref _asyncBakes);
            try
            {
                var data = await Task.Run(() => NavMeshBuilder.Build(input, cancellationToken), cancellationToken);
                return Apply(data, generation);
            }
            finally
            {
                Interlocked.Decrement(ref _asyncBakes);
            }
        }

        static bool Apply(NavMeshData data, int generation)
        {
            lock (_swapLock)
            {
                if (generation != Volatile.Read(ref _bakeGeneration)) return false;
                if (data.TriangleCount == 0)
                {
                    _data = null;
                    LastAgentHeight = data.AgentHeight;
                    LastAgentRadius = data.AgentRadius;
                    DataVersion++;
                    Log.Warning("[NavMesh] Bake produced no walkable triangles after clearance/erosion.");
                    return false;
                }
                _data = data;
                LastAgentHeight = data.AgentHeight;
                LastAgentRadius = data.AgentRadius;
                DataVersion++;
            }

            if (data.ErosionSkipped)
                Log.Warning($"[NavMesh] Agent radius {data.AgentRadius:0.##} would erode every walkable triangle; erosion skipped.");
            Log.Success($"[NavMesh] Baked: {data.Vertices.Length} vertices, {data.TriangleCount} triangles " +
                        $"(agent h={data.AgentHeight:0.##} r={data.AgentRadius:0.##}; {data.ClearanceRejected} low-ceiling, {data.ErodedLeaves} eroded cells)");
            return true;
        }

        static void ApplyEmpty(int generation, float agentHeight, float agentRadius)
        {
            lock (_swapLock)
            {
                if (generation != Volatile.Read(ref _bakeGeneration)) return;
                _data = null;
                LastAgentHeight = agentHeight;
                LastAgentRadius = agentRadius;
                DataVersion++;
            }
            Log.Warning("[NavMesh] No walkable geometry found for baking.");
        }

        /// <summary>Clear the baked NavMesh data (also discards any pending <see cref="BakeAsync"/> result).</summary>
        public static void Clear()
        {
            lock (_swapLock)
            {
                Interlocked.Increment(ref _bakeGeneration);
                _data = null;
                DataVersion++;
            }
            ResetCarvingState();
            _linkGraph = null;
            _linkGraphData = null;
        }

        /// <summary>Number of adjacency builds so far (bake-time only; path queries reuse the cached adjacency).</summary>
        internal static int AdjacencyBuildCount => NavMeshBuilder.AdjacencyBuildCount;

        // ─────────────────────────────────────────────────────────
        //  FindPath  (A* + funnel string-pulling)
        // ─────────────────────────────────────────────────────────

        /// <summary>
        /// Find a smoothed path from <paramref name="start"/> to <paramref name="end"/>
        /// using A* on the cached triangle adjacency (and off-mesh links), then funnel string-pulling.
        /// Both endpoints are projected onto the NavMesh. Triangles carved by <see cref="NavMeshObstacle"/>s are avoided.
        /// </summary>
        public static List<SN.Vector3>? FindPath(SN.Vector3 start, SN.Vector3 end)
            => FindPathInternal(start, end, null);

        // ─────────────────────────────────────────────────────────
        //  SamplePosition — closest point on NavMesh
        // ─────────────────────────────────────────────────────────

        /// <summary>
        /// Find the closest point on the NavMesh to <paramref name="position"/>.
        /// Returns true if a point was found within <paramref name="maxDistance"/>.
        /// </summary>
        public static bool SamplePosition(SN.Vector3 position, out SN.Vector3 navPos, float maxDistance = 10f)
        {
            navPos = position;
            var d = _data;
            if (d == null) return false;
            int t = FindNearestTriangle(d, position, false, maxDistance, null, out var closest);
            if (t < 0) return false;
            navPos = closest;
            return true;
        }

        // ─────────────────────────────────────────────────────────
        //  SampleHeight — get NavMesh Y at an XZ position
        // ─────────────────────────────────────────────────────────

        /// <summary>
        /// Get the NavMesh surface height at the given XZ position.
        /// Uses barycentric interpolation for accurate height.
        /// </summary>
        public static bool SampleHeight(SN.Vector3 position, out float height)
        {
            height = position.Y;
            var d = _data;
            if (d == null) return false;

            var verts = d.Vertices;
            var tris = d.Triangles;
            bool found = false;
            float bestDy = float.MaxValue;

            if (d.Grid.ContainsXZ(position.X, position.Z))
            {
                d.Grid.CellOf(position.X, position.Z, out int cx, out int cz);
                foreach (int t in d.Grid.Items(cx, cz))
                {
                    var v0 = verts[tris[t * 3]];
                    var v1 = verts[tris[t * 3 + 1]];
                    var v2 = verts[tris[t * 3 + 2]];
                    if (!PointInTriangleXZ(position, v0, v1, v2, out float u, out float v)) continue;

                    float h = (1f - u - v) * v0.Y + u * v1.Y + v * v2.Y;
                    // Among all triangles containing this XZ, pick the closest Y
                    float yDiff = MathF.Abs(h - position.Y);
                    if (yDiff < bestDy)
                    {
                        bestDy = yDiff;
                        height = h;
                        found = true;
                    }
                }
            }

            // Fallback: if XZ wasn't inside any triangle, find nearest triangle centroid within 5 units
            if (!found)
            {
                const float fallbackRange = 5f;
                var candidates = new List<int>();
                QueryTriangles(d, position.X - fallbackRange, position.Z - fallbackRange,
                    position.X + fallbackRange, position.Z + fallbackRange, candidates);
                float bestD = fallbackRange * fallbackRange;
                foreach (int t in candidates)
                {
                    var c = d.Centroids[t];
                    float dist = (position.X - c.X) * (position.X - c.X) + (position.Z - c.Z) * (position.Z - c.Z);
                    if (dist < bestD)
                    {
                        bestD = dist;
                        height = c.Y;
                        found = true;
                    }
                }
            }
            return found;
        }

        // ─────────────────────────────────────────────────────────
        //  Raycast
        // ─────────────────────────────────────────────────────────

        /// <summary>Raycast against the NavMesh surface.</summary>
        public static bool Raycast(SN.Vector3 origin, SN.Vector3 direction, float maxDist, out SN.Vector3 hitPoint)
        {
            hitPoint = origin;
            var d = _data;
            if (d == null) return false;

            var verts = d.Vertices;
            var tris = d.Triangles;
            var candidates = new List<int>();
            var end = origin + direction * MathF.Min(maxDist, 1e7f);
            QueryTriangles(d, MathF.Min(origin.X, end.X), MathF.Min(origin.Z, end.Z),
                MathF.Max(origin.X, end.X), MathF.Max(origin.Z, end.Z), candidates);

            float bestT = float.MaxValue;
            bool hit = false;
            foreach (int t in candidates)
            {
                var v0 = verts[tris[t * 3]];
                var v1 = verts[tris[t * 3 + 1]];
                var v2 = verts[tris[t * 3 + 2]];

                if (RayTriangle(origin, direction, v0, v1, v2, out float rt) && rt > 0 && rt < bestT && rt <= maxDist)
                {
                    bestT = rt;
                    hitPoint = origin + direction * rt;
                    hit = true;
                }
            }
            return hit;
        }

        // ─────────────────────────────────────────────────────────
        //  Geometry helpers
        // ─────────────────────────────────────────────────────────

        /// <summary>Closest point on a triangle to a given point.</summary>
        internal static SN.Vector3 ClosestPointOnTriangle(SN.Vector3 p, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c)
        {
            var ab = b - a; var ac = c - a; var ap = p - a;
            float d1 = SN.Vector3.Dot(ab, ap);
            float d2 = SN.Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return a; // vertex A region

            var bp = p - b;
            float d3 = SN.Vector3.Dot(ab, bp);
            float d4 = SN.Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return b; // vertex B region

            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            {
                float v = d1 / (d1 - d3);
                return a + ab * v; // edge AB
            }

            var cp = p - c;
            float d5 = SN.Vector3.Dot(ab, cp);
            float d6 = SN.Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return c; // vertex C region

            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            {
                float w = d2 / (d2 - d6);
                return a + ac * w; // edge AC
            }

            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
            {
                float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                return b + (c - b) * w; // edge BC
            }

            // Inside triangle
            float denom = 1f / (va + vb + vc);
            float v2 = vb * denom;
            float w2 = vc * denom;
            return a + ab * v2 + ac * w2;
        }

        /// <summary>
        /// Check if a point's XZ projection is inside a triangle's XZ projection.
        /// Returns barycentric coordinates (u, v) so height = (1-u-v)*v0.Y + u*v1.Y + v*v2.Y.
        /// </summary>
        private static bool PointInTriangleXZ(SN.Vector3 p, SN.Vector3 a, SN.Vector3 b, SN.Vector3 c,
            out float u, out float v)
        {
            u = v = 0f;
            float ax = b.X - a.X, az = b.Z - a.Z;
            float bx = c.X - a.X, bz = c.Z - a.Z;
            float cx = p.X - a.X, cz = p.Z - a.Z;

            float d00 = ax * ax + az * az;
            float d01 = ax * bx + az * bz;
            float d11 = bx * bx + bz * bz;
            float d20 = cx * ax + cz * az;
            float d21 = cx * bx + cz * bz;

            float denom = d00 * d11 - d01 * d01;
            if (MathF.Abs(denom) < 1e-10f) return false;

            float invDenom = 1f / denom;
            u = (d11 * d20 - d01 * d21) * invDenom;
            v = (d00 * d21 - d01 * d20) * invDenom;

            return u >= -1e-6f && v >= -1e-6f && (u + v) <= 1f + 1e-6f;
        }

        /// <summary>Möller–Trumbore ray-triangle intersection.</summary>
        private static bool RayTriangle(SN.Vector3 orig, SN.Vector3 dir,
            SN.Vector3 v0, SN.Vector3 v1, SN.Vector3 v2, out float t)
        {
            t = 0;
            var e1 = v1 - v0;
            var e2 = v2 - v0;
            var p = SN.Vector3.Cross(dir, e2);
            float det = SN.Vector3.Dot(e1, p);
            if (MathF.Abs(det) < 1e-8f) return false;

            float invDet = 1f / det;
            var tvec = orig - v0;
            float u = SN.Vector3.Dot(tvec, p) * invDet;
            if (u < 0f || u > 1f) return false;

            var q = SN.Vector3.Cross(tvec, e1);
            float v = SN.Vector3.Dot(dir, q) * invDet;
            if (v < 0f || u + v > 1f) return false;

            t = SN.Vector3.Dot(e2, q) * invDet;
            return t > 0f;
        }
    }
}
