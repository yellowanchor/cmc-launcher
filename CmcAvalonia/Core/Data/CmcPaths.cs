using System;
using System.IO;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Data;

/// <summary>
/// Locates the CMC data root. The launcher supports a portable layout
///   &lt;root&gt;\.minecraft   (game files)
///   &lt;root&gt;\CMC            (settings, accounts, cache)
/// and falls back to walking up from the binary for `dotnet run` scenarios.
/// </summary>
public sealed class CmcPaths
{
    public string Root { get; }
    public string DataDir { get; }
    public string GameDir { get; }
    public string VersionsDir { get; }
    public string LibrariesDir { get; }
    public string AssetsDir { get; }

    private CmcPaths(string root)
    {
        Root = root;
        DataDir = Path.Combine(root, "CMC");
        GameDir = Path.Combine(root, ".minecraft");
        VersionsDir = Path.Combine(GameDir, "versions");
        LibrariesDir = Path.Combine(GameDir, "libraries");
        AssetsDir = Path.Combine(GameDir, "assets");
    }

    public static CmcPaths Resolve(string[] args)
    {
        var explicitRoot = FindArg(args, "--root");
        if (explicitRoot is not null && LooksLikeRoot(explicitRoot)) return new CmcPaths(Path.GetFullPath(explicitRoot));

        var envRoot = Environment.GetEnvironmentVariable("CMC_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot) && LooksLikeRoot(envRoot)) return new CmcPaths(Path.GetFullPath(envRoot));

        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 5 && !string.IsNullOrEmpty(dir); i += 1)
        {
            if (LooksLikeRoot(dir)) return new CmcPaths(Path.GetFullPath(dir));
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar)) ?? string.Empty;
        }

        return new CmcPaths(AppContext.BaseDirectory);
    }

    private static bool LooksLikeRoot(string dir) =>
        Directory.Exists(Path.Combine(dir, ".minecraft")) && Directory.Exists(Path.Combine(dir, "CMC"));

    private static string? FindArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i += 1)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }
        return null;
    }
}
