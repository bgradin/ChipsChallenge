using N64.CodeGen;
using N64.Runtime;
using Translator.Linker;
using Win16_Runtime;

namespace ChipShift64.N64.Runtime;

/// <summary>A linked Win16 program for the N64 runtime: the bootable ELF and measurements of it.</summary>
public sealed record N64LinkedProgram(byte[] Elf, int CodeBytes, int DescriptorBytes, int Blocks, int Entries, int Imports);

/// <summary>
/// Statically translates a Win16 NE program and its utility DLL into an ELF for the N64 runtime:
/// whole-program control compilation to IR, MIPS lowering, the shared <c>task_image</c> descriptor with
/// bindings to the MIPS entry stubs (the boot record's data), then <see cref="N64Program"/> placement after the <see cref="RuntimePayload"/> and relocation against the
/// runtime's exports. Game-agnostic: the same pipeline as the Windows package, with a MIPS back end.
/// </summary>
public static class N64ProgramLinker
{
    public static N64LinkedProgram Link(byte[] source, byte[] utility, int screenWidth, int screenHeight, bool enterOriginalStartup = true)
    {
        var artifact = NeWholeProgramControlCompiler.Compile(source, backend: NeCodeBackend.Ir);
        if (!artifact.Report.Summary.AllStaticTargetsResolved)
        {
            throw new InvalidDataException("Unproven static transfers prevent translation.");
        }

        var runtime = RuntimePayload.Image;
        var exports = runtime.Exports.ToDictionary(p => p.Key, p => unchecked((int)p.Value), StringComparer.Ordinal);
        var imports = artifact.Report.Imports.ToDictionary(i => i.Import.Identity, StringComparer.Ordinal);
        var callable = imports.Values.Where(i => i.Kind != "Constant").OrderBy(i => i.Import.Identity, StringComparer.Ordinal).ToArray();
        foreach (var i in callable)
        {
            if (!Win16TaskServiceBindings.All.TryGetValue(i.Import.Identity, out var b) || !Win16TaskServiceBindings.IsNativeBound(b, exports))
            {
                throw new NotSupportedException("The N64 runtime has no service for import " + i.Import.Identity + ".");
            }
        }

        var services = callable.Select(i => Win16TaskServiceBindings.All[i.Import.Identity]).Select(b => new MipsImport(b.NativeModule, b.Ordinal)).ToArray();
        var program = new Win16MipsProgramGenerator().Generate(artifact.Blocks, artifact.SelectorBindings, artifact.AddressBindings, services);
        var bindings = new List<NeTaskImageBinding>();
        foreach (var entry in artifact.Report.Entries)
        {
            var (block, index) = artifact.BlockEntries[entry.NativeSymbol];
            bindings.Add(new(entry.RuntimeAddress, 1, program.EntryStubs[block][index]));
        }

        for (int i = 0; i < callable.Length; i++)
        {
            bindings.Add(new(callable[i].RuntimeAddress, 2, program.ImportStubs[i]));
        }

        using var image = new NeProgramLoader().Load(source, importResolver: i => imports[i.Identity].RuntimeAddress, constantResolver: i => imports[i.Identity].ConstantValue);
        var (descriptor, _) = NeTaskImageWriter.Write(image, source, utility, bindings, enterOriginalStartup);
        byte[] elf = N64Program.BuildElf(runtime, descriptor, program.Code, screenWidth, screenHeight, link: (code, address) => MipsAssembler.Relocate(code, address, program.Relocations, runtime.Resolve));
        return new(elf, program.Code.Length, descriptor.Length, artifact.Blocks.Count, bindings.Count - callable.Length, callable.Length);
    }
}
