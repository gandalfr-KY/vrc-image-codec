// Copyright (c) 2001-2016, Alliance for Open Media. All rights reserved.
// Restricted still-image decoder; AOM range arithmetic, BSD-2-Clause + PATENTS.
// The top rows hold CDFs, the range cursor and a ring of neighbour contexts.
// One instanced draw scatters both state changes and coefficient packets. Only
// state rows are copied between checkpoints. Packet halves survive in place.
Shader "VrcImageCodec/AV1 Decode"{
SubShader{Cull Off ZWrite Off ZTest Always
CGINCLUDE

#include "CodecCommon.hlsl"
#include "UnityCG.cginc"
Texture2D<float4> _Bytes, _Initial, _State;
int _ChunkStart, _OutputHeight, _StateRows;
int _Start, _End, _Cols, _Rows, _Qctx, _Subsampled, _DisableCdf;
static uint difference, range;
static int at, rangeCount, cols, rows, qctx;
static bool valid, subsampleChroma, disableCdfUpdate;
static int keys[256], counts[256];
static int4 models[1024];

static int values[64];
static int wantedBlock;
static int4 lumaMode, chromaMode;
static int coefficients[192];
static int4 metaA[16], metaB[16];
static const int locations[25] = {0,  1,  6, 6,  21, 1,  6,  6,  21, 21, 6,  6, 21,
                                  21, 21, 6, 21, 21, 21, 21, 21, 21, 21, 21, 21};
uint ByteAt(int index)
{
    int pixel = index / 4;
    uint4 b = (uint4)round(_Bytes.Load(int3(pixel % 1024, pixel / 1024, 0)) * 255);
    return b[index % 4];
}
void Refill()
{
    int shift = 8 - rangeCount;
    [loop] while (shift >= 0 && at < _End)
    {
        difference ^= ByteAt(at++) << shift;
        rangeCount += 8;
        shift -= 8;
    }
    // The arithmetic reader can consume fourteen virtual look-ahead bits.
    // Retain the signed count so the final pass can check the tile stop bit.
    if (rangeCount < -14) valid = false;
}
void NormalizeRange()
{
    if (range == 0)
    {
        valid = false;
        return;
    }
    if (range >= 32768) return;
    int shift = 15 - firstbithigh(range);
    rangeCount -= shift;
    difference = ((difference + 1) << shift) - 1;
    range <<= shift;
    if (rangeCount < 0) Refill();
}
float4 StateCell(int index)
{
    return _State.Load(int3(index % 1024, index / 1024, 0));
}
int ModelSlot(int context)
{
    int slot = (int)((uint)context * 2654435761u) & 255;
    [loop] for (int probe = 0; probe < 256; probe++)
    {
        if (keys[slot] == context + 1) return slot;
        if (keys[slot] == 0)
        {
            keys[slot] = context + 1;
            [unroll] for (int j = 0; j < 4; j++) models[slot * 4 + j] = (int4)StateCell(context * 4 + j);
            counts[slot] = models[slot * 4 + 3].w;
            return slot;
        }
        slot = (slot + 1) & 255;
    }
    valid = false;
    return 0;
}
// A chunk is an aligned 4x4 square in Morton order. Its top and left
// neighbours are already local unless the edge crosses a chunk boundary.
int MetaAddress(int block)
{
    // A superblock row spans eight block rows. Retain one extra row for top references.
    return 16386 + (block % (cols * 9)) * 2;
}
int LocalSlot(int bx, int by) { return (by & 3) * 4 + (bx & 3); }
int4 Neighbour(int bx, int by, bool above, int part)
{
    if (above ? by == 0 : bx == 0) return 0;
    bool local = ((above ? by : bx) & 3) != 0;
    int x = bx - (above ? 0 : 1), y = by - (above ? 1 : 0);
    if (!local) return (int4)StateCell(MetaAddress(y * cols + x) + part);
    int slot = LocalSlot(x, y);
    return part == 0 ? metaA[slot] : metaB[slot];
}
int Cdf(int slot, int j)
{
    int4 value = models[slot * 4 + j / 4];
    return value[j % 4];
}
int Probability(int slot, int symbol)
{
    return (symbol == 9 ? 32768 : Cdf(slot, symbol)) - (symbol == 0 ? 0 : Cdf(slot, symbol - 1));
}
int ReadAdaptive(int context, int length)
{
    int slot = ModelSlot(context);
    uint previous = range, next = range, code = difference >> 16;
    int symbol = 0;
    [loop] for (; symbol <= length; symbol++)
    {
        previous = next;
        next = symbol == length ? 0
                                : ((range >> 8) * (uint)((32768 - Cdf(slot, symbol)) >> 6) >> 1) +
                                      (uint)(4 * (length - symbol));
        if (code >= next) break;
    }
    difference -= next << 16;
    range = previous - next;
    NormalizeRange();
    if (!disableCdfUpdate)
    {
        int rate = 4 + (counts[slot] >> 4) + (length > 2 ? 1 : 0);
        // All coefficient CDFs fit in one vector. Larger alphabets update
        // up to four groups. Lanes beyond the last threshold are never read.
        [loop] for (int j = 0; j < length; j += 4)
        {
            int index = slot * 4 + j / 4;
            int4 p = models[index];
            models[index] = j + int4(0, 1, 2, 3) < symbol
                                ? p - (p >> rate) : p + ((32768 - p) >> rate);
        }
        counts[slot] = min(counts[slot] + 1, 32);
    }
    return symbol;
}
int Bit(int p)
{
    uint split = ((range >> 8) * (uint)((32768 - p) >> 6) >> 1) + 4, threshold = split << 16;
    int value = difference >= threshold ? 0 : 1;
    if (value == 0)
    {
        difference -= threshold;
        range -= split;
    }
    else
        range = split;
    NormalizeRange();
    return value;
}
static const int scan4[16] = {0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15};
static const int scan8[64] = {0,  1,  8,  16, 9,  2,  3,  10, 17, 24, 32, 25, 18, 11, 4,  5,
                              12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6,  7,  14, 21, 28,
                              35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
                              58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63};
static const int modeContexts[13] = {0, 1, 2, 3, 4, 4, 4, 4, 3, 0, 1, 2, 0};
int Scan(int k, int count)
{
    return count == 64 ? scan8[k] : scan4[k];
}
int Literal(int bits)
{
    int value = 0;
    for (int i = 0; i < bits; i++)
        value = (value << 1) | Bit(16384);
    return value;
}
int Golomb()
{
    int bits = 0;
    while (valid && Bit(16384) == 0)
    {
        if (++bits > 15)
        {
            valid = false;
            return 0;
        }
    }
    return (1 << bits) + Literal(bits) - 1;
}
void Partition(int bx, int by, int size)
{
    int context = (size == 16 ? 3 : size == 32 ? 39 : 75) + ((bx > 0 ? 2 : 0) + (by > 0 ? 1 : 0)) * 9;
    bool subRows = by * 2 + size / 8 < rows * 2, subCols = bx * 2 + size / 8 < cols * 2;
    if (subRows && subCols)
    {
        if (ReadAdaptive(context, 9) != 3) valid = false;
        return;
    }
    int slot = ModelSlot(context), p = 0;
    if (subCols)
    {
        p = Probability(slot, 2) + Probability(slot, 3) + Probability(slot, 4) + Probability(slot, 6) +
            Probability(slot, 7) + Probability(slot, 9);
        if (Bit(32768 - p) != 1) valid = false;
        return;
    }
    if (subRows)
    {
        p = Probability(slot, 1) + Probability(slot, 3) + Probability(slot, 4) + Probability(slot, 5) +
            Probability(slot, 6) + Probability(slot, 8);
        if (Bit(32768 - p) != 1) valid = false;
    }
}
void Partition8()
{
    if (ReadAdaptive(0, 3) != 0) valid = false;
}
void PredictionModes(int block, int slot, int above, int left)
{
    int prediction = ReadAdaptive(3300 + (modeContexts[above] * 5 + modeContexts[left]) * 12, 12);
    int delta = 3;
    if (prediction >= 1 && prediction <= 8) delta = ReadAdaptive(3210 + (prediction - 1) * 6, 6);
    if (prediction == 7)
    {
        valid = false;
        return;
    }
    metaA[slot].x = prediction;
    if (block == wantedBlock) lumaMode = int4(prediction, delta, 0, metaA[slot].y);
    int uv = ReadAdaptive(2928 + prediction * 13, 13), au = 0, av = 0;
    if (uv >= 1 && uv <= 8)
        if (ReadAdaptive(3210 + (uv - 1) * 6, 6) != 3) valid = false;
    if (uv == 13)
    {
        int joint = ReadAdaptive(3109 + 0, 7) + 1, su = joint / 3, sv = joint % 3;
        if (su != 0) au = (ReadAdaptive(3116 + ((su - 1) * 3 + sv) * 15, 15) + 1) * (su == 1 ? -1 : 1);
        if (sv != 0) av = (ReadAdaptive(3116 + ((sv - 1) * 3 + su) * 15, 15) + 1) * (sv == 1 ? -1 : 1);
    }
    if (uv >= 3 && uv <= 8)
    {
        valid = false;
        return;
    }
    if (!subsampleChroma && uv != 0)
    {
        valid = false;
        return;
    }
    if (block == wantedBlock) chromaMode = int4(au + 16, av + 16, uv, 0);
}
void Plane(int block, int slot, int plane, int4 above, int4 left, int4 aboveB, int4 leftB)
{
    bool large = plane == 0 || !subsampleChroma;
    int tx = large ? 1 : 0, pt = plane == 0 ? 0 : 1;
    int total = large ? 64 : 16, n = large ? 8 : 4;
    int zeroContext = plane == 0 ? 0 : 7 + above[plane + 1] + left[plane + 1];
    if (ReadAdaptive(164 + (qctx * 2 + tx) * 13 + zeroContext, 1) != 0) return;
    if (plane == 0)
    {
        int type = ReadAdaptive(112 + metaA[slot].x * 4, 4);
        if (block == wantedBlock)
            lumaMode.z = type == 0 ? 4 : type == 1 ? 0 : type == 2 ? 3 : type == 3 ? 1 : 2;
    }
    else if (plane == 1) metaA[slot].z = 1;
    else metaA[slot].w = 1;
    [loop] for (int i = 0; i < total; i++) values[i] = 0;
    int eobClass;
    if (large)
        eobClass = ReadAdaptive(268 + (qctx * 2 + pt) * 6, 6);
    else
        eobClass = ReadAdaptive(316 + (qctx * 2 + pt) * 4, 4);
    int eob = eobClass == 0 ? 1 : eobClass == 1 ? 2 : (1 << (eobClass - 1)) + 1;
    if (eobClass > 1)
    {
        int shift = eobClass - 2;
        int high = ReadAdaptive((large ? 348 : 388) +
                                    (qctx * 2 + pt) * (large ? 5 : 3) + shift,
                                1);
        int low = Literal(shift);
        eob += (high << shift) + low;
    }
    int family = (qctx * 2 + tx) * 2 + pt;
    for (int k = eob - 1; k >= 0 && valid; k--)
    {
        int loc = Scan(k, total), row = loc / n, col = loc % n, mag = 0, brMag = 0;
        if (col + 1 < n)
        {
            int c = values[loc + 1];
            mag += min(c, 3);
            brMag += min(c, 15);
        }
        if (row + 1 < n)
        {
            int c = values[loc + n];
            mag += min(c, 3);
            brMag += min(c, 15);
        }
        if (row + 1 < n && col + 1 < n)
        {
            int c = values[loc + n + 1];
            mag += min(c, 3);
            brMag += min(c, 15);
        }
        if (col + 2 < n) mag += min(values[loc + 2], 3);
        if (row + 2 < n) mag += min(values[loc + n * 2], 3);
        int value;
        if (k == eob - 1)
        {
            int ctx = k == 0 ? 0 : k <= total / 8 ? 1 : k <= total / 4 ? 2 : 3;
            value = ReadAdaptive(412 + family * 4 + ctx, 2) + 1;
        }
        else
        {
            int ctx = loc == 0 ? 0 : min((mag + 1) / 2, 4) + locations[min(row, 4) * 5 + min(col, 4)];
            value = ReadAdaptive(540 + family * 26 + ctx, 3);
        }
        if (value > 2)
        {
            int ctx = min((brMag + 1) / 2, 6) + (loc == 0 ? 0 : row < 2 && col < 2 ? 7 : 14);
            for (int j = 0; j < 4; j++)
            {
                int extra = ReadAdaptive(1788 + family * 21 + ctx, 3);
                value += extra;
                if (extra < 3) break;
            }
        }
        values[loc] = value;
    }
    for (int k = 0; k < eob && valid; k++)
    {
        int loc = Scan(k, total), value = values[loc], negative = 0;
        if (k == 0 && value != 0)
        {
            int net = aboveB[plane] + leftB[plane];
            negative = ReadAdaptive(2796 + (qctx * 2 + pt) * 3 + (net == 0 ? 0 : net < 0 ? 1 : 2), 1);
        }
        if (k > 0 && value != 0) negative = Bit(16384);
        if (value >= 15)
        {
            int extra = Golomb();
            value += extra;
            if (value > 32767)
            {
                valid = false;
                break;
            }
        }
        if (block == wantedBlock)
        {
            int offset = plane == 0 ? 0 : 64 + (plane - 1) * total;
            coefficients[offset + loc] = negative != 0 ? -value : value;
        }
        if (k == 0)
        {
            int sign = value == 0 ? 0 : negative != 0 ? -1 : 1;
            if (plane == 0) metaB[slot].x = sign;
            else if (plane == 1) metaB[slot].y = sign;
            else metaB[slot].z = sign;
        }
    }
}

int SpatialBlock(int index)
{
    int sb = index / 64, leaf = index % 64, sbCols = (cols + 7) / 8;
    int bx = (sb % sbCols) * 8 + (leaf & 1) + ((leaf >> 1) & 2) + ((leaf >> 2) & 4);
    int by = (sb / sbCols) * 8 + ((leaf >> 1) & 1) + ((leaf >> 2) & 2) + ((leaf >> 3) & 4);
    return bx < cols && by < rows ? by * cols + bx : -1;
}
void DecodeChunk(int last)
{
    cols = _Cols;
    rows = _Rows;
    qctx = _Qctx;
    subsampleChroma = _Subsampled != 0;
    disableCdfUpdate = _DisableCdf != 0;
    lumaMode = chromaMode = 0;
    if (wantedBlock >= 0)
    {
        [loop] for (int k = 0; k < (subsampleChroma ? 96 : 192); k++) coefficients[k] = 0;
    }
    [loop] for (int c = 0; c < 256; c++)
    {
        keys[c] = 0;
        counts[c] = 0;
    }
    float4 core = StateCell(16384), tail = StateCell(16385);
    difference = (uint)core.x | ((uint)core.y << 16);
    range = (uint)core.z;
    rangeCount = (int)core.w;
    at = (int)tail.x;
    valid = tail.y != 0;
    [loop] for (int index = _ChunkStart; index <= last && valid; index++)
    {
        int block = SpatialBlock(index);
        if (block < 0) continue;
        int bx = block % cols, by = block / cols, leaf = index % 64;
        if (leaf == 0) Partition(bx, by, 64);
        if (leaf % 16 == 0) Partition(bx, by, 32);
        if (leaf % 4 == 0) Partition(bx, by, 16);
        Partition8();
        int slot = LocalSlot(bx, by);
        int4 above = Neighbour(bx, by, true, 0), left = Neighbour(bx, by, false, 0);
        bool omitted = ReadAdaptive(3900 + above.y + left.y, 1) != 0;
        metaA[slot] = int4(0, omitted ? 1 : 0, 0, 0);
        metaB[slot] = 0;
        PredictionModes(block, slot, above.x, left.x);
        if (!omitted)
        {
            int4 aboveB = Neighbour(bx, by, true, 1), leftB = Neighbour(bx, by, false, 1);
            [loop] for (int plane = 0; plane < 3 && valid; plane++)
                Plane(block, slot, plane, above, left, aboveB, leftB);
        }
    }
}
struct StatePoint
{
    float4 pos : SV_Position;
    float4 value : TEXCOORD0;
};
// Restrict initialization and ping-pong copies to the live state, leaving
// previous chunks' packet rows intact in both render targets.
v2f_img StateVertex(appdata_img v)
{
    v2f_img o = vert_img(v);
    o.pos.y = o.pos.w - (o.pos.w - o.pos.y) * ((float)_StateRows / _OutputHeight);
    return o;
}
float4 Position(int index)
{
    return float4(((index % 1024) + .5) * 2 / 1024. - 1, 1 - ((index / 1024) + .5) * 2 / _OutputHeight, 0, 1);
}
float4 InitializeState(v2f_img i) : SV_Target
{
    int index = (int)i.pos.y * 1024 + (int)i.pos.x;
    if (index < 16384) return _Initial.Load(int3(index % 1024, index / 1024, 0));
    if (index == 16384 || index == 16385)
    {
        at = _Start;
        range = 32768;
        difference = 0x7fffffff;
        rangeCount = -15;
        Refill();
        if (index == 16384) return float4(difference & 65535, difference >> 16, range, rangeCount);
        return float4(at, 1, 0, 0);
    }
    return 0;
}
// 8 instances cover the 256 model slots, one writes the cursor and neighbours,
// and 16 write packets. At most 128 * (position + data) = 1024 scalars per instance.
[maxvertexcount(128)][instance(25)]
void Decode(triangle v2f_img points[3], uint primitive : SV_PrimitiveID,
            uint instance : SV_GSInstanceID, inout PointStream<StatePoint> outputStream)
{
    if (primitive != 0) return;
    cols = _Cols;
    rows = _Rows;
    int last = _ChunkStart + (instance < 9 ? 15 : (int)instance - 9);
    wantedBlock = instance < 9 ? -1 : SpatialBlock(last);
    if (instance >= 9 && wantedBlock < 0) return;
    DecodeChunk(last);
    int stride = subsampleChroma ? 26 : 50;
    int count = instance < 8 ? 128 : instance == 8 ? 34 : stride;
    [loop] for (int j = 0; j < count; j++)
    {
        int target = -1;
        float4 value = 0;
        if (instance < 8)
        {
            int index = (int)instance * 128 + j, slot = index / 4, part = index % 4;
            if (keys[slot] != 0)
            {
                int4 model = models[index];
                if (part == 3) model.w = counts[slot];
                target = (keys[slot] - 1) * 4 + part;
                value = (float4)model;
            }
        }
        else if (instance == 8)
        {
            if (j == 0)
            {
                target = 16384;
                value = float4(difference & 65535, difference >> 16, range, rangeCount);
            }
            else if (j == 1)
            {
                target = 16385;
                value = float4(at, valid ? 1 : 0, 0, 0);
            }
            else if (valid)
            {
                int block = SpatialBlock(_ChunkStart + (j - 2) / 2);
                if (block >= 0)
                {
                    int slot = LocalSlot(block % cols, block / cols);
                    target = MetaAddress(block) + (j & 1);
                    value = (float4)((j & 1) == 0 ? metaA[slot] : metaB[slot]);
                }
            }
        }
        else if (valid)
        {
            // Consecutive Morton chunks alternate on bit 2 of block X.
            int x = wantedBlock % cols, y = wantedBlock / cols;
            int packet = (y * ((cols + 7) / 8) + x / 8) * 4 + (x & 3);
            target = _StateRows * 1024 + packet * stride + j;
            if (j == 0) value = (float4)lumaMode;
            else if (j == 1) value = (float4)chromaMode;
            else
            {
                int k = (j - 2) * 4;
                value = float4(coefficients[k], coefficients[k+1], coefficients[k+2], coefficients[k+3]);
            }
        }
        if (target >= 0)
        {
            StatePoint item;
            item.pos = Position(target);
            item.value = value;
            outputStream.Append(item);
        }
    }
}
float4 StoreState(StatePoint item) : SV_Target
{
    return item.value;
}
float4 ReadStatus(v2f_img i) : SV_Target
{
    float4 tail = StateCell(16385);
    int unused = 14 + (int)StateCell(16384).w;
    if (tail.y == 0 || (int)tail.x != _End || unused < 0 || unused > 7) return CodecBytes(1);
    uint marker = 1u << unused;
    return CodecBytes((ByteAt(_End - 1) & (2u * marker - 1u)) == marker ? 0 : 1);
}
float4 CopyState(v2f_img i) : SV_Target
{
    return StateCell((int)i.pos.y * 1024 + (int)i.pos.x);
}
ENDCG
Pass{CGPROGRAM
#pragma target 5.0
#pragma vertex StateVertex
#pragma fragment InitializeState
ENDCG}
Pass{CGPROGRAM
#pragma target 5.0
// FXC cannot optimize the dynamically indexed model cache feeding GS positions (X4580).
#pragma skip_optimizations d3d11
#pragma vertex vert_img
#pragma geometry Decode
#pragma fragment StoreState
ENDCG}
Pass{CGPROGRAM
#pragma target 5.0
#pragma vertex StateVertex
#pragma fragment CopyState
ENDCG}
Pass{CGPROGRAM
#pragma target 5.0
#pragma vertex vert_img
#pragma fragment ReadStatus
ENDCG}
}}
