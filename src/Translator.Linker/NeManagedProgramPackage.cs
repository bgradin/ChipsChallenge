using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Translator.Binary;
using Translator.CodeGen;
using Win16_Runtime;

namespace Translator.Linker;

/// <summary>A translated program for hosts whose JIT compiles the IL backend to native code
/// (arm64 or x64 macOS): the persisted IL assembly plus the control-link manifest the runtime
/// needs, so players never decode or recompile the original instruction stream.</summary>
public sealed record NeManagedProgramPackage(byte[] Assembly, byte[] Manifest)
{
    public const string Format = "ChipShift64.ManagedProgram/1";

    private sealed record EntryRecord(int Segment, ushort Offset, ushort RuntimeSegment, ushort RuntimeOffset, string Symbol);

    private sealed record ImportRecord(int ModuleIndex, string Module, string? Name, ushort? Ordinal, ushort RuntimeSegment, ushort RuntimeOffset, string Status, string Kind, ushort? ConstantValue);

    private sealed record BlockEntryRecord(string Symbol, int Block, int Entry);

    private sealed record ManifestRecord(string Format, string ExecutableSha256, string AssemblySha256, string TypeName, int BlockCount, IReadOnlyList<EntryRecord> Entries, IReadOnlyList<ImportRecord> Imports, IReadOnlyDictionary<int, ushort> Selectors, IReadOnlyList<BlockEntryRecord> BlockEntries);

    /// <summary>Statically translates <paramref name="executable"/> to an IL assembly and its manifest.</summary>
    public static NeManagedProgramPackage Build(byte[] executable, string assemblyName = "CHIPS.Translated")
    {
        var artifact = NeWholeProgramControlCompiler.Compile(executable, backend: NeCodeBackend.Ir);
        if (!artifact.Report.Summary.AllStaticTargetsResolved)
        {
            throw new InvalidDataException("Unproven static transfers prevent translation.");
        }

        byte[] assembly = new Win16IlProgramGenerator().Generate(assemblyName, artifact.Blocks, artifact.SelectorBindings, artifact.AddressBindings);
        var manifest = new ManifestRecord(Format, Sha256(executable), Sha256(assembly), Win16IlProgramGenerator.BlocksTypeName, artifact.Blocks.Count, artifact.Report.Entries.Select(e => new EntryRecord(e.Original.SegmentIndex, e.Original.Offset, e.RuntimeAddress.Segment, e.RuntimeAddress.Offset, e.NativeSymbol)).ToArray(), artifact.Report.Imports.Select(i => new ImportRecord(i.Import.ModuleIndex, i.Import.Module, i.Import.Name, i.Import.Ordinal, i.RuntimeAddress.Segment, i.RuntimeAddress.Offset, i.Status, i.Kind, i.ConstantValue)).ToArray(), artifact.Selectors, artifact.BlockEntries.Select(p => new BlockEntryRecord(p.Key, p.Value.Block, p.Value.Entry)).ToArray());
        return new(assembly, JsonSerializer.SerializeToUtf8Bytes(manifest));
    }

    /// <summary>Loads a package for <paramref name="executable"/>, verifying that both belong together.</summary>
    public (NeWholeProgramControlArtifact Artifact, Win16ManagedCode Code) Load(byte[] executable)
    {
        var manifest = JsonSerializer.Deserialize<ManifestRecord>(Manifest) ?? throw new InvalidDataException("Empty translated program manifest.");
        if (manifest.Format != Format)
        {
            throw new InvalidDataException("Unsupported translated program format.");
        }

        if (!manifest.ExecutableSha256.Equals(Sha256(executable), StringComparison.Ordinal))
        {
            throw new InvalidDataException("The translated program does not belong to this executable.");
        }

        if (!manifest.AssemblySha256.Equals(Sha256(Assembly), StringComparison.Ordinal))
        {
            throw new InvalidDataException("The translated program code does not match its manifest.");
        }

        var entries = manifest.Entries.Select(e => new NeControlEntry(new NeBinaryAddress(e.Segment, e.Offset), new Win16CodeAddress(e.RuntimeSegment, e.RuntimeOffset), e.Symbol, -1, "manifest")).ToArray();
        var imports = manifest.Imports.Select(i => new NeControlImport(new NeImportReference(i.ModuleIndex, i.Module, i.Name, i.Ordinal), new Win16CodeAddress(i.RuntimeSegment, i.RuntimeOffset), i.Status)
        {
            Kind = i.Kind,
            ConstantValue = i.ConstantValue
        }).ToArray();
        var summary = new NeControlFlowSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, entries.Length, manifest.BlockCount, 0, true, true);
        var report = new NeControlFlowReport("ne-control-flow/managed", manifest.ExecutableSha256, manifest.AssemblySha256, null, "managed-il", summary, entries, imports, [], [], [], []);
        var blockEntries = manifest.BlockEntries.ToDictionary(b => b.Symbol, b => (b.Block, b.Entry), StringComparer.Ordinal);
        var artifact = new NeWholeProgramControlArtifact(report, new MachineCodeArtifact([], "il", default, "managed"), new Dictionary<string, int>(), manifest.Selectors)
        {
            BlockEntries = blockEntries
        };
        var loaded = System.Reflection.Assembly.Load(Assembly);
        return (artifact, new Win16ManagedCode(loaded, manifest.TypeName, manifest.BlockCount, blockEntries));
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
