using System.Security.Cryptography;
using N64.Runtime;

namespace ChipShift64.N64.Runtime;

/// <summary>The prebuilt Win16-on-N64 runtime (Native/rebuild_payload.py): the image in RuntimePayload.bin, loaded at
/// <see cref="LoadAddress"/>, and in RuntimePayload.g.cs the addresses translated code links against.</summary>
public static partial class RuntimePayload
{
    private const string ResourceName = "ChipShift64.N64.Runtime.RuntimePayload.bin";

    private static readonly Lazy<byte[]> _image = new(() =>
    {
        using var stream = typeof(RuntimePayload).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The N64 runtime image is missing from this build.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(ImageSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("RuntimePayload.bin does not match RuntimePayload.g.cs; run Native/rebuild_payload.py.");
        }

        return bytes;
    });

    /// <summary>A copy of the runtime image: its code and initialized data, from <see cref="LoadAddress"/>.</summary>
    public static byte[] Bytes => (byte[])_image.Value.Clone();

    /// <summary>The payload as <see cref="N64Program"/> places programs after it.</summary>
    public static N64RuntimeImage Image => new(LoadAddress, End, Bytes, Exports);
}
