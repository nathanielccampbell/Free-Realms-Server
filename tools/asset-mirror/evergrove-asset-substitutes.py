#!/usr/bin/env python3
"""
Fills the icons the asset copy lacks with a smaller size of the same icon, so the Coin Shop and inventory show a
picture instead of a blank tile.

The copy (evergrove-asset-mirror.py) lacks about 4,000 of the manifest's 128 px icons (MISSING.txt): OSFR's server
never had them. The client asks for one, gets 404 three times and gives up, so its tile stays blank. For every one of
them the copy has the 32 px file of the same icon, and often the 64 px one.

The client checks each asset it downloads against the manifest's crc32 (FreeRealms.exe 0x1098f80 drops a file whose
crc differs), so serving the smaller file under the missing name isn't enough: the manifest must say so too. And it
can, because the client takes the manifest from the asset server. At start it compares the crc of its
Assets_manifest.txt with <address>/manifest.crc and, when they differ, downloads <address>/manifest.txt.z and keeps
it (0x109bd00, 0x109bea0). So this writes:

  substitutes/manifest.txt.z   the manifest, with each substituted icon's "crc,size" copied from the line of the
                               file it is served from; every other byte unchanged
  substitutes/manifest.crc     its "<crc32>,<length>"
  ALIASES.txt                  "<url path>\\t<served file>" for each substituted icon, and the two manifest files,
                               after a first line naming the root manifest.crc they were made from
  SUBSTITUTES-REPORT.txt       what was substituted, and what couldn't be

and adds the two substitutes/ files to SHA256SUMS. evergrove-asset-server.py serves ALIASES.txt's entries after a
`systemctl reload`. To undo: delete ALIASES.txt and reload; clients see the original manifest's crc at their next
start and go back to today's behaviour.

Only missing *_128 / *_64 icons ("icon_..."), only from the same icon's next smaller size, never larger, never another
icon. When a tinted icon and its mask (<icon>_mask_128) are both missing, both are served at a size both have where
there is one. A missing mask whose icon the copy has is left alone (the client draws that icon untinted today). A
missing icon whose mask the copy has is served smaller with its full-size mask (819 icons on the 2026-10 copy;
untested in game: check one in the canary).

Run it after every mirror run (which rewrites the root manifest), as the copy's owner:
  sudo systemd-run --unit=evergrove-asset-substitutes --wait --collect -p User=evg-assets -p Group=evg-assets \\
    -p ProtectSystem=strict -p ReadWritePaths=/srv/assets -p ProtectHome=yes -p PrivateTmp=yes -p NoNewPrivileges=yes \\
    /usr/bin/python3 -I /usr/local/sbin/evergrove-asset-substitutes /srv/assets
then `sudo systemctl reload evergrove-asset-server`.

Usage: evergrove-asset-substitutes.py <asset folder> [--only FILE] [--dry-run]
  --only FILE   substitute only the missing icons named in FILE (one per line): a canary
  --dry-run     print what it would do; write nothing
"""

import argparse
import hashlib
import os
import re
import sys
import zlib

MAGIC = bytes.fromhex("a1b2c3d4")
ALIASES = "ALIASES.txt"
REPORT = "SUBSTITUTES-REPORT.txt"
OUT_DIR = "substitutes"
MANIFEST_FILES = ("manifest.txt.z", "manifest.crc")
ICON = re.compile(r"^(icon_.+)_(128|64)\.dds\.z$", re.IGNORECASE)
SMALLER = {"128": ("64", "32"), "64": ("32",)}


def s32(value):
    value &= 0xFFFFFFFF
    return value - (1 << 32) if value & 0x80000000 else value


def folder_of(name):
    """The client's folder for an asset (as evergrove-asset-mirror.py, FreeRealms.exe 0x705b00)."""
    h = 0
    for ch in name.upper():
        h = s32(ord(ch) + h)
        h = s32(h * 0x401)
        h = s32(h ^ (h >> 6))
    c = s32(h * 9)
    a = s32((c >> 11) ^ c)
    return (s32(a * 0x8001) & 0xFFFFFFFF) % 1000


def url_path(name):
    return "%03u/%s" % (folder_of(name), name)


def unpack(data):
    if len(data) < 8 or data[:4] != MAGIC:
        return None
    try:
        content = zlib.decompress(data[8:])
    except zlib.error:
        return None
    return content if len(content) == int.from_bytes(data[4:8], "big") else None


def pack(content):
    return MAGIC + len(content).to_bytes(4, "big") + zlib.compress(content, 9)


def crc_text(content, template):
    """manifest.crc for content, in template's layout (anything after the numbers, a newline say, is kept)."""
    numbers = re.match(rb"\s*\d+\s*,\s*\d+", template)
    suffix = template[numbers.end():] if numbers else b""
    return b"%d,%d" % (zlib.crc32(content), len(content)) + suffix


def write_atomically(path, data):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    temporary = path + ".part"
    with open(temporary, "wb") as file:
        file.write(data)
    os.replace(temporary, path)


def read_lines(path):
    with open(path, encoding="utf-8") as file:
        return [line.rstrip("\r\n") for line in file if line.strip()]


def plan(manifest_text, missing, kept, sizes, only=None):
    """
    The substitutions: {missing name: served name}, and what couldn't be substituted ({name: reason}).
    manifest_text: the manifest's bytes. missing: MISSING.txt's names. kept: url paths SHA256SUMS lists.
    sizes: url path -> the file's size on disk (None when it can't be read). only: names to limit it to, or None.
    """
    entries = {}  # lower-case name -> (name, crc, size)
    for raw in manifest_text.split(b"\n"):
        line = raw.rstrip(b"\r").decode("latin-1")
        if not line.strip():
            continue
        name, crc, size = line.rsplit(",", 2)
        entries.setdefault(name.lower(), (name, int(crc), int(size)))

    missing_lower = {name.lower() for name in missing}

    def available(lower):
        """The entry when the copy has this file, intact by size; else None."""
        entry = entries.get(lower)
        if entry is None or lower in missing_lower:
            return None
        path = url_path(entry[0])
        if path not in kept or sizes.get(path) != entry[2]:
            return None
        return entry

    def best(stem, size):
        """The largest smaller size of stem the copy has: (size, entry), or (None, None)."""
        for smaller in SMALLER[size]:
            entry = available(f"{stem}_{smaller}.dds.z")
            if entry:
                return smaller, entry
        return None, None

    chosen, skipped = {}, {}
    for lower in sorted(missing_lower):
        if lower not in entries:
            continue
        name = entries[lower][0]
        match = ICON.match(name)
        if not match or (only is not None and lower not in only):
            continue
        stem, size = match.group(1).lower(), match.group(2)

        if stem.endswith("_mask"):
            base = stem[:-len("_mask")]
            if available(f"{base}_{size}.dds.z"):
                skipped[name] = "its icon is there at full size; the client draws it untinted"
                continue
            # Same size as its icon's substitute where both exist.
            base_size, _ = best(base, size)
            if base_size and available(f"{stem}_{base_size}.dds.z"):
                chosen[name] = entries[f"{stem}_{base_size}.dds.z"][0]
                continue
        else:
            mask = f"{stem}_mask_{size}.dds.z"
            if mask in missing_lower and mask in entries:
                # Pick the size both the icon and its mask have, if any.
                for smaller in SMALLER[size]:
                    if available(f"{stem}_{smaller}.dds.z") and available(f"{stem}_mask_{smaller}.dds.z"):
                        chosen[name] = entries[f"{stem}_{smaller}.dds.z"][0]
                        break
                if name in chosen:
                    continue

        _, entry = best(stem, size)
        if entry:
            chosen[name] = entry[0]
        else:
            skipped[name] = "the copy has no smaller size of it"
    return chosen, skipped, entries


def patch_manifest(manifest_text, chosen, entries):
    """The manifest with each chosen line's crc,size replaced by its served file's; all else byte for byte."""
    out = []
    for raw in manifest_text.split(b"\n"):
        ending = b"\r" if raw.endswith(b"\r") else b""
        line = raw[:-1] if ending else raw
        if line.strip():
            name = line.decode("latin-1").rsplit(",", 2)[0]
            served = chosen.get(name)
            if served is not None:
                _, crc, size = entries[served.lower()]
                line = f"{name},{crc},{size}".encode("latin-1")
        out.append(line + ending)
    return b"\n".join(out)


def update_sums(folder, files):
    """SHA256SUMS with lines for files (relative paths) added or replaced, sorted by path as the mirror writes it."""
    path = os.path.join(folder, "SHA256SUMS")
    with open(path, encoding="utf-8") as sums:
        lines = {line[66:].rstrip("\n"): line.rstrip("\n") for line in sums if line.strip()}
    for relative in files:
        with open(os.path.join(folder, *relative.split("/")), "rb") as file:
            lines[relative] = f"{hashlib.sha256(file.read()).hexdigest()}  {relative}"
    write_atomically(path, "".join(lines[key] + "\n" for key in sorted(lines)).encode())


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("folder")
    parser.add_argument("--only", help="a file of missing icon names to limit it to (a canary)")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args(argv)
    folder = os.path.abspath(args.folder)

    with open(os.path.join(folder, "manifest.txt.z"), "rb") as file:
        manifest_z = file.read()
    with open(os.path.join(folder, "manifest.crc"), "rb") as file:
        manifest_crc = file.read()

    manifest_text = unpack(manifest_z)
    want_crc, want_length = (int(x) for x in manifest_crc.decode("ascii").strip().split(","))
    if manifest_text is None or zlib.crc32(manifest_text) != want_crc or len(manifest_text) != want_length:
        sys.exit("The root manifest.txt.z doesn't match manifest.crc: rerun the mirror first.")
    if b"\0" in manifest_text:
        sys.exit("The manifest has a NUL byte; the client measures it with strlen.")

    missing = read_lines(os.path.join(folder, "MISSING.txt"))
    kept = set()
    with open(os.path.join(folder, "SHA256SUMS"), encoding="utf-8") as sums:
        for line in sums:
            relative = line.rstrip("\n")[66:]
            if relative:
                kept.add(relative)

    sizes = {}
    for relative in kept:
        try:
            sizes[relative] = os.path.getsize(os.path.join(folder, *relative.split("/")))
        except OSError:
            sizes[relative] = None

    only = None
    if args.only:
        only = {name.lower() for name in read_lines(args.only)}

    chosen, skipped, entries = plan(manifest_text, missing, kept, sizes, only)
    if only is not None:
        unknown = only - {name.lower() for name in chosen} - {name.lower() for name in skipped}
        for name in sorted(unknown):
            skipped[name] = "not a missing icon"

    patched = patch_manifest(manifest_text, chosen, entries)
    patched_z = pack(patched)
    patched_crc = crc_text(patched, manifest_crc)

    # The round trip the client makes: unpack, then crc32 and length against manifest.crc.
    check = unpack(patched_z)
    if check != patched or b"\0" in check or patched_crc != crc_text(check, manifest_crc):
        sys.exit("The patched manifest doesn't round-trip; nothing written.")
    if len(patched.split(b"\n")) != len(manifest_text.split(b"\n")):
        sys.exit("The patched manifest has a different line count; nothing written.")

    by_size = {}
    for name, served in chosen.items():
        key = re.search(r"_(\d+)\.dds\.z$", served, re.IGNORECASE).group(1)
        by_size[key] = by_size.get(key, 0) + 1
    print(f"{len(chosen)} icons substituted ({', '.join(f'{n} from {s} px' for s, n in sorted(by_size.items()))}); "
          f"{len(skipped)} left missing.", flush=True)

    if args.dry_run:
        return 0

    write_atomically(os.path.join(folder, OUT_DIR, "manifest.txt.z"), patched_z)
    write_atomically(os.path.join(folder, OUT_DIR, "manifest.crc"), patched_crc)
    update_sums(folder, [f"{OUT_DIR}/{name}" for name in MANIFEST_FILES])

    report = [f"# {len(chosen)} substituted, {len(skipped)} left missing"]
    report += [f"{name}\t<- {served}" for name, served in sorted(chosen.items())]
    report += [f"{name}\tleft missing: {reason}" for name, reason in sorted(skipped.items())]
    write_atomically(os.path.join(folder, REPORT), ("\n".join(report) + "\n").encode("utf-8"))

    # Last: the server reads it at its next reload.
    # The first line ties them to this root manifest: the server ignores them once a mirror run has changed it.
    aliases = [f"# manifest.crc {manifest_crc.decode('ascii').strip()}"]
    aliases += [f"{name}\t{OUT_DIR}/{name}" for name in MANIFEST_FILES]
    aliases += [f"{url_path(name)}\t{url_path(served)}" for name, served in sorted(chosen.items())]
    write_atomically(os.path.join(folder, ALIASES), ("\n".join(aliases) + "\n").encode("utf-8"))

    print(f"Wrote {OUT_DIR}/, {ALIASES} and {REPORT}. Now: sudo systemctl reload evergrove-asset-server", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
