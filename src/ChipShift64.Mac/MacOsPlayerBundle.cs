using System.Text.Json;

namespace ChipShift64.Mac;

internal sealed record MacOsPlayerBundle(string Root, string GameDirectory, string Architecture)
{
    public static bool TryLocate(out MacOsPlayerBundle? bundle)
    {
        bundle = null;
        string? executable = Environment.ProcessPath;
        DirectoryInfo? macos = executable is null ? null : Directory.GetParent(executable);
        if (macos?.Name != "MacOS" || macos.Parent?.Name != "Contents")
        {
            return false;
        }

        string resources = Path.Combine(macos.Parent.FullName, "Resources");
        string marker = Path.Combine(resources, "ChipShift64.player.json");
        if (!File.Exists(marker))
        {
            return false;
        }

        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(marker));
        JsonElement root = document.RootElement;
        if (root.GetProperty("Format").GetString() != "ChipShift64.MacPlayer/1")
        {
            throw new InvalidDataException("The macOS player bundle has an unsupported format.");
        }

        string relative = root.GetProperty("GameDirectory").GetString() ?? throw new InvalidDataException("The player bundle has no game directory.");
        if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
        {
            throw new InvalidDataException("The player bundle game directory is invalid.");
        }

        string game = Path.GetFullPath(Path.Combine(resources, relative));
        if (!File.Exists(Path.Combine(game, "CHIPS.EXE")) || !File.Exists(Path.Combine(game, "CHIPS.DAT")))
        {
            throw new InvalidDataException("The player bundle is missing its original game resources.");
        }

        bundle = new(macos.Parent.Parent!.FullName, game, root.GetProperty("Architecture").GetString() ?? "unknown");
        return true;
    }
}
