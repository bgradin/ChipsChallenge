using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using Translator.Binary;

namespace Translator.Delivery;

internal static class MacOsEmbeddedResources
{
    public static void Write(string resourcesDirectory, byte[] executable, byte[] utility, CancellationToken token)
    {
        string root = Path.Combine(resourcesDirectory, "Embedded");
        Directory.CreateDirectory(root);
        var manifest = new List<object>();
        using var executableCatalog = new NeResourceCatalog(executable);
        using var utilityCatalog = new NeResourceCatalog(utility);
        Export("CHIPS", executableCatalog, root, manifest, token);
        Export("WEP4UTIL", utilityCatalog, root, manifest, token);

        byte[] icon = BuildIcon(executableCatalog);
        string ico = Path.Combine(resourcesDirectory, "CHIPS.ico");
        string icns = Path.Combine(resourcesDirectory, "CHIPS.icns");
        File.WriteAllBytes(ico, icon);
        ConvertIcon(ico, icns);
        File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new
        {
            Format = "ChipShift64.EmbeddedResources/1",
            ExecutableSha256 = executableCatalog.ExecutableSha256,
            UtilitySha256 = utilityCatalog.ExecutableSha256,
            Resources = manifest
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void Export(string module, NeResourceCatalog catalog, string root, List<object> manifest, CancellationToken token)
    {
        string directory = Path.Combine(root, module);
        Directory.CreateDirectory(directory);
        for (int index = 1; index <= catalog.Resources.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            NeExtractedResource resource = catalog.Extract(index);
            string type = resource.Metadata.Type.Id?.ToString() ?? "named";
            string name = resource.Metadata.Identity.Id?.ToString() ?? "named";
            string file = $"{index:D4}-type-{type}-name-{name}.bin";
            File.WriteAllBytes(Path.Combine(directory, file), resource.Bytes);
            manifest.Add(new
            {
                Module = module,
                resource.Index,
                TypeId = resource.Metadata.Type.Id,
                TypeName = resource.Metadata.Type.Name,
                NameId = resource.Metadata.Identity.Id,
                Name = resource.Metadata.Identity.Name,
                resource.Metadata.FileOffset,
                Bytes = resource.Bytes.Length,
                resource.PayloadSha256,
                File = Path.Combine(module, file).Replace(Path.DirectorySeparatorChar, '/')
            });
        }
    }

    private static byte[] BuildIcon(NeResourceCatalog catalog)
    {
        NeIconGroup group = catalog.InspectAll().Resources
            .Select(resource => resource.Decoded)
            .OfType<NeIconGroup>()
            .FirstOrDefault() ?? throw new InvalidDataException("The original executable has no valid embedded application icon.");
        var images = group.Images.Select(entry =>
        {
            NeResource resource = catalog.Resources.SingleOrDefault(candidate => candidate.Type.Id == 3 && candidate.Identity.Id == entry.ImageResourceId)
                ?? throw new InvalidDataException($"Embedded icon image #{entry.ImageResourceId} is missing.");
            int index = Enumerable.Range(0, catalog.Resources.Count).Single(i => ReferenceEquals(catalog.Resources[i], resource)) + 1;
            byte[] bytes = catalog.Extract(index).Bytes;
            if (entry.ImageBytes > bytes.Length)
            {
                throw new InvalidDataException($"Embedded icon image #{entry.ImageResourceId} is truncated.");
            }

            return (Entry: entry, Bytes: bytes.AsSpan(0, checked((int)entry.ImageBytes)).ToArray());
        }).ToArray();

        int dataOffset = 6 + images.Length * 16;
        byte[] ico = new byte[dataOffset + images.Sum(image => image.Bytes.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4), checked((ushort)images.Length));
        int payload = dataOffset;
        for (int i = 0; i < images.Length; i++)
        {
            var image = images[i];
            int at = 6 + i * 16;
            ico[at] = image.Entry.Width == 256 ? (byte)0 : checked((byte)image.Entry.Width);
            ico[at + 1] = image.Entry.Height == 256 ? (byte)0 : checked((byte)image.Entry.Height);
            ico[at + 2] = image.Entry.ColorCount;
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(at + 4), image.Entry.Planes);
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(at + 6), image.Entry.BitCount);
            BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(at + 8), checked((uint)image.Bytes.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(at + 12), checked((uint)payload));
            image.Bytes.CopyTo(ico, payload);
            payload += image.Bytes.Length;
        }

        return ico;
    }

    private static void ConvertIcon(string ico, string icns)
    {
        var start = new ProcessStartInfo("/usr/bin/sips")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("-s");
        start.ArgumentList.Add("format");
        start.ArgumentList.Add("icns");
        start.ArgumentList.Add(ico);
        start.ArgumentList.Add("--out");
        start.ArgumentList.Add(icns);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the macOS icon converter.");
        string error = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(30_000) || process.ExitCode != 0 || !File.Exists(icns) || new FileInfo(icns).Length == 0)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            throw new InvalidDataException("Could not convert the original embedded icon for macOS: " + error.Trim());
        }
    }
}
