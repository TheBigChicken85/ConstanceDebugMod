# Constance Debug Menu (BepInEx 5, Mono)

Windows (all IMGUI, draggable): **F6** main menu, **F3** quick warp.
Other hotkeys: **F7** noclip, **F8** frame-step mode, **F9** step one frame (hold to repeat),
**F10** show / hide the colour-coded hitboxes, **J / K** zoom in / out (hold), **L** reset the zoom.
All are in the `[Hotkeys]` config section.

## Install and build
1. Install BepInEx 5.4.x x64 into the game folder and start the game once.
2. Copy `local.props.example` to `local.props` and set your paths (`GameDir`; `BepInExCore` if BepInEx is not inside the game folder, e.g. installed by a mod manager; `PluginsDir` for where the DLL should go). `local.props` is not part of the zip, so new versions never overwrite it.
3. `dotnet build -c Release` - the DLL is copied to the plugins folder. A wrong path gives one clear message instead of dozens of errors.

## Main menu tabs (F6)
| Tab | What it does |
|---|---|
| **Player** | Health / paint (set, +/-, fill, infinite), pause-while-open, **game speed**. |
| **Hunt** | Finds game values by watching what changes: health, paint, the **in-game timer** (by the time shown on screen), the **current room** (by its text). |
| **Tools** | Noclip (three physics modes, methods blocked while noclipping), frame-step mode with in-game timer control. |
| **Unlocks** | Every skill and inspiration, individually, via `SceneRegistry.Inventory.Collect(player, item)`. |
| **Trace** | Finds the game's room-change method by recording which methods run while you walk through a door. |
| **Hitboxes** | Which hitboxes are drawn (each category in its own colour), line width, zoom, the word lists that decide the colours and a report of the layers / scripts found. |
| **Discover / Inspector** | Search the game's code; live view and editor of any class. The Inspector shows every field and property of any type; **Open** goes inside a struct / object (e.g. a `TimeSpan`'s `_ticks`), **Up / Root** go back, **Tm** binds a number as the timer, **Src** finds the field a read-only number is calculated from, **Frz class** makes a class's updates run only on stepped frames. |

## Unlocks
The registry class is `Constance.CConSceneRegistry` (the default; older settings are migrated automatically). `Collect` is matched flexibly: generic `Collect<T>`, base classes / interfaces, optional extra parameters (filled with their defaults) and the order `(item, player)` are all handled. If no overload accepts an item, the error lists the overloads that do exist (also written to `LogOutput.log` as `[Collectables]`).

If the registry class is not called `CConSceneRegistry`, the tab finds the real one: it repairs the setting itself when exactly one class has an `Inventory` member, otherwise press **Find registry** and **Use** on the right class (the candidates are also written to `LogOutput.log` with the prefix `[Collectables]`).

`Unlocks > Refresh` lists every loaded ScriptableObject whose type name contains the filter (default `SConCollectable_`, i.e. skills **and** inspirations; use `SConCollectable_InspirationDrawing` for inspirations only). Each row shows `SceneRegistry.Collectables.<name>` and has an **Unlock** button; **Unlock all shown** does the filtered list. Settings: `CollectMethod`, `CollectablesPath`, `CollectableTypeFilter`.

## Hitboxes (F10) and zoom (J / K)
**F10** shows / hides the game's colliders as colour-coded outlines:

| Colour | What |
|---|---|
| **yellow** | environmental hazards (spikes, traps, lava ...) |
| **red** | enemies and the player |
| **turquoise** | ground / solid geometry |
| **purple** | triggers and sensors (room bounds, doors, pickups ...) |
| **grey** | anything that could not be classified |

The lines are drawn in the very last pass of the frame (IMGUI + `GL`, no depth test), after every camera and the game's own UI, so nothing - fog, mist, post-processing, particles - can cover them. Only active, enabled, simulated colliders on screen are drawn; Constance hitboxes are also omitted while their `CConEntityHitBox` component is disabled or their `CConCollider.IsSimulated` state is false. A hitbox used by an actual `CConEntityHitBox.ExecuteHitBoxCast` attack is shown on the cast frame and the following frame even when its physics simulation is off, since some attacks use a cast instead of an active physics collider. The exception applies only to the exact hitbox component being cast and does not override its active/enabled checks. The simulation state is applied only when the wrapper's `Collider` reference matches the exact Unity collider being drawn. Attack colliders are omitted while their `CConAttackOnCollision` handler on the collider or attached body is disabled. Box, circle, capsule, polygon, edge and composite colliders are drawn with their real shape (composite colliders, i.e. merged tilemaps, as one merged outline and the pieces feeding them not at all), anything else as its bounding rectangle. A collider attached to a `Rigidbody2D` with simulation disabled or a 3D `Rigidbody` with collision detection disabled is omitted unless it is being used by an active attack cast. The line-width slider sets the base thickness at 1x; all outlines scale in thickness with the debug zoom.

**How a collider gets its colour.** The collider's layer name, tag, the names of its object and its two parents, and the names of the game's own scripts on them are searched (lower case) for words, in this order:
1. hazard words -> yellow; 2. enemy / player words -> red; 3. anything moved by physics (a dynamic or kinematic body) -> red; 4. ground words -> turquoise; 5. a trigger -> purple; 6. everything else solid -> turquoise.

The word lists are editable on the **Hitboxes** tab (also `[Hitboxes]` in the config): `HazardWords`, `EnemyWords`, `GroundWords`. If something is the wrong colour, press **Report layers / scripts**: it lists the layers and script types found with how many colliders of each colour they got - that tells you which word to add. Each category can be switched off, and the line width is adjustable. **Mirror vertically** (config `FlipVertical`, on by default) exists because inside `OnGUI` the `GL` pixel matrix counts from the top of the screen; if the outlines ever appear upside down around the middle of the screen, switch it.

**Zoom.** Hold **J** to zoom in, **K** to zoom out, **L** resets (keys in the config). The zoom is applied to the game camera only while it renders (just before culling) and taken back right after, so the game's own camera scripts never see a changed value and cannot fight it; both the built-in pipeline and URP-style scriptable pipelines are hooked. An orthographic camera changes its size, a perspective camera its field of view. The hitbox outlines use the same zoom and stay on the things they belong to. The zoom keys are ignored while you type into a text field. If the Hitboxes tab says the zoom is "not reaching the camera", the game renders in a way the hooks do not see (send me the line).

## If a warp does nothing
- **Check only (no teleport)** in the warp window builds the whole call and shows exactly what would be sent to the game (the level name, every constructor argument, the `Init` call) without teleporting. It is the safe way to see what the game is given; if something is missing or shaped differently it says what.
- An internal error never blocks a teleport and is never just "Object reference not set...": it is reported together with the methods it passed through (`NullReferenceException: ... [at PlayerLocator.Find < PlayerLocator.Get < ...]`), also in `LogOutput.log`. Bookkeeping around a teleport (change check, trace, auto force) is isolated so that it cannot stop the teleport itself. The position fallback is isolated the same way.
- The Trace tab has **Clear the room-change method**: a room-change method left over from earlier experiments (e.g. `ConLevelTransitionId.TryBuild`) is not needed when the game's own teleport is used, and a wrong one can break the older fallback.

The result of the last action is shown at the top of the warp window (`>> ...`); an error inside a warp is shown there too. After a teleport the mod checks, 3 seconds later, whether anything changed in the game (loaded scenes, current level, player position). If not it says so and what to try:
- **Force reload.** The game ignores a teleport to the level you are already in. For a level teleport to the current level the reload is forced automatically (the constructor's `ForceReload` parameter, as the boss rush mod does for resetting a boss); the *Force reload* box forces it for any teleport.
- **Trace the game's reaction.** Tick the box, teleport, and 6 seconds later the window shows which of the game's transition methods ran after the command (e.g. `CConTransitionManager.Init x1, ...`). If it shows none, the game did not even start a transition; the list is also in `LogOutput.log`. Send it along when asking for help.
- **Check only (no teleport).** Builds everything a warp would send (level name, level id, command, arguments) and shows it, without calling into the game: a risk-free way to see what the mod would do. There is the same for the checkpoint field.
- **Errors say where they happened.** An internal error is caught inside the teleport, shown as `NullReferenceException: ... [at GameTeleport.X < GameTeleport.Y]` (and logged in full), and never stops the teleport itself: the bookkeeping around it (change check, trace, auto-force) can fail without blocking it. A crash in the older position method is reported the same way.
- **A stale room-change method** (set earlier from the Trace tab, e.g. `ConLevelTransitionId.TryBuild`) is only used by the older fallback. The Trace tab has a **Clear the room-change method** button.
- The first click can stutter because the level name is worked out from the loaded scenes; the scan results are cached for a few seconds.

## If something goes wrong (stuck loading screen, crash)
- In `BepInEx/config/BepInEx.cfg`, under `[Logging.Disk]`, set `InstantFlushing = true` (if your BepInEx has it): the log is then written line by line, so a crash leaves the last lines in `BepInEx/LogOutput.log`.
- The mod logs every step: `[Teleport]` (the exact call), `[Hitboxes]` (the shader used, the physics types found). Show the last lines with
  `Select-String -Path "<game>\BepInEx\LogOutput.log" -Pattern "Teleport|Hitboxes|Exception|Error" | Select-Object -Last 40`

## Quick warp (F3 window)
All rooms of the world map, grouped by area colour (P blue, V teal, F orange, J magenta, A purple, C red, VD dark; `C91` = pogo unlock tent). Clicking a room uses **the game's own teleport** (the developer's `tel` command):

```
SceneRegistry.Get<CConTransitionManager>().Init(
    new ConTransitionCommand_Default(default, levelId, Direction.East, Vector2.zero,
                                     SceneRegistry.GlobalConfig.respawnTransitionIn), 0F);
```

It plays the game's transition and unloads the previous level, so the target level is loaded properly; you arrive where the game puts you. The level id is built from the room id (`A01`); a level whose name carries a description (`C91 - pogo unlock tent`) is tried with the full name as well. If the game rejects an id you get the game's own message. **Teleport to checkpoint** uses the developer's `tel_cp` command (`new ConCheckPointId(text)`, `ExtractLevelId()`); the checkpoint id also names the level.

**How the level name is chosen.** The game must be given the name it really uses for a level (a name it does not know is accepted but leaves it on its loading screen). The name is worked out from evidence in the game, most certain first: a *level name template* you typed (`Prod_{id}`, box *Level name* in the warp window); the exact name of a loaded scene of that level; the exact name in the game's scene list; the naming of other loaded levels applied to this id (a loaded scene `Prod_J19` gives `Prod_J20`); a prefix seen on objects of the loaded level (`Prod_J19-RoomBounds` gives `Prod_`); and only last the plain id. The window shows what a warp would send ("J20 would be sent as 'Prod_J20' (the naming of the loaded scene 'Prod_J19')"). If the level has not loaded 12 seconds after a teleport, the window warns that the name may be wrong. The game's scene list is only used to refuse unknown levels when it really contains levels; a game that loads its levels some other way (Addressables) has just a few unrelated scenes in it, and that list is ignored.

**The game's command (as it really is).** `ConTransitionCommand_Default(ConCheckPointId ToCheckPoint, ConLevelId ToLevel, Direction EnterDirection, Vector2 TransitionStartPoint, ConTransitionFadeInConfig TransitionFadeConfig, bool ForceReload = ..., bool IframesAfterRespawn = ..., ConRespawnOrigin RespawnOrigin = ..., FaceDir? = ..., ConCheckPointId FromCheckPoint = ..., object CustomInfo = ...)`. The first five are the developer's arguments, the rest are optional and keep the game's own defaults. It is a record, so it also has a compiler-written copy constructor (`original`), which is never used.
- The constructor is chosen by what it takes (it must accept the level id; scored by how many of the five it has).
- `Direction` is a class: it gets its static `Direction.East` (an enum with `East` works too; with no East known it gets `null`, as the boss rush mod passes it).
- The checkpoint goes into the **first** checkpoint parameter only; `FromCheckPoint` stays empty. The level id goes into the first parameter that wants one; an `object` parameter (`CustomInfo`) never receives our values.
- `ConLevelId` is built from the level name: its constructor / parse method if it has one, otherwise the way the boss rush mod does it, from a checkpoint id `cp_<level>_<guid>` via `ExtractLevelId()`. The game's own `IsValid()` is asked before anything is sent: a name or checkpoint it calls invalid is skipped.
- Checkpoint ids look like `cp_Prod_F28_847bed50-...` and the level inside is `Prod_F28`, so levels are named `Prod_<id>` (that name is tried right after exact evidence from loaded scenes, before the plain id).
- The game's registry may be a singleton with instance members (`CConSceneRegistry.Instance.Get<T>()`) or static; both work.

If nothing fits, the message names the closest constructor and the exact parameter it could not fill, and lists every constructor and factory of the type (also in `LogOutput.log` as `[Teleport]`).

Safety rules, so a wrong guess does not leave the game stuck: a level that does not exist in the game's scene list is refused before anything is called (and its exact scene name is used); the transition is not started if `SceneRegistry.GlobalConfig.respawnTransitionIn` is missing or a parameter of the command cannot be filled; the 5-argument constructor of the command (the developer's call) is used. While the game plays a transition it is **never paused or frozen by the menu** (pause-while-open and frame-step mode are lifted until the level is loaded and has settled), otherwise the loading screen would never finish. The window shows the exact call that was made (**Copy the last call**).

Everything is done by reflection. If a piece is missing or shaped differently, the window says exactly what was not found (and what a level id type is made of), and falls back to the older method: moving the player to a remembered position (learned the first time you enter a room, or saved by hand; `*` marks known positions) and replaying the room-change call. Rooms missing from the list (e.g. V29, C92) can be added with the `ExtraRooms` setting.

## Room setup (only needed by the older fallback method)
1. **Room-change method** - *Trace* tab (check your choice with **Replay the last call now**: standing in a room, if the screen transition plays again it is a working transition method; if it moves the player somewhere odd, try the next candidate in the list): Start, close the menu, walk through a door, reopen, Stop. The methods that ran are listed in order; press **Rm** on the one that takes the room as an argument (the log also gets the full list).
2. **Current room value** (optional, enables learning positions and skipping the transition when you are already in the right room) - *Hunt*: tick the references box, Snapshot, type the room you are in (e.g. `A01`) into *Text contains*, press **Text**, walk into another room, search again, then press **Room** on the match.

## In-game timer in frame-step mode
Freeze the game (F8), type the timer as shown on screen (e.g. `12:34.56`) into *Timer on screen*, press **Time**, and click **Tm** on the matching row (units are detected; `TimeSpan` timers are supported). The **Inspector** rows have a **Tm** button too: bind it, then on the Tools tab type the time shown on screen next to **Detect units**. Get-only properties (`{ get; }`) are written through their hidden backing field, so they can be set and used as the timer. A value that is only *calculated* (no setter, no backing field, e.g. `PlayedTime => _span.TotalMilliseconds`) is read-only. Press **Src** on its Inspector row, or **Find what it is calculated from** in the timer box on the Tools tab: every number reachable from the object that holds it (also inside structs such as `TimeSpan` and inside nested objects such as a `Stopwatch`) is changed for an instant, the change is undone at once, and the fields the value reacted to are listed with their scale. **Use as timer** then binds `Type.Value => field.path * scale`: the value is read normally and set by moving that field by (wanted - current) / scale, which also works for a clock that keeps running by itself. Frame-step mode and the speed sync work with it unchanged. If nothing reacts, the value depends on something outside the object (a static, the real clock); then try **Frz class** on the class that advances it. While frozen the timer is held still and each step adds exactly one frame.

## Game speed and the in-game timer
The **game speed** slider (Player tab) sets a wanted speed that is applied every frame while the game is running (not while it is paused by the game, a window or frame-step mode).

With **In-game timer follows the game speed** on (default), the timer bound with **Tm** is kept in step with that speed, using the same timer binding as frame-step mode. A timer that runs on real time (Stopwatch, unscaled delta time) ignores the time scale, so at x0.5 it would run twice as fast as the game; the mod looks at what the game adds to the timer each frame, works out by itself whether that clock follows the time scale, and scales it if it does not. A timer that already follows the time scale is left alone, a paused game holds a real-time timer, and a timer the game does not move (loading screens) is not advanced. It needs the timer to be bound and writable and its units to be right (Tools tab: *Detect units*); the Player tab shows what it is doing.

## Noclip modes
- **Plain** - only the position is overridden.
- **Ignore walls (doors work)** - the player's solid colliders ignore all solid colliders; triggers (room transitions) still fire.
- **Physics body off** - nothing can touch you; hold the trigger key (Left Ctrl) to switch physics back on inside a transition.

If you still get respawned, press **Blk** on the respawn / death method (Discover > Methods or Trace); blocked methods are skipped while noclip is on.

## Config reference
`BepInEx/config/community.constance.debugmenu.cfg`, `[Bindings]`: `Health`, `MaxHealth`, `Paint`, `MaxPaint`, `Timer`, `TimerUnitsPerSecond`, `CurrentRoom`, `RoomChangeMethod`, `AfterTeleportActions`, `SnapCameraAfterTeleport`, `ReapplyPositionFrames`, `ExtraRooms`, `NoclipBlockMethods`, `FreezeMethods`, `PlayerObject`, `CollectMethod`, `CollectablesPath`, `CollectableTypeFilter`.
Warp points are stored in `BepInEx/config/constance_warps.txt`.

## Notes
- Back up your save before using unlocks. Single-player use only.
- Static / instance members need a live object in the scene; bindings are re-resolved automatically.


## Unlocks: how the inventory and the player are found
Unlock calls the inventory's `Collect(player, item)`. Because the game hands out its managers through the registry's `Get<T>()` rather than at a fixed path, both objects are looked for in several ways, in this order:
- **Inventory:** the configured path (`CollectMethod`), then any registry member that looks like an inventory, then `registry.Get<T>()` for every game class that has a Collect / Unlock method, then a live object of that class.
- **Player argument:** a component of the right type on the player object (Player tab), then `registry.Get<T>()`, then a live object, then any live component of that type (also for interfaces / base classes), then something the inventory itself holds (its owner).

If nothing is found the message lists what was tried (no more guessing "load a save" / "are you in a level"). **Check (no changes)** on the Unlocks tab runs the same lookup without unlocking anything and shows: the inventory found and how, its Collect / Unlock methods, the overload that would be called and which parameter is the player, and the player object found. Press Refresh first so it can test with a real item. An error inside the game's own Collect is shown with its type and the methods it passed through.

## Savestates were removed
The savestate feature (F10 window, PageUp / PageDown, F4) is gone. Old savestate files are not used any more: you can delete the folder `BepInEx/config/constance_savestates`. Old `SaveMenuKey` / `QuickSaveKey` / `QuickLoadKey` / `NextSlotKey` lines in the config file are ignored (F10 now shows the hitboxes).
