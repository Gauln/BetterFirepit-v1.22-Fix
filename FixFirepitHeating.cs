using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

[assembly: ModInfo("Better Firepit v1.22 Fix", "betterfirepitv122fix")]

namespace FixFirepitHeating
{
    /// <summary>
    /// Entry point. Applies and removes the Harmony patch alongside the mod lifecycle.
    /// </summary>
    public class FixFirepitHeatingMod : ModSystem
    {
        private const string HarmonyId = "betterfirepitv122fix";
        private Harmony? harmony;

        public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Server;

        public override void Start(ICoreAPI api)
        {
            base.Start(api);
            harmony = new Harmony(HarmonyId);
            harmony.PatchAll(typeof(FixFirepitHeatingMod).Assembly);

            if (Patch_BlockEntityFirepit_heatInput.PatchApplied)
            {
                Mod.Logger.Notification(
                    "[BetterFirepit122Fix] OK: stack-size heating penalty removed from BlockEntityFirepit.heatInput.");
            }
            else
            {
                Mod.Logger.Error(
                    "[BetterFirepit122Fix] FAILED: could not locate the stack-size averaging instructions. " +
                    "The game's firepit code may have changed. Heating is UNCHANGED.");
            }
        }

        public override void Dispose()
        {
            harmony?.UnpatchAll(HarmonyId);
            base.Dispose();
        }
    }

    /// <summary>
    /// Transpiler that removes exactly one statement from BlockEntityFirepit.heatInput:
    ///
    ///     newTemp = (newTemp + (stackSize - 1) * oldTemp) / stackSize;
    ///
    /// This statement (added in VS 1.22.x) blends the freshly computed temperature
    /// with the old one, weighted by stack size, so a stack of N items only receives
    /// 1/N of the temperature increase per tick. Removing it makes newTemp keep the
    /// value produced by changeTemperature(), so every stack heats at the same rate
    /// regardless of size — the pre-1.22 behaviour.
    ///
    /// IL of the removed block (10 instructions):
    ///     ldloc  newTemp
    ///     ldloc  stackSize
    ///     ldc.r4 1.0
    ///     sub
    ///     ldloc  oldTemp
    ///     mul
    ///     add
    ///     ldloc  stackSize
    ///     div
    ///     stloc  newTemp
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "heatInput")]
    internal static class Patch_BlockEntityFirepit_heatInput
    {
        /// <summary>Set to true by the transpiler once the block is found and removed.</summary>
        public static bool PatchApplied { get; private set; }

        [HarmonyTranspiler]
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);

            for (int i = 2; i < codes.Count - 7; i++)
            {
                // Marker: "ldc.r4 1.0" immediately followed by "sub".
                // (Note: "inputStackCookingTime--" also produces ldc.r4 1 + sub, so we
                //  must verify the full surrounding multiply/divide pattern below.)
                if (codes[i].opcode != OpCodes.Ldc_R4) continue;
                if (codes[i].operand is not float c || Math.Abs(c - 1f) > 1e-6f) continue;

                bool match =
                    IsLdloc(codes[i - 2]) &&            // newTemp
                    IsLdloc(codes[i - 1]) &&            // stackSize
                    codes[i + 1].opcode == OpCodes.Sub &&
                    IsLdloc(codes[i + 2]) &&            // oldTemp
                    codes[i + 3].opcode == OpCodes.Mul &&
                    codes[i + 4].opcode == OpCodes.Add &&
                    IsLdloc(codes[i + 5]) &&            // stackSize
                    codes[i + 6].opcode == OpCodes.Div &&
                    IsStloc(codes[i + 7]);              // newTemp =

                if (!match) continue;

                int start = i - 2;
                const int count = 10;

                // Preserve any branch-target labels attached to the removed instructions
                // by moving them onto the instruction that follows the block.
                var movedLabels = new List<Label>();
                for (int k = start; k < start + count; k++) movedLabels.AddRange(codes[k].labels);

                codes.RemoveRange(start, count);

                if (start < codes.Count) codes[start].labels.AddRange(movedLabels);

                PatchApplied = true;
                break;
            }

            return codes;
        }

        static bool IsLdloc(CodeInstruction ci) =>
            ci.opcode == OpCodes.Ldloc_0 ||
            ci.opcode == OpCodes.Ldloc_1 ||
            ci.opcode == OpCodes.Ldloc_2 ||
            ci.opcode == OpCodes.Ldloc_3 ||
            ci.opcode == OpCodes.Ldloc_S ||
            ci.opcode == OpCodes.Ldloc;

        static bool IsStloc(CodeInstruction ci) =>
            ci.opcode == OpCodes.Stloc_0 ||
            ci.opcode == OpCodes.Stloc_1 ||
            ci.opcode == OpCodes.Stloc_2 ||
            ci.opcode == OpCodes.Stloc_3 ||
            ci.opcode == OpCodes.Stloc_S ||
            ci.opcode == OpCodes.Stloc;
    }
}
