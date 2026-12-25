using Sim.GodotShell;
using Sim.Mujoco;
using Xunit;

namespace Sim.Tests;

public sealed class ExportPathResolverTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"wushu-export-paths-{Guid.NewGuid():N}");

    public ExportPathResolverTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore temp cleanup races on Windows.
        }
    }

    [Fact]
    public void IsGodotVirtualPath_AndDefaultRobotModelsPath_MatchBuildMode()
    {
        Assert.True(DesktopPathResolver.IsGodotVirtualPath("res://robot-models.json"));
        Assert.True(DesktopPathResolver.IsGodotVirtualPath("user://robot-models.json"));
        Assert.False(DesktopPathResolver.IsGodotVirtualPath("C:/packs/robot-models.json"));
        Assert.False(DesktopPathResolver.IsGodotVirtualPath("robot-models.json"));
        Assert.False(DesktopPathResolver.IsGodotVirtualPath(null));

        Assert.Equal("res://robot-models.json", DesktopPathResolver.DefaultRobotModelsPath(isExported: false));
        Assert.Equal("user://robot-models.json", DesktopPathResolver.DefaultRobotModelsPath(isExported: true));
    }

    [Fact]
    public void ResolveDataRoot_DevMode_ReturnsParentOfResRoot()
    {
        var repo = Path.Combine(_tempRoot, "repo");
        var resRoot = Path.Combine(repo, "godot");
        Directory.CreateDirectory(resRoot);

        var resolved = DesktopPathResolver.ResolveDataRoot(
            isExported: false,
            resRootPath: resRoot,
            executablePath: @"C:\Godot\Godot.exe");

        Assert.Equal(Path.GetFullPath(repo), resolved);
    }

    [Fact]
    public void ResolveDataRoot_ExportedMode_PrefersExeDirWithMarkers_ThenParent_ThenExeDir()
    {
        var parent = Path.Combine(_tempRoot, "bundle");
        var exeDir = Path.Combine(parent, "bin");
        Directory.CreateDirectory(exeDir);
        var exePath = Path.Combine(exeDir, "WushuRingSim.exe");

        // Neither has scenarios/ or vehicles/ -> exeDir.
        Assert.Equal(Path.GetFullPath(exeDir), DesktopPathResolver.ResolveDataRoot(true, "res://", exePath));

        // Parent has vehicles/ -> falls back to parent.
        Directory.CreateDirectory(Path.Combine(parent, "vehicles"));
        Assert.Equal(Path.GetFullPath(parent), DesktopPathResolver.ResolveDataRoot(true, "res://", exePath));

        // exeDir has scenarios/ -> prefers exeDir over parent.
        Directory.CreateDirectory(Path.Combine(exeDir, "scenarios"));
        Assert.Equal(Path.GetFullPath(exeDir), DesktopPathResolver.ResolveDataRoot(true, "res://", exePath));
    }

    [Fact]
    public void MujocoNative_FindNativeLibraryPath_ChecksRuntimesAndFlatFallbacks()
    {
        var baseDir = Path.Combine(_tempRoot, "app-base");
        var procDir = Path.Combine(_tempRoot, "app-proc");
        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(procDir);
        var procPath = Path.Combine(procDir, "Sim.Cli.exe");

        Assert.Null(MujocoNative.FindNativeLibraryPath(baseDir, procPath));

        // 4. processDir/mujoco.dll
        var procFlat = Path.Combine(procDir, "mujoco.dll");
        File.WriteAllBytes(procFlat, []);
        Assert.Equal(Path.GetFullPath(procFlat), MujocoNative.FindNativeLibraryPath(baseDir, procPath));

        // 3. processDir/runtimes/win-x64/native/mujoco.dll wins over flat processDir
        var procRuntime = Path.Combine(procDir, "runtimes", "win-x64", "native", "mujoco.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(procRuntime)!);
        File.WriteAllBytes(procRuntime, []);
        Assert.Equal(Path.GetFullPath(procRuntime), MujocoNative.FindNativeLibraryPath(baseDir, procPath));

        // 2. baseDir/mujoco.dll wins over processDir
        var baseFlat = Path.Combine(baseDir, "mujoco.dll");
        File.WriteAllBytes(baseFlat, []);
        Assert.Equal(Path.GetFullPath(baseFlat), MujocoNative.FindNativeLibraryPath(baseDir, procPath));

        // 1. baseDir/runtimes/win-x64/native/mujoco.dll wins over everything
        var baseRuntime = Path.Combine(baseDir, "runtimes", "win-x64", "native", "mujoco.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(baseRuntime)!);
        File.WriteAllBytes(baseRuntime, []);
        Assert.Equal(Path.GetFullPath(baseRuntime), MujocoNative.FindNativeLibraryPath(baseDir, procPath));
    }
}
