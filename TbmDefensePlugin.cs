using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using NuclearOption.Networking;
using UnityEngine;

namespace TbmDefense;

/// <summary>Coordinates long-range SAM sites defending airbases against tactical ballistic missiles.</summary>
[BepInPlugin(PluginId, "TbmDefense", "0.1.0")]
public sealed class TbmDefensePlugin : BaseUnityPlugin
{
    private const string PluginId = "ki.tbmdefense";

    // Harmony callbacks share the live plugin until Unity destroys it.
    private static TbmDefensePlugin instance;
    private Harmony harmony;
    private ConfigEntry<DefenseVerbosity> verbosity;
    private ConfigEntry<bool> defenseEnabled;
    private ConfigEntry<bool> dryRun;
    private ConfigEntry<float> launcherMinRange;
    private ConfigEntry<int> interceptorsPerThreat;
    private ConfigEntry<int> maxInterceptorsPerThreat;
    private bool catalogued;
    private bool running;
    private float lastLevelTime;
    private float nextPass;

    // Hot-path copies of the redundancy settings, refreshed on any setting change.
    private static bool defenseArmed;
    private static int interceptorBudget = 2;
    private static int maxInterceptorBudget = 3;
    private static float launcherRange = 15000f;

    /// <summary>Returns whether the redundancy patches should act; server-only and never while DryRun is set.</summary>
    internal static bool DefenseActive => defenseArmed && ServerActive();

    /// <summary>Returns the configured interceptors per TBM, clamped when read.</summary>
    internal static int InterceptorsPerThreat => interceptorBudget;

    /// <summary>Returns the configured cap on interceptors per TBM.</summary>
    internal static int MaxInterceptorsPerThreat => maxInterceptorBudget;

    /// <summary>Returns the configured minimum range for a station to count as a TBM launcher.</summary>
    internal static float LauncherMinRange => launcherRange;

    /// <summary>Returns whether this process is running the authoritative server simulation.</summary>
    internal static bool ServerActive()
    {
        if (!NetworkManagerNuclearOption.IsLoaded) return false;
        var manager = NetworkManagerNuclearOption.i;
        return manager != null && manager.Server != null && manager.Server.Active;
    }

    /// <summary>Binds the plugin configuration and registers game callbacks.</summary>
    private void Awake()
    {
        instance = this;
        BindSettings();
        InstallHooks();
    }

    /// <summary>Reads the plugin settings and routes enabled levels to the BepInEx log source.</summary>
    private void BindSettings()
    {
        verbosity = Config.Bind("Logging", "Verbosity", DefenseVerbosity.Info,
            "TbmDefense only. Errors, Warnings, Info (startup catalogue and diagnosis), Debug (hook targets), Trace (per-decision).");
        defenseEnabled = Config.Bind("Defense", "Enabled", true,
            "Run the mod on the server: the diagnosis pass and, when DryRun is false, the redundancy patches.");
        dryRun = Config.Bind("Defense", "DryRun", true,
            "Diagnose only, leave all targeting vanilla. Set false to enable redundancy and ordered site assignments.");
        launcherMinRange = Config.Bind("Defense", "LauncherMinRange", 15000f,
            "Minimum maxRange in metres for a station to count as a TBM launcher site. 15000 keeps the R9, " +
            "NL-98 and RAM-45 (Boltstrike) and drops IR and short-range SAMs that cannot reach a re-entering TBM.");
        interceptorsPerThreat = Config.Bind("Defense", "InterceptorsPerThreat", 2,
            "Interceptors wanted per incoming TBM. Raised to CalcAttacksNeeded so several sites may engage one TBM.");
        maxInterceptorsPerThreat = Config.Bind("Defense", "MaxInterceptorsPerThreat", 3,
            "Upper bound for InterceptorsPerThreat, so a misconfigured budget cannot drain a battery.");
        verbosity.SettingChanged += ConfigureLogging;
        defenseEnabled.SettingChanged += OnDefenseSettingChanged;
        launcherMinRange.SettingChanged += OnDefenseSettingChanged;
        dryRun.SettingChanged += OnDefenseSettingChanged;
        interceptorsPerThreat.SettingChanged += OnDefenseSettingChanged;
        maxInterceptorsPerThreat.SettingChanged += OnDefenseSettingChanged;
        RefreshSettings();
        ConfigureLogging(this, EventArgs.Empty);
    }

    /// <summary>Refreshes the hot-path redundancy values from the configuration entries.</summary>
    private static void RefreshSettings()
    {
        if (instance == null) return;
        defenseArmed = instance.defenseEnabled.Value && !instance.dryRun.Value;
        interceptorBudget = DefensePolicy.TbmBudget(instance.interceptorsPerThreat.Value, instance.maxInterceptorsPerThreat.Value);
        maxInterceptorBudget = Math.Max(instance.maxInterceptorsPerThreat.Value, 1);
        launcherRange = instance.launcherMinRange.Value;
    }

    /// <summary>Logs setting changes and refreshes the cached redundancy values.</summary>
    private static void OnDefenseSettingChanged(object sender, EventArgs args)
    {
        RefreshSettings();
        instance.ResetSimulation();
        DefenseLog.Info?.Invoke($"Defense settings: Enabled={instance.defenseEnabled.Value}, DryRun={instance.dryRun.Value}, " +
            $"interceptors={interceptorBudget}/{maxInterceptorBudget}, LauncherMinRange={instance.launcherMinRange.Value:F0}m");
    }

    /// <summary>Applies the verbosity threshold selected in the configuration manager.</summary>
    private static void ConfigureLogging(object sender, EventArgs args)
    {
        DefenseLog.Configure(instance.verbosity.Value, instance.Logger.LogError, instance.Logger.LogWarning, instance.Logger.LogInfo);
        DefenseLog.Info?.Invoke($"Logging at {instance.verbosity.Value}");
    }

    /// <summary>Registers the catalog hook and the Phase 2 redundancy patches, each optional on version drift.</summary>
    private void InstallHooks()
    {
        harmony = new Harmony(PluginId);
        var missing = HookTargets.Missing();
        if (missing.Count > 0) DefenseLog.Warning?.Invoke("Hook targets missing: " + string.Join(", ", missing));
        foreach (var (name, method) in HookTargets.Resolve())
        {
            DefenseLog.Debug?.Invoke($"hook {name}: {(method == null ? "missing" : method.Name)}");
        }
        foreach (var (name, field) in HookTargets.ResolveFields())
        {
            DefenseLog.Debug?.Invoke($"field {name}: {(field == null ? "missing" : field.Name)}");
        }
        try
        {
            harmony.Patch(AccessTools.Method(typeof(Encyclopedia), "AfterLoad", Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(TbmDefensePlugin), nameof(OnEncyclopediaLoaded)));
        }
        catch (Exception error)
        {
            DefenseLog.Warning?.Invoke("Encyclopedia catalogue hook unavailable: " + error.Message);
        }
        PatchOptional("WeaponInfo.CalcAttacksNeeded", HookTargets.CalcAttacksNeeded(),
            typeof(DefenseRedundancy), prefix: null, postfix: nameof(DefenseRedundancy.CalcAttacksNeeded));
        PatchOptional("FireControl.TargetHasInboundMissiles", HookTargets.TargetHasInboundMissiles(),
            typeof(DefenseRedundancy), prefix: nameof(DefenseRedundancy.TargetHasInboundMissiles), postfix: null);
        PatchOptional("CombatAI.AnalyzeTarget", HookTargets.AnalyzeTarget(),
            typeof(DefenseInjection), prefix: null, postfix: nameof(DefenseInjection.AfterAnalyzeTarget));
        PatchOptional("Turret.ChooseTarget", HookTargets.ChooseTarget(),
            typeof(DefenseInjection), prefix: nameof(DefenseInjection.BeforeChooseTarget), postfix: null);
        PatchOptional("FireControlTarget..ctor", HookTargets.FireControlTargetCtor(),
            typeof(DefenseInjection), prefix: null, postfix: nameof(DefenseInjection.AfterFireControlTarget));
    }

    /// <summary>Installs one optional patch; a missing target or failure degrades to vanilla with a warning.</summary>
    private void PatchOptional(string label, MethodBase target, Type patchType, string prefix, string postfix)
    {
        if (target == null)
        {
            DefenseLog.Warning?.Invoke($"Patch target missing, {label} stays vanilla");
            return;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(patchType, prefix),
                postfix: postfix == null ? null : new HarmonyMethod(patchType, postfix));
            DefenseLog.Debug?.Invoke($"patched {label}");
        }
        catch (Exception error)
        {
            DefenseLog.Warning?.Invoke($"Patch failed for {label}, staying vanilla: " + error.Message);
        }
    }

    /// <summary>Dumps the defensive weapon catalogue once the encyclopedia finishes building its lookups.</summary>
    private static void OnEncyclopediaLoaded(Encyclopedia __instance)
    {
        if (instance == null || instance.catalogued || DefenseLog.Info == null) return;
        try
        {
            instance.catalogued = true;
            foreach (var line in DefenseCatalogue.Describe(__instance)) DefenseLog.Info?.Invoke(line);
        }
        catch (Exception error)
        {
            DefenseLog.Error?.Invoke("Catalogue dump failed: " + error);
        }
    }

    private void ResetSimulation()
    {
        running = false;
        nextPass = 0f;
        DefenseCoordinator.Reset();
        TbmDiagnostics.Reset();
    }

    private void Update()
    {
        if (!defenseEnabled.Value || !ServerActive())
        {
            if (running) ResetSimulation();
            return;
        }
        float now = Time.timeSinceLevelLoad;
        if (running && now < lastLevelTime) ResetSimulation();
        running = true;
        lastLevelTime = now;
        if (Time.timeScale <= 0f || now < nextPass) return;
        nextPass = now + DefenseCoordinator.IntervalSeconds;
        try
        {
            DefenseCoordinator.Tick(now, launcherRange);
        }
        catch (Exception error)
        {
            DefenseCoordinator.Reset();
            DefenseLog.WarnOnce(error, nameof(DefenseCoordinator));
        }
        try
        {
            TbmDiagnostics.Tick(now, dryRun.Value, launcherRange);
        }
        catch (Exception error)
        {
            DefenseLog.WarnOnce(error, nameof(TbmDiagnostics));
        }
    }

    /// <summary>Detaches configuration callbacks and removes the plugin's patches.</summary>
    private void OnDestroy()
    {
        DefenseLog.Debug?.Invoke("Removing hooks");
        if (verbosity != null) verbosity.SettingChanged -= ConfigureLogging;
        if (defenseEnabled != null) defenseEnabled.SettingChanged -= OnDefenseSettingChanged;
        if (launcherMinRange != null) launcherMinRange.SettingChanged -= OnDefenseSettingChanged;
        if (dryRun != null) dryRun.SettingChanged -= OnDefenseSettingChanged;
        if (interceptorsPerThreat != null) interceptorsPerThreat.SettingChanged -= OnDefenseSettingChanged;
        if (maxInterceptorsPerThreat != null) maxInterceptorsPerThreat.SettingChanged -= OnDefenseSettingChanged;
        defenseArmed = false;
        ResetSimulation();
        harmony?.UnpatchSelf();
        DefenseLog.Reset();
        instance = null;
    }
}
