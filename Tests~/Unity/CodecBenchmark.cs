#if UNITY_EDITOR
using System;
using System.IO;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.SDKBase;
using VRC.Udon;

// Only orchestration, file output and validation readbacks are native C#.
// All measured conversion is performed by the production compiled Udon components.
[DefaultExecutionOrder(32000)]
public class CodecBenchmark : MonoBehaviour
{
    public UdonBehaviour[] encoders, decoders;
    public RenderTexture input;
    public string directory;
    public int width, height;
    public bool subsampleChroma, avifOnly;
    public string[] external;
    bool External => external != null && external.Length > 0;
    [Serializable]
    public class Measurement
    {
        public string id, codec, image, sampling, error;
        public int width, height, quality, bytes, encodeFrames, decodeFrames;
        public double encodeSeconds, decodeSeconds;
        public double maxEncodeFrameMs, maxDecodeFrameMs;
    }
    int job, phase, firstFrame, oldFrameRate, oldVsync;
    double startedAt, previousFrame, lastSample;
    bool oldRunInBackground;
    Texture2D source;
    Measurement measurement;
    RenderTexture display;
    static readonly string[] Images = { "library", "bar", "lounge" };
    int Codec => External || avifOnly ? 0 : job % 2;
    int Quality => 60 + job / 6 * 10;
    string Image => Images[job / 2 % 3];

    void Start()
    {
        foreach (var bridge in Resources
                     .FindObjectsOfTypeAll<VRC.SDK3.ClientSim.ClientSimUdonInputBehaviour>())
            if (bridge.gameObject.scene.IsValid()) bridge.enabled = false;
        oldFrameRate = Application.targetFrameRate;
        oldVsync = QualitySettings.vSyncCount;
        Application.targetFrameRate = 60;
        QualitySettings.vSyncCount = 0;
        oldRunInBackground = Application.runInBackground;
        Application.runInBackground = true;
        startedAt = previousFrame = Time.realtimeSinceStartupAsDouble;
    }

    void Begin()
    {
        if (External)
        {
            byte[] bytes = File.ReadAllBytes(external[job]);
            measurement = new Measurement { id = Path.GetFileNameWithoutExtension(external[job]),
                                            codec = "AVIF", bytes = bytes.Length };
            StartDecode(bytes);
            return;
        }
        if (source) Destroy(source);
        source = new Texture2D(2, 2, TextureFormat.RGBA32, false, false);
        if (!source.LoadImage(File.ReadAllBytes(Path.Combine(directory, "images", Image + ".png"))))
            throw new InvalidDataException("Cannot load fixture: " + Image);
        Graphics.Blit(source, input);
        measurement = new Measurement { codec = Codec == 0 ? "AVIF" : "JPEG",
                                        image = Image,
                                        width = width,
                                        height = height,
                                        quality = Quality,
                                        sampling = subsampleChroma ? "420" : "444" };
        measurement.id = Image + "-" + width + "x" + height + "-" + measurement.codec + "-" +
                         measurement.sampling + "-q" + Quality;
        encoders[Codec].SetProgramVariable("quality", Quality);
        startedAt = lastSample = Time.realtimeSinceStartupAsDouble;
        firstFrame = Time.frameCount;
        phase = 1;
        encoders[Codec].SendCustomEvent("BeginEncoding");
    }

    void StartDecode(byte[] bytes)
    {
        decoders[Codec].SetProgramVariable(Codec == 0 ? "inputAvif" : "inputJpeg", bytes);
        startedAt = lastSample = Time.realtimeSinceStartupAsDouble;
        firstFrame = Time.frameCount;
        phase = 2;
        decoders[Codec].SendCustomEvent("BeginDecoding");
    }

    void LateUpdate()
    {
        try
        {
            Advance();
        }
        catch (Exception exception)
        {
            File.WriteAllText(Path.Combine(directory, "error.txt"), exception.ToString());
            phase = 9;
        }
        if (phase == 9)
        {
            EditorApplication.isPlaying = false;
            return;
        }
        // Headless Editor has no Game view to enforce the requested 60 fps.
        if (!Application.isBatchMode) return;
        double remaining = 1.0 / 60 - (Time.realtimeSinceStartupAsDouble - previousFrame);
        if (remaining > 0) Thread.Sleep((int)Math.Ceiling(remaining * 1000));
        previousFrame = Time.realtimeSinceStartupAsDouble;
    }

    void Advance()
    {
        if (phase == 9 || phase == 3) return;
        if (phase == 0)
        {
            if (Time.realtimeSinceStartupAsDouble - startedAt > 30)
                throw new TimeoutException("ClientSim did not create a local player.");
            if (!Utilities.IsValid(Networking.LocalPlayer) ||
                Time.realtimeSinceStartupAsDouble - startedAt < 3)
                return;
            Begin();
            return;
        }
        // Wall-clock frame intervals within each phase, including pacing and GPU waits.
        double now = Time.realtimeSinceStartupAsDouble;
        double frameMs = (now - lastSample) * 1000;
        lastSample = now;
        if (now - startedAt > 180)
            throw new TimeoutException(measurement.id + ", phase " + phase);
        if (phase == 1)
        {
            measurement.maxEncodeFrameMs = Math.Max(measurement.maxEncodeFrameMs, frameMs);
            if ((bool)encoders[Codec].GetProgramVariable("busy")) return;
            measurement.encodeSeconds = Time.realtimeSinceStartupAsDouble - startedAt;
            measurement.encodeFrames = Time.frameCount - firstFrame;
            if (!(bool)encoders[Codec].GetProgramVariable("complete"))
            {
                measurement.error = (string)encoders[Codec].GetProgramVariable("error");
                Finish();
                return;
            }
            byte[] bytes =
                (byte[])encoders[Codec].GetProgramVariable(Codec == 0 ? "resultAvif" : "resultJpeg");
            measurement.bytes = bytes.Length;
            File.WriteAllBytes(Path.Combine(directory, measurement.id + (Codec == 0 ? ".avif" : ".jpg")),
                               bytes);
            StartDecode(bytes);
            return;
        }
        if (phase != 2) return;
        measurement.maxDecodeFrameMs = Math.Max(measurement.maxDecodeFrameMs, frameMs);
        if ((bool)decoders[Codec].GetProgramVariable("busy")) return;
        measurement.decodeSeconds = Time.realtimeSinceStartupAsDouble - startedAt;
        measurement.decodeFrames = Time.frameCount - firstFrame;
        if (!(bool)decoders[Codec].GetProgramVariable("complete"))
        {
            measurement.error = (string)decoders[Codec].GetProgramVariable("error");
            Finish();
            return;
        }
        // Validation runs after the measured completion fence; no validation work affects timing.
        var decoded = (RenderTexture)decoders[Codec].GetProgramVariable("resultTexture");
        if (External)
        {
            width = measurement.width = decoded.width;
            height = measurement.height = decoded.height;
        }
        if (width != decoded.width || height != decoded.height)
            throw new InvalidDataException("Unexpected decoded dimensions for " + measurement.id);
        display =
            new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        display.Create();
        Graphics.Blit(decoded, display);
        phase = 3;
        AsyncGPUReadback.Request(display, 0, TextureFormat.RGBA32,
                                 request =>
                                 {
                                     if (request.hasError)
                                     {
                                         File.WriteAllText(Path.Combine(directory, "error.txt"),
                                                           "Display validation readback failed: " +
                                                               measurement.id);
                                         phase = 9;
                                         return;
                                     }
                                     File.WriteAllBytes(Path.Combine(directory, measurement.id + ".rgba"),
                                                        request.GetData<byte>().ToArray());
                                     display.Release();
                                     Destroy(display);
                                     Finish();
                                 });
    }

    void Finish()
    {
        File.AppendAllText(Path.Combine(directory, "measurements.jsonl"),
                           JsonUtility.ToJson(measurement) + "\n");
        Debug.Log("CODEC_BENCHMARK " + JsonUtility.ToJson(measurement));
        job++;
        if (job < (External ? external.Length : avifOnly ? 1 : 18))
        {
            Begin();
            return;
        }
        File.WriteAllText(Path.Combine(directory, "group.done"), "done");
        phase = 9;
    }

    void OnDestroy()
    {
        if (source) Destroy(source);
        Application.runInBackground = oldRunInBackground;
        Application.targetFrameRate = oldFrameRate;
        QualitySettings.vSyncCount = oldVsync;
    }
}
#endif
