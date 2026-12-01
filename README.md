# Liftoff MovingObjects Mod

> **Warning!** This project is not official and is not supported by the Liftoff game developers.

A Liftoff mod that **makes the moving parts of community tracks move**: animated and spinning
objects, physics, portals, boost gates and wind. Install it to **fly existing Moving Objects
tracks**. It works on **Liftoff 1.x and Liftoff 2.0**, from one build.

> **Building tracks? Use the [JMT Track Builder](https://builder.jmtfpv.com).**
> This mod's built-in track editor is **retired**: it no longer works and is no longer being
> developed. Liftoff 2.0 replaced the game's track editor that it was built on, and bringing the
> editor across would mean rewriting it. The JMT Track Builder is a browser-based track designer
> that reads and writes Liftoff tracks and races, Moving Objects included.

## What it does

Maps built with Moving Objects carry extra data on their items. With the mod installed, that data
comes to life in flight; without it, the same maps load but everything stays still.

- **Object animation:** keyframed movement plus spinning and orbiting objects, with easing,
  ping-pong, phase offsets, and triggers that start or stop them.
- **Physics:** objects that fall, launch or float, with gravity, drag and mass.
- **Triggers and portals:** checkpoints that teleport you (keeping your momentum), boost or brake
  gates, wind and force volumes, speed gates and routing, sound on trigger, and hazards that end a
  run on contact. A swept check of the drone's path keeps triggers reliable at any speed.
- **Multiplayer spectator sync:** a spectated pilot's moving objects line up again each time they
  reset.

![Animation demo](images/animation.gif)

Only maps that use these features need the mod. Ordinary Liftoff tracks play the same with or
without it.

## Install

**Flying with JMT FPV?** The JMT FPV app installs and updates this mod for you. Get the app from
[jmtfpv.com/downloads](https://jmtfpv.com/downloads), which also has the mod on its own if you'd
rather install it by hand.

To install it by hand:

1. Install [BepInEx 5](https://github.com/BepInEx/BepInEx/releases) into your Liftoff folder (the
   64-bit Mono build of BepInEx 5.4.x).
2. Download `Liftoff.MovingObjects-Race-<version>.zip` from the
   [latest release](https://github.com/geekhostuk/Liftoff.MovingObjects/releases/latest).
3. Extract it into your Liftoff install folder (the one that contains `Liftoff.exe`). It writes:
   - `BepInEx/plugins/Liftoff.MovingObjects.dll`
   - `BepInEx/patchers/Liftoff.MovingObjects.Patcher.dll`
4. Launch Liftoff. Moving Objects maps now move.

## Liftoff 2.0

From **1.4.0** the mod flies Moving Objects tracks on Liftoff 2.0 as well as 1.x. Tracks made for
1.x play on 2.0 unchanged. 2.0 builds its levels differently, and the mod keeps each item's Moving
Objects data through that: 2.0's upgrade of old triggers and checkpoints, the copies it builds a
level from, and the static batching that would otherwise freeze a moving object's visuals in place.
See the [changelog](CHANGELOG.md) for the details.

### Leaderboards on modded tracks

Runs flown with the mod used to be kept off Liftoff's leaderboards, because the injected mod trips
the game's anti-cheat. **LuGus (Liftoff's developer) now accepts leaderboard times on modded
tracks** through their backend (thanks to Jan at LuGus for the change, and to Honk for checking it).
Nothing in this mod changed for that.

## About this fork

This is a [geekhostuk fork](https://github.com/geekhostuk/Liftoff.MovingObjects) of
[ps-hek/Liftoff.MovingObjects](https://github.com/ps-hek/Liftoff.MovingObjects). **All credit for the
mod itself goes to [ps-hek](https://github.com/ps-hek)**, who designed and built it, wrote the
patcher and the editor, and made the maps the community has been racing on. This fork exists to
keep the mod working on current Liftoff: the upstream release was last published in early 2024 and
stopped working against newer builds.

For the original project, or an issue with the design rather than this fork's upkeep, go to
[ps-hek/Liftoff.MovingObjects](https://github.com/ps-hek/Liftoff.MovingObjects).

## Building from source

Only needed if you're changing the mod or rebuilding it for a newer game version. It needs the
**.NET SDK 10** (or newer, with `DOTNET_ROLL_FORWARD=Major`) and Liftoff installed through Steam:

```powershell
./build.ps1 -Configuration Race            # build the mod
./build.ps1 -Configuration Race -Deploy    # build it and copy it into BepInEx
```

`scripts/release.sh` builds and packages the release zip into `dist/v<version>/`, and
`scripts/release.sh --publish` releases it (see [CONTRIBUTING.md](CONTRIBUTING.md#releasing)).

The mod compiles against Liftoff 1.x and runs on 2.0 too, so a change has to stay within what both
games have. `tools/PatchHelper` checks that:

```sh
dotnet run --project tools/PatchHelper -- linkcheck <Liftoff.MovingObjects.dll> <patched Assembly-CSharp.dll> <Liftoff_Data/Managed>
```

It looks up every type, field and method the build uses in the given game's assemblies, by name and
signature, and lists anything that wouldn't link.

The editor code is still in the repository, as the `Release` configuration, but it builds only for
Liftoff 1.x and is no longer released or maintained.

See **[CONTRIBUTING.md](CONTRIBUTING.md)** for the build pipeline, the project architecture, and
the injected `MO_*` track schema.

## Maps (sampler)

* [MOD_PSHEK_FRPV_BANDO-NICE_1](https://steamcommunity.com/sharedfiles/filedetails/?id=3174317892)
* [Honkey Kong (3 Laps)](https://steamcommunity.com/sharedfiles/filedetails/?id=3175684498)

## Credits

- **[ps-hek](https://github.com/ps-hek)**: original author of the mod, the patcher, the editor and
  the published maps. Everything user-facing about this mod is their work.
- **[geekhostuk](https://github.com/geekhostuk)**: maintains this fork and keeps it working on new
  Liftoff builds.
- **[AMPW-german](https://github.com/AMPW-german)**: the proof of concept for multiplayer spectator
  animation sync (v1.2.2).

If you find this mod useful, please give the upstream repo a star.
