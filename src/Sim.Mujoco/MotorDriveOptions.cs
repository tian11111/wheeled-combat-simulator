namespace Sim.Mujoco;

/// <summary>
/// 电机驱动选项(电池压降参数化接口)。**默认禁用** ——
/// <see cref="Enabled"/> = false 时 <see cref="VoltageScale"/> 恒返回 1,
/// 驱动路径与无电池模型逐位一致(验收: 默认禁用下生成的 MJCF 与常量路径同哈希)。
///
/// 启用纪律(prd R2.5): 需要真车实测的电池电压-电流曲线(空载电压 V0、内阻 R、
/// 堵转电流 I_stall), 三个参数全部实测标定后才允许置 Enabled = true ——
/// **无实测数据不得发明压降数值**。本类型刻意不进场景 JSON/协议(不新增场景字段、
/// 不改协议): 只作为 Sim.Mujoco 内部构造器注入点, 未标定物理量不暴露成公开契约。
/// </summary>
internal readonly record struct MotorDriveOptions
{
    /// <summary>是否启用电池压降折算。默认 false(未标定)。</summary>
    public bool Enabled { get; init; }

    /// <summary>电池内阻 R(Ω)。默认 0 = 未标定(禁用)。</summary>
    public double BatteryInternalResistanceOhm { get; init; }

    /// <summary>电池空载电压 V0(V)。默认 0 = 未标定(禁用)。注意 12V 是 2342 的
    /// 额定电机电压, 不是实测的电池无载电压, 不得直接填这里。</summary>
    public double BatteryNoLoadVoltageVolts { get; init; }

    /// <summary>堵转电流 I_stall(A; 2342 台架实测 1.4)。默认 0 = 未标定(禁用)。</summary>
    public double StallCurrentAmps { get; init; }

    /// <summary>
    /// 端电压折扣 = (V0 − I·R)/V0, I = |duty|×I_stall(电流∝电磁扭矩的一阶线性
    /// 近似: ω=0 时起步电流 = duty×I_stall)。任一参数未标定(非正)或未启用时恒
    /// 返回 1 —— 默认路径与无电池模型逐位一致。返回值由 <c>SetControls</c> 乘在
    /// ctrl 上: 空载转速与堵转扭矩都正比端电压, 故 ctrl 折降等价于电压折降。
    /// </summary>
    internal double VoltageScale(double duty)
    {
        if (!Enabled || !(BatteryInternalResistanceOhm > 0) || !(BatteryNoLoadVoltageVolts > 0)
            || !(StallCurrentAmps > 0))
        {
            return 1.0;
        }
        var current = Math.Abs(duty) * StallCurrentAmps;
        var voltage = BatteryNoLoadVoltageVolts - current * BatteryInternalResistanceOhm;
        return Math.Clamp(voltage / BatteryNoLoadVoltageVolts, 0.0, 1.0);
    }
}

/// <summary>
/// 驱动轮-地接触参数(MuJoCo 域标定轮的注入点)。**默认(未设置)取标定值** ——
/// <see cref="Condim"/> = 0 视为未设置, 取 2026-10-02 域标定轮定值的每模型摩擦
/// (v1 slide 5.0 / v2 slide 6.0, spin 0.002 / roll 0.002, condim 3);
/// 显式注入(Condim != 0)时全三元组按注入值生效, 供探针/试验扫描。
///
/// 取值锚点(须披露): **工程初值, 无真车锚点** —— 真车胎纹各向异性(顺滚动易/横向难)
/// 无法用 MuJoCo 各向同性接触摩擦表达, 滑移转向的最优摩擦点是实测扫描峰:
/// v1 在 f4–f6 平台(峰 f5, 稳态偏航 2.54 rad/s)、v2 在 f6–f9 平台(峰 f6, 1.17 rad/s),
/// 两侧再抬高(≥f10)或降低(≤f4)都显著变差; f7–f8 处 v1 的偶发低谷为粘滑极限环
/// 模式切换, 非单调区。摩擦改变会改变 v1/v2 模型哈希(旧 MuJoCo 回放/checkpoint 失配,
/// 用户已拍板接受)。
///
/// 注意 C# 的 <c>default</c> 对 struct 是全零、不执行属性初始值设定项, 故用
/// "0=未设置"而不是属性默认值。
/// </summary>
internal readonly record struct WheelContactOptions
{
    /// <summary>接触维度: 0=未设置(取标定默认 3), 3=切向滑动, 4=+扭转, 6=+扭转+滚动。</summary>
    public int Condim { get; init; }

    /// <summary>滑动摩擦系数(未设置取每模型标定值 v1 5.0 / v2 默认 <see cref="DefaultV2LongSlide"/>)。</summary>
    public double Slide { get; init; }

    /// <summary>扭转摩擦(未设置取 0.02; condim≥4 才有效)。</summary>
    public double Spin { get; init; }

    /// <summary>滚动摩擦(未设置取 0.002; condim=6 才有效)。</summary>
    public double Roll { get; init; }

    /// <summary>
    /// 轮 geom 接触 solref timeconst(s): **0=未设置(v1 取历史字面量 0.02 逐字节不变，
    /// v2 / 碰撞包取 <see cref="DefaultV2WheelSolrefTimeconst"/> = 0.005), &gt;0=按注入值写
    /// <c>solref="{N(t)} 1"</c>**(damping ratio 恒 1)。
    /// 稳定域 timeconst ≥ 2×timestep(0.002×2 = 0.004, <see cref="MujocoModel.MjcTimestep"/>)。
    /// </summary>
    public double SolRefTimeconst { get; init; }

    /// <summary>
    /// 驱动轮-地侧向滑动摩擦系数 μ_lat（各向异性接触帧对齐用）：
    /// <list type="bullet">
    /// <item>0（默认）= 按模型默认（v1 禁用保持逐位不变；v2 / 碰撞包取 <see cref="DefaultV2LateralSlide"/>）。</item>
    /// <item>&gt; 0 = 显式启用各向异性接触对齐并取该侧向摩擦系数（探针/扫描用）。</item>
    /// <item>&lt; 0 = 显式禁用各向异性对齐（回退各向同性对照组）。</item>
    /// </list>
    /// </summary>
    public double LateralSlide { get; init; }

    /// <summary>v1 默认各向同性轮-地滑动摩擦（历史冻结值，保持 V1ModelSha256 逐位不变）。</summary>
    internal const double DefaultV1Slide = 5.0;

    /// <summary>
    /// v2 / 碰撞包轮 geom XML 本体滑动摩擦（启用各向异性轮-地接触时写入）：
    /// 仅作用于非地面接触（轮-对手底盘/轮-围栏），避免驱动高摩擦污染碰撞；
    /// 轮-可行驶面接触在 <see cref="MujocoContacts.AlignAnisotropicWheelContacts"/> 中覆写。
    /// </summary>
    internal const double DefaultV2WheelGeomSlide = 0.9;

    /// <summary>
    /// v2 / 碰撞包默认轮-地纵向滑动摩擦 μ_long（2026-12-22 pyramidal 摩擦锥 + impratio=1 + solref=0.005
    /// + WheelArmatureV2=0.0005 工程初值，无真机标定锚点，不晋升 fidelity.json）：
    /// 隔离非地面接触(轮本体 0.9)并启用 3 级 priority，同时严守 ≤10% 仿真吞吐门禁。
    /// </summary>
    internal const double DefaultV2LongSlide = 1.5;

    /// <summary>
    /// v2 / 碰撞包默认轮-地侧向滑动摩擦 μ_lat（2026-12-22 pyramidal 摩擦锥 + impratio=1 + solref=0.005
    /// + WheelArmatureV2=0.0005 工程初值，无真机标定锚点，不晋升 fidelity.json）。
    /// </summary>
    internal const double DefaultV2LateralSlide = 0.55;

    /// <summary>v2 / 碰撞包默认轮 geom 接触 solref timeconst(s)（满足 ≥ 2×MjcTimestep = 0.004）。</summary>
    internal const double DefaultV2WheelSolrefTimeconst = 0.005;

    /// <summary>
    /// v2 / 碰撞包「车轮 × 对手车体/车轮」接触滑动摩擦上限（2026-12-25 防卡缝弹飞）：
    /// 外露橡胶轮滑入对手碰撞包多凸块接缝时，高摩擦(0.9)会爬墙锁死并放大 EPA 法向反转弹射；
    /// 运行时仅压低跨车轮接触，不动轮-地抓地力或轮-围栏接触。
    /// </summary>
    internal const double DefaultV2WheelOpponentSlide = 0.20;

    /// <summary>v2 / 碰撞包「车轮 × 对手」接触 solref timeconst(s) 下限（柔和化夹挤脉冲）。</summary>
    internal const double DefaultV2WheelOpponentSolrefTimeconst = 0.020;

    /// <summary>v2 / 碰撞包「车轮 × 对手」接触 solref dampratio 下限（过阻尼抑制回弹弹飞）。</summary>
    internal const double DefaultV2WheelOpponentSolrefDampRatio = 1.5;

    /// <summary>v2 / 碰撞包「车身/铲 × 对手车身/铲」非轮接触摩擦上限（金属/亚克力碰撞近似）。</summary>
    internal const double DefaultV2BodyOpponentMaxSlide = 0.30;

    /// <summary>v2 / 碰撞包「车身 × 对手车身」接触 solref timeconst(s) 下限。</summary>
    internal const double DefaultV2BodyOpponentSolrefTimeconst = 0.015;

    /// <summary>v2 / 碰撞包「车身 × 对手车身」接触 solref dampratio 下限。</summary>
    internal const double DefaultV2BodyOpponentSolrefDampRatio = 1.2;

    /// <summary>解析为实际生效的侧向滑动摩擦；null 表示禁用各向异性接触对齐。</summary>
    internal double? ResolvedLateralSlide(bool isEnhanced)
        => LateralSlide < 0
            ? null
            : LateralSlide > 0
                ? LateralSlide
                : (isEnhanced ? DefaultV2LateralSlide : null);

    /// <summary>解析为实际生效的轮 geom 接触 solref timeconst(s)。</summary>
    internal double ResolvedSolRefTimeconst(bool isEnhanced)
        => SolRefTimeconst > 0
            ? SolRefTimeconst
            : (isEnhanced ? DefaultV2WheelSolrefTimeconst : MujocoModel.WheelSolrefTimeconstLiteral);

    /// <summary>解析为实际生效值: Condim=0(未设置) ⇒ 取每模型标定默认。</summary>
    internal (int Condim, double Slide, double Spin, double Roll) Resolved(bool isEnhanced)
        => Condim == 0
            ? (3, isEnhanced ? DefaultV2LongSlide : DefaultV1Slide, 0.02, 0.002)
            : (Condim, Slide, Spin, Roll);
}
