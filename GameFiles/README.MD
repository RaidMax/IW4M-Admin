# Game Files

GSC scripts for game servers, for IW4MAdmin integration. Three systems:

## Game Interface

Lets IW4MAdmin and a game's scripts work together, for commands such as `!god` or `!noclip` and for scripts of your own.

Each game needs the files of its own folder, and most need those of `Shared` as well:

| File in `Shared` | What it does |
|------|------|
| `_integration_base.gsc` | Exchanges data with IW4MAdmin |
| `_integration_shared.gsc` | Players, teams, web requests and commands from other scripts |
| `_integration_commands.gsc` | The commands that work the same way in every game |
| `_integration_commands_zm.gsc` | The commands for zombies. Only for World at War, Black Ops and Black Ops II |
| `_integration_message_bus.gsc` | Optional. Messages instead of dvars, only for servers behind a Plulocity proxy. Others cannot start with it |
| `_integration_utility.gsh` | Macros for scripts of your own, where the game supports them |
| `example_module.gsc` | An example of a script with commands of its own |

| Game | From its folder | From `Shared` | Where |
|------|------|------|------|
| Call of Duty, United Offensive | `IW1` | nothing | `mods/iw4madmin`, see below |
| Call of Duty 2, CoD2x | `IW2` | nothing | `mods/iw4madmin`, see below |
| Call of Duty 4 (CoD4x) | `IW3` | base, shared, commands | `main`, see below |
| Modern Warfare 2 (IW4x) | `IW4` | base, shared, commands | `userraw/scripts` |
| Modern Warfare 3 | `IW5` | base, shared, commands | `scripts` |
| Ghosts (IW6x) | `IW6` | base, shared, commands | `scripts`. Not tried since the commands were added |
| World at War | `T4` | base, shared, commands, for zombies also commands_zm | `raw/scripts`, and the game's own file in `mp` or `sp` below it |
| Black Ops | `T5` | the same | `scripts`, and the game's own file in `mp` or `sp/zom` below it |
| Black Ops II | `T6` | the same | `scripts`, with `_integration_t6mp_helper.gsc` in `mp` and `_integration_t6zm_helper.gsc` in `zm` below it |
| Black Ops III (BOIII, T7x) | `T7` | nothing | `custom_scripts/mp` or `custom_scripts/zm`, see below |

`T6/_integration_t6_file_bus.gsc` is optional and uses files instead of dvars. It needs the t6-gsc-utils plugin.

**Call of Duty, United Offensive and Call of Duty 2** have no folder for scripts that always start, and prefer their own archives to loose files. A mod folder comes before both, and players download nothing as long as it has only loose files:
1. Make the folder `mods/iw4madmin` in the game's folder.
2. Put `_callbacksetup.gsc` into `maps/mp/gametypes` in there, and `_integration_iw1.gsc` or `_integration_iw2.gsc` into `scripts`.
3. Call of Duty and United Offensive only: copy the game's library into `mods/iw4madmin` too. It is `game.mp.i386.so` from `main`, or `game.mp.uo.i386.so` from `uo`.
4. Start the server with `+set fs_game mods/iw4madmin`.

The server browser shows a server with a mod folder as modded. Call of Duty 2 with zk_libcod can do without: put `_integration_iw2.gsc` into `main/scripts`, `_callbacksetup.gsc` as `_iw4madmin_callbacks.gsc` into `main/maps/mp/gametypes`, and start the server with `+set fs_callbacks maps/mp/gametypes/_iw4madmin_callbacks`.

If you use a mod already, put them into its folder. If it has a `_callbacksetup.gsc`, add the line with `thread` to that one instead.

**CoD4x** loads loose scripts if they end in `.gsx`. Rename the files, and put `_callbacksetup.gsx` into `main/maps/mp/gametypes` and the others into `main/scripts`. For the message bus, or scripts of your own, add a line for each to `_callbacksetup.gsx`.

**Black Ops III** needs the files that end in `.compiled.gsc`. Take `.compiled` out of the names: `_integration_t7.gsc` for both modes, and `_integration_t7mp.gsc` or `_integration_t7zm.gsc`.

**Servers on [Plutainer](https://github.com/Ayymoss/Plutainer)** can install all of this by themselves, with `PLUTAINER_IW4MADMIN_SCRIPTS`. They go by `install.json`, which lists what each game needs and where. Whoever adds, renames or moves a script has to change it there too.

**Scripts from before version 3.0** no longer work. The game interface stays off on a server that still has them: the log has a warning, and players who use one of its commands are told that the scripts need an update. To update a server:
1. Replace all `_integration_*` files on it with those from the table above. The files are in other folders here than before, but on the server they go where they were. `_integration_commands.gsc` is new, and most games do not start without it.
2. Delete `_integration.gsc`, and copies of any of these files in other script folders of the game.
3. Start a new map, or restart the server.

Scripts of your own can stay. IW4MAdmin itself needs no restart.

**Changing the scripts:** `Shared/make_scripts.py` makes those of Call of Duty, Call of Duty 2 and Black Ops III from the shared ones and the `_game` file in each folder. Run it after every change. Black Ops III's also have to be compiled again.

Some commands differ by game: only MW2 and MW3 have `!vision`, and `!speed`, `!perk` and `!killstreak` need Call of Duty 4 or later. The commands for zombies are for owners, as they change what a match counts. Zombies ignore a player who is hidden or in noclip.

Most commands for a player are for yourself if you name nobody: `!noclip` switches your own, `!noclip bob` that of Bob. Only `!kill`, `!slap`, `!alert`, `!lockcontrols`, `!gotoplayer`, `!playertome` and `!spectate` need a name. `!freeze` alone is for everybody but you, and `!freeze bob` for Bob.

Full documentation: [GameInterface Wiki](https://github.com/RaidMax/IW4M-Admin/wiki/GameInterface)

## Zombie Stats

GSC scripts that emit zombie-specific telemetry (kills, downs, revives, points, rounds, power-ups, box hits, Pack-a-Punch usage, Easter Egg progress, bank/locker on T6, Gobblegums on T7) to IW4MAdmin. These feed the ZombieStats plugin for stat tracking, leaderboards, and match history.

| File | Game | Runtime |
|------|------|---------|
| `ZombieStats/_zm_stats_t4.gsc` | World at War (T4) | Plutonium |
| `ZombieStats/_zm_stats_t5.gsc` | Black Ops (T5) | Plutonium |
| `ZombieStats/_zm_stats_t6.gsc` | Black Ops II (T6) | Plutonium |
| `ZombieStats/_zm_stats_t7.gsc` (source) + `ZombieStats/_zm_stats_t7.compiled.gsc` (compiled) | Black Ops III (T7) | T7x AlterWare |

See [`ZombieStats/README.md`](ZombieStats/README.md) and [`ZombieStats/FEATURE_MATRIX.md`](ZombieStats/FEATURE_MATRIX.md) for the per-engine emission inventory, build chain, and deploy paths.

## AntiCheat

Custom callback scripts for server-side anti-cheat. Game-specific:

| Directory | Game |
|-----------|------|
| `AntiCheat/IW4x/` | Modern Warfare 2 (IW4x) |
| `AntiCheat/IW5/` | Modern Warfare 3 (IW5) |
| `AntiCheat/PT6/` | Black Ops II (Pluto T6) |

## Installation

Run `deploy.bat` to copy all scripts to Plutonium's local storage directories. Requires Plutonium to be installed at the default `%LOCALAPPDATA%\Plutonium` path.

Currently deploys to: **T4**, **IW5**, **T5**, **T6**. The others have no Plutonium: for the Game Interface see the table above, for the statistics of T7 `ZombieStats/README.md`.

### Manual Installation

Copy files to your Plutonium storage scripts directory. Path varies by game:

| Game | Base Path |
|------|-----------|
| T4 (WaW) | `%LOCALAPPDATA%\Plutonium\storage\t4\raw\scripts\` |
| T5 (BO1) | `%LOCALAPPDATA%\Plutonium\storage\t5\scripts\` |
| T6 (BO2) | `%LOCALAPPDATA%\Plutonium\storage\t6\scripts\` |
| IW5 (MW3) | `%LOCALAPPDATA%\Plutonium\storage\iw5\scripts\` |
| T7 (BO3) | `<bo3_install>\t7x\custom_scripts\` (T7x AlterWare — deploy `ZombieStats/_zm_stats_t7.compiled.gsc`) |

Place shared Game Interface files in the base scripts directory. Game-specific MP scripts go in the `mp/` subdirectory. ZM scripts go in the appropriate ZM subdirectory (`sp/` for T4, `sp/zom/` for T5, `zm/` for T6).
