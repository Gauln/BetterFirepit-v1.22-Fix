using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

[assembly: ModInfo("Better Firepit v1.22 Fix", "betterfirepitv122fix", Version = "1.4.2")]

namespace BetterFirepitFix
{
    /// <summary>
    /// User-editable settings, stored as BetterFirepitFix.json in the
    /// VintagestoryData/ModConfig folder. Network-synced between server and client.
    /// </summary>
    [ProtoContract]
    public class FirepitConfig
    {
        [ProtoMember(1)]
        public bool RemoveStackSizePenalty = true;

        [ProtoMember(2)]
        public float HeatSpeedMultiplier = 2.0f;

        [ProtoMember(3)]
        public float CookingSpeedMultiplier = 2.0f;

        [ProtoMember(4)]
        public bool SmeltFullStack = false;

        [ProtoMember(5)]
        public bool DiagnosticLogging = false;
    }

    /// <summary>
    /// Entry point. Loads config, applies Harmony patches, auto-syncs across network &amp; ConfigLib.
    /// </summary>
    public class BetterFirepitFixMod : ModSystem
    {
        private const string HarmonyId = "betterfirepitv122fix";
        private const string ConfigFile = "BetterFirepitFix.json";
        private const string NetworkChannelName = "betterfirepitv122fix";

        private Harmony? harmony;
        private ICoreAPI? api;
        private IServerNetworkChannel? serverChannel;
        private IClientNetworkChannel? clientChannel;
        private string configFilePath = "";
        private long lastConfigFileWriteTimeUtc;
        private long pollTickListenerId = -1;

        public override bool ShouldLoad(EnumAppSide forSide) => true;

        public override void Start(ICoreAPI api)
        {
            base.Start(api);
            this.api = api;

            // Load initial config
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

            if (api.Side == EnumAppSide.Server)
            {
                api.StoreModConfig(config, ConfigFile);
            }

            ApplyConfig(config);

            harmony = new Harmony(HarmonyId);
            Type firepit = typeof(BlockEntityFirepit);

            // Client & Server GUI arrow scaling
            PatchClassOnce(typeof(Patch_BlockEntityFirepit_SetDialogValues),
                AccessTools.Method(firepit, "SetDialogValues"));

            // SERVER-only simulation patches
            if (api.Side == EnumAppSide.Server)
            {
                PatchClassOnce(typeof(Patch_CollectibleObject_DoSmelt),
                    AccessTools.Method(typeof(CollectibleObject), "DoSmelt"));
                PatchClassOnce(typeof(Patch_BlockEntityFirepit_heatInput),
                    AccessTools.Method(firepit, "heatInput"));
                PatchClassOnce(typeof(Patch_BlockEntityFirepit_maxCookingTime),
                    AccessTools.Method(firepit, "maxCookingTime"));
                PatchClassOnce(typeof(Patch_BlockEntityFirepit_On500msTick),
                    AccessTools.Method(firepit, "On500msTick"));
                PatchClassOnce(typeof(Patch_Diag_OnBurnTick),
                    AccessTools.Method(firepit, "OnBurnTick"));

                Mod.Logger.Notification(
                    "[BetterFirepit122Fix] Server initialized: RemovePenalty={0}, HeatSpeed={1}x, CookingSpeed={2}x, SmeltFullStack={3}.",
                    config.RemoveStackSizePenalty, config.HeatSpeedMultiplier, config.CookingSpeedMultiplier, config.SmeltFullStack);

                RegisterCommands(api);
            }

            SetupConfigAutoReload(api);
        }

        public override void StartServerSide(ICoreServerAPI sapi)
        {
            base.StartServerSide(sapi);
            serverChannel = sapi.Network.RegisterChannel(NetworkChannelName)
                .RegisterMessageType<FirepitConfig>()
                .SetMessageHandler<FirepitConfig>(OnServerReceiveClientConfig);

            sapi.Event.PlayerJoin += (byPlayer) =>
            {
                // Sync current active config to connecting client
                serverChannel.SendPacket(GetCurrentConfig(), byPlayer);
            };
        }

        public override void StartClientSide(ICoreClientAPI capi)
        {
            base.StartClientSide(capi);
            clientChannel = capi.Network.RegisterChannel(NetworkChannelName)
                .RegisterMessageType<FirepitConfig>()
                .SetMessageHandler<FirepitConfig>(OnClientReceiveServerConfig);
        }

        private void OnServerReceiveClientConfig(IServerPlayer fromPlayer, FirepitConfig newConfig)
        {
            if (fromPlayer == null || !fromPlayer.HasPrivilege(Privilege.controlserver))
            {
                Mod.Logger.Warning("[BetterFirepit122Fix] Player {0} tried to update server config without controlserver privilege.", fromPlayer?.PlayerName);
                return;
            }

            Mod.Logger.Notification("[BetterFirepit122Fix] Received config update from admin {0}: SmeltFullStack={1}, HeatSpeed={2}x, CookingSpeed={3}x",
                fromPlayer.PlayerName, newConfig.SmeltFullStack, newConfig.HeatSpeedMultiplier, newConfig.CookingSpeedMultiplier);

            ApplyConfig(newConfig);
            api?.StoreModConfig(newConfig, ConfigFile);
            serverChannel?.BroadcastPacket(newConfig);
        }

        private void OnClientReceiveServerConfig(FirepitConfig serverConfig)
        {
            Mod.Logger.Notification("[BetterFirepit122Fix] Client received synced config from server: CookingSpeed={0}x, SmeltFullStack={1}",
                serverConfig.CookingSpeedMultiplier, serverConfig.SmeltFullStack);
            ApplyConfig(serverConfig);
        }

        private FirepitConfig GetCurrentConfig()
        {
            return new FirepitConfig
            {
                RemoveStackSizePenalty = Patch_BlockEntityFirepit_heatInput.RemoveStackSizePenalty,
                HeatSpeedMultiplier = Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier,
                CookingSpeedMultiplier = Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier,
                SmeltFullStack = Patch_CollectibleObject_DoSmelt.SmeltFullStack,
                DiagnosticLogging = Patch_Diag_OnBurnTick.Enabled
            };
        }

        private void RegisterCommands(ICoreAPI api)
        {
            if (api is not ICoreServerAPI sapi) return;

            sapi.ChatCommands.Create("bff")
                .WithDescription("Better Firepit configuration & control")
                .RequiresPrivilege(Privilege.controlserver)
                .BeginSubCommand("reload")
                    .WithDescription("Reload BetterFirepitFix.json from disk")
                    .HandleWith(args =>
                    {
                        ReloadConfig();
                        serverChannel?.BroadcastPacket(GetCurrentConfig());
                        return TextCommandResult.Success(
                            $"[BetterFirepitFix] Config reloaded: SmeltFullStack={Patch_CollectibleObject_DoSmelt.SmeltFullStack}, HeatSpeed={Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier}x, CookingSpeed={Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier}x");
                    })
                .EndSubCommand()
                .BeginSubCommand("fullstack")
                    .WithDescription("Toggle or set full stack smelting (e.g. /bff fullstack on|off)")
                    .WithArgs(sapi.ChatCommands.Parsers.OptionalWord("mode"))
                    .HandleWith(args =>
                    {
                        string mode = ((string)args[0])?.ToLowerInvariant() ?? "";
                        if (mode == "on" || mode == "true" || mode == "1")
                        {
                            Patch_CollectibleObject_DoSmelt.SmeltFullStack = true;
                        }
                        else if (mode == "off" || mode == "false" || mode == "0")
                        {
                            Patch_CollectibleObject_DoSmelt.SmeltFullStack = false;
                        }
                        else
                        {
                            Patch_CollectibleObject_DoSmelt.SmeltFullStack = !Patch_CollectibleObject_DoSmelt.SmeltFullStack;
                        }

                        var cfg = GetCurrentConfig();
                        sapi.StoreModConfig(cfg, ConfigFile);
                        serverChannel?.BroadcastPacket(cfg);
                        return TextCommandResult.Success($"[BetterFirepitFix] SmeltFullStack is now: {Patch_CollectibleObject_DoSmelt.SmeltFullStack}");
                    })
                .EndSubCommand()
                .BeginSubCommand("heatspeed")
                    .WithDescription("Set heat speed multiplier (e.g. /bff heatspeed 2.0)")
                    .WithArgs(sapi.ChatCommands.Parsers.Float("multiplier"))
                    .HandleWith(args =>
                    {
                        float val = (float)args[0];
                        if (val < 0.1f) val = 0.1f;
                        Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier = val;

                        var cfg = GetCurrentConfig();
                        sapi.StoreModConfig(cfg, ConfigFile);
                        serverChannel?.BroadcastPacket(cfg);
                        return TextCommandResult.Success($"[BetterFirepitFix] HeatSpeedMultiplier is now: {val}x");
                    })
                .EndSubCommand()
                .BeginSubCommand("cookspeed")
                    .WithDescription("Set cooking speed multiplier (e.g. /bff cookspeed 2.0)")
                    .WithArgs(sapi.ChatCommands.Parsers.Float("multiplier"))
                    .HandleWith(args =>
                    {
                        float val = (float)args[0];
                        if (val < 0.1f) val = 0.1f;
                        Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier = val;
                        Patch_BlockEntityFirepit_SetDialogValues.CookingSpeedMultiplier = val;

                        var cfg = GetCurrentConfig();
                        sapi.StoreModConfig(cfg, ConfigFile);
                        serverChannel?.BroadcastPacket(cfg);
                        return TextCommandResult.Success($"[BetterFirepitFix] CookingSpeedMultiplier is now: {val}x");
                    })
                .EndSubCommand()
                .BeginSubCommand("status")
                    .WithDescription("Display current firepit settings")
                    .HandleWith(args => TextCommandResult.Success(
                        $"[BetterFirepitFix] Settings: SmeltFullStack={Patch_CollectibleObject_DoSmelt.SmeltFullStack}, HeatSpeed={Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier}x, CookingSpeed={Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier}x, RemoveStackSizePenalty={Patch_BlockEntityFirepit_heatInput.RemoveStackSizePenalty}"))
                .EndSubCommand()
                .HandleWith(args => TextCommandResult.Success(
                    $"[BetterFirepitFix] Settings: SmeltFullStack={Patch_CollectibleObject_DoSmelt.SmeltFullStack}, HeatSpeed={Patch_BlockEntityFirepit_heatInput.HeatSpeedMultiplier}x, CookingSpeed={Patch_BlockEntityFirepit_maxCookingTime.CookingSpeedMultiplier}x. Commands: /bff fullstack on|off, /bff heatspeed <num>, /bff cookspeed <num>, /bff reload."));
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

                    // If client edited config locally (via ConfigLib), push to server
                    if (api is ICoreClientAPI capi && clientChannel != null)
                    {
                        var cfg = api.LoadModConfig<FirepitConfig>(ConfigFile);
                        if (cfg != null) clientChannel.SendPacket(cfg);
                    }
                    else if (api is ICoreServerAPI sapi && serverChannel != null)
                    {
                        serverChannel.BroadcastPacket(GetCurrentConfig());
                    }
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
                        "[BetterFirepit122Fix] Config reloaded: SmeltFullStack={0}, HeatSpeed={1}x, CookingSpeed={2}x, RemoveStackSizePenalty={3}.",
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
    /// Fixes vanilla bug: when cooking items using residual heat (unlit / cold firepit with no fuel),
    /// vanilla On500msTick skips calling MarkDirty(false), preventing the client GUI from displaying
    /// the green progress arrow.
    /// </summary>
    [HarmonyPatch(typeof(BlockEntityFirepit), "On500msTick")]
    internal static class Patch_BlockEntityFirepit_On500msTick
    {
        [HarmonyPostfix]
        static void Postfix(BlockEntityFirepit __instance)
        {
            if (__instance.Api is ICoreServerAPI && !__instance.IsBurning && __instance.canSmeltInput())
            {
                __instance.MarkDirty(false);
            }
        }
    }

    /// <summary>
    /// Speeds up the cooking/smelting/firing phase once at working temperature.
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
    /// Keeps the GUI's green arrow honest on client side.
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
    /// Transpiler over BlockEntityFirepit.heatInput:
    /// 1) Removes the stack-size averaging formula.
    /// 2) Scales heat change rate dynamically via static HeatSpeedMultiplier field.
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
    /// items one by one.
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
            inputSlot.MarkDirty();

            return false;
        }
    }
}
