// 控制器来源装配决策：桌面壳与 Sim.Tests 共用的纯逻辑（无 Godot 节点、无引擎、
// 无进程/文件 IO）。进程真正的启停留在 DesktopLiveDriver / ControllerPreflight，
// 这里只回答"这次设置应该跑哪个控制器、是否允许展演交接、失败时如何响亮回退"。
//
// 四档语义（包 1 拆分）：
// - builtin / mbri：内置控制器（无外部子进程）；
// - external：通用外部全赛程控制器（Manual 模式），legacy 与 mujoco 场景、我方与对手
//   完全对称可用，应用设置时对称预检；
// - external_exhibition：我方专属 SCORE_BLOCK RL 展演交接，只在 mujoco 线场景启用；
//   legacy 场景下被拒绝并回退内置 FSM（设置本身照旧保存，换回 mujoco 重应用即恢复）。

using Sim.Protocol;

namespace Sim.GodotShell;

/// <summary>装配结果说明的类别（响亮回退区分"拒绝"与"仅告警"）。</summary>
public static class ControllerNoticeKinds
{
    /// <summary>外部控制器被拒绝：本场回退内置 FSM（设置已保存，问题修复后重应用即恢复）。</summary>
    public const string Rejected = "rejected";

    /// <summary>预检未通过但不足以拒绝（如首帧模型加载超时或旧相对路径提示）：保留外部控制器并告警。</summary>
    public const string Warning = "warning";
}

/// <summary>一条装配说明：<see cref="Kind"/> 见 <see cref="ControllerNoticeKinds"/>。</summary>
public sealed record ControllerNotice(string Kind, string Message)
{
    public bool IsRejection => string.Equals(Kind, ControllerNoticeKinds.Rejected, StringComparison.Ordinal);
}

/// <summary>
/// 实际生效的控制器装配：替换后的双方 profile + 是否启用 SCORE_BLOCK 展演交接 +
/// 需要向控制台/HUD 响亮展示的说明（null = 无）+ 分角色说明（供 HUD 单边标红）。
/// </summary>
public sealed record ControllerAssignment(
    ControllerProfile Us,
    ControllerProfile Them,
    bool Exhibition,
    ControllerNotice? Notice,
    ControllerNotice? UsNotice = null,
    ControllerNotice? ThemNotice = null)
{
    public static ControllerAssignment BuiltIn { get; } = new(new ControllerProfile(), new ControllerProfile(), false, null);
}

public static class ControllerWiring
{
    /// <summary>拒绝原因（legacy 场景选择我方 external_exhibition）：中文短句，HUD/日志直接展示。</summary>
    public const string RequiresMujocoScenario =
        "展演需要 mujoco 场景（physics.backend 未写 = legacy，训练线为 mujoco）；已回退内置 FSM";

    /// <summary>拒绝原因（对手误配 external_exhibition）：展演仅支持我方角色。</summary>
    public const string ThemExhibitionUnsupported =
        "SCORE_BLOCK RL 展演仅支持我方角色；对手已回退内置 FSM";

    /// <summary>SCORE_BLOCK RL 展演只在 mujoco 后端场景启用（legacy 缺省视为不启用）。</summary>
    public static bool ScenarioSupportsExhibition(Scenario? scenario)
        => scenario?.Physics is { Backend: PhysicsSpec.Mujoco };

    /// <summary>
    /// 装配决策（纯函数，双方对称预检与单边回退）：
    /// ① 我方 <c>external_exhibition</c> 且场景非 mujoco ⇒ 拒绝我方（回退内置 FSM）；
    /// ② 对手 <c>external_exhibition</c> ⇒ 拒绝对手（回退内置 FSM）；
    /// ③ 任一方外部控制器（<c>external</c> 或 <c>external_exhibition</c>）预检确定性失败
    ///    （launch/protocol）⇒ 仅该方回退内置 FSM 并标红；
    /// ④ 预检超时（<c>timeout</c>）⇒ 保留外部控制器但告警；
    /// ⑤ 预检通过但触发旧版 <c>../</c> 相对路径兼容 ⇒ 保留外部控制器并附带迁移提示；
    /// ⑥ 空命令行视为内置 FSM。
    /// </summary>
    public static ControllerAssignment Resolve(
        Scenario? scenario,
        ControllerProfile? us,
        ControllerProfile? them,
        ControllerPreflightResult? usPreflight = null,
        ControllerPreflightResult? themPreflight = null)
    {
        var (resolvedUs, exhibition, usNotice) = ResolveSide(
            scenario, us ?? new ControllerProfile(), isUs: true, usPreflight);
        var (resolvedThem, _, themNotice) = ResolveSide(
            scenario, them ?? new ControllerProfile(), isUs: false, themPreflight);
        var combined = CombineNotices(usNotice, themNotice);
        return new ControllerAssignment(resolvedUs, resolvedThem, exhibition, combined, usNotice, themNotice);
    }

    private static (ControllerProfile Profile, bool Exhibition, ControllerNotice? Notice) ResolveSide(
        Scenario? scenario,
        ControllerProfile profile,
        bool isUs,
        ControllerPreflightResult? preflight)
    {
        if (!IsRunnableExternal(profile))
        {
            // 非 external 档原样保留 (内置 FSM / 内置 MBri / 3 档内置陪练): 场景内置非默认选择
            // 必须活到场景装配 (DesktopSettings.ApplyControllerSelection), 不能被默认档吞掉。
            // 空命令的 external 沿用既有语义: 视为内置 FSM (DesktopSettings.Validate
            // 已要求 external 必填命令)。
            return profile.IsScenarioBuiltIn
                ? (profile, false, null)
                : (new ControllerProfile(), false, null);
        }

        if (profile.IsExhibition)
        {
            if (!isUs)
            {
                return (new ControllerProfile(), false,
                    new ControllerNotice(ControllerNoticeKinds.Rejected, ThemExhibitionUnsupported));
            }
            if (!ScenarioSupportsExhibition(scenario))
            {
                return (new ControllerProfile(), false,
                    new ControllerNotice(ControllerNoticeKinds.Rejected, RequiresMujocoScenario));
            }
        }

        var roleLabel = isUs ? "我方" : "对手";
        if (preflight is { Ok: false })
        {
            var timeout = string.Equals(preflight.FailureKind, ControllerPreflightKinds.Timeout,
                StringComparison.Ordinal);
            var notice = new ControllerNotice(
                timeout ? ControllerNoticeKinds.Warning : ControllerNoticeKinds.Rejected,
                timeout
                    ? $"{roleLabel}外部控制器预检超时，保留外部控制器（可能是首帧模型加载慢于 TimeoutMs，建议 ≥ 5000 ms）：{preflight.Message}"
                    : $"{roleLabel}外部控制器预检失败，本场回退内置 FSM：{preflight.Message}（设置已保存，修复后重新应用即可）");
            return timeout
                ? (profile, profile.IsExhibition, notice)
                : (new ControllerProfile(), false, notice);
        }

        if (!string.IsNullOrWhiteSpace(preflight?.LegacyPathNotice))
        {
            var warning = new ControllerNotice(
                ControllerNoticeKinds.Warning,
                $"{roleLabel}：{preflight.LegacyPathNotice}");
            return (profile, profile.IsExhibition, warning);
        }

        return (profile, profile.IsExhibition, null);
    }

    private static ControllerNotice? CombineNotices(ControllerNotice? usNotice, ControllerNotice? themNotice)
    {
        if (usNotice is null)
        {
            return themNotice;
        }
        if (themNotice is null)
        {
            return usNotice;
        }
        var kind = usNotice.IsRejection || themNotice.IsRejection
            ? ControllerNoticeKinds.Rejected
            : ControllerNoticeKinds.Warning;
        return new ControllerNotice(kind, $"{usNotice.Message}；{themNotice.Message}");
    }

    /// <summary>external/external_exhibition 且命令非空才算"真的能跑"（其余按内置 FSM 处理）。</summary>
    public static bool IsRunnableExternal(ControllerProfile? profile)
        => profile is { IsExternal: true } && !string.IsNullOrWhiteSpace(profile.Command);

    /// <summary>
    /// HUD 来源描述：外部进程优先；否则取桌面非默认内置档；桌面保持默认 builtin 时回落显示场景自带的
    /// <c>vehicles[role].controller</c>（避免加载陪练/MBri 场景模板时误显示为「内置 FSM」）。
    /// </summary>
    public static string DescribeSource(ControllerProfile? profile, string? scenarioController = null)
    {
        if (!IsRunnableExternal(profile))
        {
            var effective = profile?.IsScenarioBuiltIn == true
                ? profile.Mode
                : scenarioController;
            return effective switch
            {
                ControllerModes.Mbri => "内置 MBri",
                ControllerModes.Aggressor => "陪练·激进推人",
                ControllerModes.Rusher => "陪练·极速清块",
                ControllerModes.Guardian => "陪练·稳健守台",
                _ => "内置 FSM",
            };
        }
        var name = CommandName(profile!.Command);
        return name.Length == 0 ? "外部进程" : $"外部进程 · {name}";
    }

    /// <summary>
    /// 命令行里的可读身份：优先取最后一个 <c>*.py</c> 脚本 token（RL 桥真实入口
    /// 形如 <c>py -3.12 … tools/rl-bridge/rl_desktop_runner.py --checkpoint …</c>），
    /// 否则取首个 token；去引号、去目录，保留扩展名。空命令返回空串。
    /// </summary>
    public static string CommandName(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return "";
        }
        var tokens = DesktopPathResolver.SplitCommandTokens(command);
        if (tokens.Count == 0)
        {
            return "";
        }
        var script = tokens.LastOrDefault(token =>
            token.EndsWith(".py", StringComparison.OrdinalIgnoreCase));
        return BaseName(script ?? tokens[0]);
    }

    private static string BaseName(string token)
    {
        var normalized = token.Replace('/', '\\');
        var slash = normalized.LastIndexOf('\\');
        return slash >= 0 ? normalized[(slash + 1)..] : normalized;
    }
}
