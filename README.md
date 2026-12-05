# Quadrillion Co-op

LAN co-op for **Quadrillion Carrots** (Steam). One player hosts and their world becomes the shared one; others on the
same network join and play in it together. Unofficial fan mod - not affiliated with the game's developers.

## Install (Windows)

Close the game, open **PowerShell** and run:

```powershell
irm https://raw.githubusercontent.com/ZeldoKavira/QuadrillionCoop/main/install/install.ps1 | iex
```

It finds the game through Steam and installs BepInEx (a mod loader) plus the mod. Start the game from Steam as usual;
the first start takes about a minute longer (one-time setup). Everyone playing together needs it installed.

**Updates install themselves** while the game runs: the mod checks GitHub every minute and swaps in a new version
without a restart (it waits until your co-op session ends). Press **F9** to check right now - that installs a new
version immediately, even mid-session: from 0.3.9 on the connection is handed to the new version, so nobody gets
disconnected. If two players have different versions, the
join is refused and both games fetch the latest version right away - just join again. (Different versions of the mod can
play together as long as their network protocol matches.)

Uninstall: `& ([scriptblock]::Create((irm https://raw.githubusercontent.com/ZeldoKavira/QuadrillionCoop/main/install/install.ps1))) -Uninstall`

## Playing

1. Host: load your world, press **F8**, click **Host**. Allow the game through Windows Firewall when asked.
2. Others: press **F8** (main menu or in game), pick the host under "Games on your network" (or type the host's IP)
   and click **Join**. Your game loads the host's world.
3. Leave with **F8 > Leave** (or when the host stops). You go back to the menu and get your own save back.

While you're a guest your own save waits in `%USERPROFILE%\AppData\LocalLow\OWN IT SOLUTIONS\Quadrillion Carrots\Game\qcoop-backup\`
(plus a timestamped copy in `history\` for every join). If the game closes mid-session it is put back at the next start.

Settings: `BepInEx\config\zeldo.quadrillioncarrots.coop.cfg` (name, port, F8/F9 keys) and
`BepInEx\config\zeldo.quadrillioncarrots.updater.cfg` (auto update on/off, how often).

## What's shared

| Thing | How |
| --- | --- |
| Players | Everyone sees everyone else as a walking carrot (the game's mandragora) with a name tag. Players are drawn 3x the real creature's size so you can tell them apart (`AvatarSize`); `AvatarStyle`: Carrot, Robot or Simple. |
| Explosions (optional) | `HideExplosions = true` in the `[Effects]` section of `BepInEx/config/zeldo.quadrillioncarrots.coop.cfg` hides the blast animation of explosive carrots and grenades (sound and knock-back stay). `ExplosionsSpareLooseCarrots` (on by default) keeps explosions from throwing carrots that lie on the ground. `MaxedVacuumPullsPlanted` (`[Tweaks]`, on by default): once every vacuum upgrade is bought, planted carrots go into the vacuum as fast as loose ones. Each player sets these for themselves. |
| Fields | A carrot pulled out of the ground anywhere disappears from the ground everywhere; a partly plucked carrot shows partly plucked for everyone. |
| Loose carrots | Carrots lying on the ground (dug up, dropped, knocked loose) appear for everyone; picking one up removes it everywhere. Every 10 s the games compare their fields and loose carrots and fix any difference. |
| Replant lever | Pulling it replants lost carrots for everyone. |
| Field totals | Carrots sold per field (progress, field completion and its rewards) add up across players. |
| Achievements | An achievement either player earns is unlocked for both (including ones earned before playing together). |
| Coins, keys, mandragoras, souls | One shared wallet, key ring, mandragora count and carrot souls. Earning or spending anywhere changes it for everyone. |
| Upgrades & tools | Buying an upgrade level or unlocking a tool gives it to everyone. |
| World | Zones, gates, doors, chests, coin piles, sell points, purchasables, teleports and their stones, safes, field keys, targets, collectables, elevators and hatches, great gates and energy balls, pullable props, befriended cats, fountain cooldowns. |
| Fountain buffs | Drinking from a fountain gives everyone the same buff for the same time. |
| Creatures | A mandragora or explosive carrot that is caught or destroyed is gone for everyone. |
| Carrot boxes | Boxes appear, move, fill and get sold for everyone. |
| Robots | Work in the host's game (their harvest and sales count like a player's); everyone sees them where the host's are. Buying one buys it for everyone. Anyone can pick a robot up and put it down somewhere else (an elevator platform too); it carries on working there. Propellers: opening a propeller box, taking its propeller and installing it on a robot show up for everyone. Beacons placed by anyone move the robots. **F7** (`BringRobotsKey`) teleports every robot to you. |

Each player keeps their own carried carrots, keys and mandragoras.

## Why the loader setup is unusual

The game is Unity **6000.6.7 IL2CPP**, metadata **v108**. Stock BepInEx can't load it, so the zip carries a patched
`BepInEx/core`:

- BepInEx 6 IL2CPP **be.793**.
- Cpp2IL.Core / LibCpp2IL / WasmDisassembler / StableNameDotNet **2022.1.0-development.1743** (reads metadata v108),
  AsmResolver **6.0.1**, AssetRipper.CIL 1.3.2.
- **Il2CppInterop built with `patches/il2cppinterop`** (on top of `BASE.txt`): master + PR #292's Unity 6000.5 commits +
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
| `QCoopUpdater/` | Plugin that installs new releases (`manifest.json` + sha256) into `BepInEx/scripts` for HotReloader |
| `install/install.ps1` | The one-line installer |
| `deploy.sh` | Build + hot deploy (`--plugins` also rebuilds HotReloader and QCoopUpdater) |
| `package.sh` | Build the release assets into `dist/` (full zip from this PC's working install + update files + manifest) |
| `release.sh` | Tag, push and publish a GitHub release (bump `VERSION` in `QCoop/Plugin.cs` and `QCoop.csproj` first) |

Builds need `refs/` (`./refs.sh` copies BepInEx core + the interop BepInEx generates in your game folder); they can't
be committed, so releases are built locally. Set `DOTNET` / `GH` if `dotnet` / `gh` aren't on PATH.

Dev commands: write lines into `BepInEx\config\qcoop-cmd.txt` (`continue`, `menu`, `host`, `join <ip>`, `leave`,
`status`, `coins`, `dig [r]`, `chunkpids [dist]`, `look <yaw> [pitch]`, `lobby`, `world [prefix]`, `applytest`,
`inject <key> <value>`, `boxes`, `loosetest`, `pid <id>`, `mark x y z`).

World sync (`Sync/WorldState.cs`): every 2 s the world is captured into a key -> value map using the game's own save
code (`WorldService.CaptureGameplaySave` + each object's `OnBeforeWorldSave`, into a throwaway `WorldSave`) plus live
reads (tools, upgrade levels, robot purchases, field `Collected`). Changed keys are sent; receivers apply them the way a
save load would (`OnWorldLoaded` with a one-key save, `RestoreOpen`, `UnlockInstantly`, `Upgrade.Unlock`, `Field.AddCollect`...).
Loose carrots (`Sync/LooseCarrots.cs`): a chunk's `_settledSlots` are its loose carrots; a sliced sweep diffs them; remote
ones are created like save-restored dug-up carrots (non-instanced, so they drop and settle physically).

Game facts: carrots live in `CarrotManagerBurst` chunks (`NativeList` columns, stable `PersistentId`); every planted
carrot leaving the ground goes through `SaveDugUpCarrot(persistentId, fieldId)` (collected bitset + field Pulled).
Managers are keyed by `WorldSaveId.For(terrain)`. Coins: `Game.World.Inventory.Coins` (`StatFloat`). IMGUI text
editing is stripped from the build (`GUI.TextField` throws), hence `UI/TextBox`.
