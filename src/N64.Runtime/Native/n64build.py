"""Builds a Nintendo 64 runtime payload: this folder's runtime (boot, HAL, heap, ROM file system, save store and
audio) linked with a program's own sources into one image loaded at LOAD_ADDRESS. The program defines
n64_app_main (app.h). The result is described to C# by a generated class that N64.Runtime.N64RuntimeImage wraps.

Used as a library by a program's own build script, for example:

    import n64build
    with n64build.workspace() as tmp:
        objects = n64build.compile_library(tmp) + n64build.compile([my_source], tmp, include=[my_dir])
        image = n64build.link(objects, tmp)
    text = n64build.csharp(image, namespace="My.Program", class_name="MyPayload", generator="build.py",
                           exports=lambda name: name.startswith("my_"))
    n64build.write_or_check(text, image, cs_path, bin_path, "build.py")

Requires LLVM clang with the MIPS backend and ld.lld (e.g. `brew install llvm lld`). Set N64_LLVM to the directory
holding clang, ld.lld, llvm-nm and llvm-objcopy if they are not on PATH. Set N64_KEEP_ELF to a path to keep the
linked ELF, for symbolizing crash addresses.
"""
import contextlib
import dataclasses
import hashlib
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
from typing import Callable, Iterable

HERE = pathlib.Path(__file__).resolve().parent
LOAD_ADDRESS = 0x80000400

LIBRARY_SOURCES = ("main.c", "hal.c", "heap.c", "romfs.c", "save.c", "audio.c", "libgcc.c", "crt0.S")

CFLAGS = [
    "-target", "mips-none-elf", "-march=mips3", "-mabi=32", "-EB",
    "-mno-abicalls", "-fno-pic", "-G0", "-msoft-float",
    "-O2", "-std=c2x", "-ffreestanding", "-fno-builtin", "-fno-stack-protector",
    "-fno-jump-tables", "-fvisibility=hidden", "-Wall", "-Wno-unused-function",
    "-Wno-unused-variable", "-Wno-unused-but-set-variable",
    "-Werror=incompatible-pointer-types", "-Werror=implicit-function-declaration",
]

# Defined by link.ld rather than by any source.
LINKER_SYMBOLS = frozenset({"__bss_start", "__bss_end", "__n64_payload_end", "n64_stack_top",
                            "n64_exception_stack_top", "n64_interrupt_stack_top"})


@dataclasses.dataclass(frozen=True)
class Image:
    payload: bytes
    end: int
    symbols: dict[str, int]


def tool(name: str) -> str:
    directory = os.environ.get("N64_LLVM")
    candidates = [pathlib.Path(directory) / name] if directory else []
    candidates += [pathlib.Path(p) / name for p in ("/opt/homebrew/opt/llvm/bin", "/opt/homebrew/opt/lld/bin",
                                                    "/usr/local/opt/llvm/bin", "/usr/local/opt/lld/bin")]
    for candidate in candidates:
        if candidate.exists():
            return str(candidate)
    found = shutil.which(name)
    if not found:
        raise RuntimeError(f"{name} not found; install LLVM with the MIPS backend or set N64_LLVM")
    return found


@contextlib.contextmanager
def workspace():
    with tempfile.TemporaryDirectory() as directory:
        yield pathlib.Path(directory)


def compile(sources: Iterable[pathlib.Path], tmp: pathlib.Path, include: Iterable[pathlib.Path] = (),
            flags: Iterable[str] = ()) -> list[pathlib.Path]:
    """Compiles each source to an object in tmp. This folder is always on the include path."""
    arguments = [a for d in (*include, HERE) for a in ("-I", str(d))]
    objects = []
    for source in sources:
        source = pathlib.Path(source).resolve()
        obj = tmp / f"{hashlib.sha256(str(source).encode()).hexdigest()[:12]}_{source.name}.o"
        subprocess.run([tool("clang"), *CFLAGS, *flags, *arguments, "-c", str(source), "-o", str(obj)], check=True)
        objects.append(obj)
    return objects


def compile_library(tmp: pathlib.Path) -> list[pathlib.Path]:
    return compile([HERE / s for s in LIBRARY_SOURCES], tmp)


def undefined(objects: Iterable[pathlib.Path]) -> set[str]:
    """Symbols the objects use but do not define, apart from the linker's own."""
    defined, wanted = set(), set()
    for obj in objects:
        for line in subprocess.check_output([tool("llvm-nm"), str(obj)], text=True).splitlines():
            parts = line.split()
            if len(parts) == 2 and parts[0] == "U":
                wanted.add(parts[1])
            elif len(parts) == 3:
                defined.add(parts[2])
    return wanted - defined - LINKER_SYMBOLS


def link(objects: Iterable[pathlib.Path], tmp: pathlib.Path) -> Image:
    objects = list(objects)
    left = undefined(objects)
    if left:
        raise RuntimeError(f"Undefined symbols: {sorted(left)}")
    elf = tmp / "runtime.elf"
    subprocess.run([tool("ld.lld"), "-T", str(HERE / "link.ld"), "--no-check-sections", "-o", str(elf),
                    *map(str, objects)], check=True)
    if os.environ.get("N64_KEEP_ELF"):
        shutil.copy(elf, os.environ["N64_KEEP_ELF"])
    image = tmp / "runtime.bin"
    subprocess.run([tool("llvm-objcopy"), "-O", "binary", "--only-section=.text", "--only-section=.rodata",
                    "--only-section=.data", str(elf), str(image)], check=True)
    symbols = {}
    for line in subprocess.check_output([tool("llvm-nm"), str(elf)], text=True).splitlines():
        parts = line.split()
        if len(parts) == 3:
            symbols[parts[2]] = int(parts[0], 16)
    payload = image.read_bytes()
    if symbols["_start"] != LOAD_ADDRESS:
        raise RuntimeError("Entry point is not at the load address")
    if LOAD_ADDRESS + len(payload) > symbols["__bss_start"]:
        raise RuntimeError("Loaded image overlaps .bss")
    return Image(payload, symbols["__n64_payload_end"], symbols)


def csharp(image: Image, namespace: str, class_name: str, generator: str, exports: Callable[[str], bool],
           constants: Iterable[str] = ()) -> str:
    """The generated half of a partial class describing the image: LoadAddress, End, ImageSha256, Exports (the
    symbols the exports predicate selects) and any extra constant declarations."""
    selected = {k: v for k, v in image.symbols.items() if exports(k)}
    lines = [
        f"// <auto-generated>Generated by {generator}. Do not edit.</auto-generated>",
        f"namespace {namespace};",
        "",
        f"public static partial class {class_name}",
        "{",
        f"    public const uint LoadAddress = 0x{LOAD_ADDRESS:08X};",
        "    /// <summary>First address after the runtime's code, data and zero-initialized memory.</summary>",
        f"    public const uint End = 0x{image.end:08X};",
        *[f"    {c}" for c in constants],
        f"    /// <summary>SHA-256 of the image these addresses belong to.</summary>",
        f'    public const string ImageSha256 = "{hashlib.sha256(image.payload).hexdigest()}";',
        "    public static readonly System.Collections.Generic.IReadOnlyDictionary<string, uint> Exports = new System.Collections.Generic.Dictionary<string, uint>",
        "    {",
        *[f'        ["{k}"] = 0x{v:08X},' for k, v in sorted(selected.items())],
        "    };",
        "}",
        "",
    ]
    return "\n".join(lines)


def write_or_check(text: str, image: Image, cs_path: pathlib.Path, bin_path: pathlib.Path, script: str) -> None:
    """Writes both files, or with --check on the command line fails if either differs from this build."""
    if "--check" in sys.argv:
        stale = [p.name for p, current in ((cs_path, cs_path.exists() and cs_path.read_text() == text),
                                           (bin_path, bin_path.exists() and bin_path.read_bytes() == image.payload))
                 if not current]
        if stale:
            raise SystemExit(f"{', '.join(stale)} stale; run {script}")
        print("N64 runtime payload is current")
        return
    bin_path.write_bytes(image.payload)
    cs_path.write_text(text)
    print(f"Wrote {bin_path} and {cs_path}")
