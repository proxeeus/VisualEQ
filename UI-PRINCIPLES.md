# VisualEQ: UI principles

Read this before adding or changing anything on screen. How the screen is coded is in [CLAUDE.md](CLAUDE.md), section 13.

## The goal

VisualEQ is to become the one place to edit the content of this Trilogy server, and to replace peqphpeditor.

That means many more features than today. The screen must stay as easy to read with all of them as it is now, and these principles are there for that.

## Why it looks like this

Before, every feature was one more section in one long sidebar, with its own terms. Everything was there, and nobody could find it: the owner was "lost among all the features and nitty gritty details".

The routes panel was rebuilt first: what is wrong, in one sentence, and a button that fixes it. That worked, so on 2026-12-25 the whole main screen got the same treatment, under one condition: no functionality lost.

## The pillars

1. **You click a thing and see that thing.** The screen is built around what is in the game (an NPC, a route, a zone line, a door), not around features or database tables. One thing is picked at a time.
2. **Everything has one fixed place.** Lists on the left, the picked thing on the right, saving at the bottom, the app itself at the top. The zone in the middle is what it's all about.
3. **Everyday things first, the rest one click away.** Rare fields go in rows that start closed. Simple never means removed: hide, group or rename, but don't drop a feature.
4. **Plain words.** Say what it does in the game: "Comes back after 10 min", not `respawntime`. Table names, numbers and ids go under Details or in a tooltip.
5. **Say what is wrong and offer the fix.** One sentence, one button. Show what needs attention, not everything that was checked. If there is no safe fix, say why.
6. **Nothing reaches the game by surprise.** Changes wait until Save to database. The number of unsaved changes is always in view, and they can be undone, reviewed and taken back. The few things that are written at once say so before you confirm.
7. **Protect what is easy to break.** Quest and event routes and all boats are locked, with the reason shown. Warn when a change reaches further than what you clicked, like an NPC that spawns in several places.

## Rules that follow from them

- **Color has a meaning.** Gray for everything; blue for the one button that matters, or the open tab; orange for not saved or take care; red for wrong; green for fine. They are all in `Views/Look.cs`.
- **One blue button per panel**, at most.
- **A new field goes in the panel of the thing it belongs to.** Not a new window, not a new section.
- **A new tab is only for a new kind of thing** that people look for by name.
- **One setting, one control.** If the database can store the same thing in two ways, that is our problem, not the user's. And don't show a control that does nothing for the picked thing.
- **Pick by name, never by typing a number.** The number may be shown, dimmed.
- **Link things together.** From an NPC to its route, from a route to the NPCs that walk it.
- **Shortcuts are extras.** Everything can be done with a visible button, and Help lists the keys.
- **When it gets crowded, regroup.** Don't make it smaller, and don't add a scroll bar inside a scroll bar.

## Before adding something

1. Which thing in the game is it about? That is its panel.
2. Is it for every day? If not, in which closed row does it go?
3. Would someone who doesn't know the database understand the label?
4. Does it wait for Save, and do Undo and Review cover it?
5. What else does it change, and does the screen say so?
6. Can something else be simplified or merged now?

For anything bigger than a field or a row: sketch it first, agree on it, then build it.

## On the way to replacing peqphpeditor

Today VisualEQ edits spawns, NPCs, routes, the areas NPCs wander in, zone lines, doors, loot and the factions of an NPC. An NPC's merchant and spell sets can be chosen, but not what is in them.

peqphpeditor also has, among others: what merchants sell, spell sets, factions themselves, items, spells, recipes, zone settings, objects, ground spawns, traps, fishing and foraging. It also has accounts, characters and guilds, which are not content.

A first idea of where these fit; nothing here is decided:

- **They have a place in the zone** (objects, ground spawns, traps): click them in the 3D view, like an NPC or a door. This is where VisualEQ beats a web page.
- **They belong to an NPC** (what a merchant sells, a spell set): in that NPC's panel.
- **They belong to the zone** (its settings, fishing, foraging): one panel for the zone.
- **They belong to no zone** (items, spells, recipes, factions): they need a place of their own, reachable without loading a zone. That is a new part of the screen, so sketch it first.

Only what the Trilogy client and this server use has to come along. The rest of peqphpeditor is for later expansions.
