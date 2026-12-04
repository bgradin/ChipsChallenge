# ChipShift64

[![CI](https://github.com/bgradin/ChipsChallenge/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/bgradin/ChipsChallenge/actions/workflows/ci.yml)
[![Coverage](https://codecov.io/gh/bgradin/ChipsChallenge/branch/master/graph/badge.svg)](https://codecov.io/gh/bgradin/ChipsChallenge)

ChipShift64 translates the original Windows 16-bit Chip’s Challenge into a variety of target formats:
- 64-bit Windows executable
- ARM or Intel macOS application bundle
- Nintendo 64 ROM

It reads the original NE executable, discovers code
from entry points, relocations and control flow, lowers instructions through an
intermediate representation, and links code with a Win16 compatibility
payload. The original game logic is preserved, while the
compatibility layer supplies memory, windowing, graphics, audio and other Windows
services. Embedded resources are preserved or converted, and unsupported inputs or unresolved required dependencies stop delivery.

The project targets a verified edition of the original game. It is not a general
Win16 application converter.

**This repository contains no original Chip’s Challenge source code, game binaries
or game assets**, including artwork, levels, music, sound effects and help content.
It contains the translator, compatibility code and authored test fixtures. Names,
file identifiers and interface metadata identify the external inputs it supports.
You must supply your own lawfully obtained game files.

## Requirements

- **To translate on Windows:** x64 Windows and the **.NET 10 Desktop Runtime**,
  plus the published `ChipShift64.exe`.
- **To translate on macOS:** Intel or Apple silicon macOS and the **.NET 10
  Runtime**, plus the matching published `ChipShift64` command-line app.
- **To play on Windows:** x64 Windows and the generated executable with its
  companion game assets and help files.
- **To launch the macOS application:** the matching .NET 10 Runtime. The player
  and original game resources are contained in the generated `.app` bundle.
- **To play the Nintendo 64 ROM:** an N64 emulator, or a flash cartridge on real
  hardware, that boots homebrew ROMs. The ROM is self-contained and runs on a
  standard 4 MiB console; see [Nintendo 64 ROM](#nintendo-64-rom).
- **Original files:** your own copy of the supported game and its companion files,
  listed below. ChipShift64 does not supply the original game assets.

The supported `CHIPS.EXE` is **267,776 bytes**, with SHA-256:

```text
8e26acd67cf120bd5b512de4b4e78b80aca1579413cd04f3b2b68909a375866c
```

Other executable versions are rejected. Keep these original files in the same
folder before translating:

```text
CHIPS.EXE       WEP4UTIL.DLL    CHIPS.DAT       CHIPS.HLP
CHIP01.MID      CHIP02.MID
BLIP2.WAV       BUMMER.WAV      CLICK3.WAV      DITTY1.WAV
DOOR.WAV        OOF3.WAV        POP2.WAV        STRIKE.WAV
TELEPORT.WAV    WATER2.WAV
```

## Translate and play

On Windows:

1. Launch `ChipShift64.exe` and select your original `CHIPS.EXE`.
2. Review the output location. It defaults to `CHIPS64.EXE` beside the original;
   use **Change output** to choose another name or an existing writable folder.
3. Click **Translate** and wait for completion.
4. Launch `CHIPS64.EXE` directly.

On macOS, launch `ChipShift64.app` to use the graphical translator,
which provides the same source and destination fields, translation controls,
progress, cancellation and status information as the Windows interface. It
creates a native `CHIPS.app`: Apple silicon translators produce arm64
applications and Intel translators produce x86_64 applications. The generated
bundle includes a hashed catalog of the original executable and utility binary
resources, and uses the original embedded Chip's Challenge icon as its macOS
application icon.

On macOS the original program is statically translated to a .NET IL assembly
(`Contents/Resources/Game/CHIPS.program`, with its `CHIPS.program.json` link
manifest), which the .NET JIT compiles to arm64 or x86_64 code. No x86 code is
emulated or interpreted. The player runs that code against a portable Win32
desktop (`Win16.Desktop`): windows, GDI drawing, dialogs and controls, menus shown
in the macOS menu bar, the keyboard and mouse, timers, text through Core Text, and
WAV and MIDI audio through AVFoundation and AudioToolbox. The game is shown at its
original size: one game pixel per screen point, as on a standard-resolution display,
drawn without smoothing on Retina screens. Help opens as an HTML
site converted from `CHIPS.HLP`. Profiles, saves and best times are stored in
`~/Library/Application Support/ChipShift64/Chips`. As in the original, music and
sound effects start disabled on a new profile; enable them from the **Options**
menu.

For scripting, run the translator from Terminal:

```sh
./ChipShift64.app/Contents/MacOS/ChipShift64 translate --input "/path/to/CHIPS.EXE"
# Optional: --output "/another/existing/folder/CHIPS.app"
```

Existing output files are never overwritten. Choose a new output name or move an
existing output before translating again. Original files and saves are preserved.
When you choose a different folder, required missing assets are copied there;
conflicting existing assets are refused. Saves and profiles are not copied, so a
new folder starts with its own game profile.

Keep the generated game and its companion assets together when moving it. Help
conversion creates matching `.HLP` and `.CHM` companions for the chosen output
name. The generated game no longer needs the original `CHIPS.EXE` or
`WEP4UTIL.DLL`.

For scripting, wait for the translator process to exit and check its exit code:

```powershell
$arguments = 'translate --input "C:\Games\CHIPS\CHIPS.EXE"'
$process = Start-Process .\ChipShift64.exe -ArgumentList $arguments -Wait -PassThru
$process.ExitCode
# Optional: append --output "C:\Games\CHIPS64\CHIPS64.EXE" to $arguments.
# Create the output folder first.
```

Exit codes are `0` for success, `2` for invalid input, usage or I/O errors, and
`130` for cancellation. Use `--help` to display command usage. Cancellation
removes incomplete output.

### Nintendo 64 ROM

Both Windows and Mac translator apps can also create a Nintendo 64 ROM. On Windows, select
**Nintendo 64 ROM** next to **Create:**; on macOS, choose **Nintendo 64 ROM** as the
output type. The output defaults to `CHIPS.z64` beside the original. From a script,
add `--target n64`:

```sh
ChipShift64 translate --input "/path/to/CHIPS.EXE" --target n64
# Optional: --output "/another/existing/folder/CHIPS.z64"
```

The same output rules apply: an existing ROM is never replaced. The ROM is a
single file containing the translated game, its data, sounds and music; the
original files are no longer needed to play it.

The original program is statically translated to MIPS code for the console's
VR4300 CPU and runs on bare metal, with no emulation or interpretation of x86
code. A small runtime supplies the Win32 services the game uses: windows,
drawing, dialogs, menus, timers, sound and saved settings. The game is shown at
its original size in the middle of a 640×480 TV picture.

The controller replaces the keyboard and mouse:

| Button | Action |
| --- | --- |
| D-pad or analog stick | Move Chip (the arrow keys) |
| L / R | Previous / next level (the game's own Level menu shortcuts) |
| Start | Open or close the game's menu, shown full screen; the game pauses while it is open |
| D-pad, A, B | In the menu: choose an item with up and down, open it with A or right, go back with B or left |
| A / B | In dialogs: confirm / cancel; up and down change the selection, left and right move between controls |

Some commands are left out because a console cannot use them: **Pause** (opening
the menu pauses the game), **Exit**, **Go To**, and the **Help** menu. Password
prompts are not shown, so Next and Previous only move to levels the game already
knows. Progress, best times and settings are saved to the cartridge's
battery-backed SRAM (256 Kbit) after every change. As in the original, music and
sound effects start disabled on a new save; turn them on from the **Options**
menu.

Music is rendered at translation time with the translating machine's General MIDI
instrument bank (`gm.dls` on Windows, `gs_instruments.dls` on macOS), or with a
built-in set when it has none, so the ROM's music may differ slightly between
the two.

The ROM runs in the console's standard 4 MiB of memory and uses an Expansion
Pak's extra memory when one is present. It boots with the open-source
[libdragon](https://github.com/DragonMinded/libdragon) IPL3 boot code (public
domain) and the common CIC-6102 security chip, as most homebrew ROMs do.

## Build from source

The `Translator.*` projects implement the compiler, packaging and developer tools;
`Win16.Runtime` supplies compatibility support, and `Win16.Desktop` is the portable
Win32 desktop that runs translated code on non-Windows hosts. The translator
applications are split by platform:

| Project | Contents |
| --- | --- |
| `ChipShift64.Common` | Platform-neutral host library: the `ITranslatorHost` contract, the shared command line, and `ChipShift64.Platform.props` (single-file publishing settings every platform application imports). |
| `ChipShift64.Windows` | Windows translator: Windows Forms UI and console attachment. |
| `ChipShift64.Mac` | macOS translator and the player inside generated `CHIPS.app` bundles: AppKit windows and menus, Core Text fonts, AVFoundation/AudioToolbox audio, all called directly through the Objective-C runtime and C APIs. |
| `ChipShift64.N64` | The Nintendo 64 ROM target both translators offer: the Chip's Challenge controls and menu profile, ROM title and save type. |
| `ChipShift64.N64.Runtime` | Win16 programs on the Nintendo 64: the shared Win16 runtime with N64 implementations of the Win32 services it calls (including a single-task desktop), the MIPS back end for translated code, and the linker that produces the bootable program. |

The `N64.*` projects are reusable Nintendo 64 libraries with nothing specific to
Win16 or Chip's Challenge, so other N64 programs can build on them:

| Project | Contents |
| --- | --- |
| `N64.Runtime` | A bare-metal runtime library in C (boot, hardware access, heap, ROM file system, SRAM saves, audio mixer and MIDI synthesizer), a build helper that links it with a program's own native code, and the placement of a program after its prebuilt runtime. |
| `N64.CodeGen` | A MIPS III assembler with labels and relocations. |
| `N64.Rom` | ROM packaging: header, IPL3 boot code, CIC-6102 check code, ELF image, ROM file system, and WAV and MIDI conversion for the runtime's audio. |

Platform APIs belong only in a `ChipShift64.<Platform>` project. To add a platform,
create `src/ChipShift64.<Platform>`, import `../ChipShift64.Common/ChipShift64.Platform.props`,
and implement `ITranslatorHost` with its own `Program.Main`. To run translated games
there, also implement `Win16.Desktop`'s `IDesktopPresenter` (windows and input),
`IFontRasterizer` (text) and `IDesktopAudio` (sound). Every project builds on
any OS, so one `dotnet build` checks all platforms. No original game is needed to
build the translator.

Install the **.NET 10 SDK**. From the repository root, build on either Windows or
macOS with:

```sh
dotnet build ChipShift64.sln
```

Publish the Windows GUI on Windows:

```powershell
dotnet publish .\src\ChipShift64.Windows\ChipShift64.Windows.csproj -c Release -r win-x64 --self-contained false -o .\bin\delivery\ChipShift64
```

Launch and distribute `bin\delivery\ChipShift64\ChipShift64.exe`. Publishing bundles
the referenced project assemblies into the executable. Release builds embed debug
symbols in the assemblies, so no separate `.pdb` files are needed. This
framework-dependent executable requires the .NET 10 Desktop Runtime.
Ordinary `dotnet build` output retains separate DLLs for development and tests.

Publish framework-dependent macOS application bundles for Apple silicon and
Intel Macs:

```sh
./build-macos.sh
# Or build only one architecture: ./build-macos.sh arm64
```

The macOS app and Windows GUI share the same delivery service. Each
published translator is a single executable with its project assemblies and
native project libraries bundled inside; the matching .NET runtime is still
required.

The applications use no third-party UI or graphics packages; the only NuGet
dependency outside the tests is Iced, the x86 decoder used by the translator. The
test projects use xUnit and Microsoft.NET.Test.Sdk. Normal builds use checked-in native compatibility
payloads; they do not require a C compiler, Python or the original game.

## Test

To run the development test suite from the repository root:

```powershell
.\test.ps1
# Run a selected group instead:
.\test.ps1 -TestArguments @('--filter', 'FullyQualifiedName~NeDeliveryTests')
```

The runner restores dependencies and isolates temporary test executables in
`bin/test-temp`. Windows integration and acceptance checks require Windows; checks
using the original game require a locally supplied supported binary:

```powershell
$env:CHIPS_NE_INPUT = 'C:\path\to\CHIPS.EXE'
.\test.ps1
```

The suite includes compiler unit tests, authored assembly fixtures, synthetic NE
executables, and Windows integration tests. Original-game tests skip when
`CHIPS_NE_INPUT` is absent; delivery and gameplay tests also need the companion
files beside it. A run with skipped tests does not verify original-game behavior.

Optional native development checks require Python 3:

```powershell
python tests/Translator.TestSupport/Native/test_native_source.py
```

Rebuilding native payloads additionally requires GCC, GNU binutils and
clang-format 18. See the [native development guide](src/Win16.Runtime/Native/README.md)
for regeneration commands and deeper native verification.

The Nintendo 64 runtime payload (`src/ChipShift64.N64.Runtime/RuntimePayload.bin`)
is checked in like the others. Rebuild it after changing its native sources, or
those of `N64.Runtime` or `Win16.Runtime`, with LLVM (clang with the MIPS backend,
ld.lld and llvm-objcopy) and clang-format, for example from Homebrew
(`brew install llvm lld`):

```sh
PATH="$(brew --prefix llvm)/bin:$PATH" python3 src/ChipShift64.N64.Runtime/Native/rebuild_payload.py
# Check that the checked-in payload is current instead:
PATH="$(brew --prefix llvm)/bin:$PATH" python3 src/ChipShift64.N64.Runtime/Native/rebuild_payload.py --check
```

N64 tests run the ROMs in a headless console emulator (`tests/N64.TestSupport`), so
they need no emulator or hardware. With `CHIPS_NE_INPUT` set, they also play the
translated game on it.

## CI and releases

[GitHub Actions](.github/workflows/ci.yml) builds and tests Release configuration
on Windows with .NET 10 for branch pushes, pull requests and tags. Successful
builds retain the translator ZIP, SHA-256 checksum, test results and Cobertura
coverage reports as workflow artifacts.

To publish a GitHub release, push a tag after merging the workflow, for example:

```powershell
git tag v1.0.0
git push origin v1.0.0
```

Every pushed tag runs the checks and publishes a release containing
`ChipShift64-win-x64.zip` and `SHA256SUMS` only after the build and tests pass.
The ZIP contains the framework-dependent translator, README and license;
users need the .NET 10 Desktop Runtime. It contains no original game files.
Release publication uses GitHub's automatic `GITHUB_TOKEN`; no personal access
token is required. A failed release publication that leaves a draft can be
recovered by publishing that draft from GitHub's Releases page.

Coverage uses [Codecov's free plan](https://about.codecov.io/pricing/), which
includes unlimited public repositories and public-repository uploads. This
repository is public, so no paid coverage subscription is needed. For the
coverage badge, enable this repository in [Codecov](https://codecov.io/) and add
its upload token as the GitHub Actions repository secret `CODECOV_TOKEN`.
Coverage uploads are best-effort so an unavailable service or missing token on
a fork pull request does not block builds or releases. Reports remain available
as workflow artifacts. The badges populate after the first successful uploads.
Coverage measures managed code exercised by the available tests; native payloads
and original-game checks skipped without locally supplied assets are not covered.

To collect coverage locally:

```powershell
.\test.ps1 -TestArguments @('--collect:XPlat Code Coverage', '--results-directory', 'bin/test-results')
```

## License and legal notice

The project code is licensed under the **GNU General Public License, version 2
only (GPL-2.0-only)**. See [LICENSE](LICENSE) for the full terms, including the
warranty disclaimer.

Chip’s Challenge and associated names and materials belong to their respective
rights holders. This is an independent project and is not affiliated with,
endorsed by or sponsored by those rights holders. The repository license grants
no rights to the original game or its assets.

Generated executables contain translated original game code and embedded
resources; copied assets and converted help also retain third-party content.
They are not automatically licensed under this repository’s GPL. You are
responsible for ensuring that your use, translation and any redistribution comply
with applicable law and the permissions for those materials.
