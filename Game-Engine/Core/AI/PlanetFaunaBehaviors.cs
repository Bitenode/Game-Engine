#nullable enable
using System;
using System.Collections.Generic;
using SN = System.Numerics;

namespace Game_Engine.Core.AI;

/// <summary>
/// Behavioral archetypes for planetary fauna driven by <see cref="BehaviorTree"/>.
/// </summary>
public enum FaunaArchetype
{
    HerbivoreHerd = 0,
    Predator = 1,
    Aquatic = 2,
    Nocturnal = 3
}

/// <summary>
/// Standard <see cref="Blackboard"/> key names used by <see cref="PlanetFaunaBehaviors"/>.
/// </summary>
public static class FaunaBlackboardKeys
{
    public const string SelfPosition = "SelfPosition";
    public const string ThreatPosition = "ThreatPosition";
    public const string ThreatDistance = "ThreatDistance";
    public const string HerdCenter = "HerdCenter";
    public const string WaterPosition = "WaterPosition";
    public const string ShelterPosition = "ShelterPosition";
    public const string TimeOfDay01 = "TimeOfDay01";
    public const string IsNight = "IsNight";
    public const string Hunger01 = "Hunger01";
    public const string Stamina01 = "Stamina01";
    public const string CurrentAction = "CurrentAction";
    public const string MoveTarget = "MoveTarget";
    public const string DesiredSpeedScale = "DesiredSpeedScale";

    // Optional tuning / auxiliary keys
    public const string SurfaceUp = "SurfaceUp";
    public const string PreyPosition = "PreyPosition";
    public const string PreyDistance = "PreyDistance";
    public const string FleeRadius = "FleeRadius";
    public const string ChaseRadius = "ChaseRadius";
    public const string HerdCohesionRadius = "HerdCohesionRadius";
    public const string Thirst01 = "Thirst01";
    public const string WanderSeed = "WanderSeed";
}

/// <summary>
/// Canonical action labels written to <see cref="FaunaBlackboardKeys.CurrentAction"/>.
/// </summary>
public static class FaunaActions
{
    public const string Flee = "Flee";
    public const string SeekWater = "SeekWater";
    public const string SeekShelter = "SeekShelter";
    public const string Rest = "Rest";
    public const string HerdCohesion = "HerdCohesion";
    public const string Graze = "Graze";
    public const string Chase = "Chase";
    public const string Patrol = "Patrol";
    public const string SwimPatrol = "SwimPatrol";
    public const string Forage = "Forage";
}

/// <summary>
/// Factory for reusable planetary fauna <see cref="BehaviorTree"/> graphs and archetype resolution.
/// </summary>
public static class PlanetFaunaBehaviors
{
    const float DefaultHerbivoreFleeRadius = 18f;
    const float DefaultAquaticFleeRadius = 20f;
    const float DefaultNocturnalFleeRadius = 16f;
    const float DefaultPredatorChaseRadius = 22f;
    const float DefaultHerdCohesionRadius = 14f;
    const float DefaultShelterArrivalRadius = 3.5f;
    const float DefaultAquaticRoamRadius = 28f;
    const float DefaultThirstThreshold = 0.65f;
    const float DefaultLowStaminaThreshold = 0.20f;

    /// <summary>
    /// Resolve a fauna archetype from authored data only. <paramref name="archetypeSetting"/> is the per-species
    /// setting on the fauna layer and must be an exact <see cref="FaunaArchetype"/> name; never pass a species name.
    /// </summary>
    public static FaunaArchetype ResolveArchetype(bool isAquatic, string? archetypeSetting)
        => ResolveArchetype(isAquatic, archetypeSetting, explicitOverride: null, isDiurnal: true, hasCombatAttack: false);

    /// <summary>Parse an authored archetype setting. "", "Auto" and unknown values return null.</summary>
    public static FaunaArchetype? ParseArchetype(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting)) return null;
        string s = setting.Trim();
        foreach (var a in s_archetypes)
            if (string.Equals(a.ToString(), s, StringComparison.OrdinalIgnoreCase)) return a;
        return null;
    }

    static readonly FaunaArchetype[] s_archetypes = Enum.GetValues<FaunaArchetype>();

    /// <summary>
    /// Extended archetype resolver. An override or authored setting wins; otherwise creatures that can attack
    /// are predators (in water too), swimmers are aquatic, and non-diurnal creatures are nocturnal.
    /// </summary>
    public static FaunaArchetype ResolveArchetype(
        bool isAquatic,
        string? archetypeSetting,
        FaunaArchetype? explicitOverride,
        bool isDiurnal = true,
        bool hasCombatAttack = false)
    {
        var chosen = explicitOverride ?? ParseArchetype(archetypeSetting);
        if (chosen.HasValue)
            return chosen.Value;

        if (hasCombatAttack)
            return FaunaArchetype.Predator;
        if (isAquatic)
            return FaunaArchetype.Aquatic;
        if (!isDiurnal)
            return FaunaArchetype.Nocturnal;
        return FaunaArchetype.HerbivoreHerd;
    }

    /// <summary>Build a fresh composable <see cref="BehaviorTree"/> for the requested archetype.</summary>
    public static BehaviorTree BuildTree(FaunaArchetype archetype) => archetype switch
    {
        FaunaArchetype.Predator => BuildPredatorTree(),
        FaunaArchetype.Aquatic => BuildAquaticTree(),
        FaunaArchetype.Nocturnal => BuildNocturnalTree(),
        _ => BuildHerbivoreHerdTree(),
    };

    // ── HerbivoreHerd ──
    // Flee threat -> Seek water if thirsty & water known -> Rest/shelter at night -> Herd cohesion -> Graze / wander
    static BehaviorTree BuildHerbivoreHerdTree()
    {
        return BehaviorTree.Selector(
            "HerbivoreHerd",
            MakeSequence(
                "FleeThreat",
                new ConditionNode("HasCloseThreat", bb => HasThreatWithin(bb, DefaultHerbivoreFleeRadius)),
                new ActionNode("DoFlee", (bb, _) => ExecuteFlee(bb, fleeDistance: 20f, speedScale: 1.65f))),

            MakeSequence(
                "SeekWater",
                new ConditionNode("NeedsWater", bb =>
                    bb.Has(FaunaBlackboardKeys.WaterPosition)
                    && (bb.GetFloat(FaunaBlackboardKeys.Thirst01, bb.GetFloat(FaunaBlackboardKeys.Hunger01, 0f)) >= DefaultThirstThreshold)),
                new ActionNode("MoveToWater", (bb, _) =>
                {
                    bb.Set(FaunaBlackboardKeys.CurrentAction, FaunaActions.SeekWater);
                    bb.Set(FaunaBlackboardKeys.MoveTarget, bb.GetVector3(FaunaBlackboardKeys.WaterPosition));
                    bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, 1.0f);
                    return BTStatus.Success;
                })),

            MakeSequence(
                "NightRestOrShelter",
                new ConditionNode("IsNightTime", IsNight),
                new ActionNode("ShelterOrRest", (bb, _) => ExecuteShelterOrRest(bb, speedScale: 0.75f))),

            MakeSequence(
                "HerdCohesion",
                new ConditionNode("FarFromHerd", bb =>
                {
                    if (!bb.Has(FaunaBlackboardKeys.HerdCenter)) return false;
                    float radius = bb.GetFloat(FaunaBlackboardKeys.HerdCohesionRadius, DefaultHerdCohesionRadius);
                    var self = bb.GetVector3(FaunaBlackboardKeys.SelfPosition);
                    var herd = bb.GetVector3(FaunaBlackboardKeys.HerdCenter);
                    return SN.Vector3.DistanceSquared(self, herd) > radius * radius;
                }),
                new ActionNode("MoveToHerd", (bb, _) =>
                {
                    bb.Set(FaunaBlackboardKeys.CurrentAction, FaunaActions.HerdCohesion);
                    bb.Set(FaunaBlackboardKeys.MoveTarget, bb.GetVector3(FaunaBlackboardKeys.HerdCenter));
                    bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, 1.1f);
                    return BTStatus.Success;
                })),

            new ActionNode("Graze", (bb, dt) => ExecuteRoam(bb, dt, FaunaActions.Graze, roamRadius: 10f, speedScale: 0.55f)));
    }

    // ── Predator ──
    // Rest when stamina low -> Chase prey/target if in range -> Patrol/stalk territory
    static BehaviorTree BuildPredatorTree()
    {
        return BehaviorTree.Selector(
            "Predator",
            MakeSequence(
                "RestLowStamina",
                new ConditionNode("LowStamina", bb =>
                    bb.Has(FaunaBlackboardKeys.Stamina01)
                    && bb.GetFloat(FaunaBlackboardKeys.Stamina01, 1f) < DefaultLowStaminaThreshold),
                new ActionNode("DoRest", (bb, _) =>
                {
                    bb.Set(FaunaBlackboardKeys.CurrentAction, FaunaActions.Rest);
                    bb.Set(FaunaBlackboardKeys.MoveTarget, bb.GetVector3(FaunaBlackboardKeys.SelfPosition));
                    bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, 0f);
                    return BTStatus.Success;
                })),

            MakeSequence(
                "ChasePrey",
                new ConditionNode("TargetInRange", bb => TryGetPredatorTarget(bb, out _, out _)),
                new ActionNode("DoChase", (bb, _) =>
                {
                    TryGetPredatorTarget(bb, out var targetPos, out _);
                    bb.Set(FaunaBlackboardKeys.CurrentAction, FaunaActions.Chase);
                    bb.Set(FaunaBlackboardKeys.MoveTarget, targetPos);
                    bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, 1.55f);
                    return BTStatus.Success;
                })),

            new ActionNode("Patrol", (bb, dt) => ExecuteRoam(bb, dt, FaunaActions.Patrol, roamRadius: 18f, speedScale: 0.90f)));
    }

    // ── Aquatic ──
    // Flee threat deeper into water -> Return to water if outside roam band -> Swim patrol
    static BehaviorTree BuildAquaticTree()
    {
        return BehaviorTree.Selector(
            "Aquatic",
            MakeSequence(
                "FleeDeepWater",
                new ConditionNode("HasCloseThreat", bb => HasThreatWithin(bb, DefaultAquaticFleeRadius)),
                new ActionNode("DoAquaticFlee", (bb, _) =>
                {
                    var self = bb.GetVector3(FaunaBlackboardKeys.SelfPosition);
                    var threat = bb.GetVector3(FaunaBlackboardKeys.ThreatPosition);
                    var up = GetSurfaceUp(bb);
                    var away = ProjectTangent(self - threat, up);
                    if (bb.Has(FaunaBlackboardKeys.WaterPosition))
                    {
                        var toWater = ProjectTangent(bb.GetVector3(FaunaBlackboardKeys.WaterPosition) - self, up);
                        if (toWater.LengthSquared() > 1e-6f)
                            away = NormalizeTangent(away * 0.7f + toWater * 0.3f, up);
                    }
                    bb.Set(FaunaBlackboardKeys.CurrentAction, FaunaActions.Flee);
                    bb.Set(FaunaBlackboardKeys.MoveTarget, self + away * 24f);
                    bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, 1.75f);
                    return BTStatus.Success;
                })),

            MakeSequence(
                "StayInWater",
                new ConditionNode("FarFromWater", bb =>
                {
                    if (!bb.Has(FaunaBlackboardKeys.WaterPosition)) return false;
                    var self = bb.GetVector3(FaunaBlackboardKeys.SelfPosition);
                    var water = bb.GetVector3(FaunaBlackboardKeys.WaterPosition);
                    return SN.Vector3.DistanceSquared(self, water) > DefaultAquaticRoamRadius * DefaultAquaticRoamRadius;
                }),
                new ActionNode("ReturnToWater", (bb, _) =>
                {
                    bb.Set(FaunaBlackboardKeys.CurrentAction, FaunaActions.SeekWater);
                    bb.Set(FaunaBlackboardKeys.MoveTarget, bb.GetVector3(FaunaBlackboardKeys.WaterPosition));
                    bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, 1.15f);
                    return BTStatus.Success;
                })),

            new ActionNode("SwimPatrol", (bb, dt) => ExecuteRoam(bb, dt, FaunaActions.SwimPatrol, roamRadius: 16f, speedScale: 0.85f, preferWaterAnchor: true)));
    }

    // ── Nocturnal ──
    // Flee threat -> Seek shelter/rest during daytime -> Active forage/prowl at night
    static BehaviorTree BuildNocturnalTree()
    {
        return BehaviorTree.Selector(
            "Nocturnal",
            MakeSequence(
                "FleeThreat",
                new ConditionNode("HasCloseThreat", bb => HasThreatWithin(bb, DefaultNocturnalFleeRadius)),
                new ActionNode("DoFlee", (bb, _) => ExecuteFlee(bb, fleeDistance: 18f, speedScale: 1.60f))),

            MakeSequence(
                "DaytimeShelter",
                new ConditionNode("IsDayTime", bb => !IsNight(bb)),
                new ActionNode("SeekDayShelter", (bb, _) => ExecuteShelterOrRest(bb, speedScale: 0.85f))),

            new ActionNode("NightForage", (bb, dt) => ExecuteRoam(bb, dt, FaunaActions.Forage, roamRadius: 16f, speedScale: 1.15f)));
    }

    // ── Shared helpers ──

    static SequenceNode MakeSequence(string name, params BTNode[] children)
    {
        var seq = new SequenceNode { Name = name };
        seq.Children.AddRange(children);
        return seq;
    }

    static bool HasThreatWithin(Blackboard bb, float defaultRadius)
    {
        float radius = bb.GetFloat(FaunaBlackboardKeys.FleeRadius, defaultRadius);
        if (bb.Has(FaunaBlackboardKeys.ThreatDistance))
        {
            float dist = bb.GetFloat(FaunaBlackboardKeys.ThreatDistance, float.PositiveInfinity);
            return dist >= 0f && dist < radius;
        }
        if (bb.Has(FaunaBlackboardKeys.ThreatPosition) && bb.Has(FaunaBlackboardKeys.SelfPosition))
        {
            float dSq = SN.Vector3.DistanceSquared(
                bb.GetVector3(FaunaBlackboardKeys.SelfPosition),
                bb.GetVector3(FaunaBlackboardKeys.ThreatPosition));
            return dSq < radius * radius;
        }
        return false;
    }

    static bool TryGetPredatorTarget(Blackboard bb, out SN.Vector3 targetPos, out float targetDist)
    {
        float chaseRadius = bb.GetFloat(FaunaBlackboardKeys.ChaseRadius, DefaultPredatorChaseRadius);
        var self = bb.GetVector3(FaunaBlackboardKeys.SelfPosition);

        if (bb.Has(FaunaBlackboardKeys.PreyPosition))
        {
            targetPos = bb.GetVector3(FaunaBlackboardKeys.PreyPosition);
            targetDist = bb.Has(FaunaBlackboardKeys.PreyDistance)
                ? bb.GetFloat(FaunaBlackboardKeys.PreyDistance, float.PositiveInfinity)
                : SN.Vector3.Distance(self, targetPos);
            if (targetDist >= 0f && targetDist <= chaseRadius)
                return true;
        }

        if (bb.Has(FaunaBlackboardKeys.ThreatPosition))
        {
            targetPos = bb.GetVector3(FaunaBlackboardKeys.ThreatPosition);
            targetDist = bb.Has(FaunaBlackboardKeys.ThreatDistance)
                ? bb.GetFloat(FaunaBlackboardKeys.ThreatDistance, float.PositiveInfinity)
                : SN.Vector3.Distance(self, targetPos);
            if (targetDist >= 0f && targetDist <= chaseRadius)
                return true;
        }

        targetPos = default;
        targetDist = float.PositiveInfinity;
        return false;
    }

    static bool IsNight(Blackboard bb)
    {
        if (bb.Has(FaunaBlackboardKeys.IsNight))
            return bb.GetBool(FaunaBlackboardKeys.IsNight, false);
        if (bb.Has(FaunaBlackboardKeys.TimeOfDay01))
        {
            // Matches PlanetAtmosphere: 0 = noon (cos = +1), 0.5 = midnight (cos = -1).
            float t = bb.GetFloat(FaunaBlackboardKeys.TimeOfDay01, 0f);
            return MathF.Cos(t * MathF.Tau) < -0.15f;
        }
        return false;
    }

    static BTStatus ExecuteFlee(Blackboard bb, float fleeDistance, float speedScale)
    {
        var self = bb.GetVector3(FaunaBlackboardKeys.SelfPosition);
        var threat = bb.GetVector3(FaunaBlackboardKeys.ThreatPosition);
        var up = GetSurfaceUp(bb);
        var away = ProjectTangent(self - threat, up);

        bb.Set(FaunaBlackboardKeys.CurrentAction, FaunaActions.Flee);
        bb.Set(FaunaBlackboardKeys.MoveTarget, self + away * fleeDistance);
        bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, speedScale);
        return BTStatus.Success;
    }

    static BTStatus ExecuteShelterOrRest(Blackboard bb, float speedScale)
    {
        var self = bb.GetVector3(FaunaBlackboardKeys.SelfPosition);
        if (bb.Has(FaunaBlackboardKeys.ShelterPosition))
        {
            var shelter = bb.GetVector3(FaunaBlackboardKeys.ShelterPosition);
            if (SN.Vector3.DistanceSquared(self, shelter) > DefaultShelterArrivalRadius * DefaultShelterArrivalRadius)
            {
                bb.Set(FaunaBlackboardKeys.CurrentAction, FaunaActions.SeekShelter);
                bb.Set(FaunaBlackboardKeys.MoveTarget, shelter);
                bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, speedScale);
                return BTStatus.Success;
            }
        }

        bb.Set(FaunaBlackboardKeys.CurrentAction, FaunaActions.Rest);
        bb.Set(FaunaBlackboardKeys.MoveTarget, self);
        bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, 0f);
        return BTStatus.Success;
    }

    static BTStatus ExecuteRoam(
        Blackboard bb,
        float deltaTime,
        string actionName,
        float roamRadius,
        float speedScale,
        bool preferWaterAnchor = false)
    {
        var self = bb.GetVector3(FaunaBlackboardKeys.SelfPosition);
        var up = GetSurfaceUp(bb);
        var anchor = self;
        if (preferWaterAnchor && bb.Has(FaunaBlackboardKeys.WaterPosition))
            anchor = bb.GetVector3(FaunaBlackboardKeys.WaterPosition);
        else if (bb.Has(FaunaBlackboardKeys.HerdCenter))
            anchor = bb.GetVector3(FaunaBlackboardKeys.HerdCenter);
        else if (bb.Has(FaunaBlackboardKeys.ShelterPosition))
            anchor = bb.GetVector3(FaunaBlackboardKeys.ShelterPosition);

        float phase = bb.GetFloat(FaunaBlackboardKeys.WanderSeed, 0f) + MathF.Max(0.05f, deltaTime) * 0.25f;
        if (phase > MathF.Tau) phase -= MathF.Tau;
        bb.Set(FaunaBlackboardKeys.WanderSeed, phase);

        var north = PlanetSurfaceFrame.SeedForward(up);
        var east = PlanetSurfaceFrame.NormalizeOr(SN.Vector3.Cross(north, up), SN.Vector3.UnitX);
        var offset = (north * MathF.Cos(phase) + east * MathF.Sin(phase)) * roamRadius;

        bb.Set(FaunaBlackboardKeys.CurrentAction, actionName);
        bb.Set(FaunaBlackboardKeys.MoveTarget, anchor + offset);
        bb.Set(FaunaBlackboardKeys.DesiredSpeedScale, speedScale);
        return BTStatus.Success;
    }

    static SN.Vector3 GetSurfaceUp(Blackboard bb)
    {
        if (bb.Has(FaunaBlackboardKeys.SurfaceUp))
            return PlanetSurfaceFrame.NormalizeOr(bb.GetVector3(FaunaBlackboardKeys.SurfaceUp), SN.Vector3.UnitY);
        return SN.Vector3.UnitY;
    }

    static SN.Vector3 ProjectTangent(SN.Vector3 raw, SN.Vector3 up)
    {
        if (PlanetSurfaceFrame.TryProject(raw, up, out var tangent))
            return tangent;
        return PlanetSurfaceFrame.SeedForward(up);
    }

    static SN.Vector3 NormalizeTangent(SN.Vector3 raw, SN.Vector3 up)
        => ProjectTangent(raw, up);
}
