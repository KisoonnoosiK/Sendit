# Sendit v0.4.1 — simple send box (Schedule I, IL2CPP)

By Kisoon.

(Formerly "Ender Storage". Delete the old `EnderStorage.dll` from your Mods folder; existing links carry over automatically.)

Link rack A to rack B. Anything that goes into A is moved into B, at any property, about once a second.

## Use
1. Open the rack you want to send FROM (E) and press **F8** while it's open.
2. Go to the rack you want to send TO (any property), open it, press **F8**.
3. Done. Put stuff in A (or have a handler / botanist output to A) and it shows up in B.

- Several racks can send to the same receiver. Each rack sends to only one place.
- **F8 on a sending rack** removes its link. Chains (A -> B -> C) work; loops are refused.
- **F9** shows your links on screen, grouped by receiver.
- Name your racks with the management clipboard first (e.g. "Motel OUT", "HQ IN"); the mod uses those names and follows renames.
- **F11** hides the on-screen text.

## How it's safe
- Items are moved, never copied: it puts them in B first, counts what actually landed, then removes only that much from A.
- If B is full, items wait in A.
- Slots an employee is busy with are skipped until they're done.
- Links to racks you've picked up or removed are cleaned up automatically (~15 s after the rack disappears).
- Links are saved per save file in `%LOCALAPPDATA%\ScheduleI_Sendit\`.

## Download
Grab `Sendit.dll` from the Releases page and put it in your Mods folder. Requires MelonLoader 0.7+ on the IL2CPP (default) branch of Schedule I. No other mods needed.

## Build from source
`dotnet build -c Release` (reads references from your Gale profile; override with `-p:MelonLoaderDir=...`).

## Licence
Copyright (C) 2026 Kisoon.

Sendit is free software: you can redistribute it and/or modify it under the terms of the
GNU General Public License as published by the Free Software Foundation, either version 3
of the License, or (at your option) any later version. See [LICENSE](LICENSE).

Schedule I, MelonLoader and the game's assemblies are not part of this project and are not
included in this repository.
