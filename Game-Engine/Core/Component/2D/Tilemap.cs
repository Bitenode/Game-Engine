#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Avalonia.Media;
using SN = System.Numerics;

namespace Game_Engine.Core.Component
{
    /// <summary>
    /// A single tile in a tilemap.
    /// </summary>
    public struct TileData
    {
        /// <summary>Tile ID (-1 = empty/no tile).</summary>
        public int TileId;

        /// <summary>Tile color tint.</summary>
        public Color Color;

        /// <summary>Flip flags.</summary>
        public SpriteFlip Flip;

        /// <summary>Rotation in 90-degree increments (0, 1, 2, 3).</summary>
        public byte Rotation;

        /// <summary>Custom collision flag.</summary>
        public bool HasCollision;

        public static TileData Empty => new() { TileId = -1, Color = Colors.White };
    }

    /// <summary>
    /// Tileset — defines how tile IDs map to sprite atlas UV regions.
    /// </summary>
    public sealed class Tileset
    {
        public string Name { get; set; } = "Tileset";
        public string TexturePath { get; set; } = "";
        public int TileWidth { get; set; } = 32;
        public int TileHeight { get; set; } = 32;
        public int Columns { get; set; } = 16;
        public int Rows { get; set; } = 16;
        public int Spacing { get; set; } = 0;   // Pixels between tiles
        public int Margin { get; set; } = 0;     // Pixels around the edge

        /// <summary>Get the UV region for a tile ID.</summary>
        public (float uvX, float uvY, float uvW, float uvH) GetTileUV(int tileId)
        {
            if (tileId < 0 || Columns <= 0 || Rows <= 0) return (0, 0, 0, 0);

            int col = tileId % Columns;
            int row = tileId / Columns;

            float texW = Columns * TileWidth + (Columns - 1) * Spacing + 2 * Margin;
            float texH = Rows * TileHeight + (Rows - 1) * Spacing + 2 * Margin;

            float uvX = (Margin + col * (TileWidth + Spacing)) / texW;
            float uvY = (Margin + row * (TileHeight + Spacing)) / texH;
            float uvW = TileWidth / texW;
            float uvH = TileHeight / texH;

            return (uvX, uvY, uvW, uvH);
        }

        /// <summary>Total number of tiles in this tileset.</summary>
        public int TileCount => Columns * Rows;
    }

    /// <summary>
    /// Tilemap component — renders a grid of 2D tiles for level design.
    /// Supports multiple layers, auto-tiling, and collision generation.
    /// Uses a sparse representation (only stores non-empty tiles).
    /// </summary>
    [ComponentCategory("2D")]
    [Require(typeof(MeshFilter), typeof(MeshRenderer))]
    public sealed class Tilemap : Behavior
    {
        // ── Configuration ──
        /// <summary>Width of each cell in world units.</summary>
        [Persist] public float CellSize { get; set; } = 1f;

        /// <summary>Grid width in cells.</summary>
        [Persist] public int Width { get; set; } = 32;

        /// <summary>Grid height in cells.</summary>
        [Persist] public int Height { get; set; } = 32;

        /// <summary>Sorting layer name.</summary>
        [Persist] public string SortingLayer { get; set; } = "Default";

        /// <summary>Sorting order within the layer.</summary>
        [Persist] public int SortingOrder { get; set; } = 0;

        /// <summary>Path to the tileset texture.</summary>
        [Persist] public string TilesetPath { get; set; } = "";

        /// <summary>Number of tile columns in the tileset texture.</summary>
        [Persist] public int TilesetColumns { get; set; } = 16;

        /// <summary>Number of tile rows in the tileset texture.</summary>
        [Persist] public int TilesetRows { get; set; } = 16;

        /// <summary>Tint color for the entire tilemap.</summary>
        [Persist] public Color TintColor { get; set; } = Colors.White;

        /// <summary>
        /// Compact tile payload for scene save/load: <c>x,y,id,r,g,b,a,flip,rot,col;</c> records.
        /// </summary>
        [Persist] public string TilesData { get; set; } = "";

        // ── Tile data (sparse storage) ──
        private readonly Dictionary<(int x, int y), TileData> _tiles = new();
        bool _meshDirty = true;
        Texture2D? _tex;
        string _loadedPath = "";

        /// <summary>Tileset associated with this tilemap.</summary>
        public Tileset? Tileset { get; set; }

        // ── Static registry ──
        private static readonly List<Tilemap> _all = new(16);
        public static IReadOnlyList<Tilemap> All => _all;

        public override void OnEnable()
        {
            base.OnEnable();
            if (!_all.Contains(this)) _all.Add(this);
            if (_tiles.Count == 0 && !string.IsNullOrWhiteSpace(TilesData))
                DecodeTiles(TilesData);
            _meshDirty = true;
            RebuildMesh();
        }

        public override void OnDisable()
        {
            _all.Remove(this);
            base.OnDisable();
        }

        public override void PostDeserialize()
        {
            DecodeTiles(TilesData);
            _meshDirty = true;
            RebuildMesh();
        }

        public override void LateUpdate()
        {
            if (_meshDirty) RebuildMesh();
        }

        // ── Tile operations ──

        /// <summary>Set a tile at the given grid position.</summary>
        public void SetTile(int x, int y, int tileId, Color? color = null, bool collision = false)
        {
            if (x < 0 || x >= Width || y < 0 || y >= Height) return;
            _tiles[(x, y)] = new TileData
            {
                TileId = tileId,
                Color = color ?? Colors.White,
                HasCollision = collision
            };
            MarkDirty();
        }

        /// <summary>Get the tile at the given grid position.</summary>
        public TileData GetTile(int x, int y)
        {
            return _tiles.TryGetValue((x, y), out var tile) ? tile : TileData.Empty;
        }

        /// <summary>True when a non-empty tile is stored at the given grid position.</summary>
        public bool TryGetTile(int x, int y, out TileData tile)
            => _tiles.TryGetValue((x, y), out tile) && tile.TileId >= 0;

        /// <summary>True when the cell lies inside <see cref="Width"/> × <see cref="Height"/>.</summary>
        public bool InBounds(int x, int y) => x >= 0 && x < Width && y >= 0 && y < Height;

        /// <summary>
        /// Apply many cell edits with a single re-encode. A null (or negative id) entry clears the cell;
        /// sets outside the grid bounds are ignored, clears always apply.
        /// </summary>
        public void ApplyTiles(IEnumerable<(int x, int y, TileData? tile)> changes)
        {
            bool any = false;
            foreach (var (x, y, tile) in changes)
            {
                if (tile is not { TileId: >= 0 } t)
                {
                    any |= _tiles.Remove((x, y));
                    continue;
                }
                if (!InBounds(x, y)) continue;
                _tiles[(x, y)] = t;
                any = true;
            }
            if (any) MarkDirty();
        }

        /// <summary>Remove (clear) a tile at the given grid position.</summary>
        public void ClearTile(int x, int y)
        {
            if (_tiles.Remove((x, y)))
                MarkDirty();
        }

        /// <summary>Clear all tiles.</summary>
        public void ClearAll()
        {
            _tiles.Clear();
            MarkDirty();
        }

        /// <summary>Get all non-empty tile positions.</summary>
        public IEnumerable<(int x, int y, TileData tile)> GetAllTiles()
        {
            foreach (var ((x, y), tile) in _tiles)
                yield return (x, y, tile);
        }

        /// <summary>Number of non-empty tiles.</summary>
        public int TileCount => _tiles.Count;

        /// <summary>Convert a grid position to world space.</summary>
        public Vector3 GridToWorld(int gridX, int gridY)
        {
            var pos = Transform.Position;
            return new Vector3(
                pos.X + gridX * CellSize,
                pos.Y + gridY * CellSize,
                pos.Z);
        }

        /// <summary>Convert a world position to the nearest grid cell.</summary>
        public (int x, int y) WorldToGrid(float worldX, float worldY)
        {
            var pos = Transform.Position;
            int gx = (int)MathF.Floor((worldX - (float)pos.X) / CellSize);
            int gy = (int)MathF.Floor((worldY - (float)pos.Y) / CellSize);
            return (gx, gy);
        }

        /// <summary>Check if a grid position has a collision tile.</summary>
        public bool HasCollisionAt(int x, int y)
        {
            return _tiles.TryGetValue((x, y), out var tile) && tile.HasCollision;
        }

        /// <summary>
        /// Fill a rectangular region with the same tile.
        /// </summary>
        public void FillRect(int x, int y, int width, int height, int tileId, bool collision = false)
        {
            for (int dy = 0; dy < height; dy++)
                for (int dx = 0; dx < width; dx++)
                    SetTile(x + dx, y + dy, tileId, collision: collision);
        }

        /// <summary>
        /// Check for collision with a world-space AABB (for 2D physics).
        /// Returns true if any collision tile overlaps the given bounds.
        /// </summary>
        public bool CheckCollision(float minX, float minY, float maxX, float maxY)
        {
            var (gMinX, gMinY) = WorldToGrid(minX, minY);
            var (gMaxX, gMaxY) = WorldToGrid(maxX, maxY);

            for (int gy = gMinY; gy <= gMaxY; gy++)
                for (int gx = gMinX; gx <= gMaxX; gx++)
                    if (HasCollisionAt(gx, gy)) return true;

            return false;
        }

        void MarkDirty()
        {
            _meshDirty = true;
            TilesData = EncodeTiles();
        }

        string EncodeTiles()
        {
            if (_tiles.Count == 0) return "";
            var sb = new StringBuilder(_tiles.Count * 24);
            foreach (var ((x, y), t) in _tiles)
            {
                if (t.TileId < 0) continue;
                sb.Append(x).Append(',').Append(y).Append(',').Append(t.TileId).Append(',')
                    .Append(t.Color.R).Append(',').Append(t.Color.G).Append(',').Append(t.Color.B).Append(',')
                    .Append(t.Color.A).Append(',').Append((int)t.Flip).Append(',').Append(t.Rotation).Append(',')
                    .Append(t.HasCollision ? 1 : 0).Append(';');
            }
            return sb.ToString();
        }

        void DecodeTiles(string? data)
        {
            _tiles.Clear();
            if (string.IsNullOrWhiteSpace(data)) return;
            var recs = data.Split(';', StringSplitOptions.RemoveEmptyEntries);
            foreach (var rec in recs)
            {
                var p = rec.Split(',');
                if (p.Length < 10) continue;
                if (!int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x)) continue;
                if (!int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y)) continue;
                if (!int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) continue;
                byte r = ParseByte(p[3]), g = ParseByte(p[4]), b = ParseByte(p[5]), a = ParseByte(p[6]);
                int flip = 0; byte rot = 0; int col = 0;
                int.TryParse(p[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out flip);
                byte.TryParse(p[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out rot);
                int.TryParse(p[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out col);
                _tiles[(x, y)] = new TileData
                {
                    TileId = id,
                    Color = Color.FromArgb(a, r, g, b),
                    Flip = (SpriteFlip)flip,
                    Rotation = rot,
                    HasCollision = col != 0
                };
            }
        }

        static byte ParseByte(string s)
            => byte.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (byte)255;

        /// <summary>Rebuild the combined XY mesh from non-empty tiles.</summary>
        public void RebuildMesh()
        {
            _meshDirty = false;
            if (gameObject == null) return;

            var mf = GetOrAddComponent<MeshFilter>();
            var mr = GetOrAddComponent<MeshRenderer>();

            if (!string.Equals(_loadedPath, TilesetPath, StringComparison.OrdinalIgnoreCase))
            {
                _tex = SpriteDrawUtil.TryLoadTexture(TilesetPath);
                _loadedPath = TilesetPath ?? "";
            }

            int cols = Math.Max(1, Tileset?.Columns ?? TilesetColumns);
            int rows = Math.Max(1, Tileset?.Rows ?? TilesetRows);
            float cell = CellSize <= 0.001f ? 1f : CellSize;
            float z = SortingOrder * 0.001f;

            int count = 0;
            foreach (var kv in _tiles)
                if (kv.Value.TileId >= 0) count++;

            if (count == 0)
            {
                mf.Mesh = Mesh.CreateQuadXY(0.001f, 0.001f);
                var emptyMat = SpriteDrawUtil.MakeSpriteMaterial(_tex, TilesetPath, TintColor, 0f);
                SpriteDrawUtil.ApplyRenderer(mr, emptyMat, TintColor, 0f);
                return;
            }

            var verts = new SN.Vector3[count * 4];
            var uvs = new SN.Vector2[count * 4];
            var norms = new SN.Vector3[count * 4];
            var tris = new int[count * 6];
            int qi = 0;
            foreach (var ((x, y), tile) in _tiles)
            {
                if (tile.TileId < 0) continue;
                float u0, v0, uw, uh;
                if (Tileset != null)
                    (u0, v0, uw, uh) = Tileset.GetTileUV(tile.TileId);
                else
                {
                    int col = tile.TileId % cols;
                    int row = tile.TileId / cols;
                    uw = 1f / cols;
                    uh = 1f / rows;
                    u0 = col * uw;
                    v0 = row * uh;
                }
                float u1 = u0 + uw, v1 = v0 + uh;
                if ((tile.Flip & SpriteFlip.FlipX) != 0) (u0, u1) = (u1, u0);
                if ((tile.Flip & SpriteFlip.FlipY) != 0) (v0, v1) = (v1, v0);

                float x0 = x * cell, y0 = y * cell, x1 = x0 + cell, y1 = y0 + cell;
                int v = qi * 4;
                verts[v + 0] = new SN.Vector3(x0, y0, z);
                verts[v + 1] = new SN.Vector3(x1, y0, z);
                verts[v + 2] = new SN.Vector3(x1, y1, z);
                verts[v + 3] = new SN.Vector3(x0, y1, z);
                uvs[v + 0] = new SN.Vector2(u0, v0);
                uvs[v + 1] = new SN.Vector2(u1, v0);
                uvs[v + 2] = new SN.Vector2(u1, v1);
                uvs[v + 3] = new SN.Vector2(u0, v1);
                norms[v + 0] = norms[v + 1] = norms[v + 2] = norms[v + 3] = new SN.Vector3(0, 0, 1);
                int t = qi * 6;
                tris[t + 0] = v; tris[t + 1] = v + 1; tris[t + 2] = v + 2;
                tris[t + 3] = v; tris[t + 4] = v + 2; tris[t + 5] = v + 3;
                qi++;
            }

            int[] lines = Array.Empty<int>();
            mf.Mesh = new Mesh(verts, lines, tris)
            {
                Kind = MeshKind.Generic,
                UVs = uvs,
                Normals = norms
            };
            mf.Mesh.EnsureLineIndices();
            var mat = SpriteDrawUtil.MakeSpriteMaterial(_tex, TilesetPath, TintColor, 1f);
            SpriteDrawUtil.ApplyRenderer(mr, mat, TintColor, 1f);
        }
    }
}
