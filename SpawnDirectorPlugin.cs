using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SpawnDirector
{
    [BepInPlugin(Guid, Name, Version)]
    [HarmonyPatch]
    public sealed class SpawnDirectorPlugin : BaseUnityPlugin
    {
        public const string Guid = "neutral.spawnequalizerxpediter";
        public const string Name = "Spawn Equalizer Xpediter";
        public const string Version = "1.0.0";

        public static SpawnDirectorPlugin i;
        public static ManualLogSource Log;

        public static bool Initialized;
        public static bool InMainMenu = true;
        public static uint ConfigVersion = 1u;

        public static ConfigEntry<bool> EqualizeEnabled;
        public static ConfigEntry<bool> AntiCheatEnabled;
        public static ConfigEntry<bool> AllowAllEverywhere;
        public static ConfigEntry<bool> AllowShipsToSpawnAll;
        public static ConfigEntry<bool> AllowLandBasesToSpawnAll;
        public static ConfigEntry<bool> AllowAllVTOLsOnHelipads;
        public static ConfigEntry<bool> StrictAuditorMode;
        public static ConfigEntry<bool> VerboseLogging;

        public static string[] FactionOptions = { "All" };

        private static readonly HashSet<UnitDefinition> vanillaUnits = new HashSet<UnitDefinition>();
        private static readonly HashSet<UnitDefinition> nonStandardUnits = new HashSet<UnitDefinition>();
        private static readonly Dictionary<string, Faction> factionsByName = new Dictionary<string, Faction>(StringComparer.Ordinal);

        private static bool encyclopediaReady;
        private static bool blueprinterPresent;
        private static bool blueprinterDone;

        private void Awake()
        {
            i = this;
            Log = Logger;

            SceneManager.sceneLoaded += (scene, _) => InMainMenu = scene.name == "MainMenu";
            BindGlobalConfig();

            Harmony harmony = new Harmony(Guid);
            harmony.PatchAll(typeof(SpawnDirectorPlugin).Assembly);

            Type runner = AccessTools.TypeByName("Blueprinter.PatchRunner");
            var applyOps = runner != null ? AccessTools.Method(runner, "ApplyAllOps") : null;
            if (applyOps != null)
            {
                blueprinterPresent = true;
                harmony.Patch(applyOps, postfix: new HarmonyMethod(typeof(SpawnDirectorPlugin), nameof(OnBlueprinterDone)));
            }
            else
            {
                blueprinterDone = true;
            }

            SupplyDirector.PatchReturnScopes(harmony);
            StartCoroutine(InitializeRoutine());
        }

        private void BindGlobalConfig()
        {
            const string sec = "0. Global Settings";

            Config.Bind(sec, "Reset All to Default", false, new ConfigDescription(
                "Resets all Spawn Equalizer Xpediter settings to their default values.", null,
                new ConfigurationManagerAttributes { Order = 100, CustomDrawer = DrawResetButton, HideSettingName = true, HideDefaultButton = true }));

            EqualizeEnabled = BindBool(sec, "Equalize Enabled", true, 90, "Enable modded aircraft and ground vehicle supply equalization.");
            AntiCheatEnabled = BindBool(sec, "Anti-Cheat Refund Block", true, 80, "Prevent returned airframes and cargo from printing modded supply.");
            AllowAllEverywhere = BindBool(sec, "Allow All Aircraft Everywhere", false, 70, "Bypass all hangar spawn restrictions.");
            AllowShipsToSpawnAll = BindBool(sec, "Allow Ships to Spawn All", false, 60, "Allow ship hangars, elevators, and helipads to spawn all aircraft.");
            AllowLandBasesToSpawnAll = BindBool(sec, "Allow Land Bases to Spawn All", false, 50, "Allow land hangars, shelters, pads, and helipads to spawn all aircraft.");
            AllowAllVTOLsOnHelipads = BindBool(sec, "Allow All VTOLs on Helipads", false, 40, "Allow any verticalLanding aircraft on any helipad.");
            StrictAuditorMode = BindBool(sec, "Strict Predesignated Spawns Only", false, 30, "Restrict spawning strictly to predesignated locations.");
            VerboseLogging = BindBool(sec, "Verbose Logging", false, 10, "Log equalization deliveries and spawn audits.");
        }

        private ConfigEntry<bool> BindBool(string section, string key, bool defaultVal, int order, string desc)
        {
            return Config.Bind(section, key, defaultVal, new ConfigDescription(desc, null, new ConfigurationManagerAttributes { Order = order }));
        }

        private IEnumerator InitializeRoutine()
        {
            WaitForSeconds poll = new WaitForSeconds(0.5f);
            while (!encyclopediaReady || SceneManager.GetActiveScene().name != "MainMenu")
            {
                yield return poll;
            }

            if (blueprinterPresent)
            {
                for (float waited = 0f; !blueprinterDone && waited < 600f; waited += 0.5f)
                {
                    yield return poll;
                }
            }
            else
            {
                yield return poll;
            }

            while (SceneManager.GetActiveScene().name != "MainMenu")
            {
                yield return poll;
            }

            Encyclopedia enc = Encyclopedia.i;
            BuildDynamicFactions(enc);
            IndexNonStandardUnits(enc);
            HangarDirector.Build(Config, enc);
            SupplyDirector.Build(Config, enc);

            Initialized = true;
            OnConfigChanged(this, null);
            Config.SettingChanged += OnConfigChanged;
            Config.Save();

            Log.LogInfo($"Ready: {HangarDirector.Aircraft.Length} aircraft, {SupplyDirector.ModdedVehicles.Length} modded vehicles, {HangarDirector.LocationCount} hangars, {factionsByName.Count} factions.");
        }

        [HarmonyPatch(typeof(Encyclopedia), "AfterLoad", new Type[0])]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.First)]
        private static void Encyclopedia_AfterLoad(Encyclopedia __instance)
        {
            if (__instance == null) return;
            if (vanillaUnits.Count == 0)
            {
                AddList(__instance.aircraft);
                AddList(__instance.vehicles);
                AddList(__instance.ships);
                AddList(__instance.buildings);
                AddList(__instance.otherUnits);
            }
            encyclopediaReady = true;

            static void AddList<T>(List<T> list) where T : UnitDefinition
            {
                if (list == null) return;
                for (int j = 0; j < list.Count; j++)
                {
                    if (list[j] != null) vanillaUnits.Add(list[j]);
                }
            }
        }

        private static void BuildDynamicFactions(Encyclopedia enc)
        {
            factionsByName.Clear();
            List<string> names = new List<string>(enc.factions.Count + 1) { "All" };

            for (int j = 0; j < enc.factions.Count; j++)
            {
                Faction f = enc.factions[j];
                if (f != null && !string.IsNullOrEmpty(f.factionName) && factionsByName.TryAdd(f.factionName, f))
                {
                    names.Add(f.factionName);
                }
            }
            FactionOptions = names.ToArray();
        }

        private static void IndexNonStandardUnits(Encyclopedia enc)
        {
            nonStandardUnits.Clear();
            CheckCarrierHangars(enc.buildings);
            CheckCarrierHangars(enc.ships);
            CheckCarrierHangars(enc.vehicles);
            CheckCarrierHangars(enc.otherUnits);

            for (int j = 0; j < enc.aircraft.Count; j++)
            {
                AircraftDefinition ac = enc.aircraft[j];
                if (ac == null) continue;
                if (ac.aircraftParameters == null ||
                    ac.unitPrefab == null ||
                    !ac.unitPrefab.TryGetComponent<Aircraft>(out _) ||
                    (ac.typeIdentity.surface > 0f && ac.typeIdentity.air <= 0f) ||
                    ac.unitPrefab.GetComponentInChildren<Ship>(true) != null ||
                    ac.unitPrefab.GetComponentInChildren<GroundVehicle>(true) != null)
                {
                    nonStandardUnits.Add(ac);
                }
            }

            static void CheckCarrierHangars<T>(List<T> list) where T : UnitDefinition
            {
                if (list == null) return;
                for (int j = 0; j < list.Count; j++)
                {
                    T def = list[j];
                    if (def == null || def.unitPrefab == null) continue;
                    Hangar[] hangars = def.unitPrefab.GetComponentsInChildren<Hangar>(true);
                    for (int h = 0; h < hangars.Length; h++)
                    {
                        if (hangars[h] == null || hangars[h].GetType() == typeof(Hangar)) continue;
                        nonStandardUnits.Add(def);
                        AircraftDefinition[] native = HangarDirector.GetNativeAircraft(hangars[h]);
                        if (native == null) continue;
                        for (int a = 0; a < native.Length; a++)
                        {
                            if (native[a] != null) nonStandardUnits.Add(native[a]);
                        }
                    }
                }
            }
        }

        public static void OnBlueprinterDone() => blueprinterDone = true;

        public static bool IsVanilla(UnitDefinition def) => def != null && vanillaUnits.Contains(def);

        public static bool IsNonStandard(UnitDefinition def) => def != null && nonStandardUnits.Contains(def);

        public static bool IsNonStandardHangar(Hangar hangar, Unit unit)
        {
            return hangar.GetType() != typeof(Hangar) || (unit != null && IsNonStandard(unit.definition));
        }

        public static Faction ResolveFaction(string option)
        {
            if (string.IsNullOrEmpty(option) || option == "All") return null;
            factionsByName.TryGetValue(option, out Faction faction);
            return faction;
        }

        public static bool IsFactionAllowed(Faction allowedFaction, FactionHQ hq)
        {
            return allowedFaction == null || hq == null || hq.faction == null || hq.faction == allowedFaction;
        }

        public static string FormatUnitLabel(UnitDefinition def)
        {
            string key = !string.IsNullOrEmpty(def.jsonKey) ? def.jsonKey : def.name;
            return string.IsNullOrEmpty(def.unitName) ? key : $"{def.unitName} ({key})";
        }

        private static void OnConfigChanged(object sender, SettingChangedEventArgs e)
        {
            if (Initialized) SupplyDirector.RefreshBindings();
            unchecked
            {
                if (++ConfigVersion == 0u) ConfigVersion = 1u;
            }
        }

        private static void DrawResetButton(ConfigEntryBase entry)
        {
            if (!GUILayout.Button("Reset All to Default", GUILayout.ExpandWidth(true))) return;

            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> kvp in i.Config)
            {
                if (kvp.Value != entry) kvp.Value.BoxedValue = kvp.Value.DefaultValue;
            }
            OnConfigChanged(i, null);
            i.Config.Save();
            Log.LogInfo("All settings reset to defaults.");
        }
    }
}
