"""Generate THIRD-PARTY-NOTICES.txt for the self-contained Pitwall.exe.

Usage: python -I make_notices.py <project.assets.json> <nuget-packages-dir> <output.txt>

Reads the exact package versions the Windows x64 build resolves, then collects each component's
license and third-party notices from the NuGet cache. Re-run after changing dependencies or the
.NET version (build the app first so project.assets.json is current).
"""
import hashlib
import json
import re
import sys
from pathlib import Path

MIT_TEMPLATE = """MIT License

{copyright}

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
"""

SQLITE_NOTICE = """SQLite is in the public domain (https://www.sqlite.org/copyright.html).
The author disclaims copyright to this source code. In place of a legal notice, here is a blessing:

    May you do good and not evil.
    May you find forgiveness for yourself and forgive others.
    May you share freely, never taking more than you give.
"""

# Packages that contribute nothing to the Windows x64 executable.
SKIP = re.compile(r"^(Microsoft\.NET\.ILLink\.Tasks|.*\.NativeAssets\.(Linux|macOS).*)$", re.I)

# Components grouped for the notices file: (title, url, package-name prefixes, license expression, copyright).
COMPONENTS = [
    ("CommunityToolkit.Mvvm", "https://github.com/CommunityToolkit/dotnet", ["CommunityToolkit.Mvvm"], "MIT", None),
    ("Microsoft.Data.Sqlite", "https://github.com/dotnet/efcore", ["Microsoft.Data.Sqlite"], "MIT",
     "Copyright (c) .NET Foundation and Contributors"),
    ("SQLitePCLRaw", "https://github.com/ericsink/SQLitePCL.raw", ["SQLitePCLRaw."], "Apache-2.0", None),
    ("ScottPlot", "https://scottplot.net", ["ScottPlot"], "MIT", "Copyright (c) Scott Harden / Harden Technologies, LLC"),
    ("SkiaSharp", "https://github.com/mono/SkiaSharp", ["SkiaSharp"], "MIT", None),
    ("HarfBuzzSharp", "https://github.com/mono/SkiaSharp", ["HarfBuzzSharp"], "MIT", None),
    ("OpenTK", "https://github.com/opentk/opentk", ["OpenTK"], "MIT",
     "Copyright (c) 2006 - 2020 Stefanos Apostolopoulos <stapostol@gmail.com> for the Open Toolkit library."),
]


def read(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig", errors="replace").replace("\r\n", "\n").strip() + "\n"


def nuspec_field(pkg_dir: Path, field: str) -> str | None:
    for nuspec in pkg_dir.glob("*.nuspec"):
        m = re.search(rf"<{field}[^>]*>([^<]*)</{field}>", nuspec.read_text(encoding="utf-8", errors="replace"))
        if m:
            return m.group(1).strip()
    return None


def license_files(pkg_dir: Path) -> list[Path]:
    names = ["LICENSE.txt", "LICENSE.TXT", "LICENSE", "License.md", "LICENSE.md", "COPYING.md"]
    return [pkg_dir / n for n in names if (pkg_dir / n).is_file()][:1]


def notice_files(pkg_dir: Path) -> list[Path]:
    names = ["THIRD-PARTY-NOTICES.txt", "THIRD-PARTY-NOTICES.TXT", "ThirdPartyNotices.txt"]
    return [pkg_dir / n for n in names if (pkg_dir / n).is_file()][:1]


def apache_text(packages: Path) -> str:
    """The Apache 2.0 license text, taken verbatim from a notices file in the cache."""
    for candidate in sorted(packages.glob("harfbuzzsharp/*/THIRD-PARTY-NOTICES.txt")):
        lines = read(candidate).split("\n")
        for i, line in enumerate(lines):
            if line.strip() == "Version 2.0, January 2004" and i > 0 and lines[i - 1].strip() == "Apache License":
                end = next(j for j in range(i, len(lines)) if lines[j].strip() == "END OF TERMS AND CONDITIONS")
                block = lines[i - 1:end + 1]
                indent = min(len(l) - len(l.lstrip()) for l in block if l.strip())
                return "\n".join(l[indent:] for l in block) + "\n"
    raise SystemExit("Apache-2.0 text not found in the NuGet cache")


def main() -> None:
    assets_path, packages, out = Path(sys.argv[1]), Path(sys.argv[2]), Path(sys.argv[3])
    assets = json.loads(assets_path.read_text(encoding="utf-8"))
    target = next(k for k in assets["targets"] if k.endswith("win-x64"))
    framework = target.split("/")[0]
    packages_used = {
        name.split("/")[0]: name.split("/")[1]
        for name, info in assets["targets"][target].items()
        if info.get("type") == "package" and not SKIP.match(name.split("/")[0])
    }

    sections: list[str] = []
    first_seen: dict[str, str] = {}

    def add_text(text: str, section: str) -> str:
        """Each distinct license text is reproduced once; repeats point back to where it appears."""
        digest = hashlib.sha256(text.encode()).hexdigest()
        if digest in first_seen:
            return f"(Same text as reproduced in the {first_seen[digest]} section above.)\n"
        first_seen[digest] = section
        return text

    # The bundled .NET runtime (self-contained build).
    for pack, title in [("microsoft.netcore.app.runtime.win-x64", ".NET Runtime"),
                        ("microsoft.windowsdesktop.app.runtime.win-x64", ".NET Windows Desktop Runtime (WPF)")]:
        versions = sorted((packages / pack).iterdir(), key=lambda p: [int(x) if x.isdigit() else x for x in re.split(r"[.-]", p.name)])
        major = framework.replace("net", "").split("-")[0].split(".")[0]
        pack_dir = next(p for p in reversed(versions) if p.name.split(".")[0] == major)
        body = [f"{title} {pack_dir.name}", "https://github.com/dotnet", ""]
        for f in license_files(pack_dir):
            body.append(add_text(read(f), title))
        for f in notice_files(pack_dir):
            body.append(add_text(read(f), title))
        if not notice_files(pack_dir):
            body.append("Third-party notices for this component: https://github.com/dotnet/wpf/blob/main/THIRD-PARTY-NOTICES.TXT\n")
        sections.append("\n".join(body))

    apache = apache_text(packages)
    for title, url, prefixes, expression, copyright_line in COMPONENTS:
        members = {n: v for n, v in packages_used.items() if any(n.startswith(p) for p in prefixes)}
        if not members:
            continue
        body = [title, url, "Packages: " + ", ".join(f"{n} {v}" for n, v in sorted(members.items())), ""]
        texts: list[str] = []
        for name, version in sorted(members.items()):
            if name == "OpenTK.redist.glfw":
                continue  # GLFW gets its own section below
            pkg_dir = packages / name.lower() / version.lower()
            for f in license_files(pkg_dir) + notice_files(pkg_dir):
                texts.append(read(f))
        if not texts:
            if expression == "MIT":
                texts.append(MIT_TEMPLATE.format(copyright=copyright_line or nuspec_field(packages / list(members)[0].lower() / list(members.values())[0].lower(), "copyright")))
            elif expression == "Apache-2.0":
                first = list(members)[0]
                texts.append((nuspec_field(packages / first.lower() / members[first].lower(), "copyright") or "") + "\n\n" + apache)
        for text in dict.fromkeys(texts):  # keep order, drop exact duplicates
            body.append(add_text(text, title))
        sections.append("\n".join(body))
        if title == "SQLitePCLRaw":
            sections.append("SQLite (e_sqlite3 native library, bundled by SQLitePCLRaw)\nhttps://www.sqlite.org\n\n" + SQLITE_NOTICE)
        if title == "OpenTK" and "OpenTK.redist.glfw" in members:
            glfw_dir = packages / "opentk.redist.glfw" / members["OpenTK.redist.glfw"].lower()
            sections.append("GLFW (native library, bundled by OpenTK.redist.glfw)\nhttps://www.glfw.org\n\n" + read(glfw_dir / "COPYING.md"))

    header = (
        "PITWALL - THIRD-PARTY NOTICES\n\n"
        "Pitwall by Green Delta Systems includes the third-party\n"
        "components listed below, each provided under its own license. Those licenses apply to the\n"
        "respective components only; they do not change the license terms for Pitwall itself.\n"
        f"Generated for target {target}.\n"
    )
    separator = "\n" + "=" * 78 + "\n"
    out.write_text(header + separator + separator.join(sections), encoding="utf-8", newline="\r\n")
    print(f"wrote {out} ({out.stat().st_size // 1024} KB, {len(sections)} components)")


if __name__ == "__main__":
    main()
