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
- ✅ No per-tick overhead: the fix is a one-time IL edit applied at load.
- ✅ Optional `HeatSpeedMultiplier` config so items chase the firepit temperature faster.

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
