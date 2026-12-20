#nullable enable
using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace Game_Engine.Core.Component
{
    /// <summary>Sprite flip modes.</summary>
    [Flags]
    public enum SpriteFlip
    {
        None = 0,
        FlipX = 1,
        FlipY = 2,
        FlipBoth = FlipX | FlipY
    }

    /// <summary>
    /// Sprite renderer component — renders a 2D sprite (texture region) on an XY quad
    /// via MeshFilter + MeshRenderer. Supports sprite atlases, tinting, flipping, and sorting.
    /// </summary>
    [ComponentCategory("2D")]
    [Require(typeof(MeshFilter), typeof(MeshRenderer))]
    public sealed class SpriteRenderer : Behavior
    {
        [Persist] public string SpritePath { get; set; } = "";
        [Persist] public Color Color { get; set; } = Colors.White;
        [Persist] public SpriteFlip Flip { get; set; } = SpriteFlip.None;

        [Persist] public float UVX { get; set; } = 0f;
        [Persist] public float UVY { get; set; } = 0f;
        [Persist] public float UVWidth { get; set; } = 1f;
        [Persist] public float UVHeight { get; set; } = 1f;

        /// <summary>Pixels per unit for sizing. Higher = smaller sprite.</summary>
        [Persist] public float PixelsPerUnit { get; set; } = 100f;

        [Persist] public string SortingLayer { get; set; } = "Default";
        [Persist] public int SortingOrder { get; set; } = 0;

        [Persist] public float Opacity { get; set; } = 1f;
        [Persist] public bool Billboard { get; set; } = false;

        private static readonly List<SpriteRenderer> _all = new(256);
        public static IReadOnlyList<SpriteRenderer> All => _all;

        Texture2D? _tex;
        string _loadedPath = "";
        string _sig = "";

        public override void OnEnable()
        {
            base.OnEnable();
            if (!_all.Contains(this)) _all.Add(this);
            RebuildVisual();
        }

        public override void OnDisable()
        {
            _all.Remove(this);
            base.OnDisable();
        }

        public override void PostDeserialize()
        {
            RebuildVisual();
        }

        public override void LateUpdate()
        {
            RebuildVisual();
            if (Billboard)
                FaceCamera();
        }

        public void SetSpriteFromGrid(int col, int row, int cols, int rows)
        {
            UVWidth = 1f / cols;
            UVHeight = 1f / rows;
            UVX = col * UVWidth;
            UVY = row * UVHeight;
            _sig = "";
            RebuildVisual();
        }

        /// <summary>World-space size of the sprite (texture pixels / PPU, times transform scale).</summary>
        public (float width, float height) GetWorldSize()
        {
            var (w, h) = LocalSize();
            var s = Transform?.Scale ?? new Vector3(1, 1, 1);
            return (w * (float)s.X, h * (float)s.Y);
        }

        /// <summary>Rebuild the XY quad, UVs, and sprite material. Safe to call from editor and tests.</summary>
        public void RebuildVisual()
        {
            if (gameObject == null) return;

            var mf = GetOrAddComponent<MeshFilter>();
            var mr = GetOrAddComponent<MeshRenderer>();

            if (!string.Equals(_loadedPath, SpritePath, StringComparison.OrdinalIgnoreCase))
            {
                _tex = SpriteDrawUtil.TryLoadTexture(SpritePath);
                _loadedPath = SpritePath ?? "";
            }

            var (w, h) = LocalSize();
            float u0 = UVX, v0 = UVY, u1 = UVX + UVWidth, v1 = UVY + UVHeight;
            if ((Flip & SpriteFlip.FlipX) != 0) (u0, u1) = (u1, u0);
            if ((Flip & SpriteFlip.FlipY) != 0) (v0, v1) = (v1, v0);
            float z = SortingOrder * 0.001f;

            string sig = $"{w:0.####}|{h:0.####}|{u0:0.####}|{v0:0.####}|{u1:0.####}|{v1:0.####}|{z:0.####}|{SpritePath}|{Color}|{Opacity:0.###}";
            if (sig == _sig && mf.Mesh != null && mf.Mesh.UVs != null) return;
            _sig = sig;

            mf.Mesh = Mesh.CreateQuadXY(w, h, u0, v0, u1, v1, z);
            var mat = SpriteDrawUtil.MakeSpriteMaterial(_tex, SpritePath, Color, Opacity);
            SpriteDrawUtil.ApplyRenderer(mr, mat, Color, Opacity);
        }

        (float w, float h) LocalSize()
        {
            float ppu = PixelsPerUnit <= 0.001f ? 100f : PixelsPerUnit;
            float pxW = _tex != null ? _tex.Width * Math.Max(0.001f, UVWidth) : 100f * Math.Max(0.001f, UVWidth);
            float pxH = _tex != null ? _tex.Height * Math.Max(0.001f, UVHeight) : 100f * Math.Max(0.001f, UVHeight);
            return (pxW / ppu, pxH / ppu);
        }

        void FaceCamera()
        {
            Camera? cam = null;
            foreach (var root in SceneService.Root)
            {
                cam = FindMainCamera(root);
                if (cam != null) break;
            }
            if (cam?.gameObject == null || Transform == null) return;
            var c = cam.gameObject.Transform.Position;
            var p = Transform.Position;
            float dx = (float)(c.X - p.X);
            float dz = (float)(c.Z - p.Z);
            if (dx * dx + dz * dz < 1e-8f) return;
            float yaw = MathF.Atan2(dx, dz) * (180f / MathF.PI);
            Transform.Rotation = new Vector3(Transform.Rotation.X, yaw, Transform.Rotation.Z);
        }

        static Camera? FindMainCamera(GameObject go)
        {
            if (!go.Enabled) return null;
            foreach (var b in go.Behaviors)
                if (b is Camera c && c.Enabled && c.IsMain) return c;
            foreach (var ch in go.Children)
            {
                var found = FindMainCamera(ch);
                if (found != null) return found;
            }
            return null;
        }
    }

    /// <summary>
    /// Sprite animation component — plays frame-by-frame animation from a spritesheet.
    /// Drives a SpriteRenderer's UV region over time.
    /// </summary>
    [ComponentCategory("2D")]
    [Require(typeof(SpriteRenderer))]
    public sealed class SpriteAnimator : Behavior
    {
        public sealed class SpriteClip
        {
            public string Name { get; set; } = "";
            public int StartFrame { get; set; }
            public int FrameCount { get; set; }
            public float FrameRate { get; set; } = 12f;
            public bool Loop { get; set; } = true;
        }

        [Persist] public int Columns { get; set; } = 1;
        [Persist] public int Rows { get; set; } = 1;
        [Persist] public float FrameRate { get; set; } = 12f;
        [Persist] public int TotalFrames { get; set; } = 1;
        [Persist] public bool Loop { get; set; } = true;
        [Persist] public bool PlayOnAwake { get; set; } = true;
        [Persist] public string ClipsJson { get; set; } = "[]";

        private readonly Dictionary<string, SpriteClip> _clips = new();
        private float _timer;
        private int _currentFrame;
        private bool _playing;
        private SpriteClip? _currentClip;

        public int CurrentFrame => _currentFrame;
        public bool IsPlaying => _playing;

        public IReadOnlyList<SpriteClip> GetClips()
        {
            EnsureClipsLoaded();
            return new List<SpriteClip>(_clips.Values);
        }

        public void AddClip(string name, int startFrame, int frameCount, float fps = 12f, bool loop = true)
        {
            EnsureClipsLoaded();
            _clips[name] = new SpriteClip
            {
                Name = name,
                StartFrame = startFrame,
                FrameCount = frameCount,
                FrameRate = fps,
                Loop = loop
            };
            WriteClipsJson();
        }

        void EnsureClipsLoaded()
        {
            if (_clips.Count > 0) return;
            if (string.IsNullOrWhiteSpace(ClipsJson) || ClipsJson == "[]") return;
            try
            {
                var list = System.Text.Json.JsonSerializer.Deserialize<List<SpriteClip>>(ClipsJson);
                if (list == null) return;
                foreach (var c in list)
                    if (!string.IsNullOrWhiteSpace(c.Name))
                        _clips[c.Name] = c;
            }
            catch { }
        }

        void WriteClipsJson()
        {
            ClipsJson = System.Text.Json.JsonSerializer.Serialize(new List<SpriteClip>(_clips.Values));
        }

        public override void PostDeserialize()
        {
            _clips.Clear();
            EnsureClipsLoaded();
        }

        public void Play(string clipName)
        {
            EnsureClipsLoaded();
            if (_clips.TryGetValue(clipName, out var clip))
            {
                _currentClip = clip;
                _currentFrame = clip.StartFrame;
                _timer = 0f;
                _playing = true;
            }
        }

        public void Play()
        {
            _currentClip = null;
            _currentFrame = 0;
            _timer = 0f;
            _playing = true;
        }

        public void Stop() => _playing = false;
        public void Pause() => _playing = false;
        public void Resume() => _playing = true;

        public override void Start()
        {
            if (!PlayOnAwake) return;
            EnsureClipsLoaded();
            if (_clips.Count > 0)
            {
                foreach (var clip in _clips.Values)
                {
                    Play(clip.Name);
                    return;
                }
            }
            Play();
        }

        public override void Update()
        {
            if (!_playing) return;
            EnsureClipsLoaded();

            float fps = _currentClip?.FrameRate ?? FrameRate;
            bool loop = _currentClip?.Loop ?? Loop;
            int startFrame = _currentClip?.StartFrame ?? 0;
            int frameCount = _currentClip?.FrameCount ?? TotalFrames;

            if (fps <= 0 || frameCount <= 0) return;

            _timer += Time.deltaTime;
            float frameDuration = 1f / fps;

            if (_timer >= frameDuration)
            {
                _timer -= frameDuration;
                int localFrame = _currentFrame - startFrame;
                localFrame++;

                if (localFrame >= frameCount)
                {
                    if (loop)
                        localFrame = 0;
                    else
                    {
                        localFrame = frameCount - 1;
                        _playing = false;
                    }
                }

                _currentFrame = startFrame + localFrame;
            }

            var sr = GetComponent<SpriteRenderer>();
            if (sr != null && Columns > 0 && Rows > 0)
            {
                int col = _currentFrame % Columns;
                int row = _currentFrame / Columns;
                sr.SetSpriteFromGrid(col, row, Columns, Rows);
            }
        }
    }
}
