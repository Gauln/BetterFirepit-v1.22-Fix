using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

[assembly: ModInfo("Better Firepit v1.22 Fix", "betterfirepitv122fix")]

namespace BetterFirepitFix
{
    /// <summary>
    /// User-editable settings, stored as BetterFirepitFix.json in the
    /// VintagestoryData/ModConfig folder. Read once at server start.
    /// </summary>
    public class FirepitConfig
    {
        /// <summary>
        /// Removes the VS 1.22.x stack-size averaging in BlockEntityFirepit.heatInput,
        /// so a full stack heats as fast as a single item. This is the original purpose
        /// of the mod; leave it on for vanilla "Better Firepit" behaviour.
        /// </summary>
        public bool RemoveStackSizePenalty = true;

        /// <summary>
        /// Multiplies how quickly the item in the firepit's INPUT slot (crucible,
        /// cauldron, ore, ingot mould, etc.) chases the firepit's temperature.
        /// 1.0 = vanilla speed, 2.0 = twice as fast, etc. Affects only how fast the
        /// item reaches temperature, not the smelting/cooking duration once hot.
        /// </summary>
        public float HeatSpeedMultiplier = 2.0f;

        /// <summary>
        /// Divides how long cooking/smelting/firing in the firepit takes once the item
        /// is hot enough (the green arrow phase). 1.0 = vanilla duration, 2.0 = twice
        /// as fast, etc. The dialog's progress arrow is scaled to match, so it still
        /// fills up exactly when the food/ore finishes.
        /// </summary>
        public float CookingSpeedMultiplier = 2.0f;

        /// <summary>
        /// When true, cooks/smelts the entire stack of items in the firepit's input slot
        /// (or as many batches as can fit into the output slot) in a single cooking cycle,
        /// instead of cooking items one by one (e.g. 1 rhizome or 1 meat per 30s cycle).
        /// Default is false to preserve vanilla balance.
        /// </summary>
        public bool SmeltFullStack = false;

        /// <summary>
        /// TEMPORARY: when true, logs the firepit's furnace temperature and input-item
        /// temperature once per second while heating, so we can see what actually slows.
        /// Leave false for normal play.
        /// </summary>
        public bool DiagnosticLogging = false;
    }

    /// <summary>
    /// Entry point. Loads config, applies and removes the Harmony patch alongside
    /// the mod lifecycle.
    /// </summary>
    public class BetterFirepitFixMod : ModSystem
    {
        private const string HarmonyId = "betterfirepitv122fix";
        private const string ConfigFile = "BetterFirepitFix.json";
        private Harmony? harmony;

        // Load on BOTH sides. The heating/cooking SIMULATION is server-only (the client's
        // OnBurnTick returns early), but the GUI progress arrow is computed CLIENT-side
        // (BlockEntityFirepit.SetDialogValues is only ever called on the client), so the
        // arrow-scaling patch must run on the client or it under-fills on a dedicated server.
        public override bool ShouldLoad(EnumAppSide forSide) => true;

        public override void Start(ICoreAPI api)
        {
            base.Start(api);

            // Load (or create) the config BEFORE patching: the transpiler bakes the
            // values in as IL constants, so they take effect at patch time.
            FirepitConfig config;
            try
            {
                config = api.LoadModConfig<FirepitConfig>(ConfigFile) ?? new FirepitConfig();
            }
            catch (Exception e)
            {
                config = new FirepitConfig();
                Mod.Logger.Warning("[BetterFirepit122Fix] Could not read {0}, using defaults: {1}", ConfigFile, e.Message);
            }
            // Only the server rewrites the config file (avoids both sides racing on it in SP).
            if (api.Side == EnumAppSide.Server) api.StoreModConfig(config, ConfigFile);

            Patch_BlockEntityFirepit_heatInput.RemoveStackSizePenalty = config.RemoveStackSizePenalty;
            Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier = config.HeatSpeedMultiplier;
            Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier = config.CookingSpeedMultiplier;
            Patch_BlockEntityFirepit_SetDialogValues.CookingSpeedMultiplier = config.CookingSpeedMultiplier;
            Patch_CollectibleObject_DoSmelt.SmeltFullStack = config.SmeltFullStack;
            Patch_Diag_OnBurnTick.Enabled = config.DiagnosticLogging;
            Patch_Diag_OnBurnTick.Logger = Mod.Logger;

            harmony = new Harmony(HarmonyId);
            Type firepit = typeof(BlockEntityFirepit);

            // CLIENT-relevant: scales the dialog's maxOreCookingTime so the progress arrow
            // fills exactly in step with the (shortened) cooking time. Applied on every side.
            PatchClassOnce(typeof(Patch_BlockEntityFirepit_SetDialogValues),
                AccessTools.Method(firepit, "SetDialogValues"));

            // SERVER-only: the actual heating/cooking simulation.
            if (api.Side == EnumAppSide.Server)
            {
                PatchClassOnce(typeof(Patch_CollectibleObject_DoSmelt),
                    AccessTools.Method(typeof(CollectibleObject), "DoSmelt"));
                PatchClassOnce(typeof(Patch_BlockEntityFirepit_heatInput),
                    AccessTools.Method(firepit, "heatInput"));
                PatchClassOnce(typeof(Patch_BlockEntityFirepit_maxCookingTime),
                    AccessTools.Method(firepit, "maxCookingTime"));
                PatchClassOnce(typeof(Patch_Diag_OnBurnTick),
                    AccessTools.Method(firepit, "OnBurnTick"));

                bool penaltyOk = !config.RemoveStackSizePenalty || Patch_BlockEntityFirepit_heatInput.PenaltyRemoved;
                bool speedOk = Math.Abs(config.HeatSpeedMultiplier - 1f) < 1e-6f || Patch_BlockEntityFirepit_heatInput.SpeedApplied;

                if (penaltyOk && speedOk)
                {
                    Mod.Logger.Notification(
                        "[BetterFirepit122Fix] OK (server sim): stack-size penalty removal={0}, heat-speed multiplier={1}x, cooking-speed multiplier={2}x, full-stack smelting={3}.",
                        config.RemoveStackSizePenalty, config.HeatSpeedMultiplier, config.CookingSpeedMultiplier, config.SmeltFullStack);
                }
                else
                {
                    Mod.Logger.Error(
                        "[BetterFirepit122Fix] FAILED to locate target instructions (penaltyRemoved={0}, speedApplied={1}). " +
                        "The game's firepit code may have changed. Heating may be UNCHANGED.",
                        Patch_BlockEntityFirepit_heatInput.PenaltyRemoved,
                        Patch_BlockEntityFirepit_heatInput.SpeedApplied);
                }
            }
            else
            {
                Mod.Logger.Notification(
                    "[BetterFirepit122Fix] OK (client GUI): cooking-progress arrow scaled by {0}x.",
                    config.CookingSpeedMultiplier);
            }
        }

        /// <summary>
        /// Applies one [HarmonyPatch] class to its target, but skips if this mod already
        /// patched that method. In singleplayer the client and integrated-server ModSystems
        /// both run Start() in one process (and may even hold separate copies of this
        /// assembly, so a static flag is unreliable); the shared 0Harmony registry is the
        /// authoritative guard against stacking a transpiler/postfix twice.
        /// </summary>
        private void PatchClassOnce(Type patchClass, MethodBase? target)
        {
            if (target == null) return;
            var info = Harmony.GetPatchInfo(target);
            if (info?.Owners != null && info.Owners.Contains(HarmonyId)) return;
            harmony!.CreateClassProcessor(patchClass).Patch();
        }

        public override void Dispose()
        {
            harmony?.UnpatchAll(HarmonyId);
            base.Dispose();
        }
    }

    /// <summary>
    /// Speeds up the cooking/smelting/firing phase (the green progress arrow): once the
    /// input item is at temperature, the firepit finishes it when inputStackCookingTime
    /// exceeds maxCookingTime(). Dividing maxCookingTime by the multiplier makes that
    /// happen proportionally sooner for everything cooked in a firepit (meal pots, ore,
    /// clay, modded items). Skipped entirely (Prepare) when the multiplier is 1.
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "maxCookingTime")]
    internal static class Patch_BlockEntityFirepit_maxCookingTime
    {
        public static float CookingSpeedMultiplier = 1f;

        static bool Prepare() => Math.Abs(CookingSpeedMultiplier - 1f) > 1e-6f;

        [HarmonyPostfix]
        static void Postfix(ref float __result)
        {
            __result /= CookingSpeedMultiplier;
        }
    }

    /// <summary>
    /// Keeps the GUI's green arrow honest: the dialog's progress maximum
    /// ("maxOreCookingTime") is set by SetDialogValues straight from GetMeltingDuration,
    /// NOT from maxCookingTime(), so without this the arrow would only be part-full when
    /// the item finishes. Scaling it by the same multiplier makes the arrow fill exactly
    /// in sync with the actual (shortened) cooking time.
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "SetDialogValues")]
    internal static class Patch_BlockEntityFirepit_SetDialogValues
    {
        public static float CookingSpeedMultiplier = 1f;

        static bool Prepare() => Math.Abs(CookingSpeedMultiplier - 1f) > 1e-6f;

        [HarmonyPostfix]
        static void Postfix(Vintagestory.API.Datastructures.ITreeAttribute dialogTree)
        {
            if (dialogTree.HasAttribute("maxOreCookingTime"))
            {
                dialogTree.SetFloat("maxOreCookingTime",
                    dialogTree.GetFloat("maxOreCookingTime") / CookingSpeedMultiplier);
            }
        }
    }

    /// <summary>
    /// TEMPORARY diagnostic: when enabled via config, logs the firepit's state once per
    /// second while it ticks, so we can see server-side ground truth (fire temperature,
    /// target temperature, fuel, item temperature). Read-only — changes no behaviour.
    /// Harmony skips this patch entirely (Prepare returns false) when disabled.
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "OnBurnTick")]
    internal static class Patch_Diag_OnBurnTick
    {
        public static bool Enabled;
        public static Vintagestory.API.Common.ILogger? Logger;
        private static long lastLogMs;

        static bool Prepare() => Enabled;

        [HarmonyPostfix]
        static void Postfix(BlockEntityFirepit __instance, float dt)
        {
            long now = Environment.TickCount64;
            if (now - lastLogMs < 1000) return;
            lastLogMs = now;

            Logger?.Notification(
                "[BetterFirepit122Fix DIAG] pos={0} dt={1:F3} fire={2:F1} target={3} fuel={4:F1} item={5:F1}",
                __instance.Pos, dt, __instance.furnaceTemperature, __instance.maxTemperature,
                __instance.fuelBurnTime, __instance.InputStackTemp);
        }
    }

    /// <summary>
    /// Transpiler over BlockEntityFirepit.heatInput. Performs up to two surgical edits:
    ///
    /// 1) (RemoveStackSizePenalty) Removes the statement
    ///        newTemp = (newTemp + (stackSize - 1) * oldTemp) / stackSize;
    ///    added in VS 1.22.x, which blends the freshly computed temperature with the old
    ///    one weighted by stack size — making a stack of N items receive only 1/N of the
    ///    temperature increase per tick.
    ///
    /// 2) (HeatSpeedMultiplier != 1) Multiplies the rate passed to changeTemperature so
    ///    the input item chases the firepit temperature faster. Inserts "ldc.r4 m; mul"
    ///    immediately before:
    ///        changeTemperature(inputStackTemp, furnaceTemperature, num3)
    ///    turning num3 into num3 * m. Because num3 is the only changeTemperature argument
    ///    in this method, and the firepit/output-slot calls live in other methods, this is
    ///    unambiguous.
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "heatInput")]
    internal static class Patch_BlockEntityFirepit_heatInput
    {
        public static bool RemoveStackSizePenalty = true;
        public static float HeatSpeedMultiplier = 2.0f;

        /// <summary>True once the stack-size averaging block has been removed.</summary>
        public static bool PenaltyRemoved { get; private set; }

        /// <summary>True once the heat-speed multiply has been inserted.</summary>
        public static bool SpeedApplied { get; private set; }

        [HarmonyTranspiler]
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);

            if (RemoveStackSizePenalty)
            {
                RemovePenalty(codes);
            }

            if (Math.Abs(HeatSpeedMultiplier - 1f) > 1e-6f)
            {
                ApplySpeedMultiplier(codes);
            }

            return codes;
        }

        /// <summary>
        /// Removes the 10-instruction stack-size averaging block:
        ///     ldloc newTemp; ldloc stackSize; ldc.r4 1.0; sub; ldloc oldTemp;
        ///     mul; add; ldloc stackSize; div; stloc newTemp
        /// Note: "inputStackCookingTime--" also emits ldc.r4 1 + sub, so the full
        /// surrounding multiply/divide pattern is validated to disambiguate.
        /// </summary>
        static void RemovePenalty(List<CodeInstruction> codes)
        {
            for (int i = 2; i < codes.Count - 7; i++)
            {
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

                PenaltyRemoved = true;
                return;
            }
        }

        /// <summary>
        /// Inserts "ldc.r4 HeatSpeedMultiplier; mul" before the single changeTemperature
        /// call in heatInput, scaling its rate argument (num3).
        /// </summary>
        static void ApplySpeedMultiplier(List<CodeInstruction> codes)
        {
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Call && codes[i].opcode != OpCodes.Callvirt) continue;
                if (codes[i].operand is not MethodInfo mi || mi.Name != "changeTemperature") continue;

                var insert = new[]
                {
                    new CodeInstruction(OpCodes.Ldc_R4, HeatSpeedMultiplier),
                    new CodeInstruction(OpCodes.Mul),
                };

                // The call itself carries no incoming branch label here, but transfer any
                // just in case so the multiply executes on every path that reaches the call.
                if (codes[i].labels.Count > 0)
                {
                    insert[0].labels.AddRange(codes[i].labels);
                    codes[i].labels.Clear();
                }

                codes.InsertRange(i, insert);
                SpeedApplied = true;
                return;
            }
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

    /// <summary>
    /// When SmeltFullStack is enabled, cooks or smelts the entire input stack (or as many
    /// batches as fit in the output slot) in a single cooking cycle instead of converting
    /// items one by one (int num = 1 in vanilla).
    /// Skipped entirely (Prepare returns false) when SmeltFullStack is false.
    /// </summary>
    [HarmonyPatch(typeof(CollectibleObject), "DoSmelt")]
    internal static class Patch_CollectibleObject_DoSmelt
    {
        public static bool SmeltFullStack = false;

        static bool Prepare() => SmeltFullStack;

        [HarmonyPrefix]
        static bool Prefix(
            CollectibleObject __instance,
            IWorldAccessor world,
            ISlotProvider cookingSlotsProvider,
            ItemSlot inputSlot,
            ItemSlot outputSlot)
        {
            if (inputSlot?.Itemstack == null) return false;
            if (!__instance.CanSmelt(world, cookingSlotsProvider, inputSlot.Itemstack, outputSlot?.Itemstack))
            {
                return false;
            }

            CombustibleProperties? combustibleProperties = inputSlot.Itemstack.Collectible.GetCombustibleProperties(world, inputSlot.Itemstack, null);
            if (combustibleProperties?.SmeltedStack?.ResolvedItemstack == null || combustibleProperties.SmeltedRatio <= 0)
            {
                return true; // Fallback to vanilla if combustible properties are abnormal
            }

            ItemStack itemStack = combustibleProperties.SmeltedStack.ResolvedItemstack.Clone();
            TransitionState? transitionState = __instance.UpdateAndGetTransitionState(world, new DummySlot(inputSlot.Itemstack), EnumTransitionType.Perish);
            if (transitionState != null)
            {
                TransitionState? transitionState2 = itemStack.Collectible.UpdateAndGetTransitionState(world, new DummySlot(itemStack), EnumTransitionType.Perish);
                if (transitionState2 != null)
                {
                    float val = transitionState.TransitionedHours / (transitionState.TransitionHours + transitionState.FreshHours) * 0.8f * (transitionState2.TransitionHours + transitionState2.FreshHours) - 1f;
                    itemStack.Collectible.SetTransitionState(itemStack, EnumTransitionType.Perish, Math.Max(0f, val));
                }
            }

            int maxBatchesByInput = inputSlot.Itemstack.StackSize / combustibleProperties.SmeltedRatio;
            int batchYield = Math.Max(1, itemStack.StackSize);
            int maxBatchesByOutput;

            if (outputSlot?.Itemstack == null)
            {
                maxBatchesByOutput = itemStack.Collectible.MaxStackSize / batchYield;
            }
            else
            {
                int mergable = outputSlot.Itemstack.Collectible.GetMergableQuantity(outputSlot.Itemstack, itemStack, EnumMergePriority.ConfirmedMerge);
                maxBatchesByOutput = mergable / batchYield;
            }

            int num = Math.Max(1, Math.Min(maxBatchesByInput, maxBatchesByOutput));

            if (outputSlot != null)
            {
                if (outputSlot.Itemstack == null)
                {
                    outputSlot.Itemstack = itemStack;
                    outputSlot.Itemstack.StackSize = num * batchYield;
                }
                else
                {
                    itemStack.StackSize = num * batchYield;
                    ItemStackMergeOperation op = new ItemStackMergeOperation(world, EnumMouseButton.Left, 0, EnumMergePriority.ConfirmedMerge, num * batchYield)
                    {
                        SourceSlot = new DummySlot(itemStack),
                        SinkSlot = new DummySlot(outputSlot.Itemstack)
                    };
                    outputSlot.Itemstack.Collectible.TryMergeStacks(op);
                    outputSlot.Itemstack = op.SinkSlot.Itemstack;
                }
                outputSlot.MarkDirty();
            }

            inputSlot.Itemstack.StackSize -= num * combustibleProperties.SmeltedRatio;
            if (inputSlot.Itemstack.StackSize <= 0)
            {
                inputSlot.Itemstack = null;
            }

            return false; // Handled, skip vanilla single-item DoSmelt
        }
    }
}
