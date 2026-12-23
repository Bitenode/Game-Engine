#pragma once

// Clustered point/spot lights (ClusteredLightSystem). One RGBA32F texture, width CLUSTER_TEX_WIDTH:
//   texels [0, lights*4)            light data (pos/range, color/intensity, dir/type, cosInner/cosOuter/shadowSlot/falloff)
//   texels [headerBase, +clusters)  (offset, count) per cluster
//   texels [indexBase, ...)         light indices, 4 per texel
// Cluster = (screen x, screen y, exponential view-depth slice); mirrored by ClusterGrid.

#define CLUSTER_TEX_WIDTH 1024

uniform sampler2D uClusterTex;
uniform vec4 uClusterDims;    // x, y, z cluster counts, w = max lights per cluster
uniform vec4 uClusterZ;       // slice scale, slice bias, near, far
uniform vec4 uClusterBases;   // light count, header base, index base
uniform vec2 uClusterScreen;  // render target size in pixels

vec4 ClusterTexel(int i)
{
    return texelFetch(uClusterTex, ivec2(i % CLUSTER_TEX_WIDTH, i / CLUSTER_TEX_WIDTH), 0);
}

// (first index, count) of the cluster containing fragment coordinate fragXY at positive view depth.
ivec2 ClusterLookup(vec2 fragXY, float viewDepth)
{
    vec2 uv = fragXY / uClusterScreen;
    int cx = clamp(int(uv.x * uClusterDims.x), 0, int(uClusterDims.x) - 1);
    int cy = clamp(int(uv.y * uClusterDims.y), 0, int(uClusterDims.y) - 1);
    int cz = viewDepth <= uClusterZ.z ? 0
           : clamp(int(floor(log(viewDepth) * uClusterZ.x + uClusterZ.y)), 0, int(uClusterDims.z) - 1);
    int c = (cz * int(uClusterDims.y) + cy) * int(uClusterDims.x) + cx;
    vec4 h = ClusterTexel(int(uClusterBases.y) + c);
    return ivec2(int(h.x + 0.5), int(h.y + 0.5));
}

int ClusterLightIndex(int listIndex)
{
    int i = int(uClusterBases.z) * 4 + listIndex;
    vec4 t = ClusterTexel(i / 4);
    int k = i - (i / 4) * 4;
    float v = k == 0 ? t.x : (k == 1 ? t.y : (k == 2 ? t.z : t.w));
    return int(v + 0.5);
}

void ClusterLightData(int li, out vec4 r0, out vec4 r1, out vec4 r2, out vec4 r3)
{
    int b = li * 4;
    r0 = ClusterTexel(b);
    r1 = ClusterTexel(b + 1);
    r2 = ClusterTexel(b + 2);
    r3 = ClusterTexel(b + 3);
}
