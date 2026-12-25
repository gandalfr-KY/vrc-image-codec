using UnityEngine;

namespace VrcImageCodec
{
// Allocation policy shared by codecs; callers retain ownership and release their own buffers.
public static class CodecBuffers
{
    // Byte streams use four bytes per RGBA pixel. The length excludes any spare rows.
    public const int ByteTextureColumns = 1024;
    public const int LengthPrefixBytes = 4;

    // Allocate working storage from an Editor layout without copying its pixels.
    public static RenderTexture AllocateLike(RenderTexture layout)
    {
        var texture = Surface(null, layout.width, layout.height, layout.format, layout.sRGB);
        texture.filterMode = layout.filterMode;
        return texture;
    }

    // Count-bounded shaders ignore spare rows. Avoid reallocating on small size changes,
    // but do not keep a large photograph's buffers for a much smaller workload.
    public static int ReusableRows(int previous, int required)
    {
        return previous >= required && previous <= required * 2 ? previous : required;
    }

    public static RenderTexture EncodedOutput(RenderTexture previous, int encodedBytes,
                                              RenderTextureFormat format)
    {
        // One little-endian uint32 length prefix, packed into four-byte RGBA pixels.
        int pixels = (encodedBytes + LengthPrefixBytes + 3) / 4;
        int columns = Mathf.Min(ByteTextureColumns, pixels);
        return Surface(previous, columns, (pixels + columns - 1) / columns, format);
    }
    public static void Release(RenderTexture[] textures)
    {
        for (int i = 0; i < textures.Length; i++)
            if (textures[i])
            {
                textures[i].Release();
                Object.Destroy(textures[i]);
            }
    }
    public static RenderTexture Surface(RenderTexture previous, int width, int height,
                                        RenderTextureFormat format, bool srgb = false)
    {
        if (previous && previous.width == width && previous.height == height && previous.format == format)
            return previous;
        if (previous)
        {
            previous.Release();
            Object.Destroy(previous);
        }
        var texture = new RenderTexture(width, height, 0, format,
                                        srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
        texture.filterMode = FilterMode.Point;
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.Create();
        return texture;
    }
}
}
