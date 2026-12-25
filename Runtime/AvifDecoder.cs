// Still-image AV1 decoding. Arithmetic, prediction and transforms derive from libaom, BSD-2-Clause + PATENTS.
using System;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.Rendering;
using VRC.SDKBase;
namespace VrcImageCodec
{
[AddComponentMenu("")]
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class AvifDecoder : UdonSharpBehaviour
{
    public byte[] inputAvif;
    public Material material;
    [HideInInspector]
    public Renderer materialSource;
    [HideInInspector]
    public Material entropyMaterial;
    [HideInInspector]
    public Texture2D initialCdf;
    public float frameBudgetMs = 2;
    public int diagonalsPerFrame = 8;
    [HideInInspector]
    public bool subsampleChroma = true;
    [HideInInspector]
    public RenderTexture resultTexture;
    [HideInInspector]
    public bool busy, complete, readbackPending;
    [HideInInspector]
    public string error = "";
    [HideInInspector]
    public int width, height, decodedBlocks;
    [HideInInspector]
    public float progress, elapsedSeconds, cpuSeconds, maxStepMs;
    private byte[] data, uploadBuffer;
    private byte[] statusReadback = new byte[4];
    private bool disableCdfUpdate;
    private int blockColumns, blockRows, decodedBlockCursor, blockLimit, stage, byteOffset, obuEnd, bitOffset,
        headerEnd, quantizerIndex, diagonal;
    private float startedAt;
    private bool ownsMaterials;
    private Texture2D upload;
    // Match Av1Decode.shader and the shared Av1Intra.shader pass order.
    private const int EntropyStage = 0, ReconstructionStage = 1, OutputStage = 2, IntraStage = 3;
    private const int InitializePass = 0, DecodePass = 1, CopyPass = 2, StatusPass = 3;
    private const int DirectionPass = 9, CommitPass = 10, ModesPass = 17, PredictPass = 18,
                      RgbPass = 19, RowsPass = 20;
    private const int IntraRgbPass = 21, DeblockPass = 22, IntraDirectionPass = 23, CdefPass = 24,
                      RestorePass = 25;
    private const int ChunkBlocks = 16;
    private int stateRows;
    private RenderTexture stateA, stateB, status, recon, predicted, mode, uvMode, inverseRows, output;
    private int[] dcQuant = AvifQuantization.CreateDcQuant(), acQuant = AvifQuantization.CreateAcQuant();

    public void BeginDecoding()
    {
        if (busy || readbackPending) return;
        CancelDecoding();
        busy = true;
        data = inputAvif;
        if (data == null || !material || !entropyMaterial || !materialSource || !initialCdf)
        {
            Fail(
                "AVIF decoding requires configured GPU materials/tables and a complete still-image payload.");
            return;
        }
        startedAt = Time.realtimeSinceStartup;
        if (Container()) BeginItem();
    }
    private void BeginItem()
    {
        if (!ReadProfile()) return;
        if (!ownsMaterials)
        {
            // Slot order matches ConfigureGpuDecoder: reconstruction, entropy.
            Material[] materials = materialSource.materials;
            material = materials[0];
            entropyMaterial = materials[1];
            ownsMaterials = true;
        }
        blockColumns = (codedWidth + 7) / 8;
        blockRows = (codedHeight + 7) / 8;
        if (!fixedProfile)
        {
            stage = IntraStage;
            BeginIntra();
            return;
        }
        int inputRows = CodecBuffers.ReusableRows(upload ? upload.height : 0, (data.Length + 4095) / 4096);
        if (!upload || upload.height != inputRows)
        {
            if (upload) Destroy(upload);
            upload = new Texture2D(1024, inputRows, TextureFormat.RGBA32, false, true);
            upload.filterMode = FilterMode.Point;
            upload.wrapMode = TextureWrapMode.Clamp;
        }
        int uploadBytes = upload.height * 4096;
        if (uploadBytes == data.Length)
            upload.LoadRawTextureData(data);
        else
        {
            if (uploadBuffer == null || uploadBuffer.Length != uploadBytes)
                uploadBuffer = new byte[uploadBytes];
            // All reads are bounded by the payload end, including after reuse for a smaller file.
            Array.Copy(data, uploadBuffer, data.Length);
            upload.LoadRawTextureData(uploadBuffer);
        }
        data = null;
        upload.Apply(false, false);
        // Copy only CDFs, cursor and nine rows of neighbour state per checkpoint.
        // The 4x4 Morton chunks alternate on bit 2 of X. Each atlas keeps one
        // half of the packets below the state: two mode cells and four coefficients per cell.
        stateRows = (4096 * 4 + 2 + blockColumns * 9 * 2 + 1023) / 1024;
        int packetColumns = ((blockColumns + 7) / 8) * 4;
        int packetPixels = packetColumns * blockRows * (subsampleChroma ? 26 : 50);
        int atlasHeight = stateRows + (packetPixels + 1023) / 1024;
        stateA = CodecBuffers.Surface(stateA, 1024, atlasHeight, RenderTextureFormat.ARGBFloat);
        stateB = CodecBuffers.Surface(stateB, 1024, atlasHeight, RenderTextureFormat.ARGBFloat);
        status = CodecBuffers.Surface(status, 1, 1, RenderTextureFormat.ARGB32);
        entropyMaterial.SetTexture("_Bytes", upload);
        entropyMaterial.SetTexture("_Initial", initialCdf);
        entropyMaterial.SetInt("_Start", bitOffset / 8);
        entropyMaterial.SetInt("_End", obuEnd);
        entropyMaterial.SetInt("_Cols", blockColumns);
        entropyMaterial.SetInt("_Rows", blockRows);
        entropyMaterial.SetInt("_Qctx", AvifQuantization.Context(quantizerIndex));
        entropyMaterial.SetInt("_Subsampled", subsampleChroma ? 1 : 0);
        entropyMaterial.SetInt("_DisableCdf", disableCdfUpdate ? 1 : 0);
        entropyMaterial.SetInt("_StateRows", stateRows);
        entropyMaterial.SetInt("_OutputHeight", atlasHeight);
        VRCGraphics.Blit(Texture2D.blackTexture, stateA, entropyMaterial, InitializePass);
        stage = EntropyStage;
        decodedBlockCursor = decodedBlocks = 0;
        blockLimit = ((blockColumns + 7) / 8) * ((blockRows + 7) / 8) * 64;
    }
    public void CancelDecoding()
    {
        busy = complete = false;
        error = "";
        progress = elapsedSeconds = cpuSeconds = maxStepMs = 0;
        resultTexture = null;
        data = null;
    }
    private void Update()
    {
        if (busy) StepDecoding();
    }
    public void StepDecoding()
    {
        if (!busy || readbackPending) return;
        float before = Time.realtimeSinceStartup;
        if (stage == IntraStage)
        {
            float until = before + Mathf.Max(.25f, frameBudgetMs) * .001f;
            do
            {
                IntraStep();
            } while (busy && tile < tileCount && Time.realtimeSinceStartup < until);
            if (busy && tile == tileCount) DisplayIntra();
            else if (busy) progress = (tile + (float)bitCount / (8 * (tileEnd[tile] - tileStart[tile]))) / tileCount;
        }
        else if (stage == EntropyStage)
        {
            float until = before + Mathf.Max(.25f, frameBudgetMs) * .001f;
            Texture blank = Texture2D.blackTexture;
            do
            {
                entropyMaterial.SetInt("_ChunkStart", decodedBlockCursor);
                entropyMaterial.SetTexture("_State", stateA);
                VRCGraphics.Blit(blank, stateB, entropyMaterial, CopyPass);
                VRCGraphics.Blit(blank, stateB, entropyMaterial, DecodePass);
                RenderTexture swap = stateA;
                stateA = stateB;
                stateB = swap;
                decodedBlockCursor += ChunkBlocks;
            } while (decodedBlockCursor < blockLimit && Time.realtimeSinceStartup < until);
            progress = .75f * decodedBlockCursor / blockLimit;
            if (decodedBlockCursor >= blockLimit)
            {
                entropyMaterial.SetTexture("_State", stateA);
                VRCGraphics.Blit(blank, status, entropyMaterial, StatusPass);
                readbackPending = true;
                VRCAsyncGPUReadback.Request(status, 0, TextureFormat.RGBA32, this);
            }
        }
        else
            Reconstruct();
        if (gridCols * gridRows > 1)
            progress = (tileIndex + (stage == OutputStage ? 1f : progress)) / (gridCols * gridRows);
        float work = Time.realtimeSinceStartup - before;
        cpuSeconds += work;
        maxStepMs = Mathf.Max(maxStepMs, work * 1000);
        elapsedSeconds = Time.realtimeSinceStartup - startedAt;
    }
    public override void OnAsyncGpuReadbackComplete(VRCAsyncGPUReadbackRequest request)
    {
        readbackPending = false;
        if (!busy) return;
        byte[] bytes = statusReadback;
        if (request.hasError || !request.TryGetData(bytes))
        {
            Fail("AVIF GPU readback failed.");
            return;
        }
        if (stage == OutputStage)
        {
            if (++tileIndex < gridCols * gridRows)
            {
                BeginItem();
                return;
            }
            resultTexture = output;
            busy = false;
            complete = true;
            progress = 1;
            elapsedSeconds = Time.realtimeSinceStartup - startedAt;
            return;
        }
        if (bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 0 || bytes[3] != 0)
        {
            // No AV1 sequence flag can guarantee a fixed partition tree. A
            // different encoder can use the same sequence tools. Retry once
            // with the full intra grammar, without publishing partial output.
            if (intraModels == null || intraModels.Length < 19029)
            {
                Fail("Invalid or unsupported AV1 entropy stream.");
                return;
            }
            data = inputAvif;
            SelectItem(tileItems[tileIndex]);
            if (!busy) return;
            stage = IntraStage;
            BeginIntra();
            return;
        }
        decodedBlocks = blockColumns * blockRows;
        BeginReconstruction();
    }
    private void Fail(string message)
    {
        if (!busy) return;
        busy = false;
        complete = false;
        error = message;
    }
    private bool Tag(int pos, string tag)
    {
        if (!busy || pos < 0 || pos > data.Length - 4) return false;
        for (int i = 0; i < 4; i++)
            if (data[pos + i] != tag[i]) return false;
        return true;
    }
    private int Byte()
    {
        if (!busy || byteOffset >= obuEnd)
        {
            Fail("Truncated AVIF payload.");
            return 0;
        }
        return data[byteOffset++];
    }
    private int Leb()
    {
        int value = 0;
        for (int i = 0; i < 8; i++)
        {
            int b = Byte();
            if (i < 4) value |= (b & 127) << (7 * i);
            else if ((b & 127) != 0) Fail("OBU size exceeds the AVIF file budget.");
            if (b < 128) return value;
        }
        Fail("Invalid OBU length.");
        return 0;
    }
    private int Bits(int count)
    {
        if (!busy || bitOffset + count > headerEnd * 8)
        {
            Fail("Truncated AV1 header.");
            return 0;
        }
        int value = 0;
        while (count > 0)
        {
            int available = 8 - (bitOffset & 7);
            int take = count < available ? count : available;
            int bits = data[bitOffset >> 3] >> (available - take);
            value = (value << take) | (bits & ((1 << take) - 1));
            bitOffset += take;
            count -= take;
        }
        return value;
    }
    // ISO BMFF cursor. Every read is constrained by its immediate parent, including
    // full boxes, variable-width iloc fields and large sizes. Item IDs are opaque bits.
    private const int MaxItems = 128, MaxProperties = 256, MaxExtents = 256;
    private int pos, limit, boxTag, boxEnd, boxesLeft, itemCount, propertyCount, extentCount;
    private int idat, idatEnd, primary, refBox, refEnd, infoBox, infoEnd, locBox, locEnd, propBox, propEnd;
    private int[] ids = new int[MaxItems], types = new int[MaxItems], firstExtent = new int[MaxItems],
        extentCounts = new int[MaxItems], associations = new int[MaxItems], associationEnds = new int[MaxItems],
        associationSizes = new int[MaxItems], extentStarts = new int[MaxExtents], lengths = new int[MaxExtents],
        propTags = new int[MaxProperties], propStarts = new int[MaxProperties], propEnds = new int[MaxProperties];
    private int[] tileItems = new int[64];
    private int gridCols, gridRows, gridWidth, gridHeight, tileIndex, tileWidth, tileHeight, codedWidth, codedHeight;
    private int viewX, viewY, stepXX, stepXY, stepYX, stepYY, imageWidth, imageHeight;
    private int nclx, gridColor, configuration, channels;
    private int Number(int count)
    {
        if (!busy || count < 0 || count > 8 || count > limit - pos)
        {
            Fail("Truncated AVIF box field.");
            return 0;
        }
        int value = 0;
        for (int i = count; i > 0; i--)
        {
            if (i > 4 && data[pos] != 0) Fail("AVIF offset exceeds the file budget.");
            value = (value << 8) | data[pos++];
        }
        return value;
    }
    private int Size(int count)
    {
        int value = Number(count);
        if (value < 0) Fail("Oversized AVIF length or count.");
        return value < 0 ? 0 : value;
    }
    private bool Box(int start, int end)
    {
        if (!busy || start == end) return false;
        if (--boxesLeft < 0 || start < 0 || start > end - 8)
        {
            Fail("Too many AVIF boxes or incomplete box header.");
            return false;
        }
        pos = start;
        limit = end;
        int size = Size(4);
        boxTag = pos;
        pos += 4;
        if (size == 1) size = Size(8);
        else if (size == 0) size = end - start;
        if (Tag(boxTag, "uuid")) pos += 16;
        if (!busy || size < pos - start || size > end - start)
        {
            Fail("Invalid AVIF box bounds.");
            return false;
        }
        boxEnd = limit = start + size;
        return true;
    }
    private int Version(int maxVersion)
    {
        int version = Number(1);
        Number(3);
        if (version > maxVersion) Fail("Unsupported AVIF full-box version.");
        return version;
    }
    private int FindItem(int id)
    {
        for (int i = 0; i < itemCount; i++)
            if (ids[i] == id) return i;
        Fail("AVIF reference to an undeclared item.");
        return 0;
    }
    private void ItemInfo()
    {
        pos = infoBox;
        limit = infoEnd;
        int version = Version(1);
        int count = Size(version == 0 ? 2 : 4);
        if (count < 1 || count > MaxItems)
        {
            Fail("AVIF needs 1 to 128 declared items.");
            return;
        }
        itemCount = 0;
        for (int at = pos; Box(at, infoEnd); at = boxEnd)
        {
            if (!Tag(boxTag, "infe") || itemCount >= count)
            {
                Fail("Invalid AVIF item info table.");
                return;
            }
            int v = Version(3);
            int id = Number(v == 3 ? 4 : 2);
            for (int i = 0; i < itemCount; i++)
                if (ids[i] == id) Fail("Duplicate AVIF item ID.");
            int protection = Number(2);
            ids[itemCount] = id;
            types[itemCount] = v >= 2 && protection == 0 && pos <= limit - 4 ? pos : 0;
            extentCounts[itemCount] = associations[itemCount] = 0;
            itemCount++;
        }
        if (itemCount != count) Fail("AVIF item count does not match iinf.");
        primary = FindItem(primary);
    }
    private void Locations()
    {
        pos = locBox;
        limit = locEnd;
        int version = Version(2);
        int sizes = Number(1), sizes2 = Number(1);
        int os = sizes >> 4, ls = sizes & 15, bs = sizes2 >> 4, ix = version == 0 ? 0 : sizes2 & 15;
        int count = Size(version == 2 ? 4 : 2);
        extentCount = 0;
        if (count > itemCount || os > 8 || ls > 8 || bs > 8 || ix > 8) Fail("Invalid AVIF iloc layout.");
        for (int i = 0; busy && i < count; i++)
        {
            int item = FindItem(Number(version == 2 ? 4 : 2));
            int method = version == 0 ? 0 : Number(2);
            int reference = Number(2);
            int origin = Size(bs), n = Number(2);
            if (extentCounts[item] != 0 || n == 0 || n > MaxExtents - extentCount)
            {
                Fail("Duplicate, empty or excessive AVIF extents.");
                return;
            }
            bool local = reference == 0 && (method == 0 || (method == 1 && idat != 0));
            int start = method == 1 ? idat : 0, end = method == 1 ? idatEnd : data.Length;
            firstExtent[item] = extentCount;
            extentCounts[item] = local ? n : -1;
            for (int j = 0; busy && j < n; j++)
            {
                if (ix != 0) Number(ix);
                int offset = Size(os), length = Size(ls);
                if (local && (origin > end - start || offset > end - start - origin ||
                              length > end - start - origin - offset))
                {
                    Fail("AVIF extent exceeds its data source.");
                    return;
                }
                extentStarts[extentCount] = start + origin + offset;
                lengths[extentCount++] = length == 0 ? end - start - origin - offset : length;
            }
        }
        if (pos != limit) Fail("Unexpected iloc trailing bytes.");
    }
    private void Properties()
    {
        propertyCount = 0;
        for (int at = propBox; Box(at, propEnd);)
        {
            at = boxEnd;
            if (Tag(boxTag, "ipco"))
            {
                for (int p = pos; Box(p, at); p = boxEnd)
                {
                    if (propertyCount == MaxProperties)
                    {
                        Fail("Too many AVIF properties.");
                        return;
                    }
                    propTags[propertyCount] = boxTag;
                    propStarts[propertyCount] = pos;
                    propEnds[propertyCount++] = boxEnd;
                }
            }
            else if (Tag(boxTag, "ipma"))
            {
                int version = Number(1), flags = Number(3);
                int count = Size(4), size = 1 + (flags & 1);
                if (version > 1 || flags > 1 || count > itemCount) Fail("Unsupported ipma layout.");
                for (int i = 0; busy && i < count; i++)
                {
                    int item = FindItem(Number(version == 0 ? 2 : 4));
                    int n = Number(1);
                    if (associations[item] != 0 || n * size > limit - pos)
                    {
                        Fail("Invalid AVIF property associations.");
                        return;
                    }
                    associations[item] = pos;
                    associationSizes[item] = size;
                    pos += n * size;
                    associationEnds[item] = pos;
                }
            }
        }
    }
    private void Metadata(int start, int end)
    {
        pos = start;
        limit = end;
        Version(0);
        bool pict = false, havePrimary = false;
        infoBox = locBox = propBox = idat = refBox = 0;
        for (int at = pos; Box(at, end); at = boxEnd)
        {
            if (Tag(boxTag, "hdlr"))
            {
                Version(0);
                Number(4);
                pict = pos <= limit - 4 && Tag(pos, "pict");
            }
            else if (Tag(boxTag, "pitm"))
            {
                if (havePrimary) Fail("Duplicate AVIF primary item.");
                primary = Number(Version(1) == 0 ? 2 : 4);
                havePrimary = true;
            }
            else if (Tag(boxTag, "iinf")) { infoBox = pos; infoEnd = limit; }
            else if (Tag(boxTag, "iloc")) { locBox = pos; locEnd = limit; }
            else if (Tag(boxTag, "iprp")) { propBox = pos; propEnd = limit; }
            else if (Tag(boxTag, "iref")) { refBox = pos; refEnd = limit; }
            else if (Tag(boxTag, "idat")) { idat = pos; idatEnd = limit; }
        }
        if (!pict || !havePrimary || infoBox == 0 || locBox == 0 || propBox == 0)
            Fail("Missing AVIF picture handler, primary item, item info, location or properties.");
        if (busy) ItemInfo();
        if (busy) Locations();
        if (busy) Properties();
    }
    private void SelectItem(int item)
    {
        int n = extentCounts[item], first = firstExtent[item], total = 0;
        if (n <= 0)
        {
            Fail("Missing AVIF extent or unsupported external data reference.");
            return;
        }
        for (int i = first; i < first + n; i++)
        {
            if (lengths[i] <= 0 || lengths[i] > 16777216 - total)
            {
                Fail("Empty AVIF extent or coded item above 16 MiB.");
                return;
            }
            total += lengths[i];
        }
        byteOffset = extentStarts[first];
        if (n > 1)
        {
            data = new byte[total];
            byteOffset = 0;
            int dst = 0;
            for (int i = first; i < first + n; i++)
            {
                Array.Copy(inputAvif, extentStarts[i], data, dst, lengths[i]);
                dst += lengths[i];
            }
        }
        obuEnd = byteOffset + total;
    }
    private void Grid()
    {
        SelectItem(primary);
        if (!busy) return;
        pos = byteOffset;
        limit = obuEnd;
        int version = Number(1), flags = Number(1);
        gridRows = Number(1) + 1;
        gridCols = Number(1) + 1;
        int size = flags == 1 ? 4 : 2;
        gridWidth = Size(size);
        gridHeight = Size(size);
        data = inputAvif;
        if (version != 0 || flags > 1 || pos != limit || gridRows * gridCols > tileItems.Length || refBox == 0)
        {
            Fail("Invalid AVIF grid or more than 64 tiles.");
            return;
        }
        pos = refBox;
        limit = refEnd;
        int idSize = Version(1) == 0 ? 2 : 4;
        bool found = false;
        for (int at = pos; Box(at, refEnd); at = boxEnd)
        {
            if (!Tag(boxTag, "dimg") || Number(idSize) != ids[primary]) continue;
            int count = Number(2);
            if (found || count != gridRows * gridCols || count * idSize != limit - pos)
            {
                Fail("AVIF grid dimg count mismatch.");
                return;
            }
            found = true;
            for (int i = 0; busy && i < count; i++) tileItems[i] = FindItem(Number(idSize));
        }
        if (!found) Fail("Missing AVIF grid references.");
    }
    private void Crop()
    {
        int w = Size(4), wd = Size(4), h = Size(4), hd = Size(4);
        int ox = Number(4), dx = Size(4), oy = Number(4), dy = Size(4);
        if (wd == 0 || hd == 0 || dx == 0 || dy == 0 || w < wd || h < hd || w % wd != 0 || h % hd != 0)
        {
            Fail("AVIF clean aperture needs positive integral dimensions.");
            return;
        }
        w /= wd;
        h /= hd;
        double x = (width - w) * 0.5 + (double)ox / dx;
        double y = (height - h) * 0.5 + (double)oy / dy;
        if (x < 0 || y < 0 || x > width - w || y > height - h || x != (int)x || y != (int)y)
        {
            Fail("Fractional or out-of-bounds AVIF clean aperture.");
            return;
        }
        ShiftView((int)x, (int)y);
        width = w;
        height = h;
    }
    private void ShiftView(int x, int y)
    {
        viewX += x * stepXX + y * stepYX;
        viewY += x * stepXY + y * stepYY;
    }
    private void Transform(int tag)
    {
        if (Tag(tag, "clap")) { Crop(); return; }
        int code = Number(1);
        if (Tag(tag, "imir"))
        {
            if (code == 0)
            {
                ShiftView(width - 1, 0);
                stepXX = -stepXX;
                stepXY = -stepXY;
            }
            else if (code == 1)
            {
                ShiftView(0, height - 1);
                stepYX = -stepYX;
                stepYY = -stepYY;
            }
            else Fail("Invalid AVIF mirror axis.");
            return;
        }
        if (code > 3) Fail("Invalid AVIF rotation.");
        // Inverse map for each counter-clockwise quarter turn, in top-down coordinates.
        for (int i = 0; busy && i < code; i++)
        {
            ShiftView(width - 1, 0);
            int oldX = stepXX, oldY = stepXY, oldWidth = width;
            stepXX = stepYX;
            stepXY = stepYY;
            stepYX = -oldX;
            stepYY = -oldY;
            width = height;
            height = oldWidth;
        }
    }
    private void ItemProperties(int item, bool display)
    {
        nclx = configuration = channels = imageWidth = imageHeight = 0;
        int size = associationSizes[item];
        int end = associationEnds[item];
        if (associations[item] == 0) Fail("Missing AVIF property associations.");
        for (int p = associations[item]; busy && p < end; p += size)
        {
            pos = p;
            limit = end;
            int entry = Number(size), essential = size == 1 ? 128 : 32768;
            int index = (entry & (essential - 1)) - 1;
            if (index < 0) continue;
            if (index >= propertyCount) { Fail("AVIF property index out of bounds."); return; }
            pos = propStarts[index];
            limit = propEnds[index];
            int tag = propTags[index];
            if (Tag(tag, "ispe"))
            {
                if (imageWidth != 0) Fail("Duplicate AVIF dimensions.");
                Version(0);
                imageWidth = Size(4);
                imageHeight = Size(4);
                if (imageWidth < 1 || imageHeight < 1 || imageWidth > 1920 || imageHeight > 1920 ||
                    imageWidth * imageHeight > 2073600)
                    Fail("AVIF dimensions exceed 1920 per side or 2,073,600 pixels, or are empty.");
                if (display)
                {
                    width = imageWidth;
                    height = imageHeight;
                    stepXX = stepYY = 1;
                    viewX = viewY = stepXY = stepYX = 0;
                }
            }
            else if (Tag(tag, "pixi"))
            {
                Version(0);
                channels = Number(1);
                if (channels != 1 && channels != 3) Fail("Unsupported AVIF channel count.");
                for (int c = 0; busy && c < channels; c++)
                    if (Number(1) != 8) Fail("Only 8-bit SDR AVIF is supported.");
            }
            else if (Tag(tag, "av1C"))
            {
                configuration = pos;
                if (limit - pos < 4 || Number(1) != 129) Fail("Invalid AV1 configuration record.");
            }
            else if (Tag(tag, "colr"))
            {
                if (limit - pos >= 4 && Tag(pos, "nclx"))
                {
                    if (limit - pos != 11) Fail("Invalid nclx property.");
                    nclx = pos + 4;
                }
                else if (entry >= essential) Fail("Unsupported essential AVIF color profile.");
            }
            else if (Tag(tag, "clap") || Tag(tag, "irot") || Tag(tag, "imir"))
            {
                if (!display || imageWidth == 0) Fail("AVIF display properties must follow primary ispe.");
                else Transform(tag);
                if (pos != limit) Fail("Invalid AVIF display property size.");
            }
            else if (entry >= essential) Fail("Unknown essential AVIF property.");
        }
        if (imageWidth == 0) Fail("Missing AVIF spatial extents.");
    }
    private bool Container()
    {
        if (data.Length > 16777216) { Fail("AVIF input exceeds 16 MiB."); return false; }
        int meta = 0, end = 0;
        boxesLeft = 1024;
        bool avif = false, haveType = false;
        for (int at = 0; Box(at, data.Length); at = boxEnd)
        {
            if (Tag(boxTag, "ftyp"))
            {
                if (haveType || limit - pos < 8 || ((limit - pos) & 3) != 0 || limit - pos > 1024)
                    Fail("Invalid AVIF brands.");
                haveType = true;
                for (int p = pos; busy && p < limit; p += 4)
                {
                    if (p == pos + 4) continue;
                    if (Tag(p, "avif")) avif = true;
                    if (Tag(p, "avis")) Fail("Animated AVIS is unsupported.");
                }
            }
            else if (Tag(boxTag, "meta"))
            {
                if (meta != 0) Fail("Duplicate AVIF metadata.");
                meta = pos;
                end = limit;
            }
        }
        if (!avif || meta == 0) Fail("Missing AVIF brand or metadata.");
        if (busy) Metadata(meta, end);
        if (!busy) return false;
        ItemProperties(primary, true);
        gridColor = nclx;
        gridWidth = imageWidth;
        gridHeight = imageHeight;
        gridRows = gridCols = 1;
        tileIndex = 0;
        tileItems[0] = primary;
        if (busy && Tag(types[primary], "grid"))
        {
            Grid();
            if (gridWidth != imageWidth || gridHeight != imageHeight) Fail("AVIF grid size mismatch.");
        }
        return busy;
    }
    private bool ReadProfile()
    {
        data = inputAvif;
        int item = tileItems[tileIndex];
        if (types[item] == 0 || !Tag(types[item], "av01")) Fail("Expected an unprotected AV1 image item.");
        if (busy && item != primary) ItemProperties(item, false);
        if (!busy) return false;
        if (configuration == 0) Fail("Missing AV1 configuration.");
        if (tileIndex == 0)
        {
            tileWidth = imageWidth;
            tileHeight = imageHeight;
            if (tileWidth * gridCols < gridWidth || tileHeight * gridRows < gridHeight ||
                tileWidth * (gridCols - 1) >= gridWidth || tileHeight * (gridRows - 1) >= gridHeight)
                Fail("Invalid AVIF grid coverage.");
        }
        if (tileWidth != imageWidth || tileHeight != imageHeight) Fail("Inconsistent AVIF tile size.");
        if (!busy) return false;
        SelectItem(item);
        return busy && ReadObus();
    }
    private int seqProfile, level, widthBits, heightBits, maxWidth, maxHeight, orderBits, idBits, screenTools;
    private bool reduced, mono, subX, subY, filterIntra, edgeFilter, use128, superres, cdef, restoration,
        uvDelta, fullRange, filmGrain, screen, txSelect, reducedTx, lossless, fixedProfile;
    private int matrix, chromaPosition, yDc, uDc, uAc, vDc, vAc, sbSize, tileCols, tileRows, tileBits,
        tileSizeBytes, tileCount, nextTile, cdefBits, damping, loopSharpness;
    private int[] restoreType = new int[3], unitSize = new int[3];
    private int[] tileX = new int[65], tileY = new int[65], tileStart = new int[64], tileEnd = new int[64],
        strengths = new int[16], filterLevels = new int[4];
    private bool chooseIntegerMv;
    private void Sequence()
    {
        seqProfile = Bits(3);
        int still = Bits(1);
        reduced = Bits(1) != 0;
        if (seqProfile > 2 || (reduced && still == 0)) Fail("Invalid AV1 still sequence.");
        orderBits = idBits = 0;
        screenTools = 2;
        chooseIntegerMv = true;
        if (reduced) level = Bits(5);
        else
        {
            if (Bits(1) != 0)
            {
                Bits(32);
                Bits(32);
                if (Bits(1) != 0)
                {
                    int zeros = 0;
                    while (busy && zeros < 32 && Bits(1) == 0) zeros++;
                    if (zeros < 32) Bits(zeros);
                }
                if (Bits(1) != 0) Fail("AV1 decoder timing model is unsupported.");
            }
            bool delay = Bits(1) != 0;
            int points = Bits(5) + 1;
            for (int i = 0; busy && i < points; i++)
            {
                Bits(12);
                int index = Bits(5);
                if (i == 0) level = index;
                if (index > 7) Bits(1);
                if (delay && Bits(1) != 0) Bits(4);
            }
        }
        widthBits = Bits(4) + 1;
        heightBits = Bits(4) + 1;
        maxWidth = Bits(widthBits) + 1;
        maxHeight = Bits(heightBits) + 1;
        if (!reduced && Bits(1) != 0) idBits = Bits(4) + Bits(3) + 3;
        use128 = Bits(1) != 0;
        sbSize = use128 ? 128 : 64;
        filterIntra = Bits(1) != 0;
        edgeFilter = Bits(1) != 0;
        if (!reduced)
        {
            Bits(4);
            bool orderHint = Bits(1) != 0;
            if (orderHint) Bits(2);
            if (Bits(1) == 0) screenTools = Bits(1);
            chooseIntegerMv = screenTools != 0 && Bits(1) != 0;
            if (screenTools != 0 && !chooseIntegerMv) Bits(1);
            if (orderHint) orderBits = Bits(3) + 1;
        }
        superres = Bits(1) != 0;
        cdef = Bits(1) != 0;
        restoration = Bits(1) != 0;
        if (Bits(1) != 0) Fail("10/12-bit AVIF is unsupported. Supply 8-bit SDR.");
        mono = seqProfile != 1 && Bits(1) != 0;
        int primaries = 2, transfer = 2;
        matrix = 2;
        if (Bits(1) != 0)
        {
            primaries = Bits(8);
            transfer = Bits(8);
            matrix = Bits(8);
        }
        bool identity = !mono && primaries == 1 && transfer == 13 && matrix == 0;
        fullRange = identity || Bits(1) != 0;
        subX = mono || (!identity && seqProfile != 1);
        subY = mono || (!identity && seqProfile == 0);
        chromaPosition = !mono && subX && subY ? Bits(2) : 0;
        uvDelta = !mono && Bits(1) != 0;
        filmGrain = Bits(1) != 0;
        if (Bits(1) != 1) Fail("Missing AV1 sequence trailing bit.");
        AlignHeader();
        if (bitOffset != headerEnd * 8) Fail("Unexpected AV1 sequence bytes.");
        if (!busy) return;
        int config = inputAvif[configuration + 2];
        int expected = (mono ? 16 : 0) | (subX ? 8 : 0) | (subY ? 4 : 0) | chromaPosition;
        if ((inputAvif[configuration + 1] >> 5) != seqProfile || (config & 127) != expected ||
            (channels != 0 && channels != (mono ? 1 : 3)) || chromaPosition == 3)
            Fail("AV1 sequence and AVIF configuration disagree.");
        int color = gridColor != 0 ? gridColor : nclx;
        if (color != 0)
        {
            transfer = inputAvif[color + 2] * 256 + inputAvif[color + 3];
            int code = inputAvif[color + 4] * 256 + inputAvif[color + 5];
            if (code != 2) matrix = code;
            fullRange = inputAvif[color + 6] >= 128;
        }
        if (transfer == 16 || transfer == 18) Fail("PQ and HLG HDR AVIF are unsupported.");
        if (!mono && matrix != 1 && matrix != 2 && matrix != 5 && matrix != 6 && matrix != 9 &&
            !(matrix == 0 && !subX && fullRange)) Fail("Unsupported AVIF color matrix.");
        subsampleChroma = subX && subY;
    }
    private void AlignHeader()
    {
        int count = (8 - (bitOffset & 7)) & 7;
        if (Bits(count) != 0) Fail("Invalid AV1 byte alignment.");
    }
    private int LogTiles(int count)
    {
        int bits = 0;
        while ((1 << bits) < count) bits++;
        return bits;
    }
    private int NonSymmetric(int n)
    {
        if (n <= 1) return 0;
        int w = LogTiles(n + 1);
        int m = (1 << w) - n;
        int v = Bits(w - 1);
        return v < m ? v : 2 * v - m + Bits(1);
    }
    private void TileLayout()
    {
        // With <=1920 on each axis, one tile satisfies AV1 width and area limits.
        int cols = (codedWidth + sbSize - 1) / sbSize, rows = (codedHeight + sbSize - 1) / sbSize;
        int colLog = 0, rowLog = 0, x = 0, y = 0;
        tileCols = tileRows = 0;
        if (Bits(1) != 0)
        {
            while (busy && (1 << colLog) < cols && Bits(1) != 0) colLog++;
            while (busy && (1 << rowLog) < rows && Bits(1) != 0) rowLog++;
            int w = ((cols - 1) >> colLog) + 1, h = ((rows - 1) >> rowLog) + 1;
            for (; x < cols; x += w) tileX[tileCols++] = x * sbSize;
            for (; y < rows; y += h) tileY[tileRows++] = y * sbSize;
        }
        else
        {
            while (busy && x < cols)
            {
                tileX[tileCols++] = x * sbSize;
                x += 1 + NonSymmetric(cols - x);
            }
            while (busy && y < rows)
            {
                tileY[tileRows++] = y * sbSize;
                y += 1 + NonSymmetric(rows - y);
            }
            colLog = LogTiles(tileCols);
            rowLog = LogTiles(tileRows);
        }
        tileX[tileCols] = (codedWidth + 7) & ~7;
        tileY[tileRows] = (codedHeight + 7) & ~7;
        tileBits = colLog + rowLog;
        tileCount = tileCols * tileRows;
        if (tileCount > tileStart.Length) Fail("More than 64 AV1 tiles.");
        if (tileBits != 0)
        {
            if (Bits(tileBits) >= tileCount) Fail("Invalid AV1 context tile ID.");
            tileSizeBytes = Bits(2) + 1;
        }
        nextTile = 0;
        paddingLeft = 4096;
    }
    private int paddingLeft;
    private int Delta()
    {
        if (Bits(1) == 0) return 0;
        int value = Bits(7);
        return value >= 64 ? value - 128 : value;
    }
    private void FrameHeader()
    {
        if (!reduced && Bits(4) != 1) Fail("Expected one visible AV1 key frame.");
        disableCdfUpdate = Bits(1) != 0;
        screen = screenTools == 2 ? Bits(1) != 0 : screenTools == 1;
        if (screen && chooseIntegerMv) Bits(1);
        Bits(idBits);
        bool sizeOverride = !reduced && Bits(1) != 0;
        Bits(orderBits);
        codedWidth = sizeOverride ? Bits(widthBits) + 1 : maxWidth;
        codedHeight = sizeOverride ? Bits(heightBits) + 1 : maxHeight;
        if (codedWidth != imageWidth || codedHeight != imageHeight || codedWidth > maxWidth ||
            codedHeight > maxHeight) Fail("AV1 frame dimensions differ from ispe.");
        if (superres && Bits(1) != 0) Fail("AV1 super-resolution is unsupported.");
        if (Bits(1) != 0) Bits(32);
        if (screen && Bits(1) != 0) Fail("AV1 intra block copy is unsupported.");
        if (!reduced && !disableCdfUpdate) Bits(1);
        if (!busy) return;
        TileLayout();
        quantizerIndex = Bits(8);
        yDc = Delta();
        bool separate = uvDelta && Bits(1) != 0;
        uDc = mono ? 0 : Delta();
        uAc = mono ? 0 : Delta();
        vDc = separate ? Delta() : uDc;
        vAc = separate ? Delta() : uAc;
        usingMatrices = Bits(1) != 0;
        if (usingMatrices)
        {
            matrixLevel[0] = Bits(4);
            matrixLevel[1] = Bits(4);
            matrixLevel[2] = uvDelta ? Bits(4) : matrixLevel[1];
            if (inverseWeights == null || inverseWeights.Length != 100320)
                Fail("Configure the AVIF decoder in the Editor to install the inverse quantization weights.");
        }
        Segments();
        deltaQScale = quantizerIndex != 0 && Bits(1) != 0 ? 1 << Bits(2) : 0;
        deltaLfScale = deltaQScale != 0 && Bits(1) != 0 ? 1 << Bits(2) : 0;
        multiLf = deltaLfScale != 0 && Bits(1) != 0;
        intraDelta = 0;
        for (int i = 0; i < 4; i++) filterLevels[i] = 0;
        loopSharpness = cdefBits = strengths[0] = strengths[1] = 0;
        restoreType[0] = restoreType[1] = restoreType[2] = 0;
        if (!lossless)
        {
            filterLevels[0] = Bits(6);
            filterLevels[1] = Bits(6);
            if (!mono && (filterLevels[0] | filterLevels[1]) != 0)
            {
                filterLevels[2] = Bits(6);
                filterLevels[3] = Bits(6);
            }
            loopSharpness = Bits(3);
            if (Bits(1) != 0)
            {
                intraDelta = 1;
                if (Bits(1) != 0)
                {
                    for (int i = 0; i < 10; i++)
                    {
                        if (Bits(1) == 0) continue;
                        int delta = Bits(7);
                        if (i == 0) intraDelta = delta < 64 ? delta : delta - 128;
                    }
                }
            }
            if (cdef)
            {
                damping = Bits(2) + 3;
                cdefBits = Bits(2);
                for (int i = 0; i < (1 << cdefBits); i++)
                {
                    strengths[i * 2] = Bits(6);
                    strengths[i * 2 + 1] = mono ? 0 : Bits(6);
                }
            }
            if (restoration)
            {
                for (int i = 0; i < (mono ? 1 : 3); i++) restoreType[i] = Bits(2);
                if ((restoreType[0] | restoreType[1] | restoreType[2]) != 0)
                {
                    int unit = sbSize;
                    if (unit == 64) unit <<= Bits(1);
                    if (unit > 64) unit <<= Bits(1);
                    unitSize[0] = unit;
                    if (subX && subY && (restoreType[1] | restoreType[2]) != 0) unit >>= Bits(1);
                    unitSize[1] = unitSize[2] = unit;
                }
            }
        }
        txSelect = !lossless && Bits(1) != 0;
        reducedTx = Bits(1) != 0;
        if (filmGrain && Bits(1) != 0) Fail("AV1 film grain is unsupported.");
        // Recognize the encoder's header, not just the set of enabled AV1 tools.
        // The accelerated grammar additionally assumes a fixed partition tree.
        fixedProfile = !segmented && !usingMatrices && reduced && widthBits == 16 && heightBits == 16 &&
                       yDc == 0 && uDc == -16 &&
                       uAc == -16 && deltaQScale == 0 && !restoration && !use128 && !mono &&
                       subX == subY && !screen && !edgeFilter && !filterIntra &&
                       !lossless && quantizerIndex != 0 && !txSelect && reducedTx && tileCount == 1 &&
                       filterLevels[0] == 0 && filterLevels[1] == 0 && cdefBits == 0 && strengths[1] == 0 &&
                       uDc == vDc && uAc == vAc && (strengths[0] == 0 || (strengths[0] == 26 && damping == 4));
    }
    private void TileGroup()
    {
        int start = 0, end = tileCount - 1;
        if (tileCount > 1 && Bits(1) != 0)
        {
            start = Bits(tileBits);
            end = Bits(tileBits);
        }
        AlignHeader();
        if (start != nextTile || end < start || end >= tileCount) Fail("Out-of-order AV1 tile group.");
        int p = bitOffset / 8;
        for (int t = start; busy && t <= end; t++)
        {
            int length = headerEnd - p;
            if (t < end)
            {
                if (length < tileSizeBytes) { Fail("Truncated AV1 tile length."); return; }
                length = 1;
                for (int i = 0; i < tileSizeBytes; i++) length += data[p++] << (8 * i);
            }
            if (length < 1 || length > headerEnd - p) { Fail("Bad AV1 tile bounds."); return; }
            tileStart[t] = p;
            p += length;
            // AV1 permits zero bytes after the arithmetic stop bit. Exclude them
            // from the coded interval so both range decoders verify the same end.
            int stop = p;
            while (stop > tileStart[t] && data[stop-1] == 0)
            {
                if (--paddingLeft < 0) { Fail("More than 4096 bytes of AV1 tile padding."); return; }
                stop--;
            }
            if (stop == tileStart[t]) { Fail("Missing AV1 tile stop bit."); return; }
            tileEnd[t] = stop;
        }
        nextTile = end + 1;
    }
    private bool ReadObus()
    {
        bool sequence = false, frame = false;
        int count = 0;
        while (busy && byteOffset < obuEnd)
        {
            if (++count > 256) { Fail("Too many AV1 OBUs."); return false; }
            int flags = Byte(), type = (flags >> 3) & 15;
            if ((flags & 129) != 0 || ((flags & 4) != 0 && Byte() != 0)) Fail("Invalid or layered AV1 OBU.");
            int length = (flags & 2) != 0 ? Leb() : obuEnd - byteOffset;
            if (!busy || length < 0 || length > obuEnd - byteOffset)
            {
                Fail("Invalid AV1 OBU length.");
                return false;
            }
            headerEnd = byteOffset + length;
            bitOffset = byteOffset * 8;
            if (type == 1 && !sequence && !frame)
            {
                Sequence();
                sequence = true;
            }
            else if ((type == 3 || type == 6) && sequence && !frame)
            {
                FrameHeader();
                frame = true;
                if (type == 3 && Bits(1) != 1) Fail("Missing AV1 frame header trailing bit.");
                AlignHeader();
                if (type == 6 && busy) TileGroup();
                if (type == 3 && bitOffset != headerEnd * 8) Fail("Invalid frame header length.");
            }
            else if (type == 4 && frame) TileGroup();
            else if (type != 2 && type != 5 && type != 15) Fail("Unexpected AV1 OBU or multiple frames.");
            byteOffset = headerEnd;
        }
        if (!frame || nextTile != tileCount) Fail("Missing AV1 sequence, frame or tiles.");
        if (!busy) return false;
        bitOffset = tileStart[0] * 8;
        obuEnd = tileEnd[0];
        return true;
    }

    // General intra path. Work resumes at a partition or transform boundary.
    // The shader decoder keeps its own CDFs and never allocates this state.
    [HideInInspector] public int[] intraModels;
    [HideInInspector] public byte[] inverseWeights;
    private bool usingMatrices;
    private int[] matrixLevel = new int[3];
    // By log2(width/4), log2(height/4), after clipping 64-point dimensions.
    private int[] matrixOffset = { 0,1360,2704,-1, 1392,16,1424,2832, 2768,1552,80,1680, -1,3088,2192,336 };
    private int[] cdf, above, left, topCoeff, sideCoeff, blockStack, levels, residual;
    private int[] modeContext = { 0,1,2,3,4,4,4,4,3,0,1,2,0 };
    private int[] uvTransforms = { 0,1,2,0,3,1,2,2,1,3,1,2,3,0 };
    private int[] txSymbols = { 9,0,10,11,3,1,2,9,0,3,1,2 };
    private int[] filterModes = { 0,1,2,6,0 };
    private int[] eobBases = { 3057,3137,3233,3345,3473,3617,3777 };
    private int deltaQScale, currentQ;
    private int range, code, pending, cursor, bitCount, qctx, tile, tx0, ty0, tx1, ty1, sbX, sbY, stackCount;
    private int bx, by, bw, bh, lumaMode, uvModeId, lumaAngle, uvAngle, alphaU, alphaV, filterMode;
    private int lumaW, lumaH, unitX, unitY, plane, px, py, tw, th, planeW, planeH, planeX, planeY;
    private int sx, sy, stride, planeSize, txType, cdefMask;
    private bool skipped, hasChroma, inBlock;
    private byte[] samples;
    private int[] zeroes = new int[4096];

    private int LogSize(int n)
    {
        return n <= 4 ? 0 : n <= 8 ? 1 : n <= 16 ? 2 : n <= 32 ? 3 : n <= 64 ? 4 : 5;
    }
    private int NextByte()
    {
        return cursor < tileEnd[tile] ? data[cursor++] ^ 255 : 255;
    }
    private void Normalize()
    {
        if (range < 1 || code < 0 || (code >> 8) >= range)
        {
            Fail("Invalid AV1 arithmetic interval.");
            range = 32768;
            code = 0;
            return;
        }
        int shift = 0;
        while (range < 32768)
        {
            range <<= 1;
            shift++;
        }
        if (bitCount + shift >= 8 * (tileEnd[tile] - tileStart[tile]))
        {
            Fail("AV1 entropy read past the tile end.");
            return;
        }
        // Keep eight look-ahead bits in the low byte. Bits beyond the tile are virtual ones.
        while (shift > 0 && busy)
        {
            int take = Mathf.Min(8 - (bitCount & 7), shift);
            code = ((code << take) & 16777215);
            shift -= take;
            bitCount += take;
            if ((bitCount & 7) == 0)
            {
                code |= (pending & 1) << 7;
                pending = NextByte();
                code |= pending >> 1;
            }
        }
    }
    private int Symbol(int model, int n)
    {
        if (!busy) return 0;
        int high = range, low = 0, sym = 0;
        while (sym < n - 1)
        {
            low = (((range >> 8) * ((32768 - cdf[model + sym]) >> 6)) >> 1) + 4 * (n - 1 - sym);
            if ((code >> 8) >= low) break;
            high = low;
            sym++;
        }
        if (sym == n - 1) low = 0;
        code -= low << 8;
        range = high - low;
        Normalize();
        if (!disableCdfUpdate)
        {
            int count = cdf[model + n - 1];
            int rate = 4 + (count >> 4) + (n > 3 ? 1 : 0);
            for (int j = 0; j < n - 1; j++)
            {
                int p = cdf[model + j];
                cdf[model + j] = j < sym ? p - (p >> rate) : p + ((32768 - p) >> rate);
            }
            if (count < 32) cdf[model + n - 1]++;
        }
        return sym;
    }
    private int Binary(int probabilityOne)
    {
        if (!busy) return 0;
        int threshold = (((range >> 8) * (probabilityOne >> 6)) >> 1) + 4;
        int bit = (code >> 8) < threshold ? 1 : 0;
        if (bit == 1) range = threshold;
        else { range -= threshold; code -= threshold << 8; }
        Normalize();
        return bit;
    }
    private int Literal(int n)
    {
        int value = 0;
        for (int i = 0; i < n; i++) value = 2 * value + Binary(16384);
        return value;
    }
    private int Probability(int at, int n, int s)
    {
        return (s + 1 == n ? 32768 : cdf[at + s]) - cdf[at + s - 1];
    }
    private int Partition(int x, int y, int size)
    {
        int k = LogSize(size) - 1, half = size / 2;
        bool rows = y + half < ty1, cols = x + half < tx1;
        if (!rows && !cols) return 3;
        int ctx = (y > ty0 && (above[x / 4] & 255) < size ? 1 : 0) +
                  (x > tx0 && (left[y / 4] & 255) < size ? 2 : 0);
        int n = size == 8 ? 4 : size == 128 ? 8 : 10;
        int at = (k == 0 ? 0 : 16 + (k - 1) * 40) + ctx * n;
        if (cols && rows) return Symbol(at, n);
        int prob = Probability(at,n,3) + Probability(at,n,4) + Probability(at,n,6);
        if (cols)
        {
            prob += Probability(at,n,2) + Probability(at,n,7);
            if (n == 10) prob += Probability(at,n,9);
        }
        else
        {
            prob += Probability(at,n,1) + Probability(at,n,5);
            if (n == 10) prob += Probability(at,n,8);
        }
        return Binary(prob) != 0 ? 3 : cols ? 1 : 2;
    }
    private void Push(int x, int y, int w, int h, bool split)
    {
        if (x >= tx1 || y >= ty1) return;
        // Depth-first expansion uses at most 1 + 3 * log2(128/4) pending records.
        blockStack[stackCount++] = x;
        blockStack[stackCount++] = y;
        blockStack[stackCount++] = w;
        blockStack[stackCount++] = split && w > 4 ? -h : h;
    }
    private void Expand(int x, int y, int w)
    {
        int p = Partition(x,y,w), h = w / 2;
        if (p == 0) Push(x,y,w,w,false);
        else if (p == 3)
        {
            Push(x+h,y+h,h,h,true);
            Push(x,y+h,h,h,true);
            Push(x+h,y,h,h,true);
            Push(x,y,h,h,true);
        }
        else if (p >= 8)
        {
            for (int i = 3; i >= 0; i--)
                if (p == 8) Push(x,y+i*w/4,w,w/4,false);
                else Push(x+i*w/4,y,w/4,w,false);
        }
        else if (p == 1 || p == 4 || p == 5)
        {
            if (p == 5) Push(x+h,y+h,h,h,false);
            Push(x,y+h,p == 5 ? h : w,h,false);
            if (p == 4) Push(x+h,y,h,h,false);
            Push(x,y,p == 4 ? h : w,h,false);
        }
        else
        {
            if (p == 7) Push(x+h,y+h,h,h,false);
            Push(x+h,y,h,p == 7 ? h : w,false);
            if (p == 6) Push(x,y+h,h,h,false);
            Push(x,y,h,p == 6 ? h : w,false);
        }
    }
    private int Angle(int mode)
    {
        if (mode < 1 || mode > 8 || bw * bh < 64) return 0;
        return (Symbol(844 + (mode - 1) * 7,7) - 3) * 3;
    }
    private int Alpha(int sign, int other)
    {
        if (sign == 0) return 0;
        return (Symbol(908 + ((sign - 1) * 3 + other) * 16,16) + 1) * (sign == 1 ? -1 : 1);
    }
    // A key frame supplies the complete feature table. Only the intra skip,
    // quantizer and four loop-filter features affect reconstruction.
    private bool segmented, preSkip, multiLf;
    private int lastSegment, segment, deltaLfScale, intraDelta, blockQ;
    private int[] segmentQ = new int[8], segmentLf = new int[32], currentLf = new int[4];
    private bool[] segmentSkip = new bool[8], segmentLossless = new bool[8];
    private int[] spatialCdf = {
        5622,7893,16093,18233,27809,28373,32533,0,
        14274,18230,22557,24935,29980,30851,32344,0,
        27527,28487,28723,28890,32397,32647,32679,0
    };
    private void Segments()
    {
        segmented = Bits(1) != 0;
        preSkip = false;
        lastSegment = 0;
        lossless = true;
        for (int id = 0; id < (segmented ? 8 : 1); id++)
        {
            segmentQ[id] = 0;
            segmentSkip[id] = false;
            if (segmented)
            {
                for (int f = 0; f < 8; f++)
                {
                    if (f > 0 && f < 5) segmentLf[id * 4 + f - 1] = 0;
                    if (Bits(1) == 0) continue;
                    lastSegment = id;
                    if (f >= 5) preSkip = true;
                    if (f < 5)
                    {
                        int half = f == 0 ? 256 : 64;
                        int value = Bits(f == 0 ? 9 : 7);
                        if (value >= half) value = Mathf.Max(1 - half, value - 2 * half);
                        if (f == 0) segmentQ[id] = value;
                        else segmentLf[id * 4 + f - 1] = value;
                    }
                    else if (f == 5) Bits(3);
                    else if (f == 6) segmentSkip[id] = true;
                }
            }
            segmentLossless[id] = quantizerIndex + segmentQ[id] <= 0 && (yDc | uDc | uAc | vDc | vAc) == 0;
            if (!segmentLossless[id]) lossless = false;
        }
    }
    private int ReadSegment(bool skip)
    {
        int cell = (by >> 2) * stride + (bx & ~3);
        int up = by > ty0 ? boundaries[cell - stride] >> 5 : -1;
        int side = bx > tx0 ? boundaries[cell - 4] >> 5 : -1;
        int corner = up >= 0 && side >= 0 ? boundaries[cell - stride - 4] >> 5 : -1;
        int pred = side < 0 ? Mathf.Max(up,0) : up >= 0 && corner == up ? up : side;
        if (skip) return pred;
        int ctx = corner < 0 ? 0 : corner == up && corner == side ? 2 :
                  corner == up || corner == side || up == side ? 1 : 0;
        int diff = Symbol(14533 + ctx * 8,8);
        if (diff > lastSegment) { Fail("Invalid AV1 segment ID."); return 0; }
        if (diff <= 2 * Mathf.Min(pred,lastSegment - pred))
            return pred + ((diff & 1) == 0 ? -(diff >> 1) : (diff + 1) >> 1);
        return 2 * pred <= lastSegment ? diff : lastSegment - diff;
    }
    private int ReadBlockDelta(int model)
    {
        int diff = Symbol(model,4);
        if (diff == 3)
        {
            int bits = Literal(3) + 1;
            diff = (1 << bits) + 1 + Literal(bits);
        }
        return diff != 0 && Binary(16384) != 0 ? -diff : diff;
    }
    private int BlockLevel(int index)
    {
        int level = filterLevels[index];
        if ((index >= 2 && level == 0) || (filterLevels[0] | filterLevels[1]) == 0) return 0;
        if (deltaLfScale != 0) level = Mathf.Clamp(level + currentLf[multiLf ? index : 0],0,63);
        if (segmented) level = Mathf.Clamp(level + segmentLf[segment * 4 + index],0,63);
        return Mathf.Clamp(level + (intraDelta << (level >> 5)),0,63);
    }
    // Two palettes per block (Y and joint UV). Cache only the top and left
    // edges of the traversal. Each entry holds a count followed by up to 8 colors.
    private int[] paletteEdges, paletteColors, paletteMap;
    private int paletteY, paletteUV, mapPlane, mapDiagonal;
    private int ReadColors(int p, int sizeContext)
    {
        int count = 2 + Symbol(14557 + 49*p + sizeContext*7,7);
        int top = ((bx >> 2) + p*1024)*9, side = ((by >> 2) + 512 + p*1024)*9;
        int n = (by & 63) == 0 ? 0 : paletteEdges[top], m = bx == tx0 ? 0 : paletteEdges[side];
        int used = 0, start = p*8, a = 0, b = 0, last = -1;
        while ((a < n || b < m) && used < count)
        {
            int u = a < n ? paletteEdges[top+1+a] : 256;
            int v = b < m ? paletteEdges[side+1+b] : 256;
            int color = Mathf.Min(u,v);
            if (color == u) a++;
            if (color == v) b++;
            if (color != last && Binary(16384) != 0) paletteColors[start + used++] = color;
            last = color;
        }
        if (used < count)
        {
            int value = Literal(8);
            int bits = used+1 < count ? 5+Literal(2) : 0;
            for (int i = used; i < count; i++)
            {
                if (i > used)
                {
                    value = Mathf.Min(255,value + Literal(bits) + 1 - p);
                    bits = Mathf.Min(bits,LogTiles(255 + p - value));
                }
                int j = start+i;
                while (j > start && paletteColors[j-1] > value)
                {
                    paletteColors[j] = paletteColors[j-1];
                    j--;
                }
                paletteColors[j] = value;
            }
        }
        if (p != 0)
        {
            bool delta = Binary(16384) != 0;
            int bits = delta ? 4 + Literal(2) : 8;
            paletteColors[16] = Literal(8);
            for (int i = 1; i < count; i++)
            {
                int d = Literal(bits);
                if (delta && d != 0 && Binary(16384) != 0) d = -d;
                paletteColors[16+i] = delta ? (paletteColors[15+i]+d)&255 : d;
            }
        }
        return count;
    }
    private void PaletteModes(int sizeContext, bool allowed)
    {
        int top = (bx >> 2)*9, side = ((by >> 2)+512)*9;
        int ctx = (by > ty0 && paletteEdges[top] != 0 ? 1 : 0) +
                  (bx > tx0 && paletteEdges[side] != 0 ? 1 : 0);
        if (allowed && lumaMode == 0 && Symbol(1092 + sizeContext*6 + ctx*2,2) != 0)
            paletteY = ReadColors(0,sizeContext);
        if (allowed && hasChroma && uvModeId == 0 && Symbol(paletteY > 0 ? 1136 : 1134,2) != 0)
            paletteUV = ReadColors(1,sizeContext);
        for (int p = 0; p < 2; p++)
        {
            int n = p == 0 ? paletteY : paletteUV;
            for (int i = 0; i < (bw+bh)/4; i++)
            {
                int offset = (i < bw/4 ? top + i*9 : side + (i-bw/4)*9) + p*9216;
                paletteEdges[offset] = n;
                for (int j = 0; j < n; j++) paletteEdges[offset+1+j] = paletteColors[p*8+j];
            }
        }
        mapPlane = paletteY > 0 ? 0 : paletteUV > 0 ? 1 : 2;
        mapDiagonal = 0;
    }
    // The only nonzero weights are 2 for left/up and 1 for the corner.
    // Rank those three directly. Ties use increasing palette index.
    private int ColorIndex(int at, int x, int y, int count, int model)
    {
        int first = x > 0 ? paletteMap[at-1] : paletteMap[at-64];
        int second = 8, third = 8, ctx = 0;
        if (x > 0 && y > 0)
        {
            int up = paletteMap[at-64], corner = paletteMap[at-65];
            if (first == up)
            {
                ctx = first == corner ? 4 : 3;
                if (ctx == 3) second = corner;
            }
            else
            {
                second = up;
                ctx = first == corner || up == corner ? 2 : 1;
                if (ctx == 1) third = corner;
                if (up == corner || (ctx == 1 && up < first)) { second = first; first = up; }
            }
        }
        int rank = Symbol(model + ctx*count,count);
        if (rank == 0) return first;
        if (rank == 1 && second != 8) return second;
        if (rank == 2 && third != 8) return third;
        rank -= 1 + (second != 8 ? 1 : 0) + (third != 8 ? 1 : 0);
        for (int i = 0; i < count; i++)
            if (i != first && i != second && i != third && rank-- == 0) return i;
        return 0;
    }
    private void PaletteStep()
    {
        int n = mapPlane == 0 ? paletteY : paletteUV;
        int dx = mapPlane == 0 ? 0 : sx, dy = mapPlane == 0 ? 0 : sy;
        int w = Mathf.Max(4,Mathf.Min(bw,tx1-bx) >> dx), h = Mathf.Max(4,Mathf.Min(bh,ty1-by) >> dy);
        int model = 14655 + 175*mapPlane + 5*((n-1)*n/2-1);
        int start = mapPlane * 4096;
        if (mapDiagonal == 0)
        {
            int bits = LogTiles(n+1), split = (1 << bits)-n, v = Literal(bits-1);
            paletteMap[start] = v < split ? v : 2*v - split + Binary(16384);
        }
        else
        {
            for (int x = Mathf.Min(w-1,mapDiagonal); x >= Mathf.Max(0,mapDiagonal-h+1); x--)
            {
                int y = mapDiagonal-x, at = start + 64*y + x;
                paletteMap[at] = ColorIndex(at,x,y,n,model);
            }
        }
        if (++mapDiagonal == w+h-1)
        {
            mapDiagonal = 0;
            mapPlane = mapPlane == 0 && paletteUV != 0 ? 1 : 2;
            if (mapPlane == 2) BeginTransforms();
        }
    }
    private void BlockModes()
    {
        int a = by > ty0 ? above[bx / 4] : 0, b = bx > tx0 ? left[by / 4] : 0;
        int lw = LogSize(bw), lh = LogSize(bh), small = Mathf.Min(lw,lh), big = Mathf.Max(lw,lh);
        int bs = big == small ? big * 3 : big - small == 2 ? 16 + small * 2 + (lw > lh ? 1 : 0)
                                                          : big * 3 - (lw > lh ? 1 : 2);
        segment = preSkip ? ReadSegment(false) : 0;
        skipped = (preSkip && segmentSkip[segment]) ||
                  Symbol(1004 + (((a >> 8) & 1) + ((b >> 8) & 1)) * 2, 2) != 0;
        if (segmented && !preSkip) segment = ReadSegment(skipped);
        lossless = segmentLossless[segment];
        int index = ((by - sbY) / 64) * 2 + (bx - sbX) / 64;
        if (!skipped && cdefBits != 0 && (cdefMask & (1 << index)) == 0)
        {
            int filter = Literal(cdefBits);
            for (int y = by; y < by + bh; y += 64)
                for (int x = bx; x < bx + bw; x += 64)
                {
                    cdefMask |= 1 << (((y - sbY) / 64) * 2 + (x - sbX) / 64);
                    cdefIndices[(y / 64) * 32 + x / 64] = filter;
                }
        }
        if (deltaQScale != 0 && bx == sbX && by == sbY && !(skipped && bw == sbSize && bh == sbSize))
        {
            currentQ = Mathf.Clamp(currentQ + deltaQScale * ReadBlockDelta(14513),1,255);
            if (deltaLfScale != 0)
                for (int i = 0; i < (multiLf ? (mono ? 2 : 4) : 1); i++)
                    currentLf[i] = Mathf.Clamp(currentLf[i] + deltaLfScale * ReadBlockDelta(14517 + i * 4),-63,63);
        }
        blockQ = Mathf.Clamp(currentQ + segmentQ[segment],0,255);
        int context = modeContext[(a >> 9) & 15] * 5 + modeContext[(b >> 9) & 15];
        lumaMode = Symbol(168 + context * 13,13);
        lumaAngle = Angle(lumaMode);
        hasChroma = !mono && (sx == 0 || bw > 4 || (bx & 4) != 0) && (sy == 0 || bh > 4 || (by & 4) != 0);
        uvModeId = uvAngle = alphaU = alphaV = 0;
        if (hasChroma)
        {
            bool cfl = lossless ? (bw >> sx) <= 4 && (bh >> sy) <= 4 : big <= 3;
            uvModeId = cfl ? Symbol(662 + lumaMode * 14,14) : Symbol(493 + lumaMode * 13,13);
            if (uvModeId == 13)
            {
                int joint = Symbol(900,8) + 1;
                alphaU = Alpha(joint / 3,joint % 3);
                alphaV = Alpha(joint % 3,joint / 3);
            }
            uvAngle = Angle(uvModeId);
        }
        paletteY = paletteUV = 0;
        if (screen) PaletteModes(lw + lh - 2,bs >= 3 && big <= 4);
        filterMode = -1;
        if (filterIntra && paletteY == 0 && lumaMode == 0 && big <= 3 && Symbol(1043 + bs * 2,2) != 0)
            filterMode = Symbol(1087,5);
        inBlock = true;
        if (screen && mapPlane < 2) return;
        BeginTransforms();
    }
    private void BeginTransforms()
    {
        int big = LogSize(Mathf.Max(bw,bh));
        lumaW = lossless ? 4 : Mathf.Min(bw,64);
        lumaH = lossless ? 4 : Mathf.Min(bh,64);
        if (txSelect && !lossless && big != 0)
        {
            int a = by > ty0 ? above[bx / 4] : 0, b = bx > tx0 ? left[by / 4] : 0;
            int txCtx = ((a >> 13) >= lumaW ? 1 : 0) + ((b >> 13) >= lumaH ? 1 : 0);
            int depth = big == 1 ? Symbol(1010 + txCtx * 2,2) :
                                   Symbol(1016 + (Mathf.Min(4,big) - 2) * 9 + txCtx * 3,3);
            for (int i = 0; i < depth; i++)
            {
                int oldW = lumaW;
                if (lumaW >= lumaH) lumaW >>= 1;
                if (lumaH >= oldW) lumaH >>= 1;
            }
        }
        int state = (skipped ? 256 : 0) | (lumaMode << 9);
        for (int i = bx / 4; i < (bx + bw) / 4; i++) above[i] = state | bw | (lumaW << 13);
        for (int i = by / 4; i < (by + bh) / 4; i++) left[i] = state | bh | (lumaH << 13);
        unitX = bx;
        unitY = by;
        plane = 0;
        PlaneStart();
    }
    private void PlaneStart()
    {
        int dx = plane == 0 ? 0 : sx, dy = plane == 0 ? 0 : sy;
        px = planeX = (unitX >> dx) & ~3;
        py = planeY = (unitY >> dy) & ~3;
        planeW = Mathf.Max(bw >> dx,4);
        planeH = Mathf.Max(bh >> dy,4);
        tw = plane == 0 ? lumaW : lossless ? 4 : Mathf.Min(32,planeW);
        th = plane == 0 ? lumaH : lossless ? 4 : Mathf.Min(32,planeH);
    }
    private void NextTransform()
    {
        int dx = plane == 0 ? 0 : sx, dy = plane == 0 ? 0 : sy;
        px += tw;
        if (px < Mathf.Min(planeX + Mathf.Min(planeW,64 >> dx),tx1 >> dx)) return;
        px = planeX;
        py += th;
        if (py < Mathf.Min(planeY + Mathf.Min(planeH,64 >> dy),ty1 >> dy)) return;
        if (++plane >= (hasChroma ? 3 : 1))
        {
            plane = 0;
            unitX += 64;
            if (unitX >= Mathf.Min(tx1,bx+bw))
            {
                unitX = bx;
                unitY += 64;
            }
            if (unitY >= Mathf.Min(ty1,by+bh)) { inBlock = false; return; }
        }
        PlaneStart();
    }
    private int[] scan = new int[1024], cdefIndices = new int[1024];
    private int lastScan, nonZero;
    private void Scan(int w, int h)
    {
        int key = w + h * 64;
        if (key == lastScan) return;
        lastScan = key;
        int k = 0;
        for (int d = 0; d < w + h - 1; d++)
        {
            int first = Mathf.Max(0,d - h + 1), last = Mathf.Min(w - 1,d);
            bool forward = w > h || (w == h && (d & 1) == 0);
            for (int i = first; i <= last; i++)
            {
                int x = forward ? i : first + last - i;
                scan[k++] = (d - x) * 36 + x;
            }
        }
    }
    private int Golomb()
    {
        int bits = 0;
        while (busy && Binary(16384) == 0)
        {
            if (++bits > 15) { Fail("Oversized AV1 coefficient."); return 0; }
        }
        return (1 << bits) - 1 + Literal(bits);
    }
    private int ReadCoefficients(int pt, int tx, int net)
    {
        int w = Mathf.Min(tw,32), h = Mathf.Min(th,32);
        if (Mathf.Max(tw,th) <= 16 && quantizerIndex + segmentQ[segment] > 0)
        {
            if (pt == 0)
            {
                int modeIndex = filterMode >= 0 ? filterModes[filterMode] : lumaMode;
                int ctx = LogSize(Mathf.Min(tw,th)) * 13 + modeIndex;
                txType = reducedTx || Mathf.Min(tw,th) == 16 ? txSymbols[7 + Symbol(1502 + ctx * 5,5)]
                                                             : txSymbols[Symbol(1138 + ctx * 7,7)];
            }
            else txType = uvTransforms[uvModeId];
        }
        int oneD = txType >= 10 ? 1 : 0;
        int e = LogSize(w) + LogSize(h);
        int ec = Symbol(eobBases[e] + ((qctx * 2 + pt) * 2 + oneD) * (e + 5),e + 5);
        int end = ec <= 1 ? ec + 1 : (1 << (ec - 1)) + 1;
        int family = (qctx * 5 + tx) * 2 + pt;
        if (ec >= 2)
        {
            int high = Symbol(2337 + (family * 9 + ec - 2) * 2,2);
            end += (high << (ec - 2)) + Literal(ec - 2);
        }
        nonZero = end;
        if (oneD == 0) Scan(w,h);
        Array.Copy(zeroes,levels,1296);
        int brFamily = (qctx * 5 + Mathf.Min(tx,3)) * 2 + pt;
        for (int k = end - 1; k >= 0 && busy; k--)
        {
            int loc = oneD == 0 ? scan[k] : txType == 10 ? k / w * 36 + k % w : k % h * 36 + k / h;
            int x = loc % 36, y = loc / 36;
            int step = txType == 10 ? 36 : 1;
            int v = levels[loc+1], b = levels[loc+36], c = levels[loc + (oneD == 0 ? 37 : 2*step)];
            int mag = Mathf.Min(v,3) + Mathf.Min(b,3) + Mathf.Min(c,3);
            int value;
            if (k == end - 1)
            {
                int ctx = k == 0 ? 0 : k <= w*h/8 ? 1 : k <= w*h/4 ? 2 : 3;
                value = Symbol(14033 + (family * 4 + ctx) * 3,3) + 1;
            }
            else
            {
                int ctx;
                if (oneD == 0)
                {
                    mag += Mathf.Min(levels[loc+2],3) + Mathf.Min(levels[loc+72],3);
                    ctx = tw < th && y < 2 ? 11 : tw > th && x < 2 ? 16 : x+y < 2 ? 1 : x+y < 4 ? 6 : 21;
                }
                else
                {
                    mag += Mathf.Min(levels[loc+3*step],3) + Mathf.Min(levels[loc+4*step],3);
                    ctx = 26 + 5 * Mathf.Min(2,txType == 10 ? y : x);
                }
                ctx += Mathf.Min(4,(mag+1)/2);
                if (oneD == 0 && k == 0) ctx = 0;
                value = Symbol(7313 + (family * 42 + ctx) * 4,4);
            }
            if (value > 2)
            {
                bool near = oneD == 0 ? (x < 2 && y < 2) : (txType == 10 ? y == 0 : x == 0);
                int br = Mathf.Min(6,(v+b+c+1)/2) + (k == 0 ? 0 : near ? 7 : 14);
                for (int j = 0; j < 4; j++)
                {
                    int extra = Symbol(3953 + (brFamily * 21 + br) * 4,4);
                    value += extra;
                    if (extra < 3) break;
                }
            }
            levels[loc] = value;
        }
        int sum = 0, dc = 0, shift = tw * th > 1024 ? 2 : tw * th > 256 ? 1 : 0;
        int dcQ = dcQuant[Mathf.Clamp(blockQ + (plane == 0 ? yDc : plane == 1 ? uDc : vDc),0,255)];
        int acQ = acQuant[Mathf.Clamp(blockQ + (plane == 0 ? 0 : plane == 1 ? uAc : vAc),0,255)];
        int weights = -1;
        if (usingMatrices && !lossless && txType < 9 && matrixLevel[plane] != 15)
        {
            int offset = matrixOffset[LogSize(w) * 4 + LogSize(h)];
            if (offset < 0) { Fail("Invalid AV1 quantization matrix dimensions."); return 0; }
            weights = (matrixLevel[plane] * 2 + pt) * 3344 + offset;
        }
        for (int k = 0; k < end && busy; k++)
        {
            int loc = oneD == 0 ? scan[k] : txType == 10 ? k / w * 36 + k % w : k % h * 36 + k / h;
            int value = levels[loc];
            if (value == 0) continue;
            int sign = k == 0 ? Symbol(1769 + ((qctx * 2 + pt) * 3 + (net == 0 ? 0 : net < 0 ? 1 : 2)) * 2,2)
                              : Binary(16384);
            if (k == 0) dc = sign == 0 ? 1 : -1;
            if (value == 15) value += Golomb();
            sum += value;
            int q = k == 0 ? dcQ : acQ;
            if (weights >= 0) q = (q * inverseWeights[weights + (loc % 36) * h + loc / 36] + 16) >> 5;
            int dequant = ((value * q) & 16777215) >> shift;
            residual[(loc / 36) * tw + loc % 36] = Mathf.Clamp(sign != 0 ? -dequant : dequant,-32768,32767);
        }
        return Mathf.Min(sum,63) | (dc << 8);
    }
    private void Coefficients()
    {
        int top = plane * 512 + px / 4, side = plane * 512 + py / 4;
        int a = 0, b = 0, net = 0;
        int visibleW = Mathf.Min(tw,(tx1 >> (plane == 0 ? 0 : sx)) - px);
        int visibleH = Mathf.Min(th,(ty1 >> (plane == 0 ? 0 : sy)) - py);
        for (int x = 0; x < visibleW / 4; x++)
        {
            int aboveCoeff = topCoeff[top + x];
            a |= aboveCoeff & 63;
            net += aboveCoeff >> 8;
        }
        for (int y = 0; y < visibleH / 4; y++)
        {
            int leftCoeff = sideCoeff[side + y];
            b |= leftCoeff & 63;
            net += leftCoeff >> 8;
        }
        int state = 0;
        nonZero = txType = 0;
        Array.Copy(zeroes,residual,tw*th);
        if (!skipped)
        {
            int tx = (LogSize(tw) + LogSize(th) + 1) >> 1;
            int ctx = 0;
            if (plane != 0)
                ctx = (planeW * planeH > tw*th ? 10 : 7) + (a == 0 ? 0 : 1) + (b == 0 ? 0 : 1);
            else if (planeW != tw || planeH != th)
                ctx = (a | b) == 0 ? 1 : (a == 0 || b == 0) ? ((a | b) < 4 ? 2 : 3) :
                        (a < 4 && b < 4) ? 4 : a < 4 || b < 4 ? 5 : 6;
            if (Symbol(1817 + ((qctx * 5 + tx) * 13 + ctx) * 2,2) == 0)
                state = ReadCoefficients(plane == 0 ? 0 : 1,tx,net);
        }
        for (int x = 0; x < visibleW / 4; x++) topCoeff[top + x] = state;
        for (int y = 0; y < visibleH / 4; y++) sideCoeff[side + y] = state;
    }
    private byte[] unitData;
    private int[] refTaps;
    private int Subexp(int bits, int k, int previous)
    {
        int count = 1 << bits, mk = 0, b = k, i = 0, value;
        while (count > mk + (3 << b) && Binary(16384) != 0)
        {
            mk += 1 << b;
            b = k + i++;
        }
        if (count > mk + (3 << b)) value = Literal(b);
        else
        {
            int n = count - mk;
            int width = LogTiles(n+1), m = (1 << width) - n;
            value = Literal(width - 1);
            if (value >= m) value = value * 2 - m + Binary(16384);
        }
        value += mk;
        bool flip = previous * 2 > count;
        int r = flip ? count - 1 - previous : previous;
        if (value <= 2*r) value = (value & 1) != 0 ? r - ((value+1)>>1) : r + (value>>1);
        return flip ? count - 1 - value : value;
    }
    private void RestorationUnits()
    {
        for (int p = 0; p < (mono ? 1 : 3); p++)
        {
            int type = restoreType[p];
            if (type == 0) continue;
            int dx = p == 0 ? 0 : sx, dy = p == 0 ? 0 : sy;
            int size = unitSize[p], x = sbX >> dx, y = sbY >> dy;
            int cols = Mathf.Max(1,(((codedWidth+dx)>>dx) + size/2)/size);
            int rows = Mathf.Max(1,(((codedHeight+dy)>>dy) + size/2)/size);
            if (x % size != 0 || y % size != 0 || x / size >= cols || y / size >= rows) continue;
            int offset = (p * 4096 + (y/size)*64 + x/size) * 8, baseIndex = p * 8;
            int filter = type == 1 ? Symbol(1762,3) :
                         type == 2 ? Symbol(1765,2) : Symbol(1767,2) * 2;
            unitData[offset] = (byte)filter;
            if (filter == 1)
            {
                for (int j = 0; j < 6; j++)
                {
                    int n = j % 3;
                    int min = n == 0 ? -5 : n == 1 ? -23 : -17;
                    int tap = n == 0 && p != 0 ? 0 :
                              min + Subexp(n+4,n+1,refTaps[baseIndex+j]-min);
                    refTaps[baseIndex+j] = tap;
                    unitData[offset+1+j] = (byte)(tap+128);
                }
            }
            else if (filter == 2)
            {
                int ep = Literal(4);
                int a = ep >= 10 && ep <= 13 ? 0 : Subexp(7,4,refTaps[baseIndex+6]+96)-96;
                int b = ep >= 14 ? Mathf.Clamp(128-a,-32,95) : Subexp(7,4,refTaps[baseIndex+7]+32)-32;
                unitData[offset+1] = (byte)ep;
                refTaps[baseIndex+6] = a;
                refTaps[baseIndex+7] = b;
                unitData[offset+2] = (byte)(a+128);
                unitData[offset+3] = (byte)(b+128);
            }
        }
    }
    private void StartIntraTile()
    {
        Array.Copy(intraModels,cdf,14513);
        for (int i = 14513; i < 14533; i += 4)
        {
            cdf[i] = 28160;
            cdf[i+1] = 32120;
            cdf[i+2] = 32677;
            cdf[i+3] = 0;
        }
        if (screen) Array.Copy(intraModels,18581,cdf,14557,448);
        if (segmented) Array.Copy(spatialCdf,0,cdf,14533,24);
        for (int i = 0; i < 4; i++) currentLf[i] = 0;
        currentQ = quantizerIndex;
        Array.Copy(zeroes,topCoeff,1536);
        Array.Copy(zeroes,sideCoeff,1536);
        for (int i = 0; i < 24; i += 8)
        {
            refTaps[i] = refTaps[i+3] = 3;
            refTaps[i+1] = refTaps[i+4] = -7;
            refTaps[i+2] = refTaps[i+5] = 15;
            refTaps[i+6] = -32;
            refTaps[i+7] = 31;
        }
        cursor = tileStart[tile];
        bitCount = 0;
        range = 32768;
        code = NextByte() << 15;
        code |= NextByte() << 7;
        pending = NextByte();
        code |= pending >> 1;
        tx0 = tileX[tile % tileCols];
        ty0 = tileY[tile / tileCols];
        tx1 = tileX[tile % tileCols + 1];
        ty1 = tileY[tile / tileCols + 1];
        sbX = tx0 - sbSize;
        sbY = ty0;
    }
    private void BeginIntra()
    {
        if (intraModels == null || intraModels.Length < 19029)
        {
            Fail("Configure the AVIF decoder in the Editor to install the general intra tables.");
            return;
        }
        if (cdf == null)
        {
            cdf = new int[15005];
            above = new int[512];
            left = new int[512];
            topCoeff = new int[1536];
            sideCoeff = new int[1536];
            blockStack = new int[80];
            levels = new int[1296];
            residual = new int[4096];
            refTaps = new int[24];
        }
        if (screen && paletteEdges == null)
        {
            paletteEdges = new int[18432];
            paletteColors = new int[24];
            paletteMap = new int[8192];
        }
        sx = subX ? 1 : 0;
        sy = subY ? 1 : 0;
        stride = (codedWidth + 7) & ~7;
        planeSize = stride * ((codedHeight + 7) & ~7);
        // A plane with RESTORE_NONE has no syntax to overwrite the previous item's units.
        if ((restoreType[0] | restoreType[1] | restoreType[2]) != 0) unitData = new byte[3 * 4096 * 8];
        samples = new byte[planeSize * 3];
        boundaries = new byte[planeSize * 3 / 4];
        tile = stackCount = decodedBlocks = 0;
        qctx = AvifQuantization.Context(quantizerIndex);
        inBlock = false;
        StartIntraTile();
    }
    private void IntraStep()
    {
        if (inBlock)
        {
            if (screen && mapPlane < 2) { PaletteStep(); return; }
            Coefficients();
            if (!busy) return;
            Rebuild();
            NextTransform();
            return;
        }
        if (stackCount > 0)
        {
            bh = blockStack[--stackCount];
            bw = blockStack[--stackCount];
            by = blockStack[--stackCount];
            bx = blockStack[--stackCount];
            if (bh < 0) Expand(bx,by,bw);
            else
            {
                BlockModes();
                decodedBlocks++;
            }
            return;
        }
        sbX += sbSize;
        if (sbX >= tx1)
        {
            sbX = tx0;
            sbY += sbSize;
            Array.Copy(zeroes,sideCoeff,1536);
        }
        if (sbY >= ty1)
        {
            int used = 1 + bitCount;
            int total = (tileEnd[tile] - tileStart[tile]) * 8;
            int marker = 128 >> (bitCount & 7);
            if (used > total || total - used > 7 || (data[tileEnd[tile]-1] & (2*marker-1)) != marker)
            {
                Fail("Invalid AV1 tile termination.");
                return;
            }
            if (++tile < tileCount) StartIntraTile();
            return;
        }
        cdefMask = 0;
        RestorationUnits();
        Push(sbX,sbY,sbSize,sbSize,true);
    }
    private int[] butterfly = { 14513,14549,14669,15005,15869,0,17981,18149 };
    private int[] lineA = new int[64], lineB = new int[64];
    private void InverseLine(int start, int step, int n, int kind, int shift, bool divide)
    {
        int[] src = lineA, dst = lineB;
        bool any = false;
        for (int i = 0; i < n; i++)
        {
            int x = residual[start+i*step];
            if (x != 0) any = true;
            src[i] = divide ? (x * 2896 + 2048) >> 12 : x;
        }
        if (!any) return;
        if (lossless)
        {
            int scale = step == 1 ? 2 : 0;
            int c = src[1] >> scale, b = src[3] >> scale;
            int a = (src[0] >> scale) + c, d = (src[2] >> scale) - b;
            int e = (a-d) >> 1;
            b = e - b;
            c = e - c;
            src[0] = a-b;
            src[1] = b;
            src[2] = c;
            src[3] = d+c;
        }
        else if (kind == 2)
        {
            for (int i = 0; i < n; i++)
                src[i] = n == 8 ? 2 * src[i] : ((n == 4 ? 5793 : 11586) * src[i] + 2048) >> 12;
        }
        else if (kind == 1 && n == 4)
        {
            int a = 1321*src[0] + 3803*src[2] + 2482*src[3];
            int b = 2482*src[0] - 1321*src[2] - 3803*src[3];
            int c = 3344*src[1], d = 3344*(src[0]-src[2]+src[3]);
            src[0] = (a+c+2048)>>12;
            src[1] = (b+c+2048)>>12;
            src[2] = (d+2048)>>12;
            src[3] = (a+b-c+2048)>>12;
        }
        else
        {
            // Each AV1 stage is a table of input pairs and two Q12 rotation weights.
            int index = LogSize(n) + kind * 5, at = butterfly[index];
            int end = at + n * 3 * (3 + 2 * LogSize(n) + 2 * kind);
            while (at < end)
            {
                for (int i = 0; i < n; i++)
                {
                    int pair = intraModels[at];
                    int t = src[pair & 63] * intraModels[at+1] + src[pair >> 6] * intraModels[at+2];
                    dst[i] = Mathf.Clamp((t + 2048) >> 12,-32768,32767);
                    at += 3;
                }
                int[] swap = src;
                src = dst;
                dst = swap;
            }
        }
        int bias = (1 << shift) >> 1;
        for (int i = 0; i < n; i++) residual[start + i*step] = (src[i]+bias) >> shift;
    }
    private void Inverse()
    {
        if (nonZero == 0) return;
        int horizontal = txType == 2 || txType == 3 ? 1 : txType == 9 || txType == 10 ? 2 : 0;
        int vertical = txType == 1 || txType == 3 ? 1 : txType == 9 || txType == 11 ? 2 : 0;
        int small = Mathf.Min(tw,th), big = Mathf.Max(tw,th);
        bool divide = big == small * 2;
        int shift = big == 4 || (small == 4 && big == 8) ? 0 : divide || small <= 8 && big <= 16 ? 1 : 2;
        if (nonZero == 1 && txType == 0 && !lossless)
        {
            int x = residual[0];
            if (divide) x = (x * 2896 + 2048) >> 12;
            x = (x * 2896 + 2048) >> 12;
            x = (x + ((1 << shift) >> 1)) >> shift;
            residual[0] = (((x * 2896 + 2048) >> 12) + 8) >> 4;
            return;
        }
        for (int y = 0; y < Mathf.Min(32,th); y++) InverseLine(y*tw,1,tw,horizontal,shift,divide);
        for (int x = 0; x < tw; x++) InverseLine(x,tw,th,vertical,lossless ? 0 : 4,false);
    }
    private int[] directions = {
        0, 0, 0, 1023, 0, 0, 547, 0, 0, 372, 0, 0, 0, 0, 273, 0,
        0, 215, 0, 0, 178, 0, 0, 151, 0, 0, 132, 0, 0, 116, 0, 0,
        102, 0, 0, 0, 90, 0, 0, 80, 0, 0, 71, 0, 0, 64, 0, 0,
        57, 0, 0, 51, 0, 0, 45, 0, 0, 0, 40, 0, 0, 35, 0, 0,
        31, 0, 0, 27, 0, 0, 23, 0, 0, 19, 0, 0, 15, 0, 0, 0,
        0, 11, 0, 0, 7, 0, 0, 3, 0, 0,
    };
    private int[] smooth = {
        255, 149, 85, 64, 255, 197, 146, 105, 73, 50, 37, 32, 255, 225, 196, 170,
        145, 123, 102, 84, 68, 54, 43, 33, 26, 20, 17, 16, 255, 240, 225, 210,
        196, 182, 169, 157, 145, 133, 122, 111, 101, 92, 83, 74, 66, 59, 52, 45,
        39, 34, 29, 25, 21, 17, 14, 12, 10, 9, 8, 8, 255, 248, 240, 233,
        225, 218, 210, 203, 196, 189, 182, 176, 169, 163, 156, 150, 144, 138, 133, 127,
        121, 116, 111, 106, 101, 96, 91, 86, 82, 77, 73, 69, 65, 61, 57, 54,
        50, 47, 44, 41, 38, 35, 32, 29, 27, 25, 22, 20, 18, 16, 15, 13,
        12, 10, 9, 8, 7, 6, 6, 5, 5, 4, 4, 4,
    };
    private int[] taps = {
        -6, 10, 0, 0, 0, 12, 0, 0, -5, 2, 10, 0, 0, 9, 0, 0,
        -3, 1, 1, 10, 0, 7, 0, 0, -3, 1, 1, 2, 10, 5, 0, 0,
        -4, 6, 0, 0, 0, 2, 12, 0, -3, 2, 6, 0, 0, 2, 9, 0,
        -3, 2, 2, 6, 0, 2, 7, 0, -3, 1, 2, 2, 6, 3, 5, 0,
        -10, 16, 0, 0, 0, 10, 0, 0, -6, 0, 16, 0, 0, 6, 0, 0,
        -4, 0, 0, 16, 0, 4, 0, 0, -2, 0, 0, 0, 16, 2, 0, 0,
        -10, 16, 0, 0, 0, 0, 10, 0, -6, 0, 16, 0, 0, 0, 6, 0,
        -4, 0, 0, 16, 0, 0, 4, 0, -2, 0, 0, 0, 16, 0, 2, 0,
        -8, 8, 0, 0, 0, 16, 0, 0, -8, 0, 8, 0, 0, 16, 0, 0,
        -8, 0, 0, 8, 0, 16, 0, 0, -8, 0, 0, 0, 8, 16, 0, 0,
        -4, 4, 0, 0, 0, 0, 16, 0, -4, 0, 4, 0, 0, 0, 16, 0,
        -4, 0, 0, 4, 0, 0, 16, 0, -4, 0, 0, 0, 4, 0, 16, 0,
        -2, 8, 0, 0, 0, 10, 0, 0, -1, 3, 8, 0, 0, 6, 0, 0,
        -1, 2, 3, 8, 0, 4, 0, 0, 0, 1, 2, 3, 8, 2, 0, 0,
        -1, 4, 0, 0, 0, 3, 10, 0, -1, 3, 4, 0, 0, 4, 6, 0,
        -1, 2, 3, 4, 0, 4, 4, 0, -1, 2, 2, 3, 4, 3, 3, 0,
        -12, 14, 0, 0, 0, 14, 0, 0, -10, 0, 14, 0, 0, 12, 0, 0,
        -9, 0, 0, 14, 0, 11, 0, 0, -8, 0, 0, 0, 14, 10, 0, 0,
        -10, 12, 0, 0, 0, 0, 14, 0, -9, 1, 12, 0, 0, 0, 12, 0,
        -8, 0, 0, 12, 0, 1, 11, 0, -7, 0, 0, 1, 12, 1, 9, 0,
    };
    private int[] angles = { 0,90,180,45,135,113,157,203,67 };
    private int[] north = new int[264], west = new int[264], edgeTemp = new int[132], cflPixels = new int[1024];
    private byte[] boundaries;
    private int planeBase, planeRight, planeBottom, planeLeft, planeTop;
    private bool smoothEdge;
    private int Cell(int x, int y)
    {
        return ((planeBase >> 4) + (y >> 2) * (stride >> 2) + (x >> 2)) * 4;
    }
    private int FilterStrength(int d)
    {
        int size = tw + th;
        if (smoothEdge)
        {
            if (size <= 8) return d >= 64 ? 2 : d >= 40 ? 1 : 0;
            if (size <= 16) return d >= 48 ? 2 : d >= 20 ? 1 : 0;
            return d >= (size <= 24 ? 4 : 1) ? 3 : 0;
        }
        if (size <= 16) return d >= (size == 8 ? 56 : 40) ? 1 : 0;
        if (size <= 24) return d >= 32 ? 3 : d >= 16 ? 2 : d >= 8 ? 1 : 0;
        if (size <= 32) return d >= 32 ? 3 : d >= 4 ? 2 : d >= 1 ? 1 : 0;
        return d == 0 ? 0 : 3;
    }
    private int PrepareEdge(int[] edge, int length, int d, bool available)
    {
        if (!edgeFilter || d == 0) return 0;
        int f = available ? FilterStrength(d) : 0;
        if (f != 0)
        {
            Array.Copy(edge,edgeTemp,length + 2);
            edgeTemp[0] = edgeTemp[1];
            edgeTemp[length+2] = edgeTemp[length+3] = edgeTemp[length+1];
            for (int i = 2; i < length+2; i++)
            {
                int a = edgeTemp[i-1]+edgeTemp[i+1], b = edgeTemp[i];
                edge[i] = (8 + (f == 1 ? 4*a + 8*b : f == 2 ? 5*a + 6*b :
                                 4*(a+b) + 2*(edgeTemp[i-2]+edgeTemp[i+2]))) >> 4;
            }
        }
        if (d >= 40 || tw+th > (smoothEdge ? 8 : 16)) return 0;
        edge[0] = edge[1];
        edge[length+2] = edge[length+1];
        Array.Copy(edge,edgeTemp,length + 3);
        for (int i = length - 1; i >= 0; i--)
        {
            int v = 9*(edgeTemp[i+1]+edgeTemp[i+2]) - edgeTemp[i] - edgeTemp[i+3];
            edge[2+i*2] = edgeTemp[i+2];
            edge[1+i*2] = Mathf.Clamp((v+8)>>4,0,255);
        }
        return 1;
    }
    private int Interpolate(int[] edge, int position, int scale, int length)
    {
        int loc = position << scale;
        int at = loc >> 6, end = (length - 1) << scale;
        if (at >= end) return edge[2+end];
        int frac = (loc >> 1) & 31;
        at = Mathf.Max(0,at+2);
        return (edge[at]*(32-frac) + edge[at+1]*frac + 16) >> 5;
    }
    private void FilterPredict(int mode)
    {
        // One prediction group consists of two rows of four pixels. References
        // inside this transform are predictions, before adding the residual.
        for (int y = 0; y < th; y += 2)
            for (int x = 0; x < tw; x += 4)
            {
                int off = y*tw + x;
                int a = y == 0 ? north[x+1] : x == 0 ? west[y+1] : cflPixels[off-tw-1];
                int b = y == 0 ? north[x+2] : cflPixels[off-tw];
                int c = y == 0 ? north[x+3] : cflPixels[off-tw+1];
                int d = y == 0 ? north[x+4] : cflPixels[off-tw+2];
                int e = y == 0 ? north[x+5] : cflPixels[off-tw+3];
                int f = x == 0 ? west[y+2] : cflPixels[off-1];
                int g = x == 0 ? west[y+3] : cflPixels[off+tw-1];
                for (int k = 0; k < 8; k++)
                {
                    int j = mode*64 + k*8;
                    int v = a*taps[j]+b*taps[j+1]+c*taps[j+2]+d*taps[j+3]+e*taps[j+4]+f*taps[j+5]+g*taps[j+6];
                    cflPixels[off+(k>>2)*tw+(k&3)] = Mathf.Clamp((v+8)>>4,0,255);
                }
            }
    }
    private int ChromaAverage()
    {
        int sum = 0;
        for (int y = 0; y < th; y++)
            for (int x = 0; x < tw; x++)
            {
                int p = Mathf.Min((py+y)<<sy,ty1-1-sy)*stride + Mathf.Min((px+x)<<sx,tx1-1-sx);
                int v = samples[p];
                if (sx != 0) v += samples[p+1];
                if (sy != 0) v += samples[p+stride] + samples[p+stride+1];
                v <<= 3-sx-sy;
                cflPixels[y*tw+x] = v;
                sum += v;
            }
        return (sum + tw*th/2)/(tw*th);
    }
    private void Rebuild()
    {
        Inverse();
        int dx = plane == 0 ? 0 : sx, dy = plane == 0 ? 0 : sy;
        planeBase = plane * planeSize;
        planeLeft = tx0 >> dx;
        planeRight = tx1 >> dx;
        planeTop = ty0 >> dy;
        planeBottom = ty1 >> dy;
        int w = Mathf.Min(tw,planeRight-px), h = Mathf.Min(th,planeBottom-py);
        int modeId = plane == 0 ? lumaMode : uvModeId;
        int angle = modeId > 0 && modeId <= 8 ? angles[modeId] + (plane == 0 ? lumaAngle : uvAngle) : 0;
        int offset = planeBase + py * stride + px;
        bool up = py > planeTop, side = px > planeLeft;
        int firstTop = up ? samples[offset-stride] : side ? samples[offset-1] : 127;
        int firstLeft = side ? samples[offset-1] : up ? samples[offset-stride] : 129;
        int corner = up && side ? samples[offset-stride-1] : up ? firstTop : side ? firstLeft : 128;
        int topLength = tw + (angle > 0 && angle < 90 ? th : 0), sideLength = th + (angle > 180 ? tw : 0);
        int sum = 0, last = firstTop;
        bool more = up;
        for (int x = 0; x < topLength; x++)
        {
            if (more && x >= tw && (x & 3) == 0 && px+x < planeRight)
                more = boundaries[Cell(px+x,py-1)] != 0;
            if (more && x < 2*tw && px+x < planeRight) last = samples[offset-stride+x];
            north[x+2] = last;
            if (up && x < tw) sum += last;
        }
        last = firstLeft;
        more = side;
        for (int y = 0; y < sideLength; y++)
        {
            if (more && y >= th && (y & 3) == 0 && py+y < planeBottom)
                more = boundaries[Cell(px-1,py+y)] != 0;
            if (more && y < 2*th && py+y < planeBottom) last = samples[offset-1+y*stride];
            west[y+2] = last;
            if (side && y < th) sum += last;
        }
        int count = (up ? tw : 0) + (side ? th : 0);
        int dc = count == 0 ? 128 : (sum+count/2)/count;
        if (edgeFilter && angle > 90 && angle < 180 && tw+th >= 24)
            corner = (5*(firstTop+firstLeft)+6*corner+8)>>4;
        north[1] = west[1] = corner;
        int topScale = 0, sideScale = 0, slopeX = 0, slopeY = 0;
        if (angle != 0 && angle != 90 && angle != 180)
        {
            int startX = (bx >> dx) & ~3, startY = (by >> dy) & ~3;
            smoothEdge = (startY > planeTop && (boundaries[Cell(startX,startY-1)+1] & 1) != 0) ||
                         (startX > planeLeft && (boundaries[Cell(startX-1,startY)+1] & 1) != 0);
            if (angle < 180)
            {
                topScale = PrepareEdge(north,topLength,Mathf.Abs(angle-90),up);
                slopeX = directions[angle < 90 ? angle : 180-angle];
            }
            if (angle > 90)
            {
                sideScale = PrepareEdge(west,sideLength,Mathf.Abs(angle-180),side);
                slopeY = directions[angle < 180 ? angle-90 : 270-angle];
            }
        }
        bool useFilter = plane == 0 && filterMode >= 0;
        if (useFilter) FilterPredict(filterMode);
        bool usePalette = (plane == 0 ? paletteY : paletteUV) != 0;
        int mapOrigin = (plane == 0 ? 0 : 4096) + 64*(py-planeY) + px-planeX;
        int average = modeId == 13 ? ChromaAverage() : 0, alpha = plane == 1 ? alphaU : alphaV;
        bool constant = nonZero == 1 && txType == 0 && !lossless;
        // Large flat regions are common in screen captures. Fill the first
        // row once and let the VM copy it instead of interpreting each pixel.
        if (modeId == 0 && !useFilter && !usePalette && (nonZero == 0 || constant) && w >= 8)
        {
            byte value = (byte)Mathf.Clamp(dc + residual[0],0,255);
            for (int x = 0; x < w; x++) samples[offset+x] = value;
            for (int y = 1; y < h; y++) Array.Copy(samples,offset,samples,offset+y*stride,w);
        }
        else for (int y = 0; y < h; y++)
        {
            int dst = offset+y*stride, v = west[y+2];
            for (int x = 0; x < w; x++)
            {
                int i = y*tw+x, u = north[x+2], pred = dc;
                if (usePalette) pred = paletteColors[8*plane + paletteMap[mapOrigin+64*y+x]];
                else if (useFilter) pred = cflPixels[i];
                else if (angle == 90) pred = u;
                else if (angle == 180) pred = v;
                else if (angle > 0 && angle < 90)
                    pred = Interpolate(north,64*x+(y+1)*slopeX,topScale,topLength);
                else if (angle > 180) pred = Interpolate(west,64*y+(x+1)*slopeY,sideScale,sideLength);
                else if (angle != 0)
                {
                    int loc = 64*x-(y+1)*slopeX;
                    pred = loc >= -64 ? Interpolate(north,loc,topScale,tw) :
                                        Interpolate(west,64*y-(x+1)*slopeY,sideScale,th);
                }
                else if (modeId >= 9 && modeId <= 11)
                {
                    int topWeight = smooth[th-4+y], sideWeight = smooth[tw-4+x];
                    int a = topWeight*u + (256-topWeight)*west[th+1];
                    int b = sideWeight*v + (256-sideWeight)*north[tw+1];
                    pred = modeId == 9 ? (a+b+256)>>9 : ((modeId == 10 ? a : b)+128)>>8;
                }
                else if (modeId == 12)
                {
                    int a = Mathf.Abs(u-corner), b = Mathf.Abs(v-corner), c = Mathf.Abs(u+v-2*corner);
                    pred = a <= b && a <= c ? v : b <= c ? u : corner;
                }
                else if (modeId == 13)
                {
                    int diff = alpha*(cflPixels[i]-average);
                    pred += diff < 0 ? -((-diff+32)>>6) : (diff+32)>>6;
                    pred = Mathf.Clamp(pred,0,255);
                }
                samples[dst+x] = (byte)Mathf.Clamp(pred+residual[constant ? 0 : i],0,255);
            }
        }
        // One RGBA8 cell per 4x4. R holds skip/CDEF and the segment ID. G stores
        // smooth context and vertical level. Each dimension fits five bits in
        // 4-pixel units, leaving three bits per channel for the horizontal level.
        int index = cdefBits == 0 ? 0 : cdefIndices[(by / 64) * 32 + bx / 64];
        int levelX = BlockLevel(plane == 0 ? 0 : plane + 1);
        int levelY = plane == 0 ? BlockLevel(1) : levelX;
        for (int y = 0; y < h; y += 4)
            for (int x = 0; x < w; x += 4)
            {
                int cell = Cell(px+x,py+y);
                boundaries[cell] = (byte)((segment << 5) | (skipped ? 1 : 2 + 4 * index));
                boundaries[cell+1] = (byte)((levelX << 1) | (modeId >= 9 && modeId <= 11 ? 1 : 0));
                boundaries[cell+2] = (byte)((tw >> 2) | ((levelY & 7) << 5));
                boundaries[cell+3] = (byte)((th >> 2) | ((levelY >> 3) << 5));
            }
    }


    private Texture2D intraSamples, intraBlocks, units;
    private RenderTexture vertical, deblocked, enhanced;
    private Texture2D UploadPlane(Texture2D previous, int columns, int rows, byte[] bytes)
    {
        if (!previous || previous.width != columns || previous.height != rows)
        {
            if (previous) Destroy(previous);
            previous = new Texture2D(columns, rows, TextureFormat.RGBA32, false, true);
        }
        previous.LoadRawTextureData(bytes);
        previous.Apply(false, false);
        return previous;
    }
    private void DisplayIntra()
    {
        int rows = blockRows * 24;
        intraSamples = UploadPlane(intraSamples, stride / 4, rows, samples);
        intraBlocks = UploadPlane(intraBlocks, stride / 4, rows / 4, boundaries);
        vertical = CodecBuffers.Surface(vertical, stride, rows, RenderTextureFormat.R8);
        deblocked = CodecBuffers.Surface(deblocked, stride, rows, RenderTextureFormat.R8);
        enhanced = CodecBuffers.Surface(enhanced, stride, rows, RenderTextureFormat.R8);
        mode = CodecBuffers.Surface(mode, blockColumns, blockRows, RenderTextureFormat.ARGB32);
        material.SetTexture("_IntraBlocks", intraBlocks);
        material.SetVector("_FilterParams", new Vector4(loopSharpness, damping, restoreType[0] == 0 ? 0 : unitSize[0],
                                                       (restoreType[1] | restoreType[2]) == 0 ? 0 : unitSize[1]));
        for (int i = 0; i < 4; i++)
            material.SetVector("_Strengths" + i, new Vector4(strengths[4*i], strengths[4*i+1],
                                                            strengths[4*i+2], strengths[4*i+3]));
        material.SetTexture("_IntraSamples", intraSamples);
        material.SetVector("_IntraSize", new Vector4(stride, blockRows * 8, mono ? -1 : sx, sy));
        DisplayParameters();
        output = CodecBuffers.Surface(output, width, height, RenderTextureFormat.ARGB32, true);
        status = CodecBuffers.Surface(status, 1, 1, RenderTextureFormat.ARGB32);
        Texture blank = Texture2D.blackTexture;
        material.SetInt("_Axis", 0);
        VRCGraphics.Blit(blank, vertical, material, DeblockPass);
        material.SetInt("_Axis", 1);
        VRCGraphics.Blit(vertical, deblocked, material, DeblockPass);
        material.SetTexture("_Deblocked", deblocked);
        VRCGraphics.Blit(blank, mode, material, IntraDirectionPass);
        material.SetTexture("_ModeTex", mode);
        VRCGraphics.Blit(blank, enhanced, material, CdefPass);
        if ((restoreType[0] | restoreType[1] | restoreType[2]) != 0)
        {
            units = UploadPlane(units, 128, 192, unitData);
            material.SetTexture("_UnitParams", units);
            material.SetTexture("_CdefOutput", enhanced);
            VRCGraphics.Blit(blank, vertical, material, RestorePass);
            material.SetTexture("_Filtered", vertical);
        }
        else material.SetTexture("_Filtered", enhanced);
        VRCGraphics.Blit(blank, output, material, IntraRgbPass);
        VRCGraphics.Blit(output, status);
        stage = OutputStage;
        readbackPending = true;
        VRCAsyncGPUReadback.Request(status, 0, TextureFormat.RGBA32, this);
    }
    private void DisplayParameters()
    {
        int x = (tileIndex % gridCols) * tileWidth, y = (tileIndex / gridCols) * tileHeight;
        material.SetVector("_ViewX", new Vector4(stepXX, stepYX, viewX - x, width));
        material.SetVector("_ViewY", new Vector4(stepXY, stepYY, viewY - y, height));
        material.SetVector("_SourceSize", new Vector4(codedWidth, codedHeight, chromaPosition, strengths[0]));
        float kr = matrix == 1 ? .2126f : matrix == 9 ? .2627f : .299f;
        float kb = matrix == 1 ? .0722f : matrix == 9 ? .0593f : .114f;
        float kg = 1f - kr - kb;
        material.SetVector("_Matrix", new Vector4(2 * (1 - kr), -2 * kb * (1 - kb) / kg,
                                                  -2 * kr * (1 - kr) / kg, 2 * (1 - kb)));
        material.SetVector("_Range", new Vector4(fullRange ? 0 : 16, fullRange ? 255 : 219,
                                                 fullRange ? 255 : 224, matrix));
    }
    private void BeginReconstruction()
    {
        int atlasRows = blockRows * (subsampleChroma ? 12 : 24);
        recon = CodecBuffers.Surface(recon, blockColumns * 8, atlasRows, RenderTextureFormat.ARGB32);
        predicted = CodecBuffers.Surface(predicted, blockColumns * 8, atlasRows, RenderTextureFormat.ARGB32);
        mode = CodecBuffers.Surface(mode, blockColumns, blockRows, RenderTextureFormat.ARGB32);
        uvMode = CodecBuffers.Surface(uvMode, blockColumns, blockRows, RenderTextureFormat.ARGB32);
        inverseRows = CodecBuffers.Surface(inverseRows, blockColumns * (subsampleChroma ? 24 : 48),
                                          blockRows, RenderTextureFormat.ARGBFloat);
        output = CodecBuffers.Surface(output, width, height, RenderTextureFormat.ARGB32, true);
        DisplayParameters();
        material.SetInt("_Chroma444", subsampleChroma ? 0 : 1);
        material.SetVector("_PhotoSize", new Vector4(blockColumns * 8, blockRows * 8, blockColumns, blockRows));
        material.SetVector("_AtlasSize", new Vector4(blockColumns * 8, atlasRows, 0, 0));
        // blockLimit is a multiple of 64, hence an even number of 16-block swaps.
        material.SetInt("_StateRows", stateRows);
        material.SetTexture("_EvenPackets", stateB);
        material.SetTexture("_OddPackets", stateA);
        material.SetInt("_QuantDc", dcQuant[Mathf.Clamp(quantizerIndex + yDc, 0, 255)]);
        material.SetInt("_QuantAc", acQuant[quantizerIndex]);
        material.SetInt("_QuantUvDc", dcQuant[Mathf.Clamp(quantizerIndex + uDc, 0, 255)]);
        material.SetInt("_QuantUvAc", acQuant[Mathf.Clamp(quantizerIndex + uAc, 0, 255)]);
        material.SetTexture("_ReconTex", recon);
        material.SetTexture("_Predicted", predicted);
        material.SetTexture("_ModeTex", mode);
        material.SetTexture("_UvModeTex", uvMode);
        material.SetTexture("_OptimizedTex", inverseRows);
        material.SetInt("_DecodeChroma", 0);
        VRCGraphics.Blit(Texture2D.blackTexture, mode, material, ModesPass);
        material.SetInt("_DecodeChroma", 1);
        VRCGraphics.Blit(Texture2D.blackTexture, uvMode, material, ModesPass);
        VRCGraphics.Blit(Texture2D.blackTexture, inverseRows, material, RowsPass);
        stage = ReconstructionStage;
        diagonal = 0;
    }
    private void Reconstruct()
    {
        // Chroma trails luma by one diagonal so CfL always reads completed luma.
        int diagonals = blockColumns + 2 * blockRows - 1;
        int stop = diagonal + Mathf.Clamp(diagonalsPerFrame, 1, diagonals - diagonal);
        Texture blank = Texture2D.blackTexture;
        for (; diagonal < stop; diagonal++)
        {
            material.SetInt("_Diagonal", diagonal);
            VRCGraphics.Blit(blank, predicted, material, PredictPass);
            VRCGraphics.Blit(blank, recon, material, CommitPass);
        }
        progress = .75f + .25f * diagonal / diagonals;
        if (diagonal < diagonals) return;
        VRCGraphics.Blit(blank, mode, material, DirectionPass);
        VRCGraphics.Blit(blank, output, material, RgbPass);
        // Fence the final RGB pass before publishing completion; pixels stay on the GPU.
        VRCGraphics.Blit(output, status);
        stage = OutputStage;
        readbackPending = true;
        VRCAsyncGPUReadback.Request(status, 0, TextureFormat.RGBA32, this);
    }

    private void OnDestroy()
    {
        if (ownsMaterials)
        {
            Destroy(material);
            Destroy(entropyMaterial);
        }
        if (upload) Destroy(upload);
        if (intraSamples) Destroy(intraSamples);
        if (intraBlocks) Destroy(intraBlocks);
        if (units) Destroy(units);
        CodecBuffers.Release(new RenderTexture[] { stateA, stateB, status, recon, predicted, mode,
                                                   uvMode, inverseRows, output, vertical, deblocked, enhanced });
    }
}
}
