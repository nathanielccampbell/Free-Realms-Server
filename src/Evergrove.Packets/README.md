# Evergrove.Packets

Evergrove's own packet code. It replaces `Sanctuary.Packet` one packet family at a time; until that is done, both are in use.

| File | What it is | Who wrote it |
|---|---|---|
| `Wire.cs` | Turns values into bytes and back | Qwen, from a description |
| `packets.txt` | The packets: numbers, fields, types | Qwen, from the game client's own code |
| `Packets.cs` | One class per packet. **Generated, don't edit** | `tools/packetgen` |
| `../../tools/packetgen/packetgen.py` | Makes `Packets.cs` out of `packets.txt` | Qwen, from a description |

After a change to `packets.txt`, run this in the repository's root and commit both files. CI fails when they don't match.

```
python tools/packetgen/packetgen.py src/Evergrove.Packets/packets.txt src/Evergrove.Packets/Packets.cs
```

## Done so far

What the game client sends to the server: inventory (42), commands (26), chat (15) and ready-made phrases (67), abilities
from the action bar (36), mini games (39), mounts (168), guilds (129), housing (127), fishing (138), walking paths (98),
name changes (192), titles (152), the shops (66, 165), pets (53), quests (47, 49), teleports (58, 90, 122), the games menu
(167), requests for item definitions (35) and the clock (52).
`packets.txt` has the full list.

## How this code is written

The code here must not come from other projects, so whoever writes it must not see theirs.

1. Claude has read the old code. So Claude writes descriptions of what a piece must do, and the checks, and never the piece itself.
2. Qwen, another AI model, writes the piece from the description. It has no access to the repository or the old code.
3. A script compiles the piece with every warning as an error and compares it with the running server's behaviour. Mistakes go back to Qwen as findings.
4. Claude reads all of it, and Nate tries it in the game.

Packet layouts come from the game client's own code and from recordings of the original servers, never from another project's files.
Please keep to this when you contribute: don't bring in code, tables or names from another server project.
