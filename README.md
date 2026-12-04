# Quadrillion Co-op (QCoop)

LAN co-op for **Quadrillion Carrots** (Steam 5152560). One player hosts; their world is the shared one. Others on the
same network join and play in a copy of it.

## What's synced (0.1.0)

| Thing | How |
| --- | --- |
| Players | Everyone sees everyone else as a coloured figure with a name tag (pose sent 20x/s, interpolated). |
| World on join | The host saves and sends `World.bin`; the joiner's own save is backed up and the host's world is loaded. |
| Fields | A carrot pulled out of the ground on any machine disappears from the ground everywhere (by persistent id). |
| Coins | One shared wallet owned by the host. Earning or spending anywhere changes it for everyone. |
| Robots | Run on the host only (paused on clients), so their harvest and sales aren't doubled. |

Not synced yet: upgrades/tools (each player keeps their own), zone/gate/door unlocks, chests, robot positions on
clients, carrots regrowing (replant), loose carrots lying on the ground, field "sold" totals.

## Playing

1. Both players: unzip `QCoop-<version>-full.zip` into the game folder
   (`...\steamapps\common\Quadrillion Carrots`). First launch takes about a minute while BepInEx generates its
   interop assemblies.
2. Host: load your world, press **F8**, click **Host**. Allow the game through Windows Firewall when asked
   (TCP 27615, UDP 27616 for LAN discovery).
3. Friend: press **F8** (menu or in game), pick the host under "Games on your network" or type the host's IP, **Join**.
4. Leaving: **F8 > Leave** (or the host stops). The joiner returns to the menu and gets their own save back.

Your own save while you're a guest is at `%USERPROFILE%\AppData\LocalLow\OWN IT SOLUTIONS\Quadrillion Carrots\Game\qcoop-backup\`
(`World.bin`, plus a timestamped copy in `history\` for every join). If the game closes mid-session it is restored
on the next start.

Config: `BepInEx\config\zeldo.quadrillioncarrots.coop.cfg` (name, port, lobby key).

## Why the loader setup is unusual

The game is Unity **6000.6.7 IL2CPP**, metadata **v108**. Stock BepInEx can't load it, so the zip carries a patched
`BepInEx/core`:

- BepInEx 6 IL2CPP **be.793**.
- Cpp2IL.Core / LibCpp2IL / WasmDisassembler / StableNameDotNet **2022.1.0-development.1743** (reads metadata v108),
  AsmResolver **6.0.1**, AssetRipper.CIL 1.3.2.
- **Il2CppInterop built from `tools/il2cppinterop-src`** (branch `qc6000_6`): master + PR #292's Unity 6000.5 commits +
  our `Class_6000_6.cs` and a ClassInjector change. Unity 6000.6 dropped `Il2CppClass.implementedInterfaces` and
  merged it into the interface-offset table (16-byte `{iface, offset, flag}` entries), shifting everything after
  `0x90` by 8 bytes. Offsets were read from the game's exported accessors with `tools/exportdis`.
- `BepInEx.cfg`: `UnityBaseLibrariesSource` points at `6000.6.6.zip` (6000.6.7 isn't on unity.bepinex.dev).

## Development

| Path | What |
| --- | --- |
| `QCoop/` | The mod (hot reloadable, loads from `BepInEx/scripts`). `Net/` transport + discovery, `Players/` avatars, `Sync/` gameplay, `UI/` lobby, `Dev/` test commands |
| `HotReloader/` | Reloads `BepInEx/scripts/*.dll` while the game runs, and gives scripts Unity callbacks via `HotReloader.Hooks` |
| `tools/il2dump` | Cpp2IL.Core-based dumper (`./decompile.sh` -> `decomp/`); `./sig.sh Type`, `./isil.sh Type MethodRegex` to read it |
| `tools/exportdis` | Disassembles GameAssembly exports (used to measure Il2CppClass offsets) |
| `tools/fakepeer`, `tools/fakehost` | Headless test players: a guest that circles you, and a host that sends a world |
| `deploy.sh` | Build + hot deploy (`--plugins` also rebuilds HotReloader) |
| `package.sh` | Build `dist/QCoop-<version>-full.zip` from this PC's install |

Dev commands: write lines into `BepInEx\config\qcoop-cmd.txt` (`continue`, `menu`, `host`, `join <ip>`, `leave`,
`status`, `coins`, `dig [r]`, `chunkpids [dist]`, `look <yaw> [pitch]`, `lobby`).

Game facts: carrots live in `CarrotManagerBurst` chunks (`NativeList` columns, stable `PersistentId`); every planted
carrot leaving the ground goes through `SaveDugUpCarrot(persistentId, fieldId)` (collected bitset + field Pulled).
Managers are keyed by `WorldSaveId.For(terrain)`. Coins: `Game.World.Inventory.Coins` (`StatFloat`). IMGUI text
editing is stripped from the build (`GUI.TextField` throws), hence `UI/TextBox`.
