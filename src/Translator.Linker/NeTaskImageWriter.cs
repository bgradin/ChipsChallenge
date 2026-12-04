using System.Security.Cryptography;
using System.Text;
using Translator.Binary;
using Win16_Runtime;

namespace Translator.Linker;

/// <summary>One approved original address and where its translated entry starts in the target's code.
/// <paramref name="Kind"/> 1 is compiled code, 2 an identity-mapped import.</summary>
public sealed record NeTaskImageBinding(Win16CodeAddress Address, ushort Kind, int Offset);

/// <summary>
/// Writes the <c>task_image</c> descriptor read by <c>__win16_package_bootstrap</c>
/// (src/Win16.Runtime/Native/task_image.h). The descriptor is architecture-neutral: every number is
/// little-endian and code is referenced only by offset, so the same layout serves the AMD64 package
/// and other native runtimes such as the Nintendo 64 one.
/// </summary>
public static class NeTaskImageWriter
{
    public const uint Magic = 0x374b5457;

    public static (byte[] Descriptor, IReadOnlyList<NePackageResource> Resources) Write(NeLoadedProgram image, byte[] source, byte[] utility, IEnumerable<NeTaskImageBinding> bindings, bool enterOriginalStartup)
    {
        var ordered = bindings.OrderBy(b => b.Address.Segment).ThenBy(b => b.Address.Offset).ToArray();
        var resources = new List<NePackageResource>();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        using var mainCatalog = new NeResourceCatalog(source);
        using var utilityCatalog = new NeResourceCatalog(utility);
        writer.Write(Magic);
        writer.Write(enterOriginalStartup
            ? 2u
            : 1u);
        writer.Write((uint)MachineState.AbiSize);
        writer.Write((uint)image.Report.Segments.Count);
        writer.Write((uint)ordered.Length);
        writer.Write((uint)mainCatalog.Resources.Count);
        writer.Write((uint)utilityCatalog.Resources.Count);
        writer.Write(checked((ushort)image.Report.InitialRegisters.HeapOffset!.Value));
        writer.Write(image.Report.InitialRegisters.HeapSize);
        var state = image.InitialState;
        foreach (ushort field in (ReadOnlySpan<ushort>)[state.AX, state.BX, state.CX, state.DX, state.SI, state.DI, state.BP, state.SP, state.IP, state.CS, state.DS, state.ES, state.SS, state.Flags, state.AXHigh, state.BXHigh, state.CXHigh, state.DXHigh, state.SIHigh, state.DIHigh, state.BPHigh, state.SPHigh])
        {
            writer.Write(field);
        }

        writer.Write((uint)state.CS << 16 | state.IP);
        foreach (var s in image.Report.Segments)
        {
            writer.Write(s.Selector);
            writer.Write((ushort)((s.CanRead
                ? 1
                : 0) | (s.CanWrite
                ? 2
                : 0) | (!s.IsData
                ? 4
                : 0)));
            writer.Write((uint)s.AllocatedLength);
            // Zero BSS is described by allocation length. Initialized bytes already contain all fixups.
            writer.Write((uint)s.InitializedLength);
            writer.Write(image.Memory.ReadBytes(s.Selector, 0, s.InitializedLength));
        }

        foreach (var b in ordered)
        {
            writer.Write(b.Address.Segment);
            writer.Write(b.Address.Offset);
            writer.Write(b.Kind);
            writer.Write((ushort)0);
            writer.Write((uint)b.Offset);
        }

        Catalog("CHIPS", mainCatalog);
        Catalog("WEP4UTIL", utilityCatalog);
        writer.Flush();
        return (stream.ToArray(), resources);

        void Catalog(string module, NeResourceCatalog catalog)
        {
            for (int i = 1; i <= catalog.Resources.Count; i++)
            {
                var r = catalog.Extract(i);
                var (conversion, derived) = NeWholeProgramPackager.ConvertResource(r);
                writer.Write((ushort)(r.Metadata.Type.Id ?? 0));
                writer.Write((ushort)(r.Metadata.Identity.Id ?? 0));
                Name(r.Metadata.Type.Name);
                Name(r.Metadata.Identity.Name);
                writer.Write((uint)r.Bytes.Length);
                int at = (int)stream.Position;
                writer.Write(r.Bytes);
                writer.Write((uint)derived.Length);
                int derivedAt = (int)stream.Position;
                writer.Write(derived);
                resources.Add(new(module, i, r.Metadata.Type, r.Metadata.Identity, r.Metadata.FileOffset, r.Bytes.Length, r.PayloadSha256, conversion, derived.Length, derived.Length == 0
                    ? null
                    : Hash(derived), at, derivedAt, module == "WEP4UTIL" && r.Metadata.Type.Id == 5 && r.Metadata.Identity.Id is 200 or 300
                    ? "Preserved and converted; unimported Hall-of-Fame utility dialogs require original custom classes. None of the five imported utility contracts uses these templates."
                    : r.Metadata.Type.Id is 2 or 4 or 5 or 9 or 12 or 14
                        ? "Validated through real Windows APIs by the resource-smoke bootstrap; application loads follow original code; owned objects released at teardown."
                        : "Raw catalog bytes/provenance verified independently; images/strings are consumed through their group/resource contracts."));
            }
        }

        void Name(string? name)
        {
            byte[] b = name is null
                ? []
                : Encoding.Latin1.GetBytes(name + '\0');
            writer.Write((uint)b.Length);
            writer.Write(b);
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
