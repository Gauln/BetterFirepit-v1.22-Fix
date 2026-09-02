# Better Firepit v1.22 Fix

A small **server-side** stopgap mod for [Vintage Story](https://www.vintagestory.at/) that
fixes the firepit heating problem introduced in version **1.22.x**.

> ⚠️ **This is a temporary community fix.** It exists to tide players over until the original
> [**BetterFirepit** by LeggyJameh](https://github.com/LeggyJameh/BetterFirepit) is updated for
> 1.22. If/when the original mod is fixed by its author, you should switch back to it.
>
> Created by **Gauln**, with the help of **Claude** (Anthropic's AI assistant).

## The problem

Since 1.22.x, the time it takes the firepit to heat items scales with the stack size.
A single item heats quickly, but a stack of ~40 takes an unreasonably long time to reach
working temperature — making it impractical to cook/smelt large stacks.

## What it does

Heating now happens at the **same rate regardless of how many items are in the firepit**,
exactly like in older versions of the game. Smelting/cooking output, fuel use, and
temperatures are otherwise unchanged.

- ✅ Works with **any** item that can be heated in a firepit (ore, clay, food, ingots, modded items).
- ✅ Independent of stack size — compatible with mods that raise max stack size (128, etc.).
- ✅ No per-tick overhead: the fix is a surgical Harmony patch applied at load.
- ✅ Optional `HeatSpeedMultiplier` and `CookingSpeedMultiplier` settings.
- ✅ Optional `SmeltFullStack` setting to cook/smelt the entire input stack in a single cycle (disabled by default).
- ✅ **Instant Hot-Reload**: Automatically detects changes from ConfigLib GUI or `BetterFirepitFix.json` on the fly without server restart.
- ✅ In-game command: `/bff reload` and `/bff status`.

## Configuration (`ModConfig/BetterFirepitFix.json`)

Created automatically on first run. Changes made via **ConfigLib** or directly in `BetterFirepitFix.json` are applied **instantly on the fly** without restarting the server or world!

```json
{
  "RemoveStackSizePenalty": true,
  "HeatSpeedMultiplier": 2.0,
  "CookingSpeedMultiplier": 2.0,
  "SmeltFullStack": false,
  "DiagnosticLogging": false
}
```

- **`RemoveStackSizePenalty`** (default `true`): Removes the 1.22.x stack-size averaging, so a full stack heats up as fast as a single item.
- **`HeatSpeedMultiplier`** (default `2.0`): Speed multiplier for items reaching firepit temperature.
- **`CookingSpeedMultiplier`** (default `2.0`): Speed multiplier for cooking/smelting duration once at temperature (scales dialog progress arrow).
- **`SmeltFullStack`** (default `false`): When `true`, cooks/smelts the entire stack in the input slot (or as many as fit into the output slot) in a single cycle, instead of converting items one by one (e.g. 1 rhizome or 1 meat per 30s).

## In-Game Chat Commands

- **`/bff fullstack [on|off]`**: Toggles or sets full-stack smelting on the fly and broadcasts across multiplayer.
- **`/bff heatspeed <multiplier>`**: Changes the heat-speed multiplier in real-time.
- **`/bff cookspeed <multiplier>`**: Changes the cooking duration multiplier in real-time.
- **`/bff reload`** (or `/betterfirepit reload`): Instantly reloads `BetterFirepitFix.json` from disk.
- **`/bff status`** (or `/bff`): Displays current multipliers and active features.

## 📜 Version History / Changelog

### **v1.4.3**
- **XSkills & Multi-Mod Compatibility:** Shifted full-stack smelting logic from a low-level `CollectibleObject.DoSmelt` prefix to `BlockEntityFirepit.smeltItems`. This resolves the `NullReferenceException` in `XSkills` and ensures players receive full Cooking and Survival XP for every single cooked/smelted item in the batch.

### **v1.4.2**
- **Client-Server ConfigLib Network Sync:** ConfigLib GUI changes made on the client are now automatically transmitted across a dedicated network channel to the server in real-time.
- **Residual Heat GUI Sync Fix:** Fixed vanilla bug where cooking items using residual heat in an unlit/cold firepit without fuel failed to animate the green progress arrow.
- **Interactive Chat Commands:** Added `/bff fullstack on|off`, `/bff heatspeed <num>`, and `/bff cookspeed <num>`.

### **v1.4.1**
- **Instant Hot-Reload:** Settings saved via **ConfigLib** GUI (or edited in `BetterFirepitFix.json`) are now detected and applied **on the fly** within 2 seconds without restarting the world or server.
- **In-Game Chat Commands:** Added `/bff reload` and `/bff status` commands (alias `/betterfirepit`).
- **Dynamic Harmony Variables:** Heat and cooking multipliers now read memory fields directly in real-time.

### **v1.4.0**
- **Full Stack Smelting/Cooking:** Added optional `SmeltFullStack` config setting (disabled by default). When enabled, cooks or smelts the entire input stack (or up to output slot capacity) in a single cooking cycle, instead of converting items one by one (e.g. 64 rhizomes/meat cook all at once).
- **Perish & Freshness Preservation:** Accurately transfers and preserves food freshness and spoilage state (perish timers) when batch converting stacks.
- **Recipe Ratio Support:** Supports multi-item input recipes (e.g. 2 items -> 1 output) correctly.
- **Zero Overhead:** When disabled (default), the patch is completely bypassed at launch (`Prepare` returns false).

### **v1.3.0**
- **Speed Multipliers:** Added configurable `HeatSpeedMultiplier` (faster heating) and `CookingSpeedMultiplier` (faster cooking once hot).
- **GUI Progress Sync:** Added client-side sync so the dialog's green progress arrow fills smoothly and accurately with accelerated cooking.
- **Universal Mode:** Mod runs server simulation on server and GUI scaling on client for seamless multiplayer support.
- **Config Support:** Added auto-generated config file at `ModConfig/BetterFirepitFix.json`.
- **Diagnostic Logging:** Added optional `DiagnosticLogging` setting to monitor temperature and burn ticks.

### **v1.0.0**
- **Initial Release:** Removed the Vintage Story 1.22.x stack-size heating penalty, restoring fast stack heating like in pre-1.22 versions.

## How it works (technical)

The mod uses Harmony to patch `BlockEntityFirepit.heatInput`. It removes exactly one line
that was added in 1.22.x:

```csharp
newTemp = (newTemp + (stackSize - 1) * oldTemp) / stackSize;
```

This line blended the freshly computed temperature with the previous one, weighted by stack
size, so a stack of N items received only ~1/N of the temperature increase per tick. With it
removed, `newTemp` keeps the value produced by the game's own `changeTemperature()` call, so
heating speed no longer depends on stack size.

The patch is implemented as a **transpiler** (it deletes the IL for that statement and nothing
else), so it does not re-implement any game logic and adds no runtime cost.

## Compatibility

- Vintage Story **1.22.2** (built against .NET 10, matching the game).
- Works in **singleplayer** and on **dedicated servers**. It loads on the "server" side —
  which a singleplayer world also runs internally — so single-player worlds are fully
  supported. On a multiplayer server, only the server needs the mod (clients don't).
- On startup the mod logs `[BetterFirepit122Fix] OK` if the patch applied, or a clear
  `FAILED` message if a future game update changes the method (in which case heating is
  left untouched rather than broken).

## Building from source

Requires the .NET SDK and a Vintage Story installation.

```sh
# Set VintageStoryDir in BetterFirepit-v1.22-Fix.csproj to your install path, then:
dotnet build -c Release
# Output: bin/BetterFirepit-v1.22-Fix.zip  (ready to drop into the Mods folder)
```

## Credits

- Original mod and inspiration: [**BetterFirepit** by LeggyJameh](https://github.com/LeggyJameh/BetterFirepit) (MIT).
- Firepit mechanics referenced from the official
  [vssurvivalmod](https://github.com/anegostudios/vssurvivalmod) source.
- This 1.22 fix by **Gauln**, built with the help of **Claude** (Anthropic AI).

## License

MIT — see [LICENSE](LICENSE).
