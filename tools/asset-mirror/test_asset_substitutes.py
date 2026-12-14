"""
Tests for evergrove-asset-substitutes.py and the asset server's aliases. Standard library only:
  python -I -m unittest discover -s tools/asset-mirror -p "test_*.py"
"""

import asyncio
import contextlib
import hashlib
import importlib.util
import io
import os
import tempfile
import unittest
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))


def load(name, file_name):
    spec = importlib.util.spec_from_file_location(name, os.path.join(HERE, file_name))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


substitutes = load("evergrove_asset_substitutes", "evergrove-asset-substitutes.py")
server = load("evergrove_asset_server", "evergrove-asset-server.py")
mirror = load("evergrove_asset_mirror", "evergrove-asset-mirror.py")

PREFIX = "/assets"


class Copy:
    """A small asset copy as the mirror leaves it: files, manifest, MISSING.txt, SHA256SUMS."""

    def __init__(self, folder):
        self.folder = folder
        self.lines = []      # manifest lines
        self.missing = []
        self.contents = {}   # name -> unpacked bytes, for files the copy has

    def add(self, name, have=True, content=None):
        content = content if content is not None else f"dds:{name}".encode()
        self.lines.append(f"{name},{zlib.crc32(content)},{len(substitutes.pack(content))}")
        if have:
            self.contents[name] = content
        else:
            self.missing.append(name)

    def write(self, crc_suffix=b""):
        sums = []
        for name, content in self.contents.items():
            relative = substitutes.url_path(name)
            data = substitutes.pack(content)
            path = os.path.join(self.folder, *relative.split("/"))
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, "wb") as file:
                file.write(data)
            sums.append(f"{hashlib.sha256(data).hexdigest()}  {relative}\n")

        self.manifest = ("\r\n".join(self.lines) + "\r\n").encode("latin-1")
        for name, data in (("manifest.txt.z", substitutes.pack(self.manifest)),
                           ("manifest.crc", b"%d,%d" % (zlib.crc32(self.manifest), len(self.manifest)) + crc_suffix)):
            with open(os.path.join(self.folder, name), "wb") as file:
                file.write(data)
            sums.append(f"{hashlib.sha256(data).hexdigest()}  {name}\n")

        with open(os.path.join(self.folder, "SHA256SUMS"), "w", encoding="utf-8") as file:
            file.write("".join(sorted(sums, key=lambda s: s[66:])))
        with open(os.path.join(self.folder, "MISSING.txt"), "w", encoding="utf-8") as file:
            file.write("".join(n + "\n" for n in sorted(self.missing)))

    def read(self, *parts):
        with open(os.path.join(self.folder, *parts), "rb") as file:
            return file.read()


def standard_copy(folder):
    copy = Copy(folder)
    # a: 128 missing, 64 and 32 there -> 64
    copy.add("icon_item_a_128.dds.z", have=False)
    copy.add("icon_item_a_64.dds.z")
    copy.add("icon_item_a_32.dds.z")
    # B (mixed case, as many manifest names are): 128 and 64 missing, 32 there -> both from 32
    copy.add("icon_UI_B_128.dds.z", have=False)
    copy.add("icon_UI_B_64.dds.z", have=False)
    copy.add("icon_UI_B_32.dds.z")
    # c: nothing smaller -> left missing
    copy.add("icon_item_c_128.dds.z", have=False)
    # d and its mask both missing at 128; d has 64 but its mask hasn't -> both from 32. At 64 only the mask is
    # missing -> left alone, as e's
    copy.add("icon_item_d_128.dds.z", have=False)
    copy.add("icon_item_d_64.dds.z")
    copy.add("icon_item_d_32.dds.z")
    copy.add("icon_item_d_mask_128.dds.z", have=False)
    copy.add("icon_item_d_mask_64.dds.z", have=False)
    copy.add("icon_item_d_mask_32.dds.z")
    # e: the icon is there, only its mask is missing -> mask left alone
    copy.add("icon_item_e_128.dds.z")
    copy.add("icon_item_e_mask_128.dds.z", have=False)
    copy.add("icon_item_e_mask_64.dds.z")
    # not icons: never substituted
    copy.add("hsg_chair_throne_01_128.dds.z", have=False)
    copy.add("hsg_chair_throne_01_64.dds.z")
    copy.add("Grave Elemental_Teeth Chatter_4.mp3.z", have=False)
    # an ordinary icon the copy has
    copy.add("icon_item_f_128.dds.z")
    copy.write()
    return copy


def run(folder, *args):
    out = io.StringIO()
    with contextlib.redirect_stdout(out):
        result = substitutes.main([folder, *args])
    return result, out.getvalue()


def aliases_of(copy):
    lines = copy.read("ALIASES.txt").decode().splitlines()
    assert lines[0] == "# manifest.crc " + copy.read("manifest.crc").decode().strip(), lines[0]
    return dict(line.split("\t") for line in lines[1:])


def manifest_lines(text):
    return {line.rsplit(",", 2)[0]: line for line in text.decode("latin-1").split("\r\n") if line}


class SubstitutesTool(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.folder = self.temporary.name
        self.copy = standard_copy(self.folder)

    def tearDown(self):
        self.temporary.cleanup()

    def test_substitutes_the_next_smaller_size_of_the_same_icon_only(self):
        result, out = run(self.folder)
        self.assertEqual(0, result)
        self.assertIn("5 icons substituted (4 from 32 px, 1 from 64 px); 3 left missing", out)

        aliases = aliases_of(self.copy)
        url = substitutes.url_path
        self.assertEqual({
            "manifest.txt.z": "substitutes/manifest.txt.z",
            "manifest.crc": "substitutes/manifest.crc",
            url("icon_item_a_128.dds.z"): url("icon_item_a_64.dds.z"),
            url("icon_UI_B_128.dds.z"): url("icon_UI_B_32.dds.z"),
            url("icon_UI_B_64.dds.z"): url("icon_UI_B_32.dds.z"),
            url("icon_item_d_128.dds.z"): url("icon_item_d_32.dds.z"),
            url("icon_item_d_mask_128.dds.z"): url("icon_item_d_mask_32.dds.z"),
        }, aliases)

        report = self.copy.read("SUBSTITUTES-REPORT.txt").decode()
        self.assertIn("icon_item_c_128.dds.z\tleft missing: the copy has no smaller size of it", report)
        self.assertIn("icon_item_e_mask_128.dds.z\tleft missing: its icon is there", report)
        self.assertIn("icon_item_d_mask_64.dds.z\tleft missing: its icon is there", report)

    def test_the_patched_manifest_changes_only_the_substituted_lines_and_round_trips(self):
        run(self.folder)
        patched = substitutes.unpack(self.copy.read("substitutes", "manifest.txt.z"))
        crc, length = (int(x) for x in self.copy.read("substitutes", "manifest.crc").decode().split(","))
        self.assertEqual((zlib.crc32(patched), len(patched)), (crc, length))
        self.assertNotIn(b"\0", patched)
        self.assertTrue(patched.endswith(b"\r\n"))
        self.assertEqual(self.copy.manifest.count(b"\r\n"), patched.count(b"\r\n"))

        before, after = manifest_lines(self.copy.manifest), manifest_lines(patched)
        self.assertEqual(list(before), list(after), "same names in the same order")
        changed = {name for name in before if before[name] != after[name]}
        self.assertEqual({"icon_item_a_128.dds.z", "icon_UI_B_128.dds.z", "icon_UI_B_64.dds.z", "icon_item_d_128.dds.z",
                          "icon_item_d_mask_128.dds.z"}, changed)
        # A substituted line carries its served file's crc and size, which is what the client checks the download against.
        self.assertEqual(before["icon_item_a_64.dds.z"].split(",", 1)[1], after["icon_item_a_128.dds.z"].split(",", 1)[1])
        self.assertEqual(before["icon_item_d_mask_32.dds.z"].split(",", 1)[1],
                         after["icon_item_d_mask_128.dds.z"].split(",", 1)[1])

        # The root manifest is left as the mirror wrote it.
        self.assertEqual(self.copy.manifest, substitutes.unpack(self.copy.read("manifest.txt.z")))

    def test_the_substitutes_are_listed_in_SHA256SUMS(self):
        run(self.folder)
        sums = self.copy.read("SHA256SUMS").decode().splitlines()
        listed = {line[66:]: line[:64] for line in sums}
        for name in ("substitutes/manifest.txt.z", "substitutes/manifest.crc"):
            self.assertEqual(hashlib.sha256(self.copy.read(*name.split("/"))).hexdigest(), listed[name])
        self.assertEqual(sorted(line[66:] for line in sums), [line[66:] for line in sums])

    def test_manifest_crc_keeps_its_layout(self):
        self.copy.write(crc_suffix=b"\n")
        run(self.folder)
        self.assertTrue(self.copy.read("substitutes", "manifest.crc").endswith(b"\n"))

    def test_a_dry_run_writes_nothing(self):
        before = sorted(os.listdir(self.folder))
        sums = self.copy.read("SHA256SUMS")
        result, out = run(self.folder, "--dry-run")
        self.assertEqual(0, result)
        self.assertIn("5 icons substituted", out)
        self.assertEqual(before, sorted(os.listdir(self.folder)))
        self.assertEqual(sums, self.copy.read("SHA256SUMS"))

    def test_only_limits_it_to_a_canary(self):
        only = os.path.join(self.folder, "canary.txt")
        with open(only, "w") as file:
            file.write("ICON_ITEM_A_128.dds.z\nicon_item_f_128.dds.z\n")
        run(self.folder, "--only", only)
        self.assertEqual(3, len(aliases_of(self.copy)))
        self.assertIn("icon_item_f_128.dds.z\tleft missing: not a missing icon",
                      self.copy.read("SUBSTITUTES-REPORT.txt").decode())

    def test_a_substitute_whose_file_is_damaged_is_not_used(self):
        path = os.path.join(self.folder, *substitutes.url_path("icon_item_a_64.dds.z").split("/"))
        with open(path, "ab") as file:
            file.write(b"x")
        run(self.folder)
        aliases = aliases_of(self.copy)
        self.assertEqual(substitutes.url_path("icon_item_a_32.dds.z"), aliases[substitutes.url_path("icon_item_a_128.dds.z")])

    def test_refuses_a_manifest_that_does_not_match_its_crc(self):
        with open(os.path.join(self.folder, "manifest.crc"), "wb") as file:
            file.write(b"1,2")
        with self.assertRaises(SystemExit):
            run(self.folder)
        self.assertFalse(os.path.exists(os.path.join(self.folder, "ALIASES.txt")))

    def test_the_folder_hash_is_the_mirrors(self):
        for name in ("icon_item_a_128.dds.z", "Bear Vinegolem.gfx", "hsg_pots_01.dds.z"):
            self.assertEqual(mirror.folder_of(name), substitutes.folder_of(name))


class ServerAliases(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.folder = self.temporary.name
        self.copy = standard_copy(self.folder)
        run(self.folder)

    def tearDown(self):
        self.temporary.cleanup()

    def lookup(self, asset_server, relative):
        found = asset_server.lookup(f"{PREFIX}/{relative}?123")
        if found is None:
            return None
        with open(found[0], "rb") as file:
            return file.read()

    def test_serves_the_smaller_icon_and_the_patched_manifest(self):
        asset_server = server.AssetServer(self.folder, PREFIX)
        self.assertEqual(7, asset_server.aliases)
        url = substitutes.url_path
        self.assertEqual(self.copy.read(*url("icon_item_a_64.dds.z").split("/")),
                         self.lookup(asset_server, url("icon_item_a_128.dds.z")))
        self.assertEqual(self.copy.read("substitutes", "manifest.crc"), self.lookup(asset_server, "manifest.crc"))
        self.assertEqual(self.copy.read("substitutes", "manifest.txt.z"), self.lookup(asset_server, "manifest.txt.z"))
        self.assertIsNone(self.lookup(asset_server, url("icon_item_c_128.dds.z")))
        self.assertIsNone(self.lookup(asset_server, "ALIASES.txt"))
        self.assertIsNone(self.lookup(asset_server, "SUBSTITUTES-REPORT.txt"))

    def test_an_alias_never_adds_a_file_or_hides_one_the_copy_has(self):
        url = substitutes.url_path
        with open(os.path.join(self.folder, "ALIASES.txt"), "a", encoding="utf-8") as aliases:
            aliases.write(f"{url('icon_item_f_128.dds.z')}\t{url('icon_item_a_32.dds.z')}\n")   # hides a real file
            aliases.write(f"000/anything\t../../etc/passwd\n")                                  # not a copied file
            aliases.write(f"000/chained\t{url('icon_item_a_128.dds.z')}\n")                     # an alias of an alias
            aliases.write("no tab here\n")
        asset_server = server.AssetServer(self.folder, PREFIX)
        self.assertEqual(7, asset_server.aliases)
        self.assertEqual(self.copy.read(*url("icon_item_f_128.dds.z").split("/")),
                         self.lookup(asset_server, url("icon_item_f_128.dds.z")))
        self.assertIsNone(self.lookup(asset_server, "000/anything"))
        self.assertIsNone(self.lookup(asset_server, "000/chained"))

    def test_deleting_ALIASES_and_reloading_restores_the_original(self):
        asset_server = server.AssetServer(self.folder, PREFIX)
        os.remove(os.path.join(self.folder, "ALIASES.txt"))
        with contextlib.redirect_stdout(io.StringIO()) as out:
            asset_server.reload()
        self.assertIn("0 aliases", out.getvalue())
        self.assertEqual(self.copy.read("manifest.crc"), self.lookup(asset_server, "manifest.crc"))
        self.assertIsNone(self.lookup(asset_server, substitutes.url_path("icon_item_a_128.dds.z")))

    def test_aliases_made_for_another_manifest_are_ignored(self):
        # A mirror run rewrote the root manifest; ALIASES.txt still names the old one.
        with open(os.path.join(self.folder, "manifest.crc"), "wb") as file:
            file.write(b"123,456")
        with contextlib.redirect_stdout(io.StringIO()) as out:
            asset_server = server.AssetServer(self.folder, PREFIX)
        self.assertEqual(0, asset_server.aliases)
        self.assertIn("made for another manifest", out.getvalue())
        self.assertEqual(b"123,456", self.lookup(asset_server, "manifest.crc"))

    def test_an_unreadable_ALIASES_never_stops_the_server_starting(self):
        with open(os.path.join(self.folder, "ALIASES.txt"), "wb") as file:
            file.write(b"\xff\xfe not utf-8")
        with contextlib.redirect_stdout(io.StringIO()) as out:
            asset_server = server.AssetServer(self.folder, PREFIX)
        self.assertEqual(0, asset_server.aliases)
        self.assertIn("Ignoring ALIASES.txt", out.getvalue())
        self.assertEqual(self.copy.read("manifest.crc"), self.lookup(asset_server, "manifest.crc"))

    def test_over_http_a_file_replaced_before_the_reload_is_sent_whole(self):
        async def fetch(asset_server, path):
            listener = await asyncio.start_server(asset_server.handle, "127.0.0.1", 0, limit=server.MAX_HEAD)
            port = listener.sockets[0].getsockname()[1]
            try:
                reader, writer = await asyncio.open_connection("127.0.0.1", port)
                writer.write(f"GET {PREFIX}/{path} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n".encode())
                head = (await reader.readuntil(b"\r\n\r\n")).decode()
                length = int(head.split("Content-Length: ")[1].split("\r\n")[0])
                body = await reader.readexactly(length)
                rest = await reader.read()
                writer.close()
                return body, rest
            finally:
                listener.close()
                await listener.wait_closed()

        asset_server = server.AssetServer(self.folder, PREFIX)
        replaced = b"1,2" + b"0" * 40   # the tool ran again (a different size) and nobody has reloaded yet
        with open(os.path.join(self.folder, "substitutes", "manifest.crc"), "wb") as file:
            file.write(replaced)
        body, rest = asyncio.run(fetch(asset_server, "manifest.crc"))
        self.assertEqual(replaced, body)
        self.assertEqual(b"", rest)

    def test_over_http(self):
        url = substitutes.url_path

        async def exchange():
            asset_server = server.AssetServer(self.folder, PREFIX)
            listener = await asyncio.start_server(asset_server.handle, "127.0.0.1", 0, limit=server.MAX_HEAD)
            port = listener.sockets[0].getsockname()[1]
            try:
                reader, writer = await asyncio.open_connection("127.0.0.1", port)
                answers = []
                for path in (url("icon_item_a_128.dds.z") + "?77", url("icon_item_c_128.dds.z") + "?1"):
                    writer.write(f"GET {PREFIX}/{path} HTTP/1.1\r\nHost: x\r\n\r\n".encode())
                    head = (await reader.readuntil(b"\r\n\r\n")).decode()
                    length = int(head.split("Content-Length: ")[1].split("\r\n")[0])
                    answers.append((head.split(" ")[1], await reader.readexactly(length)))
                writer.close()
                return answers
            finally:
                listener.close()
                await listener.wait_closed()

        (status, body), (missing_status, _) = asyncio.run(exchange())
        self.assertEqual("200", status)
        self.assertEqual(self.copy.read(*url("icon_item_a_64.dds.z").split("/")), body)
        self.assertEqual("404", missing_status)


if __name__ == "__main__":
    unittest.main()
