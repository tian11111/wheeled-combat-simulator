// 桌面壳的纯路径与子进程工作目录解析（无 Godot 依赖，链进 Sim.Tests 回归）：
// 1) 视觉证据包目录与 CSV 路径按「CWD → 仓库根」双向锚定，消除 `--path godot` 把
//    CWD 带入 godot/ 导致的相对路径失效；
// 2) 外部控制器 / YOLO 子进程默认把 WorkingDirectory 锚定到仓库根，使 CLI 与桌面
//    命令行写法完全一致（如 `python controllers/example_controller.py`）；若检测到
//    旧版 `../tools/...` 写法在仓库根不存在但在 godot/ 下指向仓库内文件，则自动按
//    godot/ 目录兼容运行并返回迁移提示。

namespace Sim.GodotShell;

public static class DesktopPathResolver
{
    /// <summary>判断是否为 Godot 虚拟路径（res:// 或 user://）。</summary>
    public static bool IsGodotVirtualPath(string? path)
        => !string.IsNullOrEmpty(path)
            && (path.StartsWith("res://", StringComparison.Ordinal)
                || path.StartsWith("user://", StringComparison.Ordinal));

    /// <summary>默认外观偏好文件路径：开发态沿用 res://，导出态改用可写 user://。</summary>
    public static string DefaultRobotModelsPath(bool isExported)
        => isExported ? "user://robot-models.json" : "res://robot-models.json";

    /// <summary>
    /// 解析桌面端外部数据根目录（scenarios / vehicles / rigs 等）：
    /// - 开发态（isExported=false）：返回 res:// 的父目录（即仓库根）；
    /// - 导出态（isExported=true）：优先 exe 同级目录（若含 scenarios/ 或 vehicles/），
    ///   否则回退检查 exe 上级目录，仍无则返回 exe 同级目录。
    /// </summary>
    public static string ResolveDataRoot(bool isExported, string? resRootPath, string? executablePath)
    {
        if (!isExported)
        {
            if (!string.IsNullOrWhiteSpace(resRootPath))
            {
                return Path.GetFullPath(Path.Combine(resRootPath, ".."));
            }
            var fallbackDir = TryGetDirectory(executablePath);
            return fallbackDir ?? Environment.CurrentDirectory;
        }

        var exeDir = TryGetDirectory(executablePath);
        if (string.IsNullOrWhiteSpace(exeDir))
        {
            return Environment.CurrentDirectory;
        }
        if (HasDataMarker(exeDir))
        {
            return exeDir;
        }
        var parentDir = Directory.GetParent(exeDir)?.FullName;
        if (!string.IsNullOrWhiteSpace(parentDir) && HasDataMarker(parentDir))
        {
            return parentDir;
        }
        return exeDir;
    }

    private static string? TryGetDirectory(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }
        try
        {
            return Path.GetDirectoryName(Path.GetFullPath(filePath));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool HasDataMarker(string dir)
        => Directory.Exists(Path.Combine(dir, "scenarios"))
            || Directory.Exists(Path.Combine(dir, "vehicles"));

    /// <summary>
    /// 按「绝对路径 → CWD → 仓库根」解析已有文件路径；两处都不存在时返回 CWD 绝对路径
    /// 供后续 IO 报清晰错误。
    /// </summary>
    public static string ResolveFilePath(string raw, string? cwd, string? repoRoot)
        => ResolveExistingPath(raw, cwd, repoRoot, isDirectory: false);

    /// <summary>
    /// 按「绝对路径 → CWD → 仓库根」解析已有目录路径；两处都不存在时返回 CWD 绝对路径
    /// 供后续 IO 报清晰错误。
    /// </summary>
    public static string ResolveDirectoryPath(string raw, string? cwd, string? repoRoot)
        => ResolveExistingPath(raw, cwd, repoRoot, isDirectory: true);

    /// <summary>
    /// 决定桌面子进程（外部控制器 / YOLO 推理桥）的 WorkingDirectory：
    /// 默认锚定到 <paramref name="repoRoot"/>（当存在时），让 CLI 与桌面相对路径写法
    /// 统一；若命令行里含历史 <c>../</c> 相对路径且从 <c>repoRoot/godot</c>（或
    /// <paramref name="fallbackCwd"/>）能解析到仓库内已有文件/目录，而从仓库根解析不到，
    /// 则自动回退到该旧基准目录并给出 <paramref name="legacyRelativeNotice"/> 迁移提示。
    /// </summary>
    public static string? ResolveSubprocessWorkingDirectory(
        string? command,
        string? repoRoot,
        string? fallbackCwd,
        out string? legacyRelativeNotice)
    {
        legacyRelativeNotice = null;
        var hasRepoRoot = !string.IsNullOrWhiteSpace(repoRoot) && Directory.Exists(repoRoot);
        if (!hasRepoRoot)
        {
            return !string.IsNullOrWhiteSpace(fallbackCwd) && Directory.Exists(fallbackCwd)
                ? Path.GetFullPath(fallbackCwd)
                : null;
        }

        var fullRepoRoot = Path.GetFullPath(repoRoot!);
        var legacyBase = ResolveLegacyGodotBase(fullRepoRoot, fallbackCwd);
        if (legacyBase is not null && !string.IsNullOrWhiteSpace(command))
        {
            foreach (var rawToken in SplitCommandTokens(command))
            {
                var token = Unquote(rawToken);
                if (!StartsWithParentRelative(token))
                {
                    continue;
                }
                var fromRepo = SafeFullPath(fullRepoRoot, token);
                var fromLegacy = SafeFullPath(legacyBase, token);
                if (fromRepo is not null && PathExists(fromRepo))
                {
                    continue;
                }
                if (fromLegacy is not null && PathExists(fromLegacy))
                {
                    var suggested = TryMakeRepoRelative(fullRepoRoot, fromLegacy);
                    legacyRelativeNotice = suggested is null
                        ? $"检测到旧版相对路径 '{token}'，已自动按 godot/ 目录兼容运行；现已统一以仓库根为默认工作目录"
                        : $"检测到旧版相对路径 '{token}'，已自动按 godot/ 目录兼容运行；现已统一以仓库根为默认工作目录，建议改为 '{suggested}'";
                    return legacyBase;
                }
            }
        }

        return fullRepoRoot;
    }

    /// <summary>引号感知的空白分词（供路径检测与命令名提取复用）。</summary>
    public static List<string> SplitCommandTokens(string command)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var ch in command)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                continue;
            }
            if (!quoted && char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(ch);
        }
        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }
        return tokens;
    }

    private static string ResolveExistingPath(string raw, string? cwd, string? repoRoot, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(raw) || Path.IsPathRooted(raw))
        {
            return raw;
        }

        var effectiveCwd = string.IsNullOrWhiteSpace(cwd) ? Environment.CurrentDirectory : cwd;
        var cwdCandidate = Path.GetFullPath(raw, effectiveCwd);
        if (Exists(cwdCandidate, isDirectory))
        {
            return cwdCandidate;
        }

        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            var repoCandidate = Path.GetFullPath(raw, repoRoot);
            if (Exists(repoCandidate, isDirectory))
            {
                return repoCandidate;
            }
        }

        return cwdCandidate;
    }

    private static string? ResolveLegacyGodotBase(string fullRepoRoot, string? fallbackCwd)
    {
        var godotSubdir = Path.Combine(fullRepoRoot, "godot");
        if (Directory.Exists(godotSubdir))
        {
            return Path.GetFullPath(godotSubdir);
        }
        if (!string.IsNullOrWhiteSpace(fallbackCwd) && Directory.Exists(fallbackCwd))
        {
            var fullFallback = Path.GetFullPath(fallbackCwd);
            if (!string.Equals(fullFallback, fullRepoRoot, StringComparison.OrdinalIgnoreCase))
            {
                return fullFallback;
            }
        }
        return null;
    }

    private static bool StartsWithParentRelative(string token)
        => token.StartsWith("../", StringComparison.Ordinal)
            || token.StartsWith("..\\", StringComparison.Ordinal);

    private static string Unquote(string token)
        => token.Length >= 2 && token[0] == '"' && token[^1] == '"' ? token[1..^1] : token;

    private static string? SafeFullPath(string baseDir, string relative)
    {
        try
        {
            return Path.GetFullPath(relative, baseDir);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool Exists(string path, bool isDirectory)
        => isDirectory ? Directory.Exists(path) : File.Exists(path);

    private static bool PathExists(string path)
        => File.Exists(path) || Directory.Exists(path);

    private static string? TryMakeRepoRelative(string fullRepoRoot, string target)
    {
        try
        {
            var rel = Path.GetRelativePath(fullRepoRoot, target).Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(rel) || rel.StartsWith("..", StringComparison.Ordinal))
            {
                return null;
            }
            return rel;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
