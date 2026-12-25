// Restricted still-image AV1 decoding; AOM range arithmetic, BSD-2-Clause + PATENTS.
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
    private const int EntropyStage = 0, ReconstructionStage = 1, OutputStage = 2;
    private const int InitializePass = 0, DecodePass = 1, CopyPass = 2, StatusPass = 3;
    private const int DirectionPass = 9, CommitPass = 10, ModesPass = 17, PredictPass = 18,
                      RgbPass = 19, RowsPass = 20;
    private const int ChunkBlocks = 16;
    private int stateRows;
    private RenderTexture stateA, stateB, status, recon, predicted, mode, uvMode, inverseRows, output;
    private int[] dcQuant = AvifQuantization.CreateDcQuant(), acQuant = AvifQuantization.CreateAcQuant();

    public void BeginDecoding()
    {
        if (busy || readbackPending) return;
        CancelDecoding();
        data = inputAvif;
        if (data == null || !material || !entropyMaterial || !materialSource || !initialCdf)
        {
            Fail(
                "AVIF decoding requires configured GPU materials/tables and a complete still-image payload.");
            return;
        }
        busy = true;
        startedAt = Time.realtimeSinceStartup;
        if (!ReadProfile()) return;
        if (!ownsMaterials)
        {
            // Slot order matches ConfigureGpuDecoder: reconstruction, entropy.
            Material[] materials = materialSource.materials;
            material = materials[0];
            entropyMaterial = materials[1];
            ownsMaterials = true;
        }
        blockColumns = width / 8;
        blockRows = height / 8;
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
        if (stage == EntropyStage)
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
            resultTexture = output;
            busy = false;
            complete = true;
            progress = 1;
            elapsedSeconds = Time.realtimeSinceStartup - startedAt;
            return;
        }
        if (bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 0 || bytes[3] != 0)
        {
            Fail("Invalid or unsupported AV1 entropy stream.");
            return;
        }
        decodedBlocks = blockColumns * blockRows;
        BeginReconstruction();
    }
    private void Fail(string message)
    {
        busy = false;
        complete = false;
        error = message;
    }
    private int UInt32(int pos)
    {
        if (pos < 0 || pos > data.Length - 4)
        {
            Fail("Truncated AVIF box.");
            return 0;
        }
        uint size = ((uint)data[pos] << 24) | ((uint)data[pos + 1] << 16) | ((uint)data[pos + 2] << 8) |
                    data[pos + 3];
        if (size > int.MaxValue)
        {
            Fail("Oversized AVIF box.");
            return 0;
        }
        return (int)size;
    }
    private bool Tag(int pos, string tag)
    {
        if (pos < 0 || pos > data.Length - 4) return false;
        for (int i = 0; i < 4; i++)
            if (data[pos + i] != tag[i]) return false;
        return true;
    }
    private int Byte()
    {
        if (byteOffset >= obuEnd)
        {
            Fail("Truncated AVIF payload.");
            return 0;
        }
        return data[byteOffset++];
    }
    private int Leb()
    {
        int value = 0;
        for (int i = 0; i < 4; i++)
        {
            int b = Byte();
            value |= (b & 127) << (7 * i);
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
    private void Expect(int value, int count)
    {
        if (busy && Bits(count) != value)
            Fail("Unsupported AVIF profile; use this library's single-image encoder.");
    }
    private bool ReadProfile()
    {
        if (!Tag(4, "ftyp") || !Tag(8, "avif"))
        {
            Fail("Not an AVIF image.");
            return false;
        }
        int payload = -1;
        for (int pos = 0; pos < data.Length && busy;)
        {
            int size = UInt32(pos);
            if (!busy || size < 8 || size > data.Length - pos)
            {
                Fail("Invalid AVIF box bounds.");
                break;
            }
            if (Tag(pos + 4, "mdat"))
            {
                if (payload != -1)
                {
                    Fail("Multiple AVIF payloads.");
                    break;
                }
                payload = pos + 8;
                obuEnd = pos + size;
            }
            pos += size;
        }
        if (!busy) return false;
        if (payload < 0)
        {
            Fail("Missing AVIF image payload.");
            return false;
        }
        byteOffset = payload;
        if (Byte() != 0x12 || Byte() != 0 || Byte() != 0x0a)
        {
            Fail("Unsupported AV1 sequence.");
            return false;
        }
        int sequenceLength = Leb();
        if (sequenceLength < 1 || sequenceLength > obuEnd - byteOffset)
        {
            Fail("Invalid sequence bounds.");
            return false;
        }
        bitOffset = byteOffset * 8;
        headerEnd = byteOffset + sequenceLength;
        int profile = Bits(3);
        if (profile != 0 && profile != 1)
        {
            Fail("Unsupported AV1 color profile.");
            return false;
        }
        subsampleChroma = profile == 0;
        Expect(3, 2); // Still picture and reduced header.
        int level = Bits(5);
        Expect(255, 8); // Two 16-bit dimension fields.
        width = Bits(16) + 1;
        height = Bits(16) + 1;
        if (width < 16 || height < 16 || width > 1920 || height > 1920 || width % 8 != 0 || height % 8 != 0 ||
            width * height > 2073600 || level != (width * height > 665856 ? 8 : 4))
        {
            Fail("Unsupported AVIF dimensions or AV1 level.");
            return false;
        }
        Expect(2, 6);
        Expect(0, 1);
        if (subsampleChroma) Expect(0, 1);
        Expect(1, 1);
        Expect(0x010d06, 24); // Primaries, transfer and matrix.
        Expect(1, 1);
        if (subsampleChroma) Expect(0, 2);
        Expect(0, 1);
        Expect(0, 1);
        Expect(1, 1);
        while (busy && bitOffset < headerEnd * 8)
            Expect(0, 1);
        byteOffset = headerEnd;
        if (!busy || Byte() != 0x32)
        {
            if (busy) Fail("Missing AV1 frame.");
            return false;
        }
        int frameLength = Leb();
        if (frameLength != obuEnd - byteOffset)
        {
            Fail("Invalid AV1 frame length.");
            return false;
        }
        bitOffset = byteOffset * 8;
        headerEnd = obuEnd;
        // Probability adaptation is signaled per image; reconstruction is unchanged.
        disableCdfUpdate = Bits(1) != 0;
        Expect(0, 1);
        Expect(0, 1);
        Expect(1, 1);
        if (width > 64) Expect(0, 1);
        if (height > 64) Expect(0, 1);
        quantizerIndex = Bits(8);
        Expect(0, 1);
        for (int i = 0; i < 2; i++)
        {
            Expect(1, 1);
            Expect(112, 7);
        }
        Expect(0, 19); // No quantization matrices, segmentation, delta Q or loop filtering.
        Expect(1, 2);
        Expect(0, 2);
        Expect(26, 6);
        Expect(0, 6);
        Expect(0, 1);
        Expect(1, 1);
        while (busy && (bitOffset & 7) != 0)
            Expect(0, 1);
        byteOffset = bitOffset / 8;
        if (byteOffset >= obuEnd || quantizerIndex == 0)
            Fail("Missing AV1 tile or unsupported lossless mode.");
        return busy;
    }

    private void BeginReconstruction()
    {
        int atlasRows = blockRows * (subsampleChroma ? 12 : 24);
        recon = CodecBuffers.Surface(recon, width, atlasRows, RenderTextureFormat.ARGB32);
        predicted = CodecBuffers.Surface(predicted, width, atlasRows, RenderTextureFormat.ARGB32);
        mode = CodecBuffers.Surface(mode, blockColumns, blockRows, RenderTextureFormat.ARGB32);
        uvMode = CodecBuffers.Surface(uvMode, blockColumns, blockRows, RenderTextureFormat.ARGB32);
        inverseRows = CodecBuffers.Surface(inverseRows, blockColumns * (subsampleChroma ? 24 : 48),
                                          blockRows, RenderTextureFormat.ARGBFloat);
        output = CodecBuffers.Surface(output, width, height, RenderTextureFormat.ARGB32, true);
        material.SetInt("_Chroma444", subsampleChroma ? 0 : 1);
        material.SetVector("_PhotoSize", new Vector4(width, height, blockColumns, blockRows));
        material.SetVector("_AtlasSize", new Vector4(width, atlasRows, 0, 0));
        // blockLimit is a multiple of 64, hence an even number of 16-block swaps.
        material.SetInt("_StateRows", stateRows);
        material.SetTexture("_EvenPackets", stateB);
        material.SetTexture("_OddPackets", stateA);
        material.SetInt("_QuantDc", dcQuant[quantizerIndex]);
        material.SetInt("_QuantAc", acQuant[quantizerIndex]);
        int uvIndex = Mathf.Max(0, quantizerIndex - 16);
        material.SetInt("_QuantUvDc", dcQuant[uvIndex]);
        material.SetInt("_QuantUvAc", acQuant[uvIndex]);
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
        CodecBuffers.Release(new RenderTexture[] { stateA, stateB, status, recon, predicted, mode,
                                                   uvMode, inverseRows, output });
    }
}
}
