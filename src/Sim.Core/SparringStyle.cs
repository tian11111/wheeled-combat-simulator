using Sim.Protocol;

namespace Sim.Core;

/// <summary>
/// 纯 C# 内置陪练风格参数包（零 IO、零引擎依赖、完全确定性）。
/// <see cref="Default"/> 对应既有 <c>builtin</c> FSM，并在 <see cref="FsmController"/>
/// 中走零改写短路路径，保证 <c>builtin</c> 不改变任何浮点运算或 RNG 消费。
/// </summary>
public sealed record SparringStyle
{
    public string Id { get; init; } = VehicleControllers.BuiltIn;

    public bool IsDefault { get; init; } = true;

    public double ScanW { get; init; } = 2.0;

    public double ScanPollSeconds { get; init; } = 0.20;

    public double ClassifySeconds { get; init; } = 0.50;

    public bool PreferOpponent { get; init; }

    public bool PreferBuff { get; init; }

    public bool HoldCenter { get; init; }

    /// <summary>台沿主动退避安全留白（m）；0 表示沿用默认行为。</summary>
    public double EdgeSafeMargin { get; init; }

    public double AttackSpeed { get; init; } = 1.25;

    public double AttackTurnW { get; init; } = 2.5;

    public double AttackTimeoutSeconds { get; init; } = 5.0;

    public double ScoreSpeed { get; init; } = 0.90;

    public double ScoreEdgeSpeed { get; init; } = 0.35;

    public double ScoreTurnW { get; init; } = 2.0;

    public double EvadeSpeed { get; init; } = 0.90;

    /// <summary>仅在展演清块后非默认接管模式下启用：攻势与绕行避让台上减益块（默认 false，不影响既有预设与回放）。</summary>
    public bool AvoidDebuffInAttack { get; init; }

    /// <summary>默认内置 FSM（短路路径，逐位不变）。</summary>
    public static SparringStyle Default { get; } = new();

    /// <summary>激进推人：优先追击与强推对手，近身压迫到台沿。</summary>
    public static SparringStyle Aggressor { get; } = new()
    {
        Id = VehicleControllers.Aggressor,
        IsDefault = false,
        ScanW = 2.6,
        ScanPollSeconds = 0.10,
        ClassifySeconds = 0.25,
        PreferOpponent = true,
        PreferBuff = false,
        HoldCenter = false,
        EdgeSafeMargin = 0.14,
        AttackSpeed = 1.50,
        AttackTurnW = 3.2,
        AttackTimeoutSeconds = 8.5,
        ScoreSpeed = 1.05,
        ScoreEdgeSpeed = 0.50,
        ScoreTurnW = 2.4,
        EvadeSpeed = 1.05,
    };

    /// <summary>极速清块：优先并高速推离增益块，避开与对手的无效顶牛。</summary>
    public static SparringStyle Rusher { get; } = new()
    {
        Id = VehicleControllers.Rusher,
        IsDefault = false,
        ScanW = 3.0,
        ScanPollSeconds = 0.08,
        ClassifySeconds = 0.15,
        PreferOpponent = false,
        PreferBuff = true,
        HoldCenter = false,
        EdgeSafeMargin = 0.20,
        AttackSpeed = 1.15,
        AttackTurnW = 2.5,
        AttackTimeoutSeconds = 2.5,
        ScoreSpeed = 1.35,
        ScoreEdgeSpeed = 0.65,
        ScoreTurnW = 2.8,
        EvadeSpeed = 1.20,
    };

    /// <summary>稳健守台：高台沿安全留白、倾向守住台心并谨慎清近身增益块。</summary>
    public static SparringStyle Guardian { get; } = new()
    {
        Id = VehicleControllers.Guardian,
        IsDefault = false,
        ScanW = 1.7,
        ScanPollSeconds = 0.18,
        ClassifySeconds = 0.40,
        PreferOpponent = false,
        PreferBuff = false,
        HoldCenter = true,
        EdgeSafeMargin = 0.42,
        AttackSpeed = 1.00,
        AttackTurnW = 2.2,
        AttackTimeoutSeconds = 3.5,
        ScoreSpeed = 0.72,
        ScoreEdgeSpeed = 0.30,
        ScoreTurnW = 2.0,
        EvadeSpeed = 0.80,
    };

    public static SparringStyle ForController(string? controller) => controller switch
    {
        VehicleControllers.Aggressor => Aggressor,
        VehicleControllers.Rusher => Rusher,
        VehicleControllers.Guardian => Guardian,
        _ => Default,
    };
}
