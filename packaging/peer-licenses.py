"""Writes packaging/licenses/PeerCore-LICENSES.txt: the terms of every crate in the room library.

Run it after changing native/peer-core/Cargo.lock:  python packaging/peer-licenses.py
"""

import json
import re
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parent
CRATE = ROOT.parent / "native" / "peer-core"
TARGETS = ("x86_64-pc-windows-msvc", "aarch64-apple-darwin", "x86_64-unknown-linux-gnu")


def shipped():
    """Crates linked into a release build on any platform, without build and test dependencies."""
    names = set()
    for target in TARGETS:
        tree = subprocess.run(
            ["cargo", "tree", "--locked", "--target", target, "-e", "normal,no-proc-macro", "--prefix", "none",
             "-f", "{p}"], cwd=CRATE, capture_output=True, text=True, check=True).stdout
        names |= {tuple(line.split()[:2]) for line in tree.splitlines() if line.strip()}
    return {(name, version.lstrip("v")) for name, version in names if name != "siderow-peer"}


def terms(package):
    """The license files a crate ships, leaving out Apache-2.0 when MIT is offered as well."""
    folder = Path(package["manifest_path"]).parent
    files = [f for f in sorted(folder.iterdir()) if f.is_file()
             and re.match(r"(licen[cs]e|copying|notice|copyright|unlicense)", f.name, re.I)]
    if "MIT" in (package["license"] or "") and any("mit" in f.name.lower() for f in files):
        files = [f for f in files if not re.search(r"apache|unlicense|zlib|boost|bsl", f.name, re.I)]
    return [f.read_text("utf-8", "replace").replace("\r\n", "\n").strip() for f in files]


def main():
    metadata = json.loads(subprocess.run(["cargo", "metadata", "--locked", "--format-version", "1"], cwd=CRATE,
                                         capture_output=True, encoding="utf-8", check=True).stdout)
    wanted = shipped()
    texts, missing = {}, []
    for package in metadata["packages"]:
        if (package["name"], package["version"]) not in wanted:
            continue
        label = f"{package['name']} {package['version']} ({package['license']})"
        found = terms(package)
        if not found:
            missing.append(f"{label}\n  {', '.join(package['authors']) or package['repository']}")
        for text in found:
            texts.setdefault(text, []).append(label)
    rule = "=" * 78
    out = ["Terms of the Rust crates in siderow_peer, the library SideRow uses for rooms and transfers.\n"
           "SideRow uses the MIT option wherever a crate offers a choice."]
    for text, labels in sorted(texts.items(), key=lambda item: item[1][0]):
        out.append(f"{rule}\n" + "\n".join(sorted(labels)) + f"\n{rule}\n\n{text}")
    if missing:
        out.append(f"{rule}\nThese crates name their license but ship no text of their own. The terms are the "
                   f"standard\nones printed above and in Iroh-MIT.txt.\n{rule}\n\n" + "\n".join(sorted(missing)))
    path = ROOT / "licenses" / "PeerCore-LICENSES.txt"
    path.write_text("\n\n".join(out) + "\n", encoding="utf-8", newline="\n")
    print(f"{len(wanted)} crates, {len(texts)} texts, {len(missing)} without a file, {path.stat().st_size // 1024} KiB")


main()
