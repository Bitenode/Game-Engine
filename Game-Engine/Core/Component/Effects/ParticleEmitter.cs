#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Game_Engine.Core;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>Emitter shape for particle spawning.</summary>
    public enum EmitterShape { Sphere, Cone, Box }

    /// <summary>Built-in particle presets.</summary>
    public enum ParticlePreset { Custom, Fire, Smoke, Sparks, Rain, Snow, Dust }

    /// <summary>How each particle quad is drawn. Rain and snow stay streaks. Fire uses a flame.</summary>
    public enum ParticleLook { Billboard, Streak, Flame }

    /// <summary>Particle blending. Auto keeps the legacy choice (Flame additive, everything else alpha).</summary>
    public enum ParticleBlendMode { Auto, Alpha, Additive, Premultiplied }

    /// <summary>Particle collision: a world plane, or physics raycasts against colliders.</summary>
    public enum ParticleCollisionMode { None, Plane, World }

    /// <summary>
    /// GPU-friendly particle emitter component.
    /// Spawns billboard particles with configurable emission, lifetime, physics, and color.
    /// Particles are updated on CPU and rendered as camera-facing quads via instancing.
    /// </summary>
    [ComponentCategory("Effects")]
    [Require(typeof(MeshFilter), typeof(MeshRenderer))]
    public sealed class ParticleEmitter : Behavior
    {
        // ── Emission ──
        [Persist] public float EmissionRate { get; set; } = 20f;
        [Persist] public int MaxParticles { get; set; } = 500;
        [Persist] public EmitterShape Shape { get; set; } = EmitterShape.Sphere;
        [Persist] public float ShapeRadius { get; set; } = 0.5f;
        [Persist] public float ConeAngle { get; set; } = 30f;       // degrees, for Cone shape
        [Persist] public SN.Vector3 BoxSize { get; set; } = SN.Vector3.One;

        // ── Particle properties ──
        [Persist] public float Lifetime { get; set; } = 2f;
        [Persist] public float StartSpeed { get; set; } = 2f;
        [Persist] public float SpeedVariation { get; set; } = 0.5f;
        [Persist] public float StartSize { get; set; } = 0.3f;
        [Persist] public float EndSize { get; set; } = 0.05f;
        [Persist] public float GravityMultiplier { get; set; } = 0f;
        [Persist] public float Drag { get; set; } = 0.02f;
        [Persist] public SN.Vector3 EmissionDirection { get; set; } = SN.Vector3.UnitY;
        [Persist] public bool AlignEmissionToGravity { get; set; } = false;
        [Persist] public bool UsePlanetGravity { get; set; } = false;
        [Persist] public bool StopOnPlanetSurfaceHit { get; set; } = false;
        /// <summary>
        /// Move live particles with a moving emitter. Intended for player-centered
        /// weather volumes so rain/snow coverage cannot lag behind the player.
        /// </summary>
        [Persist] public bool FollowEmitterMotion { get; set; } = false;
        /// <summary>When true, quads stretch along velocity (rain streaks) instead of circular camera billboards.</summary>
        [Persist] public bool StretchAlongVelocity { get; set; } = false;
        [Persist] public float StretchLength { get; set; } = 0.8f;
        /// <summary>Billboard is a soft circle. Streak is rain. Flame is a teardrop rising from the particle.</summary>
        [Persist] public ParticleLook Look { get; set; } = ParticleLook.Billboard;

        // ── Optional texture-sheet flipbook (1x1 = single image / procedural) ──
        /// <summary>Number of horizontal frames in an optional particle sprite-sheet texture (default 1).</summary>
        [Persist] public int FlipbookColumns { get; set; } = 1;
        /// <summary>Number of vertical frames in an optional particle sprite-sheet texture (default 1).</summary>
        [Persist] public int FlipbookRows { get; set; } = 1;

        // ── Color (start → end gradient) ──
        [Persist] public SN.Vector4 StartColor { get; set; } = new SN.Vector4(1f, 0.8f, 0.2f, 1f);
        [Persist] public SN.Vector4 EndColor { get; set; } = new SN.Vector4(0.3f, 0.1f, 0.0f, 0f);

        // ── Over lifetime: keys at t = 0, 1/3, 2/3, 1 (piecewise linear) ──
        /// <summary>Blend from StartSize (0) to EndSize (1) over the particle's life. Default is a straight ramp.</summary>
        [Persist] public SN.Vector4 SizeOverLifetime { get; set; } = ParticleCurve.Linear;
        /// <summary>Blend from StartColor.rgb (0) to EndColor.rgb (1).</summary>
        [Persist] public SN.Vector4 ColorOverLifetime { get; set; } = ParticleCurve.Linear;
        /// <summary>Blend from StartColor.a (0) to EndColor.a (1).</summary>
        [Persist] public SN.Vector4 AlphaOverLifetime { get; set; } = ParticleCurve.Linear;
        /// <summary>Velocity multiplier applied while integrating position.</summary>
        [Persist] public SN.Vector4 SpeedOverLifetime { get; set; } = ParticleCurve.One;

        // ── Rendering ──
        [Persist] public ParticleBlendMode BlendMode { get; set; } = ParticleBlendMode.Auto;
        /// <summary>Particle sprite. Empty = first albedo texture of the MeshRenderer material, else procedural shape.</summary>
        [Persist]
        [AssetPath(AssetPathKind.Image, DialogTitle = "Import Particle Texture")]
        public string TexturePath { get; set; } = "";
        /// <summary>Draw farthest particles first (alpha / premultiplied blending only).</summary>
        [Persist] public bool SortByDistance { get; set; } = true;
        /// <summary>Tint by the main light (wrapped), the scene ambient (SH probe when available) and the nearest point lights.</summary>
        [Persist] public bool Lit { get; set; }
        /// <summary>Full-view precipitation overlay (no scene depth test). Objects named BiomeWeatherPrecipitation* count too.</summary>
        [Persist] public bool IsWeather { get; set; }
        /// <summary>Fade particles out where they intersect scene geometry. Auto = on in Linear projects, off in Gamma.</summary>
        [Persist] public ParticleFeatureMode SoftParticles { get; set; } = ParticleFeatureMode.Auto;
        /// <summary>Depth gap (meters) over which soft particles fade in front of geometry.</summary>
        [Persist, Range(0.01f, 10f)] public float SoftParticleDistance { get; set; } = 0.5f;
        /// <summary>Cross-fade consecutive flipbook frames. Auto = on in Linear projects, off in Gamma.</summary>
        [Persist] public ParticleFeatureMode FlipbookBlending { get; set; } = ParticleFeatureMode.Auto;
        /// <summary>Draw into a half-resolution buffer that is upsampled onto the scene (cheaper overdraw; play views only).</summary>
        [Persist] public bool HalfResolution { get; set; }

        /// <summary><see cref="SoftParticles"/> after resolving Auto against the project color space.</summary>
        public bool EffectiveSoftParticles
            => ParticleFeature.Resolve(SoftParticles, Game_Engine.Core.Rendering.ProjectQualitySettings.LinearActive);

        /// <summary><see cref="FlipbookBlending"/> after resolving Auto against the project color space.</summary>
        public bool EffectiveFlipbookBlending
            => ParticleFeature.Resolve(FlipbookBlending, Game_Engine.Core.Rendering.ProjectQualitySettings.LinearActive);

        // ── Bursts ──
        /// <summary>Particles per burst (0 = no bursts).</summary>
        [Persist] public int BurstCount { get; set; }
        [Persist] public float BurstInterval { get; set; } = 1f;
        /// <summary>Number of bursts after Play (0 = repeat while playing).</summary>
        [Persist] public int BurstCycles { get; set; } = 1;
        [Persist] public float BurstDelay { get; set; }

        // ── Collision ──
        [Persist] public ParticleCollisionMode Collision { get; set; } = ParticleCollisionMode.None;
        /// <summary>Plane mode: world plane dot(normal, p) = offset.</summary>
        [Persist] public SN.Vector3 CollisionPlaneNormal { get; set; } = SN.Vector3.UnitY;
        [Persist] public float CollisionPlaneOffset { get; set; }
        /// <summary>Restitution of the normal velocity (0 = stick, 1 = perfect bounce).</summary>
        [Persist, Range(0f, 1f)] public float Bounce { get; set; } = 0.3f;
        /// <summary>Tangential velocity kept on contact.</summary>
        [Persist, Range(0f, 1f)] public float CollisionFriction { get; set; } = 0.9f;
        [Persist] public bool KillOnCollision { get; set; }

        // ── State ──
        [Persist] public bool PlayOnAwake { get; set; } = true;
        [Persist] public bool Loop { get; set; } = true;
        [Persist] public ParticlePreset Preset { get; set; } = ParticlePreset.Custom;

        // ── Sub-emitter (spawn particles on death) ──
        [Persist] public bool SubEmitterEnabled { get; set; } = false;
        [Persist] public int SubEmitterCount { get; set; } = 3;
        [Persist] public float SubEmitterSpeed { get; set; } = 1f;
        [Persist] public float SubEmitterLifetime { get; set; } = 0.5f;

        // ── Runtime data ──
        internal struct Particle
        {
            public SN.Vector3 Position;
            public SN.Vector3 Velocity;
            public float Life;         // remaining
            public float MaxLife;
            public float Size;
            public float Rotation;
            public bool Active;
        }

        internal Particle[] Particles = Array.Empty<Particle>();
        internal int AliveCount;
        private float _emitAccum;
        private bool _playing;
        private readonly Random _rng = new();
        bool _frustumSpawn;
        bool _unprojSpawn;
        SN.Matrix4x4 _invView;
        float _tanHalfX = 1f;
        float _tanHalfY = 1f;
        SN.Vector3 _frustumOrigin;
        SN.Vector3 _frustumForward;
        SN.Vector3 _frustumRight;
        SN.Vector3 _frustumCamUp;
        SN.Vector3 _frustumFallUp;
        float _frustumFovYRad = 60f * MathF.PI / 180f;
        float _frustumAspect = 16f / 9f;
        float _frustumNear = 1.5f;
        float _frustumFar = 28f;
        float _frustumLift = 10f;
        bool _hasFollowOrigin;
        SN.Vector3 _lastFollowOrigin;
        int _followSyncFrame = int.MinValue;

        // cache nearest planet / gravity for rain/snow sim.
        PlanetTerrain? _cachedNearestPlanet;
        SN.Vector3 _cachedNearestPlanetCenter;
        SN.Vector3 _cachedGravityDir = -SN.Vector3.UnitY;
        SN.Vector3 _planetCachePos = new(float.NaN);
        int _planetCacheFrame = int.MinValue;

        float _burstClock;
        float _nextBurstTime;
        int _burstsDone;
        SN.Vector3? _emitOrigin;

        SN.Vector3[] _sortPos = Array.Empty<SN.Vector3>();
        float[] _sortKeys = Array.Empty<float>();
        int[] _sortOrder = Array.Empty<int>();

        /// <summary>Whether particles are currently being emitted and simulated.</summary>
        public bool IsPlaying => _playing;
        public int ActiveParticleCount => AliveCount;

        /// <summary>Weather precipitation overlay: <see cref="IsWeather"/> or the legacy BiomeWeatherPrecipitation* name.</summary>
        public bool IsWeatherEmitter =>
            IsWeather || gameObject?.Name?.StartsWith("BiomeWeatherPrecipitation", StringComparison.Ordinal) == true;

        /// <summary>Blend mode after resolving <see cref="ParticleBlendMode.Auto"/>.</summary>
        public ParticleBlendMode EffectiveBlendMode =>
            BlendMode != ParticleBlendMode.Auto ? BlendMode
            : Look == ParticleLook.Flame ? ParticleBlendMode.Additive : ParticleBlendMode.Alpha;

        /// <summary>Texture from <see cref="TexturePath"/> (cached), or null.</summary>
        public Texture2D? ResolveTexture() => string.IsNullOrWhiteSpace(TexturePath) ? null : TexturePathCache.Get(TexturePath);

        /// <summary>Size and color at normalized age <paramref name="t"/> (0 = spawn, 1 = death).</summary>
        public void EvaluateOverLifetime(float t, out float size, out SN.Vector4 color)
        {
            size = StartSize + (EndSize - StartSize) * ParticleCurve.Evaluate(SizeOverLifetime, t);
            float ct = ParticleCurve.Evaluate(ColorOverLifetime, t);
            float at = ParticleCurve.Evaluate(AlphaOverLifetime, t);
            color = new SN.Vector4(
                StartColor.X + (EndColor.X - StartColor.X) * ct,
                StartColor.Y + (EndColor.Y - StartColor.Y) * ct,
                StartColor.Z + (EndColor.Z - StartColor.Z) * ct,
                StartColor.W + (EndColor.W - StartColor.W) * at);
        }

        /// <summary>Spawn <paramref name="count"/> particles now (optionally at <paramref name="worldPosition"/>), even when not playing.</summary>
        public int Emit(int count, SN.Vector3? worldPosition = null)
        {
            if (count <= 0) return 0;
            EnsureParticleArray();
            _emitOrigin = worldPosition;
            int spawned = 0;
            try
            {
                for (; spawned < count && AliveCount < Particles.Length; spawned++)
                    SpawnParticle(ref Particles[AliveCount++]);
            }
            finally { _emitOrigin = null; }
            return spawned;
        }

        void ResetBursts()
        {
            _burstClock = 0f;
            _nextBurstTime = Math.Max(0f, BurstDelay);
            _burstsDone = 0;
        }

        public override void OnEnable()
        {
            base.OnEnable();
            // Clear the default cube mesh so it doesn't render beneath the particles
            var mf = gameObject?.Behaviors.OfType<MeshFilter>().FirstOrDefault();
            if (mf != null) mf.Mesh = null;

            // Runtime AddBehavior only calls OnEnable (not Awake/Start). Mist/geyser
            // emitters spawned mid-play must still allocate + autoplay here.
            EnsureRuntimeReady();
        }

        public override void Awake()
        {
            if (Preset != ParticlePreset.Custom)
                ApplyPreset(Preset);
            EnsureRuntimeReady();
        }

        public override void Start()
        {
            if (PlayOnAwake) Play();
        }

        void EnsureRuntimeReady()
        {
            EnsureParticleArray();
            if (PlayOnAwake)
                Play();
        }

        void EnsureParticleArray()
        {
            if (MaxParticles <= 0) MaxParticles = 1;
            if (Particles == null || Particles.Length != MaxParticles)
            {
                int keep = Math.Min(AliveCount, MaxParticles);
                var next = new Particle[MaxParticles];
                if (keep > 0 && Particles != null && Particles.Length > 0)
                    Array.Copy(Particles, next, Math.Min(Particles.Length, keep));
                Particles = next;
                AliveCount = keep;
            }
        }

        public void Play()
        {
            if (!_playing) ResetBursts();
            _playing = true;
        }
        public void Stop() { _playing = false; }
        public void Clear()
        {
            AliveCount = 0;
            _emitAccum = 0f;
            _hasFollowOrigin = false;
            for (int i = 0; i < Particles.Length; i++)
                Particles[i].Active = false;
        }

        /// <summary>
        /// Spawn inside the camera view (plus a lift along gravity-up so rain/snow falls through the lens).
        /// </summary>
        public void SetCameraFrustumSpawn(
            SN.Vector3 origin,
            SN.Vector3 forward,
            SN.Vector3 right,
            SN.Vector3 cameraUp,
            SN.Vector3 fallUp,
            float fovYDegrees,
            float aspect,
            float nearMeters,
            float farMeters,
            float liftMeters)
        {
            _frustumSpawn = true;
            _frustumOrigin = origin;
            _frustumForward = SafeNormalize(forward, new SN.Vector3(0f, 0f, -1f));
            _frustumRight = SafeNormalize(right, SN.Vector3.UnitX);
            _frustumCamUp = SafeNormalize(cameraUp, SN.Vector3.UnitY);
            _frustumFallUp = SafeNormalize(fallUp, SN.Vector3.UnitY);
            _frustumFovYRad = Math.Clamp(fovYDegrees, 1f, 170f) * MathF.PI / 180f;
            _frustumAspect = Math.Clamp(aspect, 0.4f, 3.5f);
            _frustumNear = Math.Max(0.4f, nearMeters);
            _frustumFar = Math.Max(_frustumNear + 1f, farMeters);
            _frustumLift = Math.Max(0f, liftMeters);
        }

        public void ClearCameraFrustumSpawn()
        {
            _frustumSpawn = false;
            _unprojSpawn = false;
        }

        /// <summary>
        /// Spawn across the full camera lens using the same view/projection Game view just drew with.
        /// Horizontal/vertical coverage comes from the projection's width/height (M11/M22), not ViewportW.
        /// </summary>
        public void SetViewProjectionSpawn(in SN.Matrix4x4 view, in SN.Matrix4x4 proj, SN.Vector3 fallUp, float liftMeters)
        {
            _unprojSpawn = true;
            _frustumSpawn = false;
            if (!SN.Matrix4x4.Invert(view, out _invView))
                _invView = SN.Matrix4x4.Identity;
            _frustumOrigin = new SN.Vector3(_invView.M41, _invView.M42, _invView.M43);
            // Numerics perspective: M11 = 1/(aspect*tanHalfFovY), M22 = 1/tanHalfFovY.
            float m11 = MathF.Abs(proj.M11);
            float m22 = MathF.Abs(proj.M22);
            _tanHalfY = m22 > 1e-8f ? 1f / m22 : MathF.Tan(30f * MathF.PI / 180f);
            _tanHalfX = m11 > 1e-8f ? 1f / m11 : _tanHalfY * (16f / 9f);
            _frustumFallUp = SafeNormalize(fallUp, SN.Vector3.UnitY);
            _frustumLift = Math.Max(0f, liftMeters);
            _frustumNear = 1.2f;
            _frustumFar = Math.Clamp(10f + liftMeters, 14f, 36f);
        }

        /// <summary>Particles live in world space; move them with a floating-origin or orbit shift.</summary>
        internal void ShiftCachedWorld(SN.Vector3 delta)
        {
            int n = Math.Min(AliveCount, Particles.Length);
            for (int i = 0; i < n; i++)
                Particles[i].Position += delta;
            _frustumOrigin += delta;
            _invView.Translation += delta;
            _lastFollowOrigin += delta;
            _cachedNearestPlanetCenter += delta;
            _planetCachePos += delta;
            if (Collision == ParticleCollisionMode.Plane)
            {
                var normal = SafeNormalize(CollisionPlaneNormal, SN.Vector3.UnitY);
                CollisionPlaneOffset += SN.Vector3.Dot(normal, delta);
            }
        }

        SN.Vector3 GetWorldPosition()
        {
            if (gameObject != null)
            {
                var world = SceneGraphUtil.AccumulateWorld(gameObject);
                return new SN.Vector3(world.M41, world.M42, world.M43);
            }
            var p = Transform.Position;
            return new SN.Vector3((float)p.X, (float)p.Y, (float)p.Z);
        }

        public override void Update()
        {
            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            // Ensure array sized. Compact live particles live in [0, AliveCount).
            if (Particles.Length != MaxParticles)
            {
                var old = Particles;
                int keep = Math.Min(AliveCount, MaxParticles);
                Particles = new Particle[MaxParticles];
                if (keep > 0)
                    Array.Copy(old, Particles, Math.Min(old.Length, keep));
                AliveCount = keep;
            }

            var emitterPos = (_unprojSpawn || _frustumSpawn) ? _frustumOrigin : GetWorldPosition();
            // weather LateUpdate owns follow sync when FollowEmitterMotion is set
            // (avoids Update + LateUpdate double carry of the whole particle list).
            if (!FollowEmitterMotion)
                SynchronizeFollowOrigin(emitterPos);

            SN.Vector3 gravityDir = -SN.Vector3.UnitY;
            PlanetTerrain? nearestSurfacePlanet = null;
            var nearestSurfaceCenter = SN.Vector3.Zero;
            float planetGravity = 9.81f;
            float planetAirDrag = 1f;
            if (UsePlanetGravity || StopOnPlanetSurfaceHit)
            {
                EnsurePlanetCache(emitterPos);
                if (UsePlanetGravity)
                {
                    gravityDir = _cachedGravityDir;
                    if (_cachedNearestPlanet?.Config is { PlanetPhysics.Length: > 0 } pCfg)
                    {
                        var upDir = -gravityDir;
                        float normAlt = _cachedNearestPlanet.BiomeMap != null
                            ? _cachedNearestPlanet.BiomeMap.NormalizeAltitude((emitterPos - _cachedNearestPlanetCenter).Length() / MathF.Max(0.0001f, pCfg.WorldRadiusScale) - pCfg.Radius)
                            : 0.5f;
                        planetGravity = pCfg.SampleSurfaceGravity(upDir, normAlt, _cachedNearestPlanet.BiomeMap);
                        planetAirDrag = pCfg.SampleAirDragMultiplier(upDir, normAlt, _cachedNearestPlanet.BiomeMap);
                    }
                }
                if (StopOnPlanetSurfaceHit)
                {
                    nearestSurfacePlanet = _cachedNearestPlanet;
                    nearestSurfaceCenter = _cachedNearestPlanetCenter;
                }
            }

            bool speedCurve = SpeedOverLifetime != ParticleCurve.One;
            var collision = Collision;
            int i = 0;
            while (i < AliveCount)
            {
                ref var p = ref Particles[i];
                p.Life -= dt;
                if (p.Life <= 0f)
                {
                    var deathPos = p.Position;
                    RemoveAliveAt(i);
                    if (SubEmitterEnabled)
                        SpawnSubParticles(deathPos);
                    continue;
                }

                p.Velocity += gravityDir * (planetGravity * GravityMultiplier * dt);
                p.Velocity *= (1f - Drag * planetAirDrag * dt);
                float speedMul = 1f;
                if (speedCurve)
                {
                    float age = p.MaxLife > 1e-6f ? 1f - p.Life / p.MaxLife : 1f;
                    speedMul = ParticleCurve.Evaluate(SpeedOverLifetime, age);
                }
                var prevPos = p.Position;
                p.Position += p.Velocity * (dt * speedMul);

                if (StopOnPlanetSurfaceHit && HasHitPlanetSurface(p.Position, nearestSurfacePlanet, nearestSurfaceCenter))
                {
                    RemoveAliveAt(i);
                    continue;
                }
                if (collision != ParticleCollisionMode.None && Collide(ref p, prevPos, collision) && KillOnCollision)
                {
                    RemoveAliveAt(i);
                    continue;
                }
                i++;
            }

            if (_playing)
            {
                _emitAccum += EmissionRate * dt;
                int toSpawn = (int)_emitAccum;
                _emitAccum -= toSpawn;

                for (int s = 0; s < toSpawn && AliveCount < Particles.Length; s++)
                    SpawnParticle(ref Particles[AliveCount++]);

                if (BurstCount > 0)
                {
                    _burstClock += dt;
                    float interval = MathF.Max(0.01f, BurstInterval);
                    while (_burstClock >= _nextBurstTime && (BurstCycles <= 0 || _burstsDone < BurstCycles))
                    {
                        Emit(BurstCount);
                        _burstsDone++;
                        _nextBurstTime += interval;
                    }
                }

                bool burstsPending = BurstCount > 0 && (BurstCycles <= 0 || _burstsDone < BurstCycles);
                if (!Loop && _emitAccum <= 0f && AliveCount == 0 && !burstsPending)
                    _playing = false;
            }
        }

        /// <summary>Collide one particle that moved from <paramref name="prevPos"/>; true on contact.</summary>
        bool Collide(ref Particle p, SN.Vector3 prevPos, ParticleCollisionMode mode)
        {
            if (mode == ParticleCollisionMode.Plane)
            {
                var velBefore = p.Velocity;
                if (!ParticleCollision.ResolvePlane(ref p.Position, ref p.Velocity, CollisionPlaneNormal, CollisionPlaneOffset, Bounce))
                    return false;
                ApplyFriction(ref p.Velocity, CollisionPlaneNormal, velBefore);
                return true;
            }

            var delta = p.Position - prevPos;
            float dist = delta.Length();
            if (dist < 1e-5f) return false;
            var dir = delta / dist;
            if (!global::Game_Engine.Core.Physics.Physics.Raycast(prevPos, dir, out var hit, dist + 0.01f,
                    global::Game_Engine.Core.Physics.Physics.DefaultRaycastLayers))
                return false;
            var n = hit.Normal.LengthSquared() > 1e-8f ? SN.Vector3.Normalize(hit.Normal) : -dir;
            var before = p.Velocity;
            p.Velocity = ParticleCollision.Reflect(p.Velocity, n, Bounce);
            ApplyFriction(ref p.Velocity, n, before);
            p.Position = hit.Point + n * 0.01f;
            return true;
        }

        void ApplyFriction(ref SN.Vector3 vel, SN.Vector3 normal, SN.Vector3 velBefore)
        {
            if (normal.LengthSquared() < 1e-12f) return;
            var n = SN.Vector3.Normalize(normal);
            var tangentialBefore = velBefore - n * SN.Vector3.Dot(velBefore, n);
            var tangentialAfter = vel - n * SN.Vector3.Dot(vel, n);
            vel += tangentialBefore * Math.Clamp(CollisionFriction, 0f, 1f) - tangentialAfter;
        }

        void RemoveAliveAt(int index)
        {
            AliveCount--;
            if (index < AliveCount)
                Particles[index] = Particles[AliveCount];
            if (AliveCount >= 0 && AliveCount < Particles.Length)
                Particles[AliveCount].Active = false;
        }

        /// <summary>
        /// Immediately move live particles with a player-centered weather volume.
        /// Calling this from LateUpdate removes the one-frame camera-order lag.
        /// </summary>
        public void SynchronizeFollowOrigin(SN.Vector3 worldOrigin)
        {
            if (!FollowEmitterMotion)
            {
                _hasFollowOrigin = false;
                return;
            }

            if (_hasFollowOrigin)
            {
                var delta = worldOrigin - _lastFollowOrigin;
                float maxCarry = MathF.Max(12f, MathF.Max(BoxSize.X, BoxSize.Z) * 2f);
                if (delta.LengthSquared() > maxCarry * maxCarry)
                {
                    // Teleport / scene change: stale weather would cross the planet.
                    Clear();
                }
                else if (delta.LengthSquared() > 1e-10f)
                {
                    for (int i = 0; i < AliveCount; i++)
                        Particles[i].Position += delta;
                }
            }
            _lastFollowOrigin = worldOrigin;
            _hasFollowOrigin = true;
            _followSyncFrame = Time.frameCount;
        }

        private void SpawnSubParticles(SN.Vector3 deathPos)
        {
            for (int i = 0; i < SubEmitterCount && AliveCount < Particles.Length; i++)
            {
                ref var p = ref Particles[AliveCount++];
                p.Position = deathPos;
                p.Velocity = RandomOnSphere() * SubEmitterSpeed;
                p.Life = SubEmitterLifetime * (0.8f + 0.4f * (float)_rng.NextDouble());
                p.MaxLife = p.Life;
                p.Size = StartSize * 0.5f;
                p.Rotation = (float)_rng.NextDouble() * MathF.Tau;
                p.Active = true;
            }
        }

        private void SpawnParticle(ref Particle p)
        {
            SN.Vector3 pos = _emitOrigin ?? GetWorldPosition();
            SN.Vector3 dir = SafeNormalize(EmissionDirection, SN.Vector3.UnitY);

            if (_unprojSpawn && _emitOrigin == null)
            {
                pos = SpawnFromViewProjection();
            }
            else if (_frustumSpawn && _emitOrigin == null)
            {
                pos = SpawnInCameraFrustum();
            }
            else
            {
            switch (Shape)
            {
                case EmitterShape.Sphere:
                    var radial = RandomOnSphere();
                    pos += radial * ShapeRadius * (float)_rng.NextDouble();
                    break;
                case EmitterShape.Cone:
                    float angle = ConeAngle * MathF.PI / 180f;
                    float theta = (float)_rng.NextDouble() * MathF.Tau;
                    float phi = (float)_rng.NextDouble() * angle;
                    var cone = new SN.Vector3(
                        MathF.Sin(phi) * MathF.Cos(theta),
                        MathF.Cos(phi),
                        MathF.Sin(phi) * MathF.Sin(theta));
                    dir = AimFromUp(cone, SafeNormalize(EmissionDirection, SN.Vector3.UnitY));
                    break;
                case EmitterShape.Box:
                    var localBox = new SN.Vector3(
                        (float)(_rng.NextDouble() - 0.5) * BoxSize.X,
                        (float)(_rng.NextDouble() - 0.5) * BoxSize.Y,
                        (float)(_rng.NextDouble() - 0.5) * BoxSize.Z);
                    if (UsePlanetGravity)
                    {
                        // BoxSize is (tangent, up, bitangent) so rain/snow sheets follow the globe.
                        var up = -ResolveGravityDirection(pos);
                        BuildTangentFrame(up, out var tangent, out var bitangent);
                        pos += tangent * localBox.X + up * localBox.Y + bitangent * localBox.Z;
                    }
                    else
                    {
                        pos += localBox;
                    }
                    break;
            }
            }
            if (AlignEmissionToGravity)
                dir = ResolveGravityDirection(pos);

            float speed = StartSpeed + (float)(_rng.NextDouble() - 0.5) * 2f * SpeedVariation;

            p.Position = pos;
            p.Velocity = dir * speed;
            p.Life = Lifetime * (0.8f + 0.4f * (float)_rng.NextDouble());
            p.MaxLife = p.Life;
            p.Size = StartSize;
            p.Rotation = (float)_rng.NextDouble() * MathF.Tau;
            p.Active = true;
        }

        private SN.Vector3 RandomOnSphere()
        {
            float u = (float)_rng.NextDouble() * 2f - 1f;
            float theta = (float)_rng.NextDouble() * MathF.Tau;
            float r = MathF.Sqrt(1f - u * u);
            return new SN.Vector3(r * MathF.Cos(theta), u, r * MathF.Sin(theta));
        }

        /// <summary>Apply a built-in preset configuration.</summary>
        public void ApplyPreset(ParticlePreset preset)
        {
            StretchAlongVelocity = false;
            StretchLength = 0.8f;
            Look = ParticleLook.Billboard;
            switch (preset)
            {
                case ParticlePreset.Fire:
                    EmissionRate = 40f; Lifetime = 0.85f; StartSpeed = 0.7f; SpeedVariation = 0.25f;
                    StartSize = 0.55f; EndSize = 0.2f; GravityMultiplier = -0.12f; Drag = 0.2f;
                    StartColor = new SN.Vector4(1f, 0.55f, 0.08f, 0.95f);
                    EndColor = new SN.Vector4(0.75f, 0.08f, 0.0f, 0.35f);
                    Shape = EmitterShape.Cone; ConeAngle = 14f; ShapeRadius = 0.22f;
                    Look = ParticleLook.Flame;
                    StretchAlongVelocity = false;
                    SubEmitterEnabled = false;
                    break;
                case ParticlePreset.Smoke:
                    EmissionRate = 15f; Lifetime = 4f; StartSpeed = 0.8f; SpeedVariation = 0.2f;
                    StartSize = 0.3f; EndSize = 1.5f; GravityMultiplier = -0.1f; Drag = 0.3f;
                    StartColor = new SN.Vector4(0.5f, 0.5f, 0.5f, 0.7f);
                    EndColor = new SN.Vector4(0.3f, 0.3f, 0.3f, 0f);
                    Shape = EmitterShape.Sphere; ShapeRadius = 0.3f;
                    SubEmitterEnabled = false;
                    break;
                case ParticlePreset.Sparks:
                    EmissionRate = 60f; Lifetime = 0.8f; StartSpeed = 5f; SpeedVariation = 2f;
                    StartSize = 0.08f; EndSize = 0.02f; GravityMultiplier = 1f; Drag = 0.05f;
                    StartColor = new SN.Vector4(1f, 0.9f, 0.3f, 1f);
                    EndColor = new SN.Vector4(1f, 0.4f, 0.0f, 0f);
                    Shape = EmitterShape.Sphere; ShapeRadius = 0.1f;
                    SubEmitterEnabled = false;
                    break;
                case ParticlePreset.Rain:
                    EmissionRate = 520f; MaxParticles = 2500; Lifetime = 2.4f; StartSpeed = 22f; SpeedVariation = 4f;
                    StartSize = 0.055f; EndSize = 0.045f; GravityMultiplier = 1.15f; Drag = 0.0f;
                    StartColor = new SN.Vector4(0.78f, 0.84f, 0.92f, 0.95f);
                    EndColor = new SN.Vector4(0.70f, 0.78f, 0.88f, 0.55f);
                    Shape = EmitterShape.Box; BoxSize = new SN.Vector3(22f, 16f, 22f);
                    EmissionDirection = -SN.Vector3.UnitY;
                    AlignEmissionToGravity = true;
                    UsePlanetGravity = true;
                    StopOnPlanetSurfaceHit = true;
                    StretchAlongVelocity = true;
                    StretchLength = 1.15f;
                    SubEmitterEnabled = false;
                    break;
                case ParticlePreset.Snow:
                    EmissionRate = 160f; MaxParticles = 1400; Lifetime = 9f; StartSpeed = 1.4f; SpeedVariation = 0.6f;
                    StartSize = 0.16f; EndSize = 0.12f; GravityMultiplier = 0.12f; Drag = 0.35f;
                    StartColor = new SN.Vector4(0.97f, 0.98f, 1f, 0.95f);
                    EndColor = new SN.Vector4(0.92f, 0.95f, 1f, 0.55f);
                    Shape = EmitterShape.Box; BoxSize = new SN.Vector3(24f, 14f, 24f);
                    EmissionDirection = -SN.Vector3.UnitY;
                    AlignEmissionToGravity = true;
                    UsePlanetGravity = true;
                    StopOnPlanetSurfaceHit = true;
                    StretchAlongVelocity = false;
                    StretchLength = 0.8f;
                    SubEmitterEnabled = false;
                    break;
                case ParticlePreset.Dust:
                    EmissionRate = 10f; Lifetime = 3f; StartSpeed = 0.3f; SpeedVariation = 0.2f;
                    StartSize = 0.1f; EndSize = 0.3f; GravityMultiplier = -0.05f; Drag = 0.8f;
                    StartColor = new SN.Vector4(0.7f, 0.6f, 0.4f, 0.5f);
                    EndColor = new SN.Vector4(0.6f, 0.5f, 0.3f, 0f);
                    Shape = EmitterShape.Box; BoxSize = new SN.Vector3(5f, 0.5f, 5f);
                    SubEmitterEnabled = false;
                    break;
            }
            Preset = preset;
        }

        private bool HasHitPlanetSurface(SN.Vector3 worldPos, PlanetTerrain? nearest, SN.Vector3 nearestCenter)
        {
            if (nearest == null) return false;

            var toPos = worldPos - nearestCenter;
            float lenSq = toPos.LengthSquared();
            if (lenSq <= 1e-8f) return true;

            float dist = MathF.Sqrt(lenSq);
            var dir = toPos / dist;
            float surfaceRadius = nearest.SampleStandWorldRadius(dir);
            return dist <= surfaceRadius;
        }

        private PlanetTerrain? ResolveNearestPlanet(SN.Vector3 worldPos, out SN.Vector3 nearestCenter)
        {
            EnsurePlanetCache(worldPos);
            nearestCenter = _cachedNearestPlanetCenter;
            return _cachedNearestPlanet;
        }

        private SN.Vector3 ResolveGravityDirection(SN.Vector3 atWorldPos)
        {
            if (!UsePlanetGravity || PlanetTerrain.ActivePlanets.Count == 0)
                return -SN.Vector3.UnitY;
            EnsurePlanetCache(atWorldPos);
            return _cachedGravityDir;
        }

        void EnsurePlanetCache(SN.Vector3 worldPos)
        {
            int frame = Time.frameCount;
            if (frame == _planetCacheFrame
                && !float.IsNaN(_planetCachePos.X)
                && SN.Vector3.DistanceSquared(worldPos, _planetCachePos) < 4f)
                return;

            _planetCacheFrame = frame;
            _planetCachePos = worldPos;
            _cachedNearestPlanet = null;
            _cachedNearestPlanetCenter = SN.Vector3.Zero;
            _cachedGravityDir = -SN.Vector3.UnitY;

            if (PlanetTerrain.ActivePlanets.Count == 0)
                return;

            PlanetTerrain? nearest = null;
            SN.Vector3 nearestCenter = SN.Vector3.Zero;
            float nearestSq = float.MaxValue;

            for (int i = 0; i < PlanetTerrain.ActivePlanets.Count; i++)
            {
                var p = PlanetTerrain.ActivePlanets[i];
                if (p?.gameObject == null) continue;

                var center = p.GetWorldCenter();
                float d2 = SN.Vector3.DistanceSquared(worldPos, center);
                if (d2 < nearestSq)
                {
                    nearestSq = d2;
                    nearest = p;
                    nearestCenter = center;
                }
            }

            _cachedNearestPlanet = nearest;
            _cachedNearestPlanetCenter = nearestCenter;
            if (nearest != null && nearestSq < float.MaxValue)
            {
                var down = nearestCenter - worldPos;
                _cachedGravityDir = SafeNormalize(down, -SN.Vector3.UnitY);
            }
        }

        /// <summary>Map a cone built around +Y onto <paramref name="up"/>.</summary>
        static SN.Vector3 AimFromUp(SN.Vector3 local, SN.Vector3 up)
        {
            float d = SN.Vector3.Dot(SN.Vector3.UnitY, up);
            if (d > 0.9999f) return local;
            if (d < -0.9999f) return new SN.Vector3(local.X, -local.Y, local.Z);
            var axis = SN.Vector3.Normalize(SN.Vector3.Cross(SN.Vector3.UnitY, up));
            float ang = MathF.Acos(Math.Clamp(d, -1f, 1f));
            return SN.Vector3.Transform(local, SN.Quaternion.CreateFromAxisAngle(axis, ang));
        }

        private static SN.Vector3 SafeNormalize(SN.Vector3 v, SN.Vector3 fallback)
        {
            float lsq = v.LengthSquared();
            if (lsq <= 1e-10f) return fallback;
            return v / MathF.Sqrt(lsq);
        }

        SN.Vector3 SpawnFromViewProjection()
        {
            // Full NDC [-1,1] in X and Y — covers the referenced camera width and height.
            float ndcX = ((float)_rng.NextDouble() * 2f - 1f) * 0.98f;
            float ndcY = ((float)_rng.NextDouble() * 2f - 1f) * 0.98f;
            float t = (float)_rng.NextDouble();
            float z = _frustumNear + (_frustumFar - _frustumNear) * (0.04f + t * 0.38f);
            float vx = ndcX * _tanHalfX * z;
            float vy = ndcY * _tanHalfY * z;
            // Small extra height so streaks fall through the lens, still in view-space Y.
            vy += _tanHalfY * z * 0.12f * (float)_rng.NextDouble();
            var viewPos = new SN.Vector3(vx, vy, -z);
            return SN.Vector3.Transform(viewPos, _invView);
        }

        SN.Vector3 SpawnInCameraFrustum()
        {
            float u = (float)_rng.NextDouble() * 2f - 1f;
            float v = (float)_rng.NextDouble() * 2f - 1f;
            float t = (float)_rng.NextDouble();
            // Bias slightly toward the near field so streaks read in the foreground.
            float z = _frustumNear + (_frustumFar - _frustumNear) * (t * t * 0.35f + t * 0.65f);
            float halfH = MathF.Tan(_frustumFovYRad * 0.5f) * z * 1.18f;
            float halfW = halfH * _frustumAspect * 1.18f;
            float lift = _frustumLift * (float)_rng.NextDouble();
            return _frustumOrigin
                + _frustumForward * z
                + _frustumRight * (u * halfW)
                + _frustumCamUp * (v * halfH)
                + _frustumFallUp * lift;
        }

        static void BuildTangentFrame(SN.Vector3 up, out SN.Vector3 tangent, out SN.Vector3 bitangent)
        {
            up = SafeNormalize(up, SN.Vector3.UnitY);
            var hint = MathF.Abs(up.Y) > 0.9f ? SN.Vector3.UnitX : SN.Vector3.UnitY;
            tangent = SafeNormalize(SN.Vector3.Cross(hint, up), SN.Vector3.UnitX);
            bitangent = SafeNormalize(SN.Vector3.Cross(up, tangent), SN.Vector3.UnitZ);
        }

        public SN.Vector3 GetRenderFallDirection()
        {
            for (int i = 0; i < AliveCount; i++)
            {
                ref var p = ref Particles[i];
                if (p.Velocity.LengthSquared() > 1e-8f)
                    return SafeNormalize(p.Velocity, -SN.Vector3.UnitY);
            }
            return ResolveGravityDirection((_frustumSpawn || _unprojSpawn) ? _frustumOrigin : GetWorldPosition());
        }

        /// <summary>
        /// Get particle instance data for rendering (position, color, size).
        /// Called by the renderer each frame.
        /// </summary>
        public int FillRenderData(SN.Vector4[] positions, SN.Vector4[] colors, int maxCount, int skipActive = 0, SN.Vector4[]? stretch = null)
        {
            int skipped = 0;
            int count = 0;
            int n = Math.Min(AliveCount, Particles.Length);
            for (int i = 0; i < n && count < maxCount; i++)
            {
                ref var p = ref Particles[i];
                if (skipped < skipActive)
                {
                    skipped++;
                    continue;
                }

                float t = p.MaxLife > 1e-6f ? Math.Clamp(1f - (p.Life / p.MaxLife), 0f, 1f) : 1f; // 0 at spawn, 1 at death
                EvaluateOverLifetime(t, out float size, out var color);

                positions[count] = new SN.Vector4(p.Position, size);
                colors[count] = color;
                if (stretch != null)
                {
                    var vel = p.Velocity;
                    float len = StretchAlongVelocity ? Math.Max(0.12f, StretchLength) : size;
                    stretch[count] = new SN.Vector4(vel.X, vel.Y, vel.Z, len);
                }
                count++;
            }
            return count;
        }

        /// <summary>
        /// Pack all active particles into an interleaved GPU instance float buffer (12 floats / 48 bytes per particle):
        ///   [pos.x, pos.y, pos.z, size, col.r, col.g, col.b, col.a, rotationRad, normalizedAge, flipbookCols, flipbookRows]
        /// </summary>
        /// <remarks>With <paramref name="sortFromCamera"/>, instances are written farthest-first from that point.</remarks>
        internal int FillInstancedData(float[] dst, int maxInstances, SN.Vector3? sortFromCamera = null)
        {
            int n = Math.Min(AliveCount, Particles.Length);
            if (n <= 0 || maxInstances <= 0) return 0;

            int limit = Math.Min(n, maxInstances);
            int maxByBuf = dst.Length / 12;
            if (limit > maxByBuf) limit = maxByBuf;

            float cols = Math.Max(1, FlipbookColumns);
            float rows = Math.Max(1, FlipbookRows);

            int[]? order = null;
            if (sortFromCamera.HasValue && n > 1)
            {
                if (_sortOrder.Length < n)
                {
                    int cap = Math.Max(n, _sortOrder.Length * 3 / 2);
                    _sortPos = new SN.Vector3[cap];
                    _sortKeys = new float[cap];
                    _sortOrder = new int[cap];
                }
                for (int i = 0; i < n; i++)
                    _sortPos[i] = Particles[i].Position;
                ParticleSort.BackToFront(_sortPos.AsSpan(0, n), sortFromCamera.Value, _sortOrder, _sortKeys);
                order = _sortOrder;
            }

            for (int i = 0; i < limit; i++)
            {
                ref var p = ref Particles[order != null ? order[i] : i];
                float t = p.MaxLife > 1e-6f ? Math.Clamp(1f - (p.Life / p.MaxLife), 0f, 1f) : 1f;
                EvaluateOverLifetime(t, out float size, out var color);

                int o = i * 12;
                dst[o + 0] = p.Position.X;
                dst[o + 1] = p.Position.Y;
                dst[o + 2] = p.Position.Z;
                dst[o + 3] = size;

                dst[o + 4] = color.X;
                dst[o + 5] = color.Y;
                dst[o + 6] = color.Z;
                dst[o + 7] = color.W;

                dst[o + 8] = p.Rotation;
                dst[o + 9] = t;
                dst[o + 10] = cols;
                dst[o + 11] = rows;
            }
            return limit;
        }
    }
}
