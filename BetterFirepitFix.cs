using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

[assembly: ModInfo("Better Firepit v1.22 Fix", "betterfirepitv122fix", Version = "1.4.1")]

namespace BetterFirepitFix
{
    /// <summary>
    /// User-editable settings, stored as BetterFirepitFix.json in the
    /// VintagestoryData/ModConfig folder. Read at start and hot-reloaded automatically.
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
    /// Entry point. Loads config, applies Harmony patches, and auto-monitors config changes on the fly.
    /// </summary>
    public class BetterFirepitFixMod : ModSystem
    {
        private const string HarmonyId = "betterfirepitv122fix";
        private const string ConfigFile = "BetterFirepitFix.json";
        private Harmony? harmony;
        private ICoreAPI? api;
        private string configFilePath = "";
        private long lastConfigFileWriteTimeUtc;
        private long pollTickListenerId = -1;

        // Load on BOTH sides. The heating/cooking SIMULATION is server-only (the client's
        // OnBurnTick returns early), but the GUI progress arrow is computed CLIENT-side
        // (BlockEntityFirepit.SetDialogValues is only ever called on the client), so the
        // arrow-scaling patch must run on the client or it under-fills on a dedicated server.
        public override bool ShouldLoad(EnumAppSide forSide) => true;

        public override void Start(ICoreAPI api)
        {
            base.Start(api);
            this.api = api;

            // Load (or create) the initial config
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

            // Only the server rewrites the config file at start (avoids both sides racing on it in SP).
            if (api.Side == EnumAppSide.Server) api.StoreModConfig(config, ConfigFile);

            ApplyConfig(config);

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
                bool speedOk = Patch_BlockEntityFirepit_heatInput.SpeedApplied;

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

                RegisterCommands(api);
            }
            else
            {
                Mod.Logger.Notification(
                    "[BetterFirepit122Fix] OK (client GUI): cooking-progress arrow scaled by {0}x.",
                    config.CookingSpeedMultiplier);
            }

            SetupConfigAutoReload(api);
        }

        private void RegisterCommands(ICoreAPI api)
        {
            if (api is not ICoreServerAPI sapi) return;

            sapi.ChatCommands.Create("bff")
                .WithDescription("Better Firepit configuration and status")
                .RequiresPrivilege(Privilege.controlserver)
                .BeginSubCommand("reload")
                    .WithDescription("Reload BetterFirepitFix.json settings from disk on the fly")
                    .HandleWith(args =>
                    {
                        ReloadConfig();
                        return TextCommandResult.Success(
                            $"[BetterFirepitFix] Config reloaded: SmeltFullStack={Patch_CollectibleObject_DoSmelt.SmeltFullStack}, HeatSpeed={Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier}x, CookingSpeed={Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier}x");
                    })
                .EndSubCommand()
                .BeginSubCommand("status")
                    .WithDescription("Display current firepit settings")
                    .HandleWith(args => TextCommandResult.Success(
                        $"[BetterFirepitFix] Current settings: SmeltFullStack={Patch_CollectibleObject_DoSmelt.SmeltFullStack}, HeatSpeed={Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier}x, CookingSpeed={Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier}x, RemoveStackSizePenalty={Patch_BlockEntityFirepit_heatInput.RemoveStackSizePenalty}"))
                .EndSubCommand()
                .HandleWith(args => TextCommandResult.Success(
                    $"[BetterFirepitFix] Current settings: SmeltFullStack={Patch_CollectibleObject_DoSmelt.SmeltFullStack}, HeatSpeed={Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier}x, CookingSpeed={Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier}x. Use '/bff reload' to reload from disk."));
        }

        private void SetupConfigAutoReload(ICoreAPI api)
        {
            try
            {
                string modConfigDir = Path.Combine(GamePaths.DataPath, "ModConfig");
                configFilePath = Path.Combine(modConfigDir, ConfigFile);
                if (File.Exists(configFilePath))
                {
                    lastConfigFileWriteTimeUtc = File.GetLastWriteTimeUtc(configFilePath).Ticks;
                }

                // In-game polling every 2 seconds (0.00% CPU cost)
                pollTickListenerId = api.Event.RegisterGameTickListener(OnConfigPollTick, 2000, 2000);
            }
            catch (Exception e)
            {
                Mod.Logger.Warning("[BetterFirepit122Fix] Could not initialize auto-reload listener: {0}", e.Message);
            }
        }

        private void OnConfigPollTick(float dt)
        {
            if (string.IsNullOrEmpty(configFilePath) || !File.Exists(configFilePath)) return;

            try
            {
                long currentWriteTime = File.GetLastWriteTimeUtc(configFilePath).Ticks;
                if (currentWriteTime != lastConfigFileWriteTimeUtc)
                {
                    lastConfigFileWriteTimeUtc = currentWriteTime;
                    ReloadConfig();
                }
            }
            catch
            {
                // Ignore transient file sharing locks
            }
        }

        public void ReloadConfig()
        {
            if (api == null) return;
            try
            {
                var cfg = api.LoadModConfig<FirepitConfig>(ConfigFile);
                if (cfg != null)
                {
                    ApplyConfig(cfg);
                    Mod.Logger.Notification(
                        "[BetterFirepit122Fix] Config hot-reloaded successfully: SmeltFullStack={0}, HeatSpeed={1}x, CookingSpeed={2}x, RemoveStackSizePenalty={3}.",
                        cfg.SmeltFullStack, cfg.HeatSpeedMultiplier, cfg.CookingSpeedMultiplier, cfg.RemoveStackSizePenalty);
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warning("[BetterFirepit122Fix] Could not reload config: {0}", ex.Message);
            }
        }

        private void ApplyConfig(FirepitConfig config)
        {
            Patch_BlockEntityFirepit_heatInput.RemoveStackSizePenalty = config.RemoveStackSizePenalty;
            Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier = config.HeatSpeedMultiplier;
            Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier = config.CookingSpeedMultiplier;
            Patch_BlockEntityFirepit_SetDialogValues.CookingSpeedMultiplier = config.CookingSpeedMultiplier;
            Patch_CollectibleObject_DoSmelt.SmeltFullStack = config.SmeltFullStack;
            Patch_Diag_OnBurnTick.Enabled = config.DiagnosticLogging;
            Patch_Diag_OnBurnTick.Logger = Mod.Logger;
        }

        /// <summary>
        /// Applies one [HarmonyPatch] class to its target, but skips if this mod already
        /// patched that method.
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
            if (pollTickListenerId >= 0 && api != null)
            {
                api.Event.UnregisterGameTickListener(pollTickListenerId);
                pollTickListenerId = -1;
            }
            harmony?.UnpatchAll(HarmonyId);
            base.Dispose();
        }
    }

    /// <summary>
    /// Speeds up the cooking/smelting/firing phase (the green progress arrow): once the
    /// input item is at temperature, the firepit finishes it when inputStackCookingTime
    /// exceeds maxCookingTime(). Dividing maxCookingTime by the multiplier makes that
    /// happen proportionally sooner for everything cooked in a firepit.
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "maxCookingTime")]
    internal static class Patch_BlockEntityFirepit_maxCookingTime
    {
        public static float CookingSpeedMultiplier = 1f;

        [HarmonyPostfix]
        static void Postfix(ref float __result)
        {
            if (CookingSpeedMultiplier > 1e-4f)
            {
                __result /= CookingSpeedMultiplier;
            }
        }
    }

    /// <summary>
    /// Keeps the GUI's green arrow honest: the dialog's progress maximum
    /// ("maxOreCookingTime") is set by SetDialogValues straight from GetMeltingDuration.
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "SetDialogValues")]
    internal static class Patch_BlockEntityFirepit_SetDialogValues
    {
        public static float CookingSpeedMultiplier = 1f;

        [HarmonyPostfix]
        static void Postfix(Vintagestory.API.Datastructures.ITreeAttribute dialogTree)
        {
            if (CookingSpeedMultiplier > 1e-4f && dialogTree.HasAttribute("maxOreCookingTime"))
            {
                dialogTree.SetFloat("maxOreCookingTime",
                    dialogTree.GetFloat("maxOreCookingTime") / CookingSpeedMultiplier);
            }
        }
    }

    /// <summary>
    /// TEMPORARY diagnostic logger.
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "OnBurnTick")]
    internal static class Patch_Diag_OnBurnTick
    {
        public static bool Enabled;
        public static Vintagestory.API.Common.ILogger? Logger;
        private static long lastLogMs;

        [HarmonyPostfix]
        static void Postfix(BlockEntityFirepit __instance, float dt)
        {
            if (!Enabled) return;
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
    /// Transpiler over BlockEntityFirepit.heatInput.
    /// 1) Removes the stack-size averaging formula.
    /// 2) Scales heat change rate by dynamically referencing the static HeatSpeedMultiplier field.
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "heatInput")]
    internal static class Patch_BlockEntityFirepit_heatInput
    {
        public static bool RemoveStackSizePenalty = true;
        public static float HeatSpeedMultiplier = 2.0f;

        public static bool PenaltyRemoved { get; private set; }
        public static bool SpeedApplied { get; private set; }

        [HarmonyTranspiler]
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);

            if (RemoveStackSizePenalty)
            {
                RemovePenalty(codes);
            }

            ApplySpeedMultiplier(codes);

            return codes;
        }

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

                var movedLabels = new List<Label>();
                for (int k = start; k < start + count; k++) movedLabels.AddRange(codes[k].labels);

                codes.RemoveRange(start, count);

                if (start < codes.Count) codes[start].labels.AddRange(movedLabels);

                PenaltyRemoved = true;
                return;
            }
        }

        static void ApplySpeedMultiplier(List<CodeInstruction> codes)
        {
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Call && codes[i].opcode != OpCodes.Callvirt) continue;
                if (codes[i].operand is not MethodInfo mi || mi.Name != "changeTemperature") continue;

                var insert = new[]
                {
                    new CodeInstruction(OpCodes.Ldsfld, AccessTools.Field(typeof(Patch_BlockEntityFirepit_heatInput), nameof(HeatSpeedMultiplier))),
                    new CodeInstruction(OpCodes.Mul),
                };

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
    /// When SmeltFullStack is true, cooks or smelts the entire input stack (or as many
    /// batches as fit in the output slot) in a single cooking cycle instead of converting
    /// items one by one. Dynamically checks SmeltFullStack on every call.
    /// </summary>
    [HarmonyPatch(typeof(CollectibleObject), "DoSmelt")]
    internal static class Patch_CollectibleObject_DoSmelt
    {
        public static bool SmeltFullStack = false;

        [HarmonyPrefix]
        static bool Prefix(
            CollectibleObject __instance,
            IWorldAccessor world,
            ISlotProvider cookingSlotsProvider,
            ItemSlot inputSlot,
            ItemSlot outputSlot)
        {
            if (!SmeltFullStack) return true; // Vanilla single-item behavior when disabled
            if (inputSlot?.Itemstack == null) return false;
            if (!__instance.CanSmelt(world, cookingSlotsProvider, inputSlot.Itemstack, outputSlot?.Itemstack))
            {
                return false;
            }

            CombustibleProperties? combustibleProperties = inputSlot.Itemstack.Collectible.GetCombustibleProperties(world, inputSlot.Itemstack, null);
            if (combustibleProperties?.SmeltedStack?.ResolvedItemstack == null || combustibleProperties.SmeltedRatio <= 0)
            {
                return true;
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

            return false;
        }
    }
}
