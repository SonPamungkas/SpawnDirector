using System;
using System.Collections;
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
    internal sealed class AircraftItem
    {
        public int Id;
        public AircraftDefinition Def;
        public string Label;
        public string ToggleKey;
        public int Rank;
        public bool IsVanilla;
        public bool IsSpecial;
        public bool IsVTOL;

        public ConfigEntry<string> FactionEntry;
        public Faction AllowedFaction;
        public ConfigEntry<bool> Equalize;
        public ConfigEntry<float> Multiplier;
    }

    [HarmonyPatch]
    internal static class HangarDirector
    {
        private const float EnvelopeTolerance = 1.15f;

        private sealed class Location
        {
            public string Path;
            public Vector3 LocalPos;
            public string BaseLabel;
            public string SectionHeadline;

            public bool IsShip;
            public bool IsVanillaUnit;
            public bool IsElevator;
            public bool HasDoors;
            public bool IsHelipad;
            public bool AllowsFixed;
            public bool AllowsVTOL;

            public float DimLength;
            public float DimWidth;
            public float MaxFixedHeight;

            public HashSet<AircraftDefinition> NativeSet;
            public bool[] PredesignatedMask;
            public ConfigEntry<bool>[] Permissions;
        }

        private sealed class Slot
        {
            public bool NonStandard;
            public bool IsShip;
            public bool IsHelipad;
            public Location Location;
            public bool[] NativeMask;

            public uint CachedVersion;
            public Faction CachedFaction;
            public AircraftDefinition[] CachedAvailable;
        }

        public static AircraftItem[] Aircraft = Array.Empty<AircraftItem>();
        public static readonly Dictionary<AircraftDefinition, AircraftItem> AircraftByDef = new Dictionary<AircraftDefinition, AircraftItem>();
        public static int LocationCount;

        private static readonly AccessTools.FieldRef<Hangar, AircraftDefinition[]> availableAircraftRef =
            AccessTools.FieldRefAccess<Hangar, AircraftDefinition[]>("availableAircraft");

        private static readonly AccessTools.FieldRef<Hangar, bool> elevatorRef =
            AccessTools.FieldRefAccess<Hangar, bool>("elevator");

        private static readonly AccessTools.FieldRef<Hangar, HangarDoor[]> doorsRef =
            AccessTools.FieldRefAccess<Hangar, HangarDoor[]>("doors");

        private static readonly Dictionary<UnitDefinition, Location[]> locationsByUnit = new Dictionary<UnitDefinition, Location[]>();
        private static readonly ConditionalWeakTable<Hangar, Slot> slots = new ConditionalWeakTable<Hangar, Slot>();
        private static readonly List<AircraftDefinition> scratch = new List<AircraftDefinition>(32);

        public static AircraftDefinition[] GetNativeAircraft(Hangar hangar) => availableAircraftRef(hangar);

        public static void Build(ConfigFile config, Encyclopedia enc)
        {
            AircraftByDef.Clear();
            locationsByUnit.Clear();

            List<AircraftDefinition> rawAc = new List<AircraftDefinition>(enc.aircraft.Count);
            for (int i = 0; i < enc.aircraft.Count; i++)
            {
                AircraftDefinition ac = enc.aircraft[i];
                if (ac != null && !SpawnDirectorPlugin.IsNonStandard(ac))
                {
                    rawAc.Add(ac);
                }
            }

            rawAc.Sort((a, b) =>
            {
                bool aSpec = !a.IsAllowed(false);
                bool bSpec = !b.IsAllowed(false);
                return aSpec != bSpec
                    ? (aSpec ? 1 : -1)
                    : string.Compare(a.unitName, b.unitName, StringComparison.OrdinalIgnoreCase);
            });

            HashSet<string> usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Aircraft = new AircraftItem[rawAc.Count];

            for (int i = 0; i < rawAc.Count; i++)
            {
                AircraftDefinition ac = rawAc[i];
                bool special = !ac.IsAllowed(false);
                string title = string.IsNullOrEmpty(ac.unitName) ? ac.name : ac.unitName;
                string dims = FormatDimensions(ac.length, ac.width);

                string toggleKey = SanitizeKey(special ? $"{title} - {ac.name} ({dims})" : $"{title} ({dims})");
                if (!usedKeys.Add(toggleKey))
                {
                    toggleKey = SanitizeKey($"{title} - {ac.name} ({dims})");
                    usedKeys.Add(toggleKey);
                }

                AircraftItem item = new AircraftItem
                {
                    Id = i,
                    Def = ac,
                    Label = $"{title} ({ac.name})",
                    ToggleKey = toggleKey,
                    Rank = ac.aircraftParameters != null ? ac.aircraftParameters.rankRequired : 0,
                    IsVanilla = SpawnDirectorPlugin.IsVanilla(ac),
                    IsSpecial = special,
                    IsVTOL = ac.aircraftParameters != null && ac.aircraftParameters.verticalLanding
                };
                Aircraft[i] = item;
                AircraftByDef[ac] = item;
            }

            List<UnitDefinition> grounds = new List<UnitDefinition>(16);
            List<UnitDefinition> ships = new List<UnitDefinition>(16);
            CollectCarriers(enc.buildings, grounds, ships);
            CollectCarriers(enc.ships, grounds, ships);
            CollectCarriers(enc.vehicles, grounds, ships);
            CollectCarriers(enc.otherUnits, grounds, ships);

            grounds.Sort((a, b) => string.Compare(a.unitName, b.unitName, StringComparison.OrdinalIgnoreCase));
            ships.Sort((a, b) =>
            {
                int cmp = b.mass.CompareTo(a.mass);
                return cmp != 0 ? cmp : string.Compare(a.unitName, b.unitName, StringComparison.OrdinalIgnoreCase);
            });

            List<Location> allLocations = new List<Location>(64);
            Dictionary<string, List<(string HangarName, AircraftDefinition Aircraft)>> pendingByUnit = ReadBlueprinterPendingHangars();
            BuildLocations(grounds, "1. Ground", isShip: false, pendingByUnit, allLocations);
            BuildLocations(ships, "2. Ship", isShip: true, pendingByUnit, allLocations);
            LocationCount = allLocations.Count;

            int acCount = Aircraft.Length;
            for (int l = 0; l < allLocations.Count; l++)
            {
                Location loc = allLocations[l];
                loc.PredesignatedMask = new bool[acCount];
                loc.Permissions = new ConfigEntry<bool>[acCount];
                int order = acCount;

                for (int a = 0; a < acCount; a++)
                {
                    AircraftItem ac = Aircraft[a];
                    bool allowed = IsDefaultAllowed(ac, loc);
                    loc.PredesignatedMask[a] = allowed;
                    loc.Permissions[a] = config.Bind(
                        loc.SectionHeadline,
                        ac.ToggleKey,
                        allowed,
                        new ConfigDescription(
                            $"Allow {ac.ToggleKey} to spawn at {loc.SectionHeadline}.",
                            null,
                            new ConfigurationManagerAttributes { DispName = ac.ToggleKey, Order = order-- }));
                }
                loc.NativeSet = null;
            }

            static void CollectCarriers<T>(List<T> list, List<UnitDefinition> groundOut, List<UnitDefinition> shipOut) where T : UnitDefinition
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    T def = list[i];
                    if (def == null || def.unitPrefab == null || string.IsNullOrEmpty(def.unitName) || SpawnDirectorPlugin.IsNonStandard(def))
                    {
                        continue;
                    }
                    Hangar[] hangars = def.unitPrefab.GetComponentsInChildren<Hangar>(true);
                    if (hangars == null || hangars.Length == 0) continue;

                    if (def is ShipDefinition || def.unitPrefab.GetComponentInChildren<Ship>(true) != null) shipOut.Add(def);
                    else groundOut.Add(def);
                }
            }
        }

        private static Dictionary<string, List<(string HangarName, AircraftDefinition Aircraft)>> ReadBlueprinterPendingHangars()
        {
            var map = new Dictionary<string, List<(string, AircraftDefinition)>>(StringComparer.Ordinal);
            Type handlerType = AccessTools.TypeByName("Blueprinter.Ops.OpAddAircraftToHangarsHandler");
            FieldInfo pendingField = handlerType != null ? AccessTools.Field(handlerType, "Pending") : null;
            if (pendingField == null || !(pendingField.GetValue(null) is IList pendingList))
            {
                return map;
            }

            for (int i = 0; i < pendingList.Count; i++)
            {
                if (!(pendingList[i] is ITuple tuple) || tuple.Length < 3) continue;
                if (!(tuple[0] is string unitJsonKey) || !(tuple[1] is string hangarName) || !(tuple[2] is AircraftDefinition ac) || ac == null)
                {
                    continue;
                }

                if (!map.TryGetValue(unitJsonKey, out List<(string, AircraftDefinition)> list))
                {
                    list = new List<(string, AircraftDefinition)>(4);
                    map[unitJsonKey] = list;
                }
                list.Add((hangarName, ac));
            }
            return map;
        }

        private static string CleanHangarName(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            int idx = name.IndexOf(" (", StringComparison.Ordinal);
            return idx >= 0 ? name.Substring(0, idx) : name;
        }

        private static void BuildLocations(
            List<UnitDefinition> units,
            string prefix,
            bool isShip,
            Dictionary<string, List<(string HangarName, AircraftDefinition Aircraft)>> pendingByUnit,
            List<Location> dest)
        {
            Dictionary<string, int> totals = new Dictionary<string, int>(StringComparer.Ordinal);
            Dictionary<string, int> indices = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int u = 0; u < units.Count; u++)
            {
                UnitDefinition def = units[u];
                Transform root = def.unitPrefab.transform;
                Airbase prefabAirbase = def.unitPrefab.GetComponentInChildren<Airbase>(true);
                bool hasRunways = prefabAirbase != null && prefabAirbase.runways != null && prefabAirbase.runways.Length > 0;

                Hangar[] hangars = def.unitPrefab.GetComponentsInChildren<Hangar>(true);
                Location[] unitLocs = new Location[hangars.Length];
                string unitTitle = string.IsNullOrEmpty(def.unitName) ? def.name : def.unitName;
                bool isVanillaUnit = SpawnDirectorPlugin.IsVanilla(def);

                bool unitHasFixed = false;
                float maxAbsZ = def.length * 0.5f;

                for (int h = 0; h < hangars.Length; h++)
                {
                    Hangar hangar = hangars[h];
                    Transform spawnXf = hangar.GetSpawnTransform() != null ? hangar.GetSpawnTransform() : hangar.transform;
                    Vector3 localPos = root.InverseTransformPoint(spawnXf.position);
                    float absZ = Mathf.Abs(localPos.z);
                    if (absZ > maxAbsZ) maxAbsZ = absZ;

                    bool isElevator = elevatorRef(hangar);
                    HangarDoor[] doors = doorsRef(hangar);
                    bool hasDoors = doors != null && doors.Length > 0;

                    AircraftDefinition[] nativeArr = availableAircraftRef(hangar);
                    HashSet<AircraftDefinition> nativeSet = new HashSet<AircraftDefinition>();
                    bool allowsFixed = false;
                    bool allowsVTOL = false;
                    float maxL = 0f, maxW = 0f, maxFixedH = 0f;

                    if (nativeArr != null)
                    {
                        for (int n = 0; n < nativeArr.Length; n++)
                        {
                            AddDefaultAircraft(nativeArr[n]);
                        }
                    }

                    if (!string.IsNullOrEmpty(def.jsonKey) && pendingByUnit.TryGetValue(def.jsonKey, out List<(string HangarName, AircraftDefinition Aircraft)> pendingForUnit))
                    {
                        string cleanHangarName = CleanHangarName(hangar.name);
                        for (int p = 0; p < pendingForUnit.Count; p++)
                        {
                            if (string.Equals(pendingForUnit[p].HangarName, cleanHangarName, StringComparison.OrdinalIgnoreCase))
                            {
                                AddDefaultAircraft(pendingForUnit[p].Aircraft);
                            }
                        }
                    }

                    void AddDefaultAircraft(AircraftDefinition nad)
                    {
                        if (nad == null || !nativeSet.Add(nad)) return;

                        if (nad.length > maxL) maxL = nad.length;
                        if (nad.width > maxW) maxW = nad.width;

                        if (nad.aircraftParameters != null && nad.aircraftParameters.verticalLanding)
                        {
                            allowsVTOL = true;
                        }
                        else
                        {
                            allowsFixed = true;
                            unitHasFixed = true;
                            if (nad.height > maxFixedH) maxFixedH = nad.height;
                        }
                    }

                    if (isShip && isElevator && TryMeasureElevatorPlatform(doors, root, spawnXf, out float elevL, out float elevW))
                    {
                        maxL = elevL;
                        maxW = elevW;
                    }

                    bool isHelipad = !isElevator && !hasDoors && !allowsFixed &&
                                     (allowsVTOL || MatchesVerticalLandingPoint(prefabAirbase, spawnXf.position) || (prefabAirbase != null && !hasRunways));

                    unitLocs[h] = new Location
                    {
                        Path = GetRelativePath(hangar.transform, root),
                        LocalPos = localPos,
                        IsShip = isShip,
                        IsVanillaUnit = isVanillaUnit,
                        IsElevator = isElevator,
                        HasDoors = hasDoors,
                        IsHelipad = isHelipad,
                        AllowsFixed = allowsFixed,
                        AllowsVTOL = allowsVTOL || isHelipad,
                        DimLength = maxL,
                        DimWidth = maxW,
                        MaxFixedHeight = maxFixedH,
                        NativeSet = nativeSet
                    };
                }

                if (unitLocs.Length > 1)
                {
                    Array.Sort(unitLocs, (a, b) =>
                        Mathf.Abs(a.LocalPos.z - b.LocalPos.z) > 1f
                            ? b.LocalPos.z.CompareTo(a.LocalPos.z)
                            : a.LocalPos.x.CompareTo(b.LocalPos.x));
                }

                totals.Clear();
                indices.Clear();

                for (int h = 0; h < unitLocs.Length; h++)
                {
                    Location loc = unitLocs[h];
                    bool vtolDedicated = unitHasFixed && !loc.AllowsFixed && loc.AllowsVTOL;

                    string kind = loc.IsElevator ? (vtolDedicated ? "VTOL Elevator" : "Elevator")
                                : loc.IsHelipad ? "Helipad"
                                : !loc.HasDoors ? (isShip ? "Deckspawn" : "Pad")
                                : (vtolDedicated ? "VTOL Hangar" : "Hangar");

                    if (unitLocs.Length > 1 && maxAbsZ > 0.5f)
                    {
                        float nz = loc.LocalPos.z / maxAbsZ;
                        loc.BaseLabel = (nz > 0.25f ? "Bow " : nz < -0.25f ? "Aft " : "Mid ") + kind;
                    }
                    else
                    {
                        loc.BaseLabel = kind;
                    }

                    totals.TryGetValue(loc.BaseLabel, out int count);
                    totals[loc.BaseLabel] = count + 1;
                }

                for (int h = 0; h < unitLocs.Length; h++)
                {
                    Location loc = unitLocs[h];
                    string label = loc.BaseLabel;
                    if (totals[label] > 1)
                    {
                        indices.TryGetValue(label, out int idx);
                        indices[label] = ++idx;
                        label = $"{label} {idx}";
                    }

                    string dimSuffix = loc.DimLength > 0.1f && loc.DimWidth > 0.1f
                        ? $" ({FormatDimensions(loc.DimLength, loc.DimWidth)})"
                        : string.Empty;

                    loc.SectionHeadline = SanitizeKey($"{prefix} - {unitTitle} - {label}{dimSuffix}");
                    dest.Add(loc);
                }

                locationsByUnit[def] = unitLocs;
            }
        }

        private static bool TryMeasureElevatorPlatform(HangarDoor[] doors, Transform shipRoot, Transform spawnXf, out float length, out float width)
        {
            length = 0f;
            width = 0f;
            if (doors == null || doors.Length == 0) return false;

            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            if (!TryPass(1) && !TryPass(2) && !TryPass(3)) return false;

            Vector3 localFwd = shipRoot.InverseTransformDirection(spawnXf.forward);
            bool foreAft = Mathf.Abs(localFwd.z) >= Mathf.Abs(localFwd.x);
            float extentZ = max.z - min.z;
            float extentX = max.x - min.x;
            length = foreAft ? extentZ : extentX;
            width = foreAft ? extentX : extentZ;
            return length > 1f && width > 1f;

            bool TryPass(int pass)
            {
                for (int i = 0; i < doors.Length; i++)
                {
                    HangarDoor d = doors[i];
                    if (d == null) continue;

                    if (pass == 1 && d.animatedPhysicsSurface != null)
                    {
                        if (!EncapsulateHierarchy(d.animatedPhysicsSurface.transform, shipRoot, ref min, ref max) && d.transform != null)
                        {
                            EncapsulateHierarchy(d.transform, shipRoot, ref min, ref max);
                        }
                    }
                    else if (pass == 2 && d.transform != null && Mathf.Abs(d.openPos.y) > 0.25f && d.openAngle.sqrMagnitude < 1f)
                    {
                        EncapsulateHierarchy(d.transform, shipRoot, ref min, ref max);
                    }
                    else if (pass == 3 && d.transform != null)
                    {
                        EncapsulateHierarchy(d.transform, shipRoot, ref min, ref max);
                    }
                }
                return (max.x - min.x) > 1f && (max.z - min.z) > 1f;
            }
        }

        private static bool EncapsulateHierarchy(Transform target, Transform root, ref Vector3 min, ref Vector3 max)
        {
            Vector3 cMin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 cMax = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            bool found = false;

            Collider[] colliders = target.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider col = colliders[i];
                if (col == null || col.isTrigger) continue;

                if (col is BoxCollider box)
                {
                    EncapsulateLocalBox(box.transform, root, box.center, box.size, ref cMin, ref cMax);
                    found = true;
                }
                else if (col is MeshCollider meshCol && meshCol.sharedMesh != null)
                {
                    Bounds b = meshCol.sharedMesh.bounds;
                    EncapsulateLocalBox(meshCol.transform, root, b.center, b.size, ref cMin, ref cMax);
                    found = true;
                }
            }

            if (!found || (cMax.x - cMin.x) <= 1f || (cMax.z - cMin.z) <= 1f)
            {
                found = false;
                MeshFilter[] filters = target.GetComponentsInChildren<MeshFilter>(true);
                for (int i = 0; i < filters.Length; i++)
                {
                    MeshFilter mf = filters[i];
                    if (mf != null && mf.sharedMesh != null)
                    {
                        Bounds b = mf.sharedMesh.bounds;
                        EncapsulateLocalBox(mf.transform, root, b.center, b.size, ref cMin, ref cMax);
                        found = true;
                    }
                }
            }

            if (!found || (cMax.x - cMin.x) <= 1f || (cMax.z - cMin.z) <= 1f) return false;
            min = Vector3.Min(min, cMin);
            max = Vector3.Max(max, cMax);
            return true;
        }

        private static void EncapsulateLocalBox(Transform localXf, Transform root, Vector3 center, Vector3 size, ref Vector3 min, ref Vector3 max)
        {
            Vector3 ext = size * 0.5f;
            for (int ix = -1; ix <= 1; ix += 2)
            {
                for (int iy = -1; iy <= 1; iy += 2)
                {
                    for (int iz = -1; iz <= 1; iz += 2)
                    {
                        Vector3 p = root.InverseTransformPoint(localXf.TransformPoint(center + new Vector3(ext.x * ix, ext.y * iy, ext.z * iz)));
                        if (p.x < min.x) min.x = p.x;
                        if (p.y < min.y) min.y = p.y;
                        if (p.z < min.z) min.z = p.z;
                        if (p.x > max.x) max.x = p.x;
                        if (p.y > max.y) max.y = p.y;
                        if (p.z > max.z) max.z = p.z;
                    }
                }
            }
        }

        private static string FormatDimensions(float length, float width) => $"{length:F1}m x {width:F1}m";

        private static bool MatchesVerticalLandingPoint(Airbase airbase, Vector3 worldPos)
        {
            if (airbase == null || airbase.verticalLandingPoints == null) return false;
            Airbase.VerticalLandingPoint[] pts = airbase.verticalLandingPoints;
            for (int i = 0; i < pts.Length; i++)
            {
                if (pts[i] != null && pts[i].point != null && FastMath.InRange(pts[i].point.position, worldPos, pts[i].size))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsDefaultAllowed(AircraftItem ac, Location loc)
        {
            if (loc.NativeSet.Contains(ac.Def)) return true;
            if (ac.IsVanilla || ac.IsSpecial) return false;
            if (loc.IsShip && !loc.IsVanillaUnit) return false;

            bool fitsFootprint = (loc.DimLength <= 0f || ac.Def.length <= loc.DimLength * EnvelopeTolerance) &&
                                 (loc.DimWidth <= 0f || ac.Def.width <= loc.DimWidth * EnvelopeTolerance);

            if (loc.IsHelipad) return ac.IsVTOL && (!loc.IsShip || fitsFootprint);
            if (ac.IsVTOL) return loc.AllowsVTOL && fitsFootprint;
            return loc.AllowsFixed && fitsFootprint && (loc.MaxFixedHeight <= 0f || ac.Def.height <= loc.MaxFixedHeight * EnvelopeTolerance);
        }

        private static Slot GetSlot(Hangar hangar)
        {
            if (slots.TryGetValue(hangar, out Slot slot)) return slot;

            Unit unit = hangar.attachedUnit;
            bool nonStandard = SpawnDirectorPlugin.IsNonStandardHangar(hangar, unit);
            slot = new Slot { NonStandard = nonStandard };

            if (!nonStandard)
            {
                Location loc = ResolveLocation(hangar, unit);
                if (loc != null)
                {
                    slot.Location = loc;
                    slot.IsShip = loc.IsShip;
                    slot.IsHelipad = loc.IsHelipad;
                }
                else
                {
                    slot.NativeMask = new bool[Aircraft.Length];
                    AircraftDefinition[] nativeArr = availableAircraftRef(hangar);
                    bool allowsFixed = false;
                    bool allowsVTOL = false;

                    if (nativeArr != null)
                    {
                        for (int i = 0; i < nativeArr.Length; i++)
                        {
                            AircraftDefinition nad = nativeArr[i];
                            if (nad == null) continue;
                            if (nad.aircraftParameters != null && nad.aircraftParameters.verticalLanding) allowsVTOL = true;
                            else allowsFixed = true;

                            if (AircraftByDef.TryGetValue(nad, out AircraftItem item))
                            {
                                slot.NativeMask[item.Id] = true;
                            }
                        }
                    }

                    HangarDoor[] doors = doorsRef(hangar);
                    slot.IsShip = unit is Ship;
                    slot.IsHelipad = !elevatorRef(hangar) && (doors == null || doors.Length == 0) && !allowsFixed && allowsVTOL;
                }
            }

            slots.Add(hangar, slot);
            return slot;
        }

        private static Location ResolveLocation(Hangar hangar, Unit unit)
        {
            if (unit == null || unit.definition == null) return null;
            if (!locationsByUnit.TryGetValue(unit.definition, out Location[] locs) || locs.Length == 0) return null;
            if (locs.Length == 1) return locs[0];

            string relPath = GetRelativePath(hangar.transform, unit.transform);
            for (int i = 0; i < locs.Length; i++)
            {
                if (string.Equals(locs[i].Path, relPath, StringComparison.Ordinal)) return locs[i];
            }

            Transform spawnXf = hangar.GetSpawnTransform() != null ? hangar.GetSpawnTransform() : hangar.transform;
            Vector3 localPos = unit.transform.InverseTransformPoint(spawnXf.position);
            Location best = locs[0];
            float bestDistSq = (locs[0].LocalPos - localPos).sqrMagnitude;

            for (int i = 1; i < locs.Length; i++)
            {
                float dSq = (locs[i].LocalPos - localPos).sqrMagnitude;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = locs[i];
                }
            }
            return best;
        }

        private static bool CanSpawn(Slot slot, AircraftItem ac, FactionHQ hq)
        {
            if (!SpawnDirectorPlugin.IsFactionAllowed(ac.AllowedFaction, hq)) return false;

            Location loc = slot.Location;
            if (SpawnDirectorPlugin.StrictAuditorMode.Value)
            {
                return loc != null ? loc.PredesignatedMask[ac.Id] : slot.NativeMask[ac.Id];
            }

            if (SpawnDirectorPlugin.AllowAllEverywhere.Value) return true;
            if (slot.IsShip && SpawnDirectorPlugin.AllowShipsToSpawnAll.Value) return true;
            if (!slot.IsShip && SpawnDirectorPlugin.AllowLandBasesToSpawnAll.Value) return true;
            if (slot.IsHelipad && SpawnDirectorPlugin.AllowAllVTOLsOnHelipads.Value && ac.IsVTOL) return true;

            return loc != null ? loc.Permissions[ac.Id].Value : slot.NativeMask[ac.Id];
        }

        private static FactionHQ GetHQ(Hangar hangar)
        {
            if (hangar.attachedUnit != null && hangar.attachedUnit.NetworkHQ != null)
            {
                return hangar.attachedUnit.NetworkHQ;
            }
            return hangar.parentAirbase != null ? hangar.parentAirbase.CurrentHQ : null;
        }

        private static string GetRelativePath(Transform leaf, Transform root)
        {
            if (leaf == null || root == null || leaf == root) return leaf != null ? leaf.name : string.Empty;
            string path = leaf.name;
            for (Transform cur = leaf.parent; cur != null && cur != root; cur = cur.parent)
            {
                path = cur.name + "/" + path;
            }
            return path;
        }

        private static string SanitizeKey(string s)
        {
            return s.Replace('[', '(').Replace(']', ')').Replace('=', '-').Replace('\\', '/')
                    .Replace("'", string.Empty).Replace("\"", string.Empty).Trim();
        }

        [HarmonyPatch(typeof(Hangar), nameof(Hangar.CanSpawnAircraft), new[] { typeof(AircraftDefinition) })]
        [HarmonyPostfix]
        private static void Hangar_CanSpawnAircraft(Hangar __instance, AircraftDefinition definition, ref bool __result)
        {
            if (!SpawnDirectorPlugin.Initialized || SpawnDirectorPlugin.InMainMenu || __instance == null || definition == null) return;
            if (!__instance.Available)
            {
                __result = false;
                return;
            }

            Slot slot = GetSlot(__instance);
            if (!slot.NonStandard && !SpawnDirectorPlugin.IsNonStandard(definition) && AircraftByDef.TryGetValue(definition, out AircraftItem ac))
            {
                __result = CanSpawn(slot, ac, GetHQ(__instance));
            }
        }

        [HarmonyPatch(typeof(Hangar), nameof(Hangar.GetAvailableAircraft), new Type[0])]
        [HarmonyPostfix]
        private static void Hangar_GetAvailableAircraft(Hangar __instance, ref AircraftDefinition[] __result)
        {
            if (!SpawnDirectorPlugin.Initialized || SpawnDirectorPlugin.InMainMenu || __instance == null) return;
            if (__instance.Disabled)
            {
                __result = Array.Empty<AircraftDefinition>();
                return;
            }

            Slot slot = GetSlot(__instance);
            if (slot.NonStandard) return;

            FactionHQ hq = GetHQ(__instance);
            Faction faction = hq != null ? hq.faction : null;
            uint ver = SpawnDirectorPlugin.ConfigVersion;

            if (slot.CachedAvailable == null || slot.CachedVersion != ver || slot.CachedFaction != faction)
            {
                scratch.Clear();
                for (int i = 0; i < Aircraft.Length; i++)
                {
                    if (CanSpawn(slot, Aircraft[i], hq)) scratch.Add(Aircraft[i].Def);
                }
                slot.CachedAvailable = scratch.Count > 0 ? scratch.ToArray() : Array.Empty<AircraftDefinition>();
                slot.CachedVersion = ver;
                slot.CachedFaction = faction;
            }

            __result = slot.CachedAvailable;
        }

        [HarmonyPatch(typeof(Hangar), "SpawnAircraft", new[] { typeof(Player), typeof(AircraftDefinition), typeof(Loadout), typeof(float), typeof(LiveryKey) })]
        [HarmonyPostfix]
        private static void Hangar_SpawnAircraft(Hangar __instance, AircraftDefinition definition)
        {
            if (!SpawnDirectorPlugin.Initialized ||
                !SpawnDirectorPlugin.StrictAuditorMode.Value ||
                !SpawnDirectorPlugin.VerboseLogging.Value ||
                __instance == null || definition == null)
            {
                return;
            }

            Slot slot = GetSlot(__instance);
            if (!slot.NonStandard && !SpawnDirectorPlugin.IsNonStandard(definition))
            {
                SpawnDirectorPlugin.Log.LogInfo($"[Auditor] Spawned '{definition.unitName}' at '{slot.Location?.SectionHeadline ?? __instance.name}'.");
            }
        }
    }
}
