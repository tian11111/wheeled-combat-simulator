using Sim.Core;
using Sim.Protocol;

namespace Sim.Mujoco;

/// <summary>Host injection point for explicitly selected MuJoCo scenarios.</summary>
public sealed class MujocoPhysicsBackendFactory : IPhysicsBackendFactory
{
    private readonly double _inPlaceTurnCompensation;

    /// <summary>
    /// 可选注入原地转向补偿系数; null 用生产默认值
    /// (MujocoPhysicsBackend.DefaultInPlaceTurnCompensation)。候选对照测试各自
    /// 持有 factory 注入自己的取值, 不再改进程级静态状态。
    /// </summary>
    public MujocoPhysicsBackendFactory(double? inPlaceTurnCompensation = null)
    {
        _inPlaceTurnCompensation = inPlaceTurnCompensation
            ?? MujocoPhysicsBackend.DefaultInPlaceTurnCompensation;
    }

    public static MujocoPhysicsBackendFactory Instance { get; } = new();

    public IPhysicsBackend Create(PhysicsBackendContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Scenario.Physics?.Backend != PhysicsSpec.Mujoco)
        {
            throw new ArgumentException("The MuJoCo factory requires physics.backend='mujoco'.", nameof(context));
        }
        var wheelContact = ResolveWheelContact(context);
        return new MujocoPhysicsBackend(context, _inPlaceTurnCompensation, wheelContact: wheelContact);
    }

    internal static WheelContactOptions ResolveWheelContact(PhysicsBackendContext context)
    {
        var physics = context.Scenario.Physics;
        if (physics is null || (physics.WheelSlideFrictionScale is null && physics.WheelLateralFrictionScale is null))
        {
            return default;
        }

        // 碰撞包角色走 v2 口径的轮-地接触(各向异性侧向摩擦), 故 DR 的侧向缩放对其同样生效。
        var isV2 = MujocoModel.IsV2(context) || MujocoModel.HasAnyCollisionPack(context);
        var slideScale = physics.WheelSlideFrictionScale;
        var latScale = isV2 ? physics.WheelLateralFrictionScale : null;

        var condim = slideScale is not null ? 3 : 0;
        var baseSlide = isV2 ? WheelContactOptions.DefaultV2LongSlide : WheelContactOptions.DefaultV1Slide;
        var slide = slideScale is { } s ? baseSlide * s : 0.0;
        var lateralSlide = latScale is { } l ? WheelContactOptions.DefaultV2LateralSlide * l : 0.0;

        return new WheelContactOptions
        {
            Condim = condim,
            Slide = slide,
            Spin = condim != 0 ? 0.02 : 0.0,
            Roll = condim != 0 ? 0.002 : 0.0,
            LateralSlide = lateralSlide,
        };
    }
}
