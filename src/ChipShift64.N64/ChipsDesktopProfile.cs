using ChipShift64.N64.Runtime;
using N64.Rom;
using Translator.Binary;

namespace ChipShift64.N64;

/// <summary>
/// How Chip's Challenge is presented on the console. The choices are made here; the menu commands and dialog
/// captions they name are read from the original executable's own menu and dialog resources, so the ROM never
/// carries a hand-copied id or caption. A resource that is not as expected stops the build.
/// </summary>
public static class ChipsDesktopProfile
{
    private const string MenuName = "CHIPSMENU";
    private const int MenuType = 4, DialogType = 5, AcceleratorType = 9;
    private const ushort VkLeft = 0x25, VkUp = 0x26, VkRight = 0x27, VkDown = 0x28;

    public static DesktopProfile Create(byte[] original)
    {
        using var catalog = new NeResourceCatalog(original);
        var menu = NeTemplates.Menu(Resource(catalog, MenuType, MenuName));
        var accelerators = NeTemplates.Accelerators(Resource(catalog, AcceleratorType, MenuName));
        var profile = new DesktopProfile { StickAsDpad = true };

        // Chip moves with the d-pad (or stick), as with the arrow keys.
        profile.Keys[N64Button.Up] = VkUp;
        profile.Keys[N64Button.Down] = VkDown;
        profile.Keys[N64Button.Left] = VkLeft;
        profile.Keys[N64Button.Right] = VkRight;

        // The shoulder buttons step through the levels: L types the game's own shortcut for Level > Previous and R
        // the one for Level > Next, so the game decides, as for the keyboard, whether the step is allowed.
        profile.Keys[N64Button.L] = Shortcut(accelerators, Command(menu, "Level", "Previous"));
        profile.Keys[N64Button.R] = Shortcut(accelerators, Command(menu, "Level", "Next"));

        // Opening the menu with Start pauses the game, so Pause is not needed, and a console game has nothing to
        // exit to.
        profile.HiddenCommands.Add(Command(menu, "Game", "Pause"));
        profile.HiddenCommands.Add(Command(menu, "Game", "Exit"));

        // Passwords are typed on a keyboard. Go To only asks for one, so it is left out; the game's password prompts
        // (Go To's, and the one Next and Previous show for a level not yet reached) are cancelled through the game's
        // own dialog code, so those commands move only to levels the game already knows.
        profile.HiddenCommands.Add(Command(menu, "Level", "Go To..."));
        profile.SuppressedDialogs.Add(NeTemplates.DialogCaption(Resource(catalog, DialogType, "DLG_PASSWORD")));
        profile.SuppressedDialogs.Add(NeTemplates.DialogCaption(Resource(catalog, DialogType, "DLG_GOTO")));

        // Help opens WinHelp files, which the console cannot show.
        profile.HiddenPopups.Add(Popup(menu, "Help"));
        return profile;
    }

    private static byte[] Resource(NeResourceCatalog catalog, int type, string name)
    {
        for (int i = 0; i < catalog.Resources.Count; i++)
        {
            var resource = catalog.Resources[i];
            if (resource.Type.Id == type && string.Equals(resource.Identity.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return catalog.Extract(i + 1).Bytes;
            }
        }

        throw new InvalidDataException($"The original executable has no {name} resource.");
    }

    /// <summary>The keys that type the accelerator for a command, as a profile key.</summary>
    private static ushort Shortcut(IReadOnlyList<NeAccelerator> accelerators, ushort command)
    {
        var accelerator = accelerators.FirstOrDefault(a => a.Command == command && !a.Alt)
            ?? throw new InvalidDataException($"The {MenuName} accelerators have no shortcut for command {command}.");
        if (accelerator.VirtualKey)
        {
            return (ushort)((accelerator.Key & 0xFF) | (accelerator.Control ? DesktopProfile.Control : 0) | (accelerator.Shift ? DesktopProfile.Shift : 0));
        }

        // A character: a control character is Ctrl and its letter (0x0E is Ctrl+N); a letter or digit is its key.
        int c = accelerator.Key;
        return c switch
        {
            >= 1 and <= 26 => (ushort)(DesktopProfile.Control | ('A' + c - 1)),
            >= 'a' and <= 'z' => (ushort)(c - 32),
            >= 'A' and <= 'Z' => (ushort)(DesktopProfile.Shift | c),
            >= '0' and <= '9' => (ushort)c,
            _ => throw new InvalidDataException($"The shortcut for command {command} cannot be typed from the controller.")
        };
    }

    private static int Popup(IReadOnlyList<NeMenuItem> menu, string label)
    {
        for (int i = 0; i < menu.Count; i++)
        {
            if (menu[i].IsPopup && menu[i].Label == label)
            {
                return i;
            }
        }

        throw new InvalidDataException($"The {MenuName} menu has no {label} popup.");
    }

    private static ushort Command(IReadOnlyList<NeMenuItem> menu, string popup, string label) =>
        menu[Popup(menu, popup)].Items!.SingleOrDefault(i => !i.IsPopup && i.Id != 0 && i.Label == label)?.Id
        ?? throw new InvalidDataException($"The {MenuName} menu has no {popup} > {label} command.");
}
