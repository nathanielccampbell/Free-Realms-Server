"""
Tests for evergrove-asset-server.py's request path: what the table may hold, and what a client that misbehaves or goes
away can make the server do. Loopback only. Standard library only:
  python -I -m unittest discover -s tools/asset-mirror -p "test_*.py"
"""

import asyncio
import contextlib
import hashlib
import io
import importlib.util
import os
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))

spec = importlib.util.spec_from_file_location("evergrove_asset_server_requests", os.path.join(HERE, "evergrove-asset-server.py"))
server = importlib.util.module_from_spec(spec)
spec.loader.exec_module(server)

PREFIX = "/assets"


def write_copy(folder, files, extra_sums=()):
    """Writes the files and a SHA256SUMS listing them, then the extra lines as given."""
    lines = []
    for relative, data in files.items():
        path = os.path.join(folder, *relative.split("/"))
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "wb") as file:
            file.write(data)
        lines.append(f"{hashlib.sha256(data).hexdigest()}  {relative}\n")
    lines.extend(f"{'0' * 64}  {relative}\n" for relative in extra_sums)
    with open(os.path.join(folder, "SHA256SUMS"), "w", encoding="utf-8", newline="\n") as sums:
        sums.write("".join(lines))


class TableTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.outer = self.temporary.name
        self.folder = os.path.join(self.outer, "assets")
        os.makedirs(self.folder)

    def tearDown(self):
        self.temporary.cleanup()

    def test_paths_that_could_leave_the_folder_are_left_out(self):
        with open(os.path.join(self.outer, "outside.txt"), "wb") as file:
            file.write(b"outside")
        os.makedirs(os.path.join(self.folder, "000"))
        write_copy(self.folder, {"000/a.dds.z": b"a"},
                   extra_sums=["../outside.txt", "000/../../outside.txt", "./000/a.dds.z", "000//a.dds.z",
                               "000\\a.dds.z", "/000/a.dds.z"])

        table = server.load_table(self.folder, PREFIX)

        self.assertEqual({f"{PREFIX}/000/a.dds.z"}, set(table))

    def test_only_regular_files_are_served(self):
        write_copy(self.folder, {"000/a.dds.z": b"a"}, extra_sums=["000"])
        if hasattr(os, "mkfifo"):
            os.mkfifo(os.path.join(self.folder, "000", "pipe"))
            with open(os.path.join(self.folder, "SHA256SUMS"), "a", encoding="utf-8", newline="\n") as sums:
                sums.write(f"{'0' * 64}  000/pipe\n")

        table = server.load_table(self.folder, PREFIX)

        self.assertEqual({f"{PREFIX}/000/a.dds.z"}, set(table))

    def test_a_name_with_spaces_still_loads(self):
        write_copy(self.folder, {"010/Grave Elemental_Teeth Chatter_4.mp3.z": b"x"})

        self.assertIn(f"{PREFIX}/010/Grave Elemental_Teeth Chatter_4.mp3.z", server.load_table(self.folder, PREFIX))


class RequestTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.folder = self.temporary.name
        write_copy(self.folder, {"000/a.dds.z": b"A" * 100, "000/empty.txt": b"", "000/big.bin": b"B" * (4 * 1024 * 1024)})

    def tearDown(self):
        self.temporary.cleanup()

    def run_with_server(self, scenario):
        """
        Runs scenario(port) against a server on loopback. Returns the scenario's result, the server, and every error:
        what reached asyncio's exception handler, and any "Error answering" line the server printed.
        """
        errors = []
        printed = io.StringIO()

        async def main():
            loop = asyncio.get_running_loop()
            loop.set_exception_handler(lambda _, context: errors.append(context))
            asset_server = server.AssetServer(self.folder, PREFIX)
            listener = await asyncio.start_server(asset_server.handle, host="127.0.0.1", port=0, limit=server.MAX_HEAD)
            try:
                result = await scenario(listener.sockets[0].getsockname()[1])
                await asyncio.sleep(0.2)
                return result, asset_server
            finally:
                listener.close()
                await listener.wait_closed()

        with contextlib.redirect_stdout(printed):
            result, asset_server = asyncio.run(main())
        errors.extend(line for line in printed.getvalue().splitlines() if line.startswith("Error answering"))
        return result, asset_server, errors

    @staticmethod
    async def fetch(port, raw):
        reader, writer = await asyncio.open_connection("127.0.0.1", port)
        writer.write(raw)
        await writer.drain()
        data = await asyncio.wait_for(reader.read(), 5)
        writer.close()
        return data

    def test_an_empty_file_is_answered_without_an_error(self):
        async def scenario(port):
            return await self.fetch(port, b"GET /assets/000/empty.txt HTTP/1.1\r\nConnection: close\r\n\r\n")

        data, _, errors = self.run_with_server(scenario)

        self.assertTrue(data.startswith(b"HTTP/1.1 200 OK\r\n"))
        self.assertIn(b"Content-Length: 0\r\n", data)
        self.assertEqual([], errors)

    def test_a_client_that_leaves_mid_download_leaves_no_error_and_no_count(self):
        async def scenario(port):
            for _ in range(10):
                reader, writer = await asyncio.open_connection("127.0.0.1", port)
                writer.write(b"GET /assets/000/big.bin HTTP/1.1\r\n\r\n")
                await writer.drain()
                await reader.read(1000)
                writer.transport.abort()
            await asyncio.sleep(0.5)

        _, asset_server, errors = self.run_with_server(scenario)

        self.assertEqual([], errors)
        self.assertEqual(0, asset_server.connections)
        self.assertEqual({}, asset_server.per_address)


class ErrorPrintTests(unittest.TestCase):
    def test_the_servers_own_errors_are_printed_once_a_minute_with_a_count(self):
        with tempfile.TemporaryDirectory() as folder:
            write_copy(folder, {"000/a.dds.z": b"a"})
            asset_server = server.AssetServer(folder, PREFIX)
            printed = io.StringIO()

            async def main():
                for _ in range(5):
                    asset_server.print_error(KeyError("x"))
                asset_server.last_error_print -= server.ERROR_PRINT_INTERVAL
                asset_server.print_error(ValueError("y"))

            with contextlib.redirect_stdout(printed):
                asyncio.run(main())

        lines = printed.getvalue().splitlines()
        self.assertEqual(2, len(lines))
        self.assertIn("KeyError", lines[0])
        self.assertIn("ValueError: y (4 more since the last line like this)", lines[1])


if __name__ == "__main__":
    unittest.main()
