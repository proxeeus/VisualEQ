<div align="center">

# VisualEQ

**Edit your EQEmu server inside the zone itself.**<br>
Click an NPC, a route, a zone line or a door in 3D, change it, save it to the database.

![Server: EQEmu](https://img.shields.io/badge/server-EQEmu-c8942b)
![Platforms: Windows, macOS, browser](https://img.shields.io/badge/runs%20on-Windows%20%C2%B7%20macOS%20%C2%B7%20browser-555555)
![.NET 10](https://img.shields.io/badge/.NET-10-6e7fa8)
[![Licence: MIT](https://img.shields.io/badge/licence-MIT-7a5c3a)](LICENSE)

[Screenshots](#screenshots) · [What it does](#what-it-does) · [What it needs](#what-it-needs) · [Get it](#get-it) · [Keys](#keys) · [State](#state) · [For developers](#for-developers)

<a href="docs/screens/nagafen.webp"><img src="docs/screens/nagafen.webp" width="820" alt="Lord Nagafen picked in his lair, with everything about him in the panel on the right"></a>

</div>

VisualEQ draws a zone straight from the EverQuest client's files and puts your server's NPCs, routes, zone lines and doors in it.

> [!IMPORTANT]
> **No game files are in this repository, and none may be added.** VisualEQ reads your own EverQuest folder, and never
> changes it.

## Screenshots

Click one to enlarge it.

<table>
<tr>
<td align="center" width="50%"><a href="docs/screens/guards.webp"><img src="docs/screens/guards.webp" alt="Dwarven guards at the gate of Kaladim, one of them picked"></a><br><sub>Every NPC where it stands, and how often it is there</sub></td>
<td align="center" width="50%"><a href="docs/screens/loot.webp"><img src="docs/screens/loot.webp" alt="Lord Nagafen's loot, with the chance of each item"></a><br><sub>What it drops, and the chance of each item</sub></td>
</tr>
<tr>
<td align="center" width="50%"><a href="docs/screens/route.webp"><img src="docs/screens/route.webp" alt="A guard's route in West Freeport: the old one in yellow, the new one in green"></a><br><sub>A guard's route with 505 points where 19 do: one button fixes it</sub></td>
<td align="center" width="50%"><a href="docs/screens/review.webp"><img src="docs/screens/review.webp" alt="The list of unsaved changes, each with a Take back button"></a><br><sub>65 routes fixed, not saved yet: take back any of them</sub></td>
</tr>
<tr>
<td align="center" width="50%"><a href="docs/screens/zoneline.webp"><img src="docs/screens/zoneline.webp" alt="Two green boxes side by side fill a teleport alcove in Cabilis"></a><br><sub>Two boxes side by side fill a teleport in Cabilis</sub></td>
<td align="center" width="50%"><a href="docs/screens/wall.webp"><img src="docs/screens/wall.webp" alt="A zone line between the two halves of Cabilis that catches the wrong people, with a button to replace it"></a><br><sub>A zone line that catches the wrong people, and the way out</sub></td>
</tr>
</table>

## What it does

| Tab | What you can do there |
|---|---|
| **NPCs** | Move, turn, add, duplicate and delete them. Change who spawns at a spot and how often, their looks, combat numbers, behaviour, factions and loot, and which spell set and merchant list they use. Draw the area an NPC wanders in right on the ground: green is where it walks, red is where it has no way to |
| **Routes** | Draw new ones and drag their points. See the way the server really leads an NPC around walls. Find the routes that need fixing, and fix them one by one or all the safe ones at once |
| **Zone lines** | Draw them as boxes or walls, set where players land, and get a warning about those that can't work |
| **Doors** | Doors, gates, lifts, levers and teleporters, looking and moving like in the game. Move, turn, add, duplicate and delete them, change what they do, their key or lock, and where a teleporter leads |

**Nothing is saved until you press Save to database.** Until then, **Undo** and **Review** take changes back. Fixing
routes or saving doors or areas also writes the old ones to an undo file first. Routes used by quests, events and boats are locked.

> [!TIP]
> A few things are written at once: copies of an NPC or its loot, and new empty loot tables, drops and faction sets.
> Their window says so.

## What it needs

| Needed | For |
|---|---|
| An EverQuest client folder (the one with the `.s3d` files) | the zones and models |
| An EQEmu database, MySQL or MariaDB | NPCs, routes, zone lines and doors. Without one, VisualEQ only shows the empty zones |
| The server's `quests` folder | finding the routes to fix, and locking those quests use |
| The server's `maps` folder, next to `quests` | showing the way NPCs really walk |

Zone lines are read from `trilogy_zone_points`, a table of [our own server](https://github.com/proxeeus/Server) for the
2001 Trilogy client. A standard EQEmu database doesn't have it.

## Get it

**Windows:** take the zip from the [Releases page](https://github.com/proxeeus/VisualEQ/releases), unzip it anywhere and
run `VisualEQ.exe`. There is nothing else to install.

> [!NOTE]
> The latest release, v0.4.0, is older than the screen shown here. For that one, build it yourself for now.

**Mac, or in a browser:** both come with [eqemu-docker](https://github.com/proxeeus/eqemu-docker#visualeq), the whole
server in Docker. There, `./eqctl visualeq` builds the Mac app and connects it to the database.

**The first time:**

1. Open **Settings** and give it your EverQuest folder and, if you have one, your database.
2. Pick a zone.
3. Click something, turn on **Editing** at the top, and change it on the right.
4. Press **Save to database**, then use `#repop` in game to see your NPCs, routes and areas.

For doors use `#reload static`. Zone lines take effect when the zone starts again.

> [!WARNING]
> Saving changes the database VisualEQ is connected to. Make a backup first, or try things out on a copy.

## Keys

| Key | What it does |
|---|---|
| **W A S D**, right-drag | Move and look around; **Shift** is faster |
| **Space** | Fly to where the mouse points |
| **F** | Fly to the picked NPC or door |
| Left-click, left-drag | Pick something, move it |
| **E** | Editing on or off |
| **Ctrl+Z**, **Ctrl+Y** | Undo, redo |
| **Ctrl+D** | Duplicate the picked NPC, box or door |
| **F10** | Change zone |
| **F1** | All the others |

On a Mac, Cmd works like Ctrl.

## State

| ✅ Works | 🧪 Not tried yet | ❌ Missing |
|---|---|---|
| The Mac app, on a Trilogy server | The new screen on Windows and in the browser | What a merchant sells, and the spells in a spell set |
| Zones and models of the 2001 client | Clients and databases of later expansions | Items, spells and objects |

The goal is one editor for everything on the server, in place of a web page full of numbers.

## For developers

```bash
git clone https://github.com/proxeeus/VisualEQ.git
cd VisualEQ
dotnet build
```

This needs the .NET 10 SDK. On Windows, `dev\visualeq.bat` starts what you built.

<details>
<summary><b>Windows on ARM (Parallels on a Mac)</b></summary>

Install both the ARM64 SDK and the x64 runtime: `cimgui.dll` exists only for x64. See [dev/README.md](dev/README.md).

</details>

<details>
<summary><b>Making a release</b></summary>

```powershell
./publish-release.ps1 -Version 0.1.0-dev
```

This makes `release/VisualEQ-<version>-win-x64.zip`. GitHub runs the same script when a `v*` tag is pushed.

</details>

<details>
<summary><b>Where settings are kept</b></summary>

In `%APPDATA%\VisualEQ` on Windows and `~/Library/Application Support/VisualEQ` on a Mac, with your unsaved changes and
the undo files. The database password is in there too, and never in this repository.

</details>

| Folder | What is in it |
|---|---|
| `VisualEQ/` | The app: the screen, NPCs, routes, zone lines, doors, saving |
| `Engine/` | 3D drawing, camera, picking with the mouse |
| `Database/` | Everything that reads or writes the database |
| `ConverterCore/`, `LegacyFileReader/`, `ImageLib/` | Reading the client's files |
| `CollisionManager/` | Floors and walls |
| `ModelLister/`, `OesDumper/`, `ConverterApp/` | Small tools for studying the client's files |

Before changing something, read [CONTRIBUTING.md](CONTRIBUTING.md), [UI-PRINCIPLES.md](UI-PRINCIPLES.md) for anything on
screen, and [CLAUDE.md](CLAUDE.md) for how it all works.

## Licence and thanks

- VisualEQ is under the [MIT licence](LICENSE).
- It continues, in a different form, the VisualEQ viewer by Daeken. Thanks to Daeken, to the
  [EQEmu project](https://www.eqemulator.org/) and to everyone who contributed.
- EverQuest and its files belong to their owners. This project is not connected with or endorsed by them.
- The screenshots show the game's artwork, which belongs to its owners too. They are here only to show the editor at work.
