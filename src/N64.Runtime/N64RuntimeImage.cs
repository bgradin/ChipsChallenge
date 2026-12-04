namespace N64.Runtime;

/// <summary>A prebuilt runtime payload: the N64.Runtime library linked with a program's own native sources by
/// Native/n64build.py, loaded at <see cref="LoadAddress"/>. A program embeds its payload and describes it with
/// this type.</summary>
/// <param name="LoadAddress">Where the image is loaded and entered.</param>
/// <param name="End">First address after the image's code, data, zero-initialized memory and stacks: where
/// <see cref="N64Program"/> places the boot record.</param>
/// <param name="Bytes">The image's code and initialized data, from <paramref name="LoadAddress"/>. Not copied:
/// callers must not change it.</param>
/// <param name="Exports">Addresses of the symbols the program's code links against.</param>
public sealed record N64RuntimeImage(uint LoadAddress, uint End, byte[] Bytes, IReadOnlyDictionary<string, uint> Exports)
{
    /// <summary>The address of an exported symbol.</summary>
    public uint Resolve(string symbol) => Exports.TryGetValue(symbol, out uint address)
        ? address
        : throw new InvalidDataException("The N64 runtime does not export " + symbol + ".");
}
