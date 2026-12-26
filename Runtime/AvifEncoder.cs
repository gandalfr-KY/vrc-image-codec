using UdonSharp;
using UnityEngine;

namespace VrcImageCodec
{
// Coordinates GPU stages. Image coding and AVIF assembly stay on the GPU.
[AddComponentMenu("")]
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class AvifEncoder : UdonSharpBehaviour
{
    public const int DefaultQuality = 60;
    public bool subsampleChroma = true;
    public int width = 640, height = 360;
    [Range(0, 100)]
    public int quality = DefaultQuality;
    public AvifGpuTransform gpuTransform;
    public AvifGpuEntropy gpuEntropy;
    [HideInInspector]
    public byte[] resultAvif;
    [HideInInspector]
    public bool busy, complete;
    [HideInInspector]
    public string error = "";
    [HideInInspector]
    public float progress, elapsedSeconds, cpuSeconds, maxStepMs, lastWorkTime;
    private float startedAt;
    private const int TransformStage = 0, EntropyStage = 1;
    private int stage, quantizerIndex;
    private int[] dcQuant = AvifQuantization.CreateDcQuant();
    private int[] acQuant = AvifQuantization.CreateAcQuant();

    public void BeginEncoding()
    {
        if (gpuEntropy && gpuEntropy.readbackPending)
        {
            error = "Previous AVIF GPU readback is still pending.";
            return;
        }
        CancelEncoding();
        if (!gpuTransform || !gpuEntropy || !gpuTransform.material || !gpuEntropy.syntaxMaterial ||
            !gpuEntropy.cdfMaterial || !gpuEntropy.rangeMaterial || !gpuEntropy.materialSource ||
            !gpuEntropy.initialCdf || !gpuEntropy.containerHeaders || width != gpuEntropy.width ||
            height != gpuEntropy.height || subsampleChroma != gpuEntropy.subsampleChroma || quality < 0 ||
            quality > 100)
        {
            error = "Configure the encoder's GPU resources and dimensions before encoding.";
            return;
        }
        quantizerIndex = Mathf.Clamp((100 - quality) * 255 / 100 + 16, 1, 255);
        gpuTransform.subsampleChroma = subsampleChroma;
        gpuTransform.width = width;
        gpuTransform.height = height;
        gpuTransform.quantDc = dcQuant[quantizerIndex];
        gpuTransform.quantAc = acQuant[quantizerIndex];
        startedAt = lastWorkTime = Time.realtimeSinceStartup;
        elapsedSeconds = cpuSeconds = maxStepMs = 0;
        gpuTransform.BeginTransform();
        if (!gpuTransform.busy)
        {
            error = gpuTransform.error;
            return;
        }
        // BeginTransform has acquired this instance's material. Never modify the shared template.
        int uvIndex = Mathf.Max(0, quantizerIndex - 16);
        gpuTransform.material.SetInt("_QuantUvDc", dcQuant[uvIndex]);
        gpuTransform.material.SetInt("_QuantUvAc", acQuant[uvIndex]);
        busy = true;
        stage = TransformStage;
    }

    public void CancelEncoding()
    {
        if (gpuTransform) gpuTransform.CancelTransform();
        if (gpuEntropy) gpuEntropy.CancelEncoding();
        busy = complete = false;
        error = "";
        resultAvif = null;
        progress = 0;
    }

    private void Update()
    {
        if (busy) StepEncoding();
    }

    public void StepEncoding()
    {
        if (!busy) return;
        lastWorkTime = Time.realtimeSinceStartup;
        elapsedSeconds = lastWorkTime - startedAt;
        if (stage == TransformStage && gpuTransform.busy) return;
        if (stage == EntropyStage && gpuEntropy.busy) return;
        float before = Time.realtimeSinceStartup;
        if (stage == TransformStage)
        {
            if (!gpuTransform.complete)
            {
                Fail(gpuTransform.error);
                return;
            }
            gpuEntropy.BeginEncoding(gpuTransform.packedTexture, quantizerIndex);
            stage = EntropyStage;
            progress = .8f;
            float work = Time.realtimeSinceStartup - before;
            cpuSeconds += work;
            maxStepMs = Mathf.Max(maxStepMs, work * 1000);
            return;
        }
        if (!gpuEntropy.complete)
        {
            Fail(gpuEntropy.error);
            return;
        }
        resultAvif = gpuEntropy.result;
        gpuEntropy.result = null;
        busy = false;
        complete = true;
        progress = 1;
    }

    private void Fail(string message)
    {
        busy = complete = false;
        error = message;
    }
}
}
