using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Data;

/// <summary>账户类型常量与展示名。type 语义与旧 Electron 版保持一致，禁止修改。</summary>
public static class AccountTypes
{
    public const string Offline = "offline";
    public const string Msa = "msa";
    public const string Authlib = "authlib";

    private static readonly Regex OfflineNamePattern = new("^[A-Za-z0-9_]{3,16}$", RegexOptions.Compiled);

    public static string Normalize(string? type)
    {
        var value = (type ?? "").Trim().ToLowerInvariant();
        return value is Msa or Authlib ? value : Offline;
    }

    public static string Label(string? type) => Normalize(type) switch
    {
        Msa => "微软正版",
        Authlib => "皮肤站",
        _ => "离线",
    };

    /// <summary>校验离线名；合法返回 null，否则返回中文提示。</summary>
    public static string? CheckOfflineName(string? name)
    {
        var value = (name ?? "").Trim();
        if (value.Length == 0) return "请输入账户名";
        if (!OfflineNamePattern.IsMatch(value)) return "名字需为 3–16 位字母、数字或下划线";
        return null;
    }

    /// <summary>把 32 位 hex 的 profile id 补成带连字符的 UUID；不是 32 位则原样返回。</summary>
    public static string FormatUuid(string? raw)
    {
        var value = (raw ?? "").Trim().Replace("-", "");
        if (value.Length != 32) return (raw ?? "").Trim();
        return $"{value[..8]}-{value[8..12]}-{value[12..16]}-{value[16..20]}-{value[20..]}";
    }
}

public sealed class AccountException : Exception
{
    public AccountException(string message) : base(message) { }
}

/// <summary>accounts.json 中的一个账户。字段读写直接映射到原始 JsonObject，未知字段原样保留。</summary>
public sealed class AccountEntry
{
    internal AccountEntry(JsonObject data)
    {
        Data = data;
    }

    internal JsonObject Data { get; }

    public string Id
    {
        get => AccountStore.ReadString(Data, "id");
        internal set => Data["id"] = value;
    }

    public string Name
    {
        get => AccountStore.ReadString(Data, "name");
        internal set => Data["name"] = value;
    }

    public string Type => AccountTypes.Normalize(AccountStore.ReadString(Data, "type"));

    internal void SetType(string type) => Data["type"] = AccountTypes.Normalize(type);

    public string Uuid
    {
        get => AccountStore.ReadString(Data, "uuid");
        internal set => Data["uuid"] = value;
    }

    public long LastUsed
    {
        get => AccountStore.ReadLong(Data, "lastUsed");
        internal set => Data["lastUsed"] = value;
    }

    // ---- msa ----
    public string RefreshToken
    {
        get => AccountStore.ReadString(Data, "refreshToken");
        internal set => Data["refreshToken"] = value;
    }

    public string Xuid
    {
        get => AccountStore.ReadString(Data, "xuid");
        internal set => Data["xuid"] = value;
    }

    public long ExpiresAt
    {
        get => AccountStore.ReadLong(Data, "expiresAt");
        internal set => Data["expiresAt"] = value;
    }

    // ---- authlib ----
    public string ServerUrl
    {
        get
        {
            var value = AccountStore.ReadString(Data, "serverUrl");
            if (value.Length == 0) value = AccountStore.ReadString(Data, "authlibServer");
            return value.TrimEnd('/');
        }
        internal set
        {
            var normalized = value.TrimEnd('/');
            Data["serverUrl"] = normalized;
            // 旧版字段若存在同步更新，避免两个版本互相看不到对方的地址。
            if (Data.ContainsKey("authlibServer")) Data["authlibServer"] = normalized;
        }
    }

    public string AccessToken
    {
        get => AccountStore.ReadString(Data, "accessToken");
        internal set => Data["accessToken"] = value;
    }

    public string ClientToken
    {
        get => AccountStore.ReadString(Data, "clientToken");
        internal set => Data["clientToken"] = value;
    }

    public string ProfileId
    {
        get => AccountStore.ReadString(Data, "profileId");
        internal set => Data["profileId"] = value;
    }

    /// <summary>UI 展示用名字（缺 name 的脏数据兜底）。</summary>
    public string DisplayName => Name.Length > 0 ? Name : $"未命名-{Id[..Math.Min(6, Id.Length)]}";

    public bool IsCurrent { get; internal set; }
}

public sealed class AccountsSnapshot
{
    public AccountEntry? Current { get; init; }
    public IReadOnlyList<AccountEntry> All { get; init; } = Array.Empty<AccountEntry>();
    public IReadOnlyList<AccountEntry> Offline { get; init; } = Array.Empty<AccountEntry>();
    public IReadOnlyList<AccountEntry> Msa { get; init; } = Array.Empty<AccountEntry>();
    public IReadOnlyList<AccountEntry> Authlib { get; init; } = Array.Empty<AccountEntry>();
}

/// <summary>
/// accounts.json 的读写层：原子落盘、备份坏文件、保留未知字段。
/// 只在 UI 线程使用；启动前读取一次即可。
/// </summary>
public sealed class AccountStore
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _file;
    private readonly JsonObject _root;
    private readonly JsonArray _array;
    private readonly List<AccountEntry> _accounts = new();
    private readonly Action<string>? _log;
    private string? _currentId;

    private AccountStore(string file, JsonObject root, JsonArray array, Action<string>? log, string? backupPath, string? loadError)
    {
        _file = file;
        _root = root;
        _array = array;
        _log = log;
        BackupPath = backupPath;
        LoadError = loadError;
    }

    public string? BackupPath { get; }
    public string? LoadError { get; }
    public IReadOnlyList<AccountEntry> Accounts => _accounts;

    public AccountEntry? Current
    {
        get
        {
            var current = _accounts.FirstOrDefault(a => string.Equals(a.Id, _currentId, StringComparison.Ordinal));
            return current ?? _accounts.FirstOrDefault();
        }
    }

    public static AccountStore Open(CmcPaths paths, Action<string>? log = null)
    {
        Directory.CreateDirectory(paths.DataDir);
        var file = Path.Combine(paths.DataDir, "accounts.json");
        string? backup = null;
        string? loadError = null;
        JsonObject root;

        if (!File.Exists(file))
        {
            root = NewRoot();
        }
        else
        {
            try
            {
                root = ReadRoot(file);
            }
            catch (Exception error)
            {
                loadError = error.Message;
                backup = BackupBadFile(file, log);
                log?.Invoke($"accounts.json 无法解析（{error.Message}），已备份到 {Path.GetFileName(backup)} 并重建空账户表。");
                root = NewRoot();
                TryWrite(file, root.ToJsonString(WriteOptions), log);
            }
        }

        var array = root["accounts"] as JsonArray;
        if (array is null)
        {
            loadError ??= "accounts 字段不是数组";
            backup ??= BackupBadFile(file, log);
            log?.Invoke($"accounts.json 的 accounts 字段不是数组，已备份到 {Path.GetFileName(backup)} 并重建空账户表。");
            root = NewRoot();
            array = (JsonArray)root["accounts"]!;
            TryWrite(file, root.ToJsonString(WriteOptions), log);
        }

        var store = new AccountStore(file, root, array, log, backup, loadError);
        store.LoadEntries();
        return store;
    }

    private static JsonObject NewRoot() => new()
    {
        ["version"] = 1,
        ["current"] = null,
        ["accounts"] = new JsonArray(),
    };

    private static JsonObject ReadRoot(string file)
    {
        var text = File.ReadAllText(file);
        if (string.IsNullOrWhiteSpace(text)) throw new JsonException("文件为空");
        var root = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("顶层不是 JSON 对象");
        return root;
    }

    private void LoadEntries()
    {
        _accounts.Clear();
        var skipped = 0;
        foreach (var node in _array)
        {
            if (node is not JsonObject data)
            {
                skipped++;
                continue;
            }

            var entry = new AccountEntry(data);
            if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = Guid.NewGuid().ToString();
            var name = entry.Name.Trim();
            if (name.Length == 0)
            {
                // 缺名字的脏数据不删除、不参与 UI，保存时原样留在数组里。
                skipped++;
                continue;
            }
            entry.Name = name;
            var normalizedType = AccountTypes.Normalize(entry.Type);
            entry.SetType(normalizedType);
            if (string.IsNullOrWhiteSpace(entry.Uuid))
            {
                if (normalizedType == AccountTypes.Offline) entry.Uuid = global::CmcAvalonia.Core.Data.Accounts.OfflineUuid(name);
            }
            _accounts.Add(entry);
        }

        if (skipped > 0) _log?.Invoke($"accounts.json 有 {skipped} 条无法识别的账户记录，已原样保留但不会显示。");

        _currentId = ReadString(_root, "current");
        if (_accounts.Count > 0 && _accounts.All(a => !string.Equals(a.Id, _currentId, StringComparison.Ordinal)))
        {
            _currentId = _accounts[0].Id;
        }
        RefreshCurrentFlags();
    }

    private void RefreshCurrentFlags()
    {
        foreach (var account in _accounts)
        {
            account.IsCurrent = string.Equals(account.Id, _currentId, StringComparison.Ordinal);
        }
    }

    public AccountsSnapshot Snapshot()
    {
        var current = Current;
        return new AccountsSnapshot
        {
            Current = current,
            All = _accounts.ToList(),
            Offline = _accounts.Where(a => a.Type == AccountTypes.Offline).ToList(),
            Msa = _accounts.Where(a => a.Type == AccountTypes.Msa).ToList(),
            Authlib = _accounts.Where(a => a.Type == AccountTypes.Authlib).ToList(),
        };
    }

    public AccountEntry AddOffline(string name)
    {
        var trimmed = (name ?? "").Trim();
        var error = AccountTypes.CheckOfflineName(trimmed);
        if (error is not null) throw new AccountException(error);

        var existing = _accounts.FirstOrDefault(a =>
            a.Type == AccountTypes.Offline && string.Equals(a.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Name = trimmed;
            existing.Uuid = global::CmcAvalonia.Core.Data.Accounts.OfflineUuid(trimmed);
            existing.LastUsed = Now();
            _currentId = existing.Id;
            Save();
            return existing;
        }

        var data = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString(),
            ["name"] = trimmed,
            ["type"] = AccountTypes.Offline,
            ["uuid"] = global::CmcAvalonia.Core.Data.Accounts.OfflineUuid(trimmed),
            ["lastUsed"] = Now(),
        };
        _array.Add(data);
        var entry = new AccountEntry(data);
        _accounts.Insert(0, entry);
        _currentId = entry.Id;
        Save();
        return entry;
    }

    /// <summary>保存 / 更新 authlib 账户，成功登录后调用。</summary>
    public AccountEntry UpsertAuthlib(string serverUrl, string accessToken, string clientToken, string profileId, string profileName)
    {
        var normalizedServer = (serverUrl ?? "").Trim().TrimEnd('/');
        var rawProfile = (profileId ?? "").Trim().Replace("-", "");
        var uuid = AccountTypes.FormatUuid(rawProfile);

        var existing = _accounts.FirstOrDefault(a =>
            a.Type == AccountTypes.Authlib &&
            ((rawProfile.Length > 0 && string.Equals(a.ProfileId, rawProfile, StringComparison.OrdinalIgnoreCase)) ||
             (a.ServerUrl.Length > 0 && string.Equals(a.ServerUrl, normalizedServer, StringComparison.OrdinalIgnoreCase) &&
              string.Equals(a.Name, profileName, StringComparison.OrdinalIgnoreCase))));

        if (existing is null)
        {
            var data = new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["name"] = profileName,
                ["type"] = AccountTypes.Authlib,
                ["uuid"] = uuid,
                ["lastUsed"] = Now(),
            };
            _array.Add(data);
            existing = new AccountEntry(data);
            _accounts.Insert(0, existing);
        }

        existing.Name = profileName;
        existing.Uuid = uuid;
        existing.ServerUrl = normalizedServer;
        existing.AccessToken = accessToken;
        existing.ClientToken = clientToken;
        existing.ProfileId = rawProfile;
        existing.LastUsed = Now();
        _currentId = existing.Id;
        Save();
        return existing;
    }

    /// <summary>保存 / 更新微软账户，设备码登录或静默续期成功后调用。</summary>
    public AccountEntry UpsertMsa(string profileId, string profileName, string refreshToken, string accessToken, long expiresAt, string xuid)
    {
        var rawProfile = (profileId ?? "").Trim().Replace("-", "");
        var uuid = AccountTypes.FormatUuid(rawProfile);

        var existing = _accounts.FirstOrDefault(a =>
            a.Type == AccountTypes.Msa &&
            ((rawProfile.Length > 0 && string.Equals(a.Uuid.Replace("-", ""), rawProfile, StringComparison.OrdinalIgnoreCase)) ||
             string.Equals(a.Name, profileName, StringComparison.OrdinalIgnoreCase)));

        if (existing is null)
        {
            var data = new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString(),
                ["name"] = profileName,
                ["type"] = AccountTypes.Msa,
                ["uuid"] = uuid,
                ["lastUsed"] = Now(),
            };
            _array.Add(data);
            existing = new AccountEntry(data);
            _accounts.Insert(0, existing);
        }

        existing.Name = profileName;
        existing.Uuid = uuid;
        existing.RefreshToken = refreshToken;
        existing.AccessToken = accessToken;
        existing.ExpiresAt = expiresAt;
        existing.Xuid = xuid;
        existing.LastUsed = Now();
        _currentId = existing.Id;
        Save();
        return existing;
    }

    public void Select(AccountEntry account)
    {
        EnsureKnown(account);
        _currentId = account.Id;
        account.LastUsed = Now();
        Save();
    }

    public void Rename(AccountEntry account, string name)
    {
        EnsureKnown(account);
        if (account.Type != AccountTypes.Offline) throw new AccountException("只有离线账户可以改名");
        var trimmed = (name ?? "").Trim();
        var error = AccountTypes.CheckOfflineName(trimmed);
        if (error is not null) throw new AccountException(error);
        if (_accounts.Any(a => a != account && a.Type == AccountTypes.Offline &&
                               string.Equals(a.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            throw new AccountException("已存在同名离线账户");
        }

        account.Name = trimmed;
        account.Uuid = global::CmcAvalonia.Core.Data.Accounts.OfflineUuid(trimmed);
        account.LastUsed = Now();
        Save();
    }

    public void Remove(AccountEntry account)
    {
        EnsureKnown(account);
        _accounts.Remove(account);
        _array.Remove(account.Data);
        if (string.Equals(_currentId, account.Id, StringComparison.Ordinal))
        {
            _currentId = _accounts.FirstOrDefault()?.Id;
        }
        RefreshCurrentFlags();
        Save();
    }

    public void Save()
    {
        var version = ReadLong(_root, "version");
        _root["version"] = version > 0 ? version : 1;
        _root["current"] = _currentId;
        RefreshCurrentFlags();
        var json = _root.ToJsonString(WriteOptions);
        WriteAtomic(_file, json);
    }

    private void EnsureKnown(AccountEntry account)
    {
        if (!_accounts.Contains(account)) throw new AccountException("账户不存在或已被删除");
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string? BackupBadFile(string file, Action<string>? log)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var backup = $"{file}.bak-{DateTime.Now:yyyyMMdd-HHmmss}";
            var suffix = 1;
            while (File.Exists(backup))
            {
                backup = $"{file}.bak-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix++}";
            }
            File.Copy(file, backup, overwrite: false);
            log?.Invoke($"已备份 accounts.json 到 {Path.GetFileName(backup)}");
            return backup;
        }
        catch (Exception error)
        {
            log?.Invoke($"备份 accounts.json 失败：{error.Message}");
            return null;
        }
    }

    private static void TryWrite(string file, string json, Action<string>? log)
    {
        try
        {
            WriteAtomic(file, json);
        }
        catch (Exception error)
        {
            log?.Invoke($"重建 accounts.json 失败：{error.Message}");
        }
    }

    private static void WriteAtomic(string file, string json)
    {
        var directory = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(directory);
        var temp = file + ".tmp";
        File.WriteAllText(temp, json);
        if (File.Exists(file))
        {
            File.Replace(temp, file, null);
        }
        else
        {
            File.Move(temp, file);
        }
    }

    internal static string ReadString(JsonObject data, string key)
    {
        if (!data.TryGetPropertyValue(key, out var node) || node is null) return "";
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text ?? "";
            return value.ToJsonString().Trim('"');
        }
        return "";
    }

    internal static long ReadLong(JsonObject data, string key)
    {
        if (!data.TryGetPropertyValue(key, out var node) || node is null) return 0;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var number)) return number;
            if (value.TryGetValue<double>(out var dbl)) return (long)dbl;
            if (value.TryGetValue<string>(out var text) && long.TryParse(text, out var parsed)) return parsed;
        }
        return 0;
    }
}
