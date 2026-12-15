# Asset mirror

The game ships with only part of its content. Whatever isn't in its packs (about 162,000 textures, models, sounds and
UI files, 4.1 GB) it downloads while playing from `AssetDelivery:IndirectServerAddress`, a launch argument WebAPI
hands the client (`WebAPI:LaunchArguments`). The client keeps them in `AssetsW_*.pack` in the game folder.

Sanctuary's default points at OSFR's asset server, `http://osfr.editz.dev/assets`. Whoever runs that address decides
what every player's game downloads and opens, and the launcher's client pinning can't see any of it. So Evergrove
serves its own frozen copy, made once with `evergrove-asset-mirror.py`.

## What the client asks for

Found in `FreeRealms.exe` and its `Logs/FreeRealms.log`:

| URL | What |
|---|---|
| `<address>/manifest.crc` | `<crc32 of the manifest text>,<its length>` |
| `<address>/manifest.txt.z` | The manifest, lines `name,crc32,size`. Saved as `Assets_manifest.txt` |
| `<address>/NNN/<name>?<crc32>` | One asset. `NNN` is the client's hash of the upper-cased name, modulo 1000 (`0x705b00`, a one-at-a-time hash with signed shifts) |

A `.z` file is `a1b2c3d4`, the unpacked length (big-endian), then a zlib stream; its manifest crc32 is of the
unpacked data. Other files (`.gfx`, `.mp3`, `.png`...) are stored as is, and their crc32 is of the file.

## Making the copy

```bash
sudo install -m 755 evergrove-asset-mirror.py /usr/local/sbin/evergrove-asset-mirror
sudo useradd --system --no-create-home --shell /usr/sbin/nologin evg-assets
sudo install -d -m 755 -o evg-assets -g evg-assets /srv/assets
sudo systemd-run --unit=evergrove-asset-mirror -p User=evg-assets -p Group=evg-assets \
  -p ProtectSystem=strict -p ReadWritePaths=/srv/assets -p ProtectHome=yes -p PrivateTmp=yes -p NoNewPrivileges=yes \
  /usr/bin/python3 -I /usr/local/sbin/evergrove-asset-mirror http://osfr.editz.dev/assets /srv/assets --workers 4
journalctl -u evergrove-asset-mirror -f
```

Every file is checked against the manifest (size, and crc32 as above) before it's kept, and written atomically. A
rerun keeps the files that still check out and fetches the rest, so an interrupted copy resumes. The manifest is
written last. At the end:

- `SHA256SUMS`: every kept file, to notice any later change (`cd /srv/assets && sha256sum -c --quiet SHA256SUMS`).
- `MISSING.txt`: assets in the manifest the source doesn't have (404). The client asks for them anyway; OSFR's
  server lacks some housing pieces, for example `hsg_chair_throne_01.dds.z`.
- `BAD.txt`: assets that failed the check. They aren't kept.
- `FAILED.txt`: assets that couldn't be downloaded (network errors). A rerun retries them.
- `SKIPPED-CODE.txt`: programs in the manifest, never copied or served. OSFR's manifest lists `PlayClient.exe` and
  three installer DLLs, leftovers of SOE's.

Names are URL-encoded: 703 of them have spaces or characters like `^ & ( ) ' ! +` (`Bear Vinegolem.gfx`).

To run it again (to resume, or to retry `FAILED.txt`), clear the finished unit first:
`sudo systemctl reset-failed evergrove-asset-mirror`, then the same `systemd-run` line.

The copy trusts the source's manifest at the moment it's made. After that nothing changes unless it's run again on
purpose, and `SHA256SUMS` shows what changed if it is.

## Serving it

**Its own small server, not Caddy or nginx.** The client puts asset names into its request line without encoding them
(FreeRealms.exe joins the address and path with `%s%s` and sends `GET %s HTTP/1.1`; its URL-escaping function is
never called), and 479 of the copied assets have spaces: `GET /assets/010/Grave Elemental_Teeth Chatter_4.mp3.z?123
HTTP/1.1`. Go's HTTP server, so Caddy, and current nginx both answer that with 400 (tested). Only the Cloudflare front
of OSFR's server accepted it.

[evergrove-asset-server.py](evergrove-asset-server.py) reads the request line the same way: the method up to the
first space, the version after the last, the target in between. It serves only the files listed in `SHA256SUMS`,
looked up in a table by URL, so a request never becomes a filesystem path. GET and HEAD only, no bodies, bounded
requests, timeouts, connection caps per address and in total, no per-request logging, and files streamed from disk.
Plain HTTP on port 8080, because the client has no HTTPS; Caddy keeps 80 and 443.

```bash
sudo install -m 755 evergrove-asset-server.py /usr/local/sbin/evergrove-asset-server
sudo install -m 644 evergrove-asset-server.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now evergrove-asset-server
sudo ufw allow 8080/tcp comment 'Game asset downloads'
```

It runs as `evg-assets` with read-only access to `/srv/assets` and little else (see the unit). After the copy changes,
`sudo systemctl reload evergrove-asset-server` rereads the file list.

Then point WebAPI at it, for example in the VPS's `docker-compose.override.yml`:

```yaml
WebAPI__LaunchArguments: "AssetDelivery:IndirectServerAddress=http://play.evergrove.fyi:8080/assets"
```

Players pick it up at their next login. A test session on 2026-10-08 fetched 2,114 assets from it with the address's
`:8080` port; every "not found" was an asset OSFR's server lacks too.

## Icons the copy lacks

OSFR's server never had about 4,000 of the manifest's 128 px icons and 2,500 of its 64 px ones (`MISSING.txt`), so
their Coin Shop tiles and inventory slots stay blank: the client gets 404 three times and gives up. The copy has a
smaller size of almost every one. [evergrove-asset-substitutes.py](evergrove-asset-substitutes.py) serves that
instead.

The client checks each download against the manifest's crc32 and drops a file that differs (`FreeRealms.exe`
0x1098f80), so the manifest has to say so too. It can, because the client takes the manifest from here: at start it
compares its `Assets_manifest.txt` with `manifest.crc` and downloads `manifest.txt.z` when they differ (0x109bd00,
0x109bea0). The tool writes, and never touches the copy's own files:

- `substitutes/manifest.txt.z` and `substitutes/manifest.crc`: the manifest with each substituted icon's `crc,size`
  copied from the file it's served from. Every other byte is unchanged. It adds both to `SHA256SUMS`.
- `ALIASES.txt`: `<url path><TAB><served file>`, for each substituted icon and for the two manifest files.
- `SUBSTITUTES-REPORT.txt`: what was substituted, and what couldn't be.

The server adds `ALIASES.txt`'s URLs at start and at `reload`. An alias only points a URL at a file the copy has; it
never adds a file, and it never hides one, except the two manifest files.

Rules: only `icon_*_128` and `icon_*_64`, only from the same icon's next smaller size (64, then 32), never larger.
When a tinted icon and its `_mask` are both missing, both get a size both have where there is one. A missing mask
whose icon is there is left alone (the client draws that icon untinted today). A missing icon whose mask is there is
served smaller with its full-size mask: 819 of them, not yet seen in game. On the 2026-10 copy: 6,414 icons, about
100 left missing.

`ALIASES.txt` starts with the root `manifest.crc` it was made from. A mirror run that changes the manifest makes it
stale, and the server then ignores it (and says so in its log) until the tool is run again. An unreadable
`ALIASES.txt` is ignored the same way: the server always starts.

Run it after every mirror run (which rewrites the root manifest), then reload:

```bash
sudo install -m 755 evergrove-asset-substitutes.py /usr/local/sbin/evergrove-asset-substitutes
sudo systemd-run --unit=evergrove-asset-substitutes --wait --collect -p User=evg-assets -p Group=evg-assets \
  -p ProtectSystem=strict -p ReadWritePaths=/srv/assets -p ProtectHome=yes -p PrivateTmp=yes -p NoNewPrivileges=yes \
  /usr/bin/python3 -I /usr/local/sbin/evergrove-asset-substitutes /srv/assets
sudo systemctl reload evergrove-asset-server
```

`--dry-run` prints the counts and writes nothing; `--only <file>` limits it to the names in a file (a canary).
Reload when nobody is starting the game: a client that reads `manifest.crc` before the reload and `manifest.txt.z`
after it finds them different, and gets no assets that session.

**To undo:** `sudo rm /srv/assets/ALIASES.txt && sudo systemctl reload evergrove-asset-server`. Each client sees the
original manifest's crc at its next start, downloads it again, and asks for the missing icons as before (404).

Tests (standard library only): `python3 -I -m unittest discover -s tools/asset-mirror -p "test_*.py"`.
