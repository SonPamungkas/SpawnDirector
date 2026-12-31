using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace SpawnDirector
{
    internal sealed class VehicleItem
    {
        public VehicleDefinition Def;
        public string Label;
        public ConfigEntry<string> LinkedVanilla;
        public VehicleDefinition LinkedDef;
        public ConfigEntry<float> Multiplier;
        public ConfigEntry<string> FactionEntry;
        public Faction AllowedFaction;
    }

    [HarmonyPatch]
    internal static class SupplyDirector
    {
        private readonly struct Tier
        {
            public readonly int Rank;
            public readonly AircraftDefinition[] Vanilla;
            public readonly AircraftItem[] Modded;

            public Tier(int rank, AircraftDefinition[] vanilla, AircraftItem[] modded)
            {
                Rank = rank;
                Vanilla = vanilla;
                Modded = modded;
            }
        }

        public static VehicleItem[] ModdedVehicles = Array.Empty<VehicleItem>();

        private static readonly AccessTools.FieldRef<GroundVehicle, bool> vehicleMobileRef =
            AccessTools.FieldRefAccess<GroundVehicle, bool>("mobile");

        private static readonly AccessTools.FieldRef<GroundVehicle, float> vehicleOffroadSpeedRef =
            AccessTools.FieldRefAccess<GroundVehicle, float>("topSpeedOffroad");

        private static Tier[] tiers = Array.Empty<Tier>();
        private static readonly Dictionary<string, VehicleDefinition> vanillaVehiclesByLabel = new Dictionary<string, VehicleDefinition>(StringComparer.Ordinal);
        private static readonly HashSet<VehicleDefinition> stationaryVehicles = new HashSet<VehicleDefinition>();
        private static readonly ConditionalWeakTable<FactionHQ, Dictionary<UnitDefinition, float>> fractionalCache = new ConditionalWeakTable<FactionHQ, Dictionary<UnitDefinition, float>>();

        private static bool equalizing;
        private static int suppressDepth;

        public static void Build(ConfigFile config, Encyclopedia enc)
        {
            vanillaVehiclesByLabel.Clear();
            stationaryVehicles.Clear();

            const string airSec = "3. Aircraft Equalization";
            const string groundSec = "4. Vehicle Equalization";
            const string factionSec = "5. Faction Control";

            AcceptableValueList<string> factionDropdown = new AcceptableValueList<string>(SpawnDirectorPlugin.FactionOptions);
            Dictionary<int, List<AircraftDefinition>> vanillaRanks = new Dictionary<int, List<AircraftDefinition>>();
            Dictionary<int, List<AircraftItem>> moddedRanks = new Dictionary<int, List<AircraftItem>>();

            AircraftItem[] aircraft = HangarDirector.Aircraft;
            int order = aircraft.Length * 2;
            int fOrder = (aircraft.Length + enc.vehicles.Count) * 2;

            for (int i = 0; i < aircraft.Length; i++)
            {
                AircraftItem ac = aircraft[i];
                if (ac.IsSpecial) continue;

                if (ac.IsVanilla)
                {
                    if (!vanillaRanks.TryGetValue(ac.Rank, out List<AircraftDefinition> list))
                    {
                        list = new List<AircraftDefinition>(4);
                        vanillaRanks[ac.Rank] = list;
                    }
                    list.Add(ac.Def);
                }
                else
                {
                    ac.Equalize = config.Bind(airSec, $"{ac.Label} Equalize Enabled", true,
                        new ConfigDescription($"Enable rank-tier equalization for {ac.Label}.", null,
                        new ConfigurationManagerAttributes { Order = order-- }));

                    ac.Multiplier = config.Bind(airSec, $"{ac.Label} Multiplier", 1f,
                        new ConfigDescription($"Supply multiplier for {ac.Label} relative to same-rank vanilla aircraft.",
                        new AcceptableValueRange<float>(0f, 10f),
                        new ConfigurationManagerAttributes { Order = order-- }));

                    if (!moddedRanks.TryGetValue(ac.Rank, out List<AircraftItem> list))
                    {
                        list = new List<AircraftItem>(4);
                        moddedRanks[ac.Rank] = list;
                    }
                    list.Add(ac);
                }
            }

            List<Tier> builtTiers = new List<Tier>(moddedRanks.Count);
            foreach (KeyValuePair<int, List<AircraftItem>> kvp in moddedRanks)
            {
                if (vanillaRanks.TryGetValue(kvp.Key, out List<AircraftDefinition> vList) && vList.Count > 0)
                {
                    builtTiers.Add(new Tier(kvp.Key, vList.ToArray(), kvp.Value.ToArray()));
                }
            }
            tiers = builtTiers.ToArray();

            List<string> vanillaLabels = new List<string>(enc.vehicles.Count);
            List<VehicleDefinition> moddedDefs = new List<VehicleDefinition>(16);

            for (int i = 0; i < enc.vehicles.Count; i++)
            {
                VehicleDefinition vd = enc.vehicles[i];
                if (vd == null || SpawnDirectorPlugin.IsNonStandard(vd)) continue;

                if (IsStationaryVehicle(vd)) stationaryVehicles.Add(vd);

                if (SpawnDirectorPlugin.IsVanilla(vd))
                {
                    string label = SpawnDirectorPlugin.FormatUnitLabel(vd);
                    if (vanillaVehiclesByLabel.TryAdd(label, vd)) vanillaLabels.Add(label);
                }
                else
                {
                    moddedDefs.Add(vd);
                }
            }

            vanillaLabels.Sort(StringComparer.OrdinalIgnoreCase);
            string[] vehicleOptions = new string[vanillaLabels.Count + 1];
            vehicleOptions[0] = "None";
            for (int i = 0; i < vanillaLabels.Count; i++)
            {
                vehicleOptions[i + 1] = vanillaLabels[i];
            }

            moddedDefs.Sort((a, b) => string.Compare(a.unitName, b.unitName, StringComparison.OrdinalIgnoreCase));
            AcceptableValueList<string> vehicleDropdown = new AcceptableValueList<string>(vehicleOptions);
            ModdedVehicles = new VehicleItem[moddedDefs.Count];
            int vOrder = moddedDefs.Count * 2;

            for (int i = 0; i < moddedDefs.Count; i++)
            {
                VehicleDefinition vd = moddedDefs[i];
                string label = SpawnDirectorPlugin.FormatUnitLabel(vd);
                string note = stationaryVehicles.Contains(vd)
                    ? " Stationary unit: kept in inventory for aircraft cargo deployment and blocked from depot spawning."
                    : string.Empty;

                ModdedVehicles[i] = new VehicleItem
                {
                    Def = vd,
                    Label = label,
                    LinkedVanilla = config.Bind(groundSec, $"{label} Linked Vanilla Unit", "None",
                        new ConfigDescription($"Vanilla vehicle whose stock and production drive {label}.{note}", vehicleDropdown,
                        new ConfigurationManagerAttributes { Order = vOrder-- })),
                    Multiplier = config.Bind(groundSec, $"{label} Multiplier", 1f,
                        new ConfigDescription($"Supply multiplier for {label}.", new AcceptableValueRange<float>(0f, 10f),
                        new ConfigurationManagerAttributes { Order = vOrder-- }))
                };
            }

            
            for (int i = 0; i < aircraft.Length; i++)
            {
                AircraftItem ac = aircraft[i];
                ac.FactionEntry = config.Bind(factionSec, $"{ac.Label} Faction", "All",
                    new ConfigDescription($"Faction availability for {ac.Label}.", factionDropdown,
                    new ConfigurationManagerAttributes { Order = fOrder-- }));
            }

            for (int i = 0; i < ModdedVehicles.Length; i++)
            {
                VehicleItem mv = ModdedVehicles[i];
                mv.FactionEntry = config.Bind(factionSec, $"{mv.Label} Faction", "All",
                    new ConfigDescription($"Faction availability for {mv.Label}.", factionDropdown,
                    new ConfigurationManagerAttributes { Order = fOrder-- }));
            }
        }

        public static void RefreshBindings()
        {
            AircraftItem[] ac = HangarDirector.Aircraft;
            for (int i = 0; i < ac.Length; i++)
            {
                if (ac[i].FactionEntry != null) ac[i].AllowedFaction = SpawnDirectorPlugin.ResolveFaction(ac[i].FactionEntry.Value);
            }

            for (int i = 0; i < ModdedVehicles.Length; i++)
            {
                VehicleItem mv = ModdedVehicles[i];
                if (mv.FactionEntry != null) mv.AllowedFaction = SpawnDirectorPlugin.ResolveFaction(mv.FactionEntry.Value);

                VehicleDefinition linked = null;
                string key = mv.LinkedVanilla != null ? mv.LinkedVanilla.Value : null;
                if (!string.IsNullOrEmpty(key) && key != "None")
                {
                    vanillaVehiclesByLabel.TryGetValue(key, out linked);
                }
                mv.LinkedDef = linked;
            }
        }

        [HarmonyPatch(typeof(FactionHQ), "OnMissionLoad", new[] { typeof(Mission) })]
        [HarmonyPostfix]
        private static void FactionHQ_OnMissionLoad(FactionHQ __instance)
        {
            if (!SpawnDirectorPlugin.Initialized || !SpawnDirectorPlugin.EqualizeEnabled.Value) return;
            if (__instance == null || !__instance.IsServer || __instance.faction == null) return;

            equalizing = true;
            try
            {
                for (int t = 0; t < tiers.Length; t++)
                {
                    Tier tier = tiers[t];
                    int minVanilla = int.MaxValue;
                    for (int v = 0; v < tier.Vanilla.Length; v++)
                    {
                        int count = __instance.GetUnitSupply(tier.Vanilla[v]);
                        if (count < minVanilla) minVanilla = count;
                    }
                    if (minVanilla == int.MaxValue) continue;

                    for (int m = 0; m < tier.Modded.Length; m++)
                    {
                        AircraftItem modded = tier.Modded[m];
                        if (!modded.Equalize.Value || !SpawnDirectorPlugin.IsFactionAllowed(modded.AllowedFaction, __instance)) continue;

                        Unrestrict(__instance, modded.Def);
                        CreditSupply(__instance, modded.Def, Mathf.RoundToInt(minVanilla * modded.Multiplier.Value) - __instance.GetUnitSupply(modded.Def), modded.Label);
                    }
                }

                for (int i = 0; i < ModdedVehicles.Length; i++)
                {
                    VehicleItem mv = ModdedVehicles[i];
                    if (mv.LinkedDef == null || !SpawnDirectorPlugin.IsFactionAllowed(mv.AllowedFaction, __instance)) continue;

                    int vanillaStock = __instance.GetUnitSupply(mv.LinkedDef);
                    if (vanillaStock > 0)
                    {
                        CreditSupply(__instance, mv.Def, Mathf.RoundToInt(vanillaStock * mv.Multiplier.Value) - __instance.GetUnitSupply(mv.Def), mv.Label);
                    }
                }
            }
            finally
            {
                equalizing = false;
            }
        }

        [HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.AddSupplyUnit), new[] { typeof(UnitDefinition), typeof(int) })]
        [HarmonyPostfix]
        private static void FactionHQ_AddSupplyUnit(FactionHQ __instance, UnitDefinition unitDefinition, int amount)
        {
            if (equalizing || amount <= 0 || unitDefinition == null) return;
            if (!SpawnDirectorPlugin.Initialized || !SpawnDirectorPlugin.EqualizeEnabled.Value) return;
            if (__instance == null || !__instance.IsServer || __instance.faction == null) return;
            if (SpawnDirectorPlugin.AntiCheatEnabled.Value && suppressDepth > 0) return;

            equalizing = true;
            try
            {
                if (unitDefinition is AircraftDefinition acDef)
                {
                    if (!HangarDirector.AircraftByDef.TryGetValue(acDef, out AircraftItem item) || !item.IsVanilla || item.IsSpecial) return;

                    for (int t = 0; t < tiers.Length; t++)
                    {
                        if (tiers[t].Rank != item.Rank) continue;

                        Dictionary<UnitDefinition, float> frac = fractionalCache.GetOrCreateValue(__instance);
                        AircraftItem[] moddedList = tiers[t].Modded;
                        for (int m = 0; m < moddedList.Length; m++)
                        {
                            AircraftItem modded = moddedList[m];
                            float mult = modded.Multiplier.Value;
                            if (mult <= 0f || !modded.Equalize.Value || !SpawnDirectorPlugin.IsFactionAllowed(modded.AllowedFaction, __instance)) continue;

                            Unrestrict(__instance, modded.Def);
                            CreditSupply(__instance, modded.Def, Accumulate(frac, modded.Def, amount * mult), modded.Label);
                        }
                        break;
                    }
                }
                else if (unitDefinition is VehicleDefinition vanillaVd && SpawnDirectorPlugin.IsVanilla(vanillaVd))
                {
                    Dictionary<UnitDefinition, float> frac = fractionalCache.GetOrCreateValue(__instance);
                    int vanillaStock = __instance.GetUnitSupply(vanillaVd);

                    for (int i = 0; i < ModdedVehicles.Length; i++)
                    {
                        VehicleItem mv = ModdedVehicles[i];
                        float mult = mv.Multiplier.Value;
                        if (mult <= 0f || mv.LinkedDef != vanillaVd || !SpawnDirectorPlugin.IsFactionAllowed(mv.AllowedFaction, __instance)) continue;

                        int add = Accumulate(frac, mv.Def, amount * mult);
                        if (add <= 0) continue;

                        int capGap = Mathf.RoundToInt(vanillaStock * mult) - __instance.GetUnitSupply(mv.Def);
                        if (capGap > 0)
                        {
                            CreditSupply(__instance, mv.Def, Mathf.Min(add, capGap), mv.Label);
                        }
                    }
                }
            }
            finally
            {
                equalizing = false;
            }
        }

        private static void CreditSupply(FactionHQ hq, UnitDefinition def, int add, string label)
        {
            if (add <= 0) return;
            hq.AddSupplyUnit(def, add);
            if (SpawnDirectorPlugin.VerboseLogging.Value)
            {
                SpawnDirectorPlugin.Log.LogInfo($"[Equalize] +{add} {label} -> {hq.faction.factionName}");
            }
        }

        private static int Accumulate(Dictionary<UnitDefinition, float> frac, UnitDefinition def, float delta)
        {
            frac.TryGetValue(def, out float acc);
            acc += delta;
            int whole = Mathf.FloorToInt(acc);
            frac[def] = whole > 0 ? acc - whole : acc;
            return whole;
        }

        private static bool IsStationaryVehicle(VehicleDefinition vd)
        {
            if (vd.unitPrefab == null || !vd.unitPrefab.TryGetComponent<GroundVehicle>(out GroundVehicle gv)) return false;
            return !vehicleMobileRef(gv) || (gv.GetTopSpeed() <= 0f && vehicleOffroadSpeedRef(gv) <= 0f);
        }

        [HarmonyPatch(typeof(VehicleDepot), nameof(VehicleDepot.TrySpawnVehicle), new[] { typeof(VehicleDefinition) })]
        [HarmonyPrefix]
        private static bool VehicleDepot_TrySpawnVehicle(VehicleDefinition vehicleDefinition, ref bool __result)
        {
            if (SpawnDirectorPlugin.Initialized && vehicleDefinition != null && stationaryVehicles.Contains(vehicleDefinition))
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static void Unrestrict(FactionHQ hq, AircraftDefinition def)
        {
            if (hq.restrictedAircraft != null && !string.IsNullOrEmpty(def.jsonKey))
            {
                hq.restrictedAircraft.Remove(def.jsonKey);
            }
        }

        private static void BeginReturnScope() => suppressDepth++;

        private static Exception EndReturnScope(Exception __exception)
        {
            if (suppressDepth > 0) suppressDepth--;
            return __exception;
        }

        public static void PatchReturnScopes(Harmony harmony)
        {
            HarmonyMethod prefix = new HarmonyMethod(typeof(SupplyDirector), nameof(BeginReturnScope));
            HarmonyMethod finalizer = new HarmonyMethod(typeof(SupplyDirector), nameof(EndReturnScope));

            MethodInfo[] targets =
            {
                AccessTools.Method(typeof(Aircraft), nameof(Aircraft.ReturnToInventory), Type.EmptyTypes),
                AccessTools.Method(typeof(WeaponManager), nameof(WeaponManager.ReturnWeapons), Type.EmptyTypes),
                AccessTools.FirstMethod(typeof(Player), m => m.Name.StartsWith("UserCode_CmdReturnAirframe", StringComparison.Ordinal))
            };

            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i] != null) harmony.Patch(targets[i], prefix: prefix, finalizer: finalizer);
            }
        }
    }
}
