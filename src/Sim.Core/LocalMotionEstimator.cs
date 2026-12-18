using Sim.Protocol;

namespace Sim.Core;

/// <summary>
/// Deterministic relative wheel-odometry and optional IMU gyro estimator.
/// Always anchored at (0, 0, 0) on spawn and every ResetRobot; never leaks world pose.
/// Uses isolated DeterministicRandom.LocalMotionRandom draws (never touches Mulberry32).
/// </summary>
internal sealed class LocalMotionRuntime
{
    private readonly long _seed;
    private readonly bool _isUs;
    private readonly string _mode;
    private readonly double _vNoiseStd;
    private readonly double _wNoiseStd;
    private readonly double _slipFactor;
    private readonly double _gyroNoiseStd;
    private readonly double _gyroBiasMax;

    private double _prevX;
    private double _prevY;
    private double _prevTh;
    private double _odomX;
    private double _odomY;
    private double _odomTh;
    private double _vx;
    private double _wz;
    private double _gyroBias;
    private double _gyroZ;
    private double _yawDelta;
    private long _resetCount;

    public bool HasImu => string.Equals(_mode, LocalMotionModes.WheelOdomImu, StringComparison.Ordinal);

    public LocalMotionRuntime(long seed, bool isUs, LocalMotionSpec spec, RobotRuntime initialRobot)
    {
        _seed = seed;
        _isUs = isUs;
        _mode = spec.Mode;
        _vNoiseStd = spec.VelocityNoiseStd ?? 0.03;
        _wNoiseStd = spec.YawRateNoiseStd ?? 0.08;
        _slipFactor = spec.SlipFactor ?? 0.35;
        _gyroNoiseStd = spec.GyroNoiseStd ?? 0.015;
        _gyroBiasMax = spec.GyroBiasMaxRadPerSec ?? 0.008;
        Reset(initialRobot);
    }

    public void Reset(RobotRuntime robot)
    {
        _prevX = robot.X;
        _prevY = robot.Y;
        _prevTh = robot.Th;
        _odomX = 0;
        _odomY = 0;
        _odomTh = 0;
        _vx = 0;
        _wz = 0;
        _yawDelta = 0;
        _gyroZ = 0;
        _resetCount++;
        var u = DeterministicRandom.LocalMotionRandom(_seed, _isUs, _resetCount, "gyro_bias");
        _gyroBias = (u * 2.0 - 1.0) * _gyroBiasMax;
    }

    public void Update(long stepIndex, double dt, RobotRuntime robot)
    {
        if (dt <= 1e-9)
        {
            return;
        }
        var dx = robot.X - _prevX;
        var dy = robot.Y - _prevY;
        var dth = Js.Norm(robot.Th - _prevTh);

        var midTh = _prevTh + dth * 0.5;
        var cos = Math.Cos(midTh);
        var sin = Math.Sin(midTh);
        var trueVx = (dx * cos + dy * sin) / dt;
        var trueVy = (-dx * sin + dy * cos) / dt;
        var trueWz = dth / dt;

        // Wheel slip: under stall, high lateral slip, or fast skid-steer turning, wheel encoders
        // drift toward commanded speed instead of true ground displacement.
        var slipBlend = 0.0;
        if (robot.IsStalled)
        {
            slipBlend = _slipFactor;
        }
        else if (Math.Abs(trueVy) > 0.08 || Math.Abs(trueWz) > 1.2)
        {
            slipBlend = _slipFactor * 0.5;
        }

        var vNoisy = trueVx * (1.0 - slipBlend) + robot.CmdV * slipBlend
            + Gaussian(stepIndex, "vx1", "vx2") * _vNoiseStd;
        var wNoisy = trueWz * (1.0 - slipBlend * 0.5) + robot.CmdW * (slipBlend * 0.5)
            + Gaussian(stepIndex, "wz1", "wz2") * _wNoiseStd;

        _vx = vNoisy;
        _wz = wNoisy;
        _odomTh = Js.Norm(_odomTh + _wz * dt);
        _odomX += _vx * Math.Cos(_odomTh) * dt;
        _odomY += _vx * Math.Sin(_odomTh) * dt;

        if (HasImu)
        {
            _gyroZ = trueWz + _gyroBias + Gaussian(stepIndex, "gz1", "gz2") * _gyroNoiseStd;
            _yawDelta = Js.Norm(_yawDelta + _gyroZ * dt);
        }

        _prevX = robot.X;
        _prevY = robot.Y;
        _prevTh = robot.Th;
    }

    public LocalMotionView BuildView() => new()
    {
        Mode = _mode,
        Vx = Math.Round(_vx, 4),
        Wz = Math.Round(_wz, 4),
        OdomX = Math.Round(_odomX, 4),
        OdomY = Math.Round(_odomY, 4),
        OdomTh = Math.Round(_odomTh, 4),
        GyroZ = HasImu ? Math.Round(_gyroZ, 4) : null,
        YawDelta = HasImu ? Math.Round(_yawDelta, 4) : null,
    };

    private double Gaussian(long stepIndex, string tag1, string tag2)
        => DeterministicRandom.NextGaussian(
            DeterministicRandom.LocalMotionRandom(_seed, _isUs, stepIndex, tag1),
            DeterministicRandom.LocalMotionRandom(_seed, _isUs, stepIndex, tag2));
}
