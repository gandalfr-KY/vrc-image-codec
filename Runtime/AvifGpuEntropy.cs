// AV1 arithmetic: Alliance for Open Media, BSD-2-Clause + PATENTS.
using System;
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.SDK3.Rendering;

namespace VrcImageCodec
{
// The syntax count sizes both the adaptive coding buffers and a bounded final readback.
[AddComponentMenu("")]
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class AvifGpuEntropy : UdonSharpBehaviour
{
    public Material syntaxMaterial, cdfMaterial, rangeMaterial;
    [HideInInspector]
    public Renderer materialSource;
    public Texture2D initialCdf, containerHeaders;
    public bool subsampleChroma = true;
    public int width = 640, height = 360;
    [HideInInspector]
    public Vector4 headerSizes, headerPatch;
    [HideInInspector]
    public int quantizerBit;
    [HideInInspector]
    public bool busy, complete, readbackPending;
    [HideInInspector]
    public string error = "";
    [HideInInspector]
    public byte[] result;
    private RenderTexture prefixA, prefixB, countTexture, events;
    private RenderTexture sortedA, sortedB, cdfCheckpoints, intervals, resolvedTokens;
    private RenderTexture rangeCheckpoints, rangeCount, rangeDigits, rangeOutput;
    private const int SyntaxCountStage = 0, ImageStage = 1;
    // Pass numbers follow the syntax, CDF and range shaders respectively.
    private const int CountPass = 0, ScanPass = 1, TotalPass = 2, EventsPass = 3;
    private const int RecordsPass = 0, MergePass = 1, CdfCheckpointsPass = 2, IntervalsPass = 3,
                      TokensPass = 4;
    private const int RangeCheckpointsPass = 0, ByteCountPass = 1, DigitsPass = 2, AssemblePass = 3;
    private int readbackStage, outputCapacity;

    private byte[] countReadback = new byte[4];
    private byte[] imageReadback;
    private bool ownsMaterials;

    public void BeginEncoding(RenderTexture packet, int quantizerIndex)
    {
        if (!ownsMaterials)
        {
            // Slot order matches ConfigureEntropy: syntax, CDF, range.
            Material[] materials = materialSource.materials;
            syntaxMaterial = materials[0];
            cdfMaterial = materials[1];
            rangeMaterial = materials[2];
            ownsMaterials = true;
        }
        busy = true;
        complete = false;
        error = "";
        result = null;
        int cols = (width + 7) / 8, rows = (height + 7) / 8;
        int blocks = ((cols + 7) / 8) * ((rows + 7) / 8) * 64;
        prefixA = CodecBuffers.Surface(prefixA, 1024, (blocks + 1023) / 1024, RenderTextureFormat.RFloat);
        prefixB = CodecBuffers.Surface(prefixB, 1024, prefixA.height, RenderTextureFormat.RFloat);
        countTexture = CodecBuffers.Surface(countTexture, 1, 1, RenderTextureFormat.ARGB32);
        syntaxMaterial.SetInt("_Chroma444", subsampleChroma ? 0 : 1);
        syntaxMaterial.SetInt("_Cols", cols);
        syntaxMaterial.SetInt("_Rows", rows);
        syntaxMaterial.SetInt("_Blocks", blocks);
        syntaxMaterial.SetInt("_Qctx", AvifQuantization.Context(quantizerIndex));
        syntaxMaterial.SetTexture("_Packet", packet);
        rangeMaterial.SetTexture("_Headers", containerHeaders);
        rangeMaterial.SetVector("_HeaderSizes", headerSizes);
        rangeMaterial.SetVector("_HeaderPatch", headerPatch);
        rangeMaterial.SetInt("_QuantBit", quantizerBit);
        rangeMaterial.SetInt("_QuantIndex", quantizerIndex);
        Texture blank = Texture2D.blackTexture;
        VRCGraphics.Blit(blank, prefixA, syntaxMaterial, CountPass);
        for (int step = 1; step < blocks; step *= 2)
        {
            syntaxMaterial.SetTexture("_Prefix", prefixA);
            syntaxMaterial.SetInt("_Stride", step);
            VRCGraphics.Blit(blank, prefixB, syntaxMaterial, ScanPass);
            RenderTexture swap = prefixA;
            prefixA = prefixB;
            prefixB = swap;
        }
        syntaxMaterial.SetTexture("_Prefix", prefixA);
        VRCGraphics.Blit(blank, countTexture, syntaxMaterial, TotalPass);
        readbackStage = SyntaxCountStage;
        readbackPending = true;
        VRCAsyncGPUReadback.Request(countTexture, 0, TextureFormat.RGBA32, this);
    }

    private void EncodeRecords(int count)
    {
        int rows = CodecBuffers.ReusableRows(events ? events.height : 0, (count + 1023) / 1024);
        events = CodecBuffers.Surface(events, 1024, rows, RenderTextureFormat.ARGB32);
        sortedA = CodecBuffers.Surface(sortedA, 1024, rows, RenderTextureFormat.RGFloat);
        sortedB = CodecBuffers.Surface(sortedB, 1024, rows, RenderTextureFormat.RGFloat);
        cdfCheckpoints = CodecBuffers.Surface(cdfCheckpoints, 1024, (((count + 255) / 256) * 4 + 1023) / 1024,
                                              RenderTextureFormat.ARGBFloat);
        intervals = CodecBuffers.Surface(intervals, 1024, rows, RenderTextureFormat.RGFloat);
        resolvedTokens = CodecBuffers.Surface(resolvedTokens, 1024, rows, RenderTextureFormat.RFloat);
        syntaxMaterial.SetInt("_Count", count);
        Texture blank = Texture2D.blackTexture;
        VRCGraphics.Blit(blank, events, syntaxMaterial, EventsPass);
        cdfMaterial.SetInt("_Count", count);
        cdfMaterial.SetTexture("_Events", events);
        cdfMaterial.SetTexture("_Initial", initialCdf);
        VRCGraphics.Blit(blank, sortedA, cdfMaterial, RecordsPass);
        for (int run = 1; run < count; run *= 2)
        {
            cdfMaterial.SetTexture("_Sorted", sortedA);
            cdfMaterial.SetInt("_Run", run);
            VRCGraphics.Blit(blank, sortedB, cdfMaterial, MergePass);
            RenderTexture swap = sortedA;
            sortedA = sortedB;
            sortedB = swap;
        }
        cdfMaterial.SetTexture("_Sorted", sortedA);
        cdfMaterial.SetTexture("_Checkpoints", cdfCheckpoints);
        cdfMaterial.SetTexture("_Intervals", intervals);
        VRCGraphics.Blit(blank, cdfCheckpoints, cdfMaterial, CdfCheckpointsPass);
        VRCGraphics.Blit(blank, intervals, cdfMaterial, IntervalsPass);
        VRCGraphics.Blit(blank, resolvedTokens, cdfMaterial, TokensPass);
        // Two pixels per checkpoint, tiled rather than assuming a device's maximum texture width.
        int checkpointPixels = 2 * ((count + 2047) / 2048 + 1);
        int checkpointColumns = Mathf.Min(CodecBuffers.ByteTextureColumns, checkpointPixels);
        rangeCheckpoints = CodecBuffers.Surface(
            rangeCheckpoints, checkpointColumns,
            (checkpointPixels + checkpointColumns - 1) / checkpointColumns, RenderTextureFormat.ARGBFloat);
        rangeMaterial.SetInt("_CheckpointWidth", checkpointColumns);
        rangeCount = CodecBuffers.Surface(rangeCount, 1, 1, RenderTextureFormat.ARGBFloat);
        rangeMaterial.SetInt("_TokenCount", count);
        rangeMaterial.SetTexture("_Tokens", resolvedTokens);
        rangeMaterial.SetTexture("_Checkpoints", rangeCheckpoints);
        rangeMaterial.SetTexture("_Counts", rangeCount);
        VRCGraphics.Blit(blank, rangeCheckpoints, rangeMaterial, RangeCheckpointsPass);
        VRCGraphics.Blit(blank, rangeCount, rangeMaterial, ByteCountPass);
        // Every range interval is at least 4, so normalization shifts by at most 13 bits.
        // Initial rangeCount = -9 and FinishRange adds 10: ceil((13 * count + 1) / 8).
        // The fourth header includes the longest possible LEB128 frame length.
        outputCapacity = (int)headerSizes.w + (13 * count + 8) / 8;
        int columns = CodecBuffers.ByteTextureColumns;
        int requiredRows = (outputCapacity + CodecBuffers.LengthPrefixBytes + 4 * columns - 1) / (4 * columns);
        int outputRows = CodecBuffers.ReusableRows(rangeOutput ? rangeOutput.height : 0, requiredRows);
        // Each unpropagated digit is at most 9 bits, exactly representable in half precision.
        rangeDigits = CodecBuffers.Surface(rangeDigits, columns, outputRows, RenderTextureFormat.ARGBHalf);
        rangeOutput = CodecBuffers.Surface(rangeOutput, columns, outputRows, RenderTextureFormat.ARGB32);
        rangeMaterial.SetInt("_ByteTextureWidth", columns);
        rangeMaterial.SetTexture("_Digits", rangeDigits);
        VRCGraphics.Blit(blank, rangeDigits, rangeMaterial, DigitsPass);
        VRCGraphics.Blit(blank, rangeOutput, rangeMaterial, AssemblePass);
        int readbackBytes = columns * outputRows * 4;
        if (imageReadback == null || imageReadback.Length != readbackBytes)
            imageReadback = new byte[readbackBytes];
        readbackStage = ImageStage;
        readbackPending = true;
        VRCAsyncGPUReadback.Request(rangeOutput, 0, TextureFormat.RGBA32, this);
    }

    public void CancelEncoding()
    {
        busy = complete = false;
        result = null;
        error = "";
        // An outstanding readback must drain before reusing resources.
    }

    public override void OnAsyncGpuReadbackComplete(VRCAsyncGPUReadbackRequest request)
    {
        readbackPending = false;
        if (!busy) return;
        byte[] bytes = readbackStage == ImageStage ? imageReadback : countReadback;
        if (request.hasError || !request.TryGetData(bytes))
        {
            busy = false;
            error = "AVIF GPU readback failed.";
            return;
        }
        int length = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24);
        if (readbackStage == SyntaxCountStage)
        {
            if (length < 1)
            {
                busy = false;
                error = "AV1 syntax is empty.";
                return;
            }
            EncodeRecords(length);
            return;
        }
        if (length <= 0 || length > outputCapacity)
        {
            busy = false;
            error = "Invalid GPU-generated AVIF length.";
            return;
        }
        result = new byte[length];
        Array.Copy(bytes, CodecBuffers.LengthPrefixBytes, result, 0, length);
        busy = false;
        complete = true;
    }

    private void OnDestroy()
    {
        if (ownsMaterials)
        {
            Destroy(syntaxMaterial);
            Destroy(cdfMaterial);
            Destroy(rangeMaterial);
        }
        RenderTexture[] textures = { prefixA,        prefixB,
                                     countTexture,   events,
                                     sortedA,        sortedB,
                                     cdfCheckpoints, intervals,
                                     resolvedTokens, rangeCheckpoints,
                                     rangeCount,     rangeDigits,
                                     rangeOutput };
        CodecBuffers.Release(textures);
    }
}
}
