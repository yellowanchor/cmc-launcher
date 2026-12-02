using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Theming;

/// <summary>一个账号当前的皮肤状态（回读出来的事实，不是本地缓存的选择）。</summary>
public sealed class SkinState
{
    public string AccountId { get; init; } = string.Empty;

    public string AccountName { get; init; } = string.Empty;

    /// <summary>皮肤 PNG 字节；没有皮肤时为 null。</summary>
    public byte[]? Bytes { get; init; }

    /// <summary>是内置皮肤时返回 "steve" / "alex"，自定义皮肤为 null。</summary>
    public string? Preset { get; init; }

    public string FilePath { get; init; } = string.Empty;

    public bool HasSkin => Bytes is { Length: > 0 };
}

/// <summary>
/// 离线皮肤：把 <c>CMC/skins/&lt;accountId&gt;.png</c> 当作账号皮肤，
/// 「应用到当前版本」时打包成资源包塞进实例 <c>resourcepacks/</c>，
/// 并把条目**追加到 options.txt 的 resourcePacks 末尾**（绝不重排其它条目）。
///
/// 对齐旧版 <c>core/skins.ts</c>：资源包名 <c>CMC-&lt;账号&gt;.zip</c>，内部四个纹理路径
/// （wide/slim 的 steve/alex）都写同一张图，这样无论账号模型是经典还是纤细都能覆盖。
/// </summary>
public static class Skins
{
    /// <summary>账号皮肤缓存目录：<c>CMC/skins</c>。</summary>
    public static string Folder(CmcPaths paths) => Path.Combine(paths.DataDir, "skins");

    public static string FileFor(CmcPaths paths, string accountId) =>
        Path.Combine(Folder(paths), Sanitize(accountId) + ".png");

    /// <summary>读账号皮肤；没有文件返回一个 HasSkin = false 的状态。</summary>
    public static SkinState Read(CmcPaths paths, string accountId, string accountName)
    {
        var file = FileFor(paths, accountId);
        if (!File.Exists(file))
        {
            return new SkinState { AccountId = accountId, AccountName = accountName, FilePath = file };
        }

        try
        {
            var bytes = File.ReadAllBytes(file);
            return new SkinState
            {
                AccountId = accountId,
                AccountName = accountName,
                Bytes = bytes,
                Preset = BuiltinSkins.PresetOf(bytes),
                FilePath = file
            };
        }
        catch (Exception)
        {
            return new SkinState { AccountId = accountId, AccountName = accountName, FilePath = file };
        }
    }

    /// <summary>保存自定义皮肤（先校验是 64×64 或 64×32 的 PNG）。</summary>
    public static void Save(CmcPaths paths, string accountId, byte[] bytes)
    {
        if (!IsSkin(bytes, out var error)) throw new InvalidDataException(error);

        var folder = Folder(paths);
        Directory.CreateDirectory(folder);
        var file = FileFor(paths, accountId);
        var tmp = file + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>保存内置皮肤（steve / alex / random）。</summary>
    public static string SavePreset(CmcPaths paths, string accountId, string preset)
    {
        var chosen = string.Equals(preset, "random", StringComparison.OrdinalIgnoreCase)
            ? BuiltinSkins.PickRandom()
            : string.Equals(preset, BuiltinSkins.Alex, StringComparison.OrdinalIgnoreCase) ? BuiltinSkins.Alex : BuiltinSkins.Steve;

        Save(paths, accountId, BuiltinSkins.Bytes(chosen));
        return chosen;
    }

    /// <summary>校验皮肤文件：必须是 PNG 且 64×64 / 64×32（旧版同规则）。</summary>
    public static bool IsSkin(byte[]? bytes, out string error)
    {
        error = string.Empty;
        if (bytes is null || bytes.Length < 33)
        {
            error = "皮肤文件是空的，或不是 PNG";
            return false;
        }

        if (!TryPngSize(bytes, out var width, out var height))
        {
            error = "皮肤必须是 PNG 图片";
            return false;
        }

        if (width == 64 && (height == 64 || height == 32)) return true;
        error = $"皮肤尺寸必须是 64×64 或 64×32（当前 {width}×{height}）";
        return false;
    }

    /// <summary>读 PNG 尺寸（直接读 IHDR，不解码，够快）。</summary>
    public static bool TryPngSize(byte[] bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 24) return false;
        // PNG 魔数 + IHDR
        var signature = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        for (var i = 0; i < signature.Length; i += 1)
        {
            if (bytes[i] != signature[i]) return false;
        }

        if (bytes[12] != 'I' || bytes[13] != 'H' || bytes[14] != 'D' || bytes[15] != 'R') return false;
        width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
        height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
        return width > 0 && height > 0;
    }

    /// <summary>
    /// 把账号皮肤应用到实例：写 <c>resourcepacks/CMC-&lt;账号&gt;.zip</c>，
    /// 再把 <c>file/CMC-&lt;账号&gt;.zip</c> 追加进 options.txt 的 resourcePacks 末尾。
    /// 返回资源包文件名；失败抛异常（调用方负责提示）。
    /// </summary>
    public static string ApplyToInstance(CmcPaths paths, InstanceInfo instance, string accountName, byte[] bytes, Action<string>? log = null)
    {
        if (!IsSkin(bytes, out var error)) throw new InvalidDataException(error);

        var gameDir = instance.GameDir(paths);
        var packsDir = Path.Combine(gameDir, "resourcepacks");
        Directory.CreateDirectory(packsDir);

        var player = Sanitize(accountName);
        if (player.Length == 0) player = "player";
        var fileName = $"CMC-{player}.zip";
        var zipPath = Path.Combine(packsDir, fileName);

        var packFormat = PackFormat(instance.McVersion);
        var texturePaths = new[]
        {
            "assets/minecraft/textures/entity/player/wide/steve.png",
            "assets/minecraft/textures/entity/player/slim/alex.png",
            "assets/minecraft/textures/entity/steve.png",
            "assets/minecraft/textures/entity/alex.png"
        };

        var tmp = zipPath + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);

        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var texturePath in texturePaths)
            {
                var entry = archive.CreateEntry(texturePath, CompressionLevel.Optimal);
                using var entryStream = entry.Open();
                entryStream.Write(bytes, 0, bytes.Length);
            }

            var meta = archive.CreateEntry("pack.mcmeta", CompressionLevel.Optimal);
            var json = "{\n  \"pack\": {\n    \"pack_format\": " + packFormat +
                       ",\n    \"description\": " + JsonSerializer.Serialize($"CMC 离线皮肤 - {accountName}") + "\n  }\n}\n";
            using (var writer = new StreamWriter(meta.Open(), new UTF8Encoding(false)))
            {
                writer.Write(json);
            }

            var icon = archive.CreateEntry("pack.png", CompressionLevel.Optimal);
            using (var iconStream = icon.Open())
            {
                iconStream.Write(bytes, 0, bytes.Length);
            }
        }

        File.Move(tmp, zipPath, overwrite: true);
        log?.Invoke($"已生成皮肤资源包：{zipPath}");

        var result = OptionsTxtPacks.SetEnabled(gameDir, fileName, true, out var message);
        if (result == OptionsTxtPacks.Result.Missing || result == OptionsTxtPacks.Result.Unchanged)
        {
            log?.Invoke(message);
        }
        else
        {
            log?.Invoke(message);
        }

        // CustomSkinLoader 存在时才写本地皮肤（旧版同逻辑，避免给没装 CSL 的实例造垃圾目录）
        var csl = Path.Combine(gameDir, "CustomSkinLoader");
        if (Directory.Exists(csl))
        {
            var localSkinDir = Path.Combine(csl, "LocalSkin", "skins");
            try
            {
                Directory.CreateDirectory(localSkinDir);
                File.WriteAllBytes(Path.Combine(localSkinDir, player + ".png"), bytes);
                log?.Invoke($"已同步 CustomSkinLoader 本地皮肤：{Path.Combine(localSkinDir, player + ".png")}");
            }
            catch (Exception error2)
            {
                log?.Invoke("写入 CustomSkinLoader 本地皮肤失败：" + error2.Message);
            }
        }

        return fileName;
    }

    /// <summary>资源包 pack_format：按 MC 版本给数值，未知版本按最新（旧版同样回落）。</summary>
    public static int PackFormat(string mcVersion)
    {
        var text = (mcVersion ?? string.Empty).Trim();
        if (text.Length == 0) return 15;

        // 只取 1.20.1 这种三段式，1.20.1 之前的两位数版本另算
        var parts = text.Split('.');
        if (parts.Length < 2 || !int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
            return 15;

        if (major != 1) return 46;
        if (minor <= 8) return 1;
        if (minor == 9) return 3;

        var patch = parts.Length > 2 && int.TryParse(parts[2], out var p) ? p : 0;
        return minor switch
        {
            10 => 4,
            11 => 5,
            12 => 6,
            13 => 7,
            14 => 8,
            15 => 9,
            16 => patch >= 2 ? 8 : 7,
            17 => 8,
            18 => patch >= 2 ? 9 : 8,
            19 => 9,
            20 => patch switch
            {
                0 => 15,
                1 => 15,
                2 => 18,
                3 or 4 => 22,
                5 or 6 => 32,
                _ => 32
            },
            21 => patch switch
            {
                0 or 1 => 34,
                2 or 3 => 42,
                _ => 46
            },
            _ => 46
        };
    }

    /// <summary>文件名 / 账号名清洗：去掉 Windows 非法字符，限长 40（旧版一致）。</summary>
    public static string Sanitize(string? value)
    {
        var text = value ?? string.Empty;
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|') continue;
            if (char.IsControl(ch)) continue;
            builder.Append(ch);
        }
        var cleaned = builder.ToString().Trim();
        return cleaned.Length > 40 ? cleaned[..40] : cleaned;
    }

    /// <summary>皮肤列表（给「应用到当前版本」挑账号用）。</summary>
    public static IReadOnlyList<SkinState> All(CmcPaths paths)
    {
        var list = new List<SkinState>();
        try
        {
            var folder = Folder(paths);
            if (!Directory.Exists(folder)) return list;
            foreach (var file in Directory.EnumerateFiles(folder, "*.png"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                var bytes = File.ReadAllBytes(file);
                list.Add(new SkinState
                {
                    AccountId = id,
                    AccountName = id,
                    Bytes = bytes,
                    Preset = BuiltinSkins.PresetOf(bytes),
                    FilePath = file
                });
            }
        }
        catch (Exception)
        {
            // 目录读不出来就当没有
        }
        return list;
    }
}
