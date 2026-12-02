using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Data;

/// <summary>servers.dat 里的一条记录。</summary>
public sealed class ServerEntry
{
    public string Name { get; set; } = string.Empty;

    public string Ip { get; set; } = string.Empty;

    /// <summary>服务器图标：base64 的 64×64 PNG（不带 data: 前缀），可以为空。</summary>
    public string? Icon { get; set; }

    /// <summary>是否已同意资源包；null = 文件里本来没有这个字段（不要凭空加）。</summary>
    public bool? AcceptTextures { get; set; }

    /// <summary>是否隐藏；null = 文件里本来没有。</summary>
    public bool? Hidden { get; set; }

    /// <summary>原始 NBT 节点：写回时用它保留我们不懂的字段（PCL 等工具可能加过东西）。</summary>
    internal NbtCompound? Raw { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Ip : Name;
}

/// <summary>一次服务器列表 ping 的结果。</summary>
public sealed class ServerPing
{
    public bool Online { get; init; }

    public string VersionName { get; init; } = string.Empty;

    public int OnlinePlayers { get; init; }

    public int MaxPlayers { get; init; }

    public string Motd { get; init; } = string.Empty;

    public long LatencyMs { get; init; }

    public string Error { get; init; } = string.Empty;

    public string Summary => Online
        ? $"{OnlinePlayers}/{MaxPlayers} · {VersionName} · {LatencyMs} ms"
        : "离线";
}

/// <summary>
/// 读写实例的 <c>servers.dat</c>（游戏内多人列表），并实现服务器列表 ping。
///
/// 文件名/位置：版本隔离时在 <c>versions/&lt;id&gt;/servers.dat</c>，否则在游戏根目录。
/// 格式：TAG_Compound { servers: TAG_List(TAG_Compound) }，元素字段 name / ip / icon /
/// acceptTextures / hidden。写前一定留 <c>servers.dat.bak</c>——游戏自己不会备份，
/// 写坏了玩家就丢服务器列表。
/// </summary>
public static class ServerList
{
    public const string FileName = "servers.dat";

    private const int MaxNameLength = 64;
    private const int MaxIpLength = 255;

    /// <summary>状态查询的默认协议号（1.20.1 = 763 是网络协议，状态查询里用哪个都能通过）。</summary>
    private const int DefaultProtocol = 763;

    public static string FileFor(string gameDir) => Path.Combine(gameDir, FileName);

    /// <summary>读服务器列表。文件不存在 = 空列表（不是错误）。</summary>
    public static List<ServerEntry> Read(string gameDir)
    {
        var file = FileFor(gameDir);
        if (!File.Exists(file)) return new List<ServerEntry>();

        var data = File.ReadAllBytes(file);
        if (data.Length == 0) return new List<ServerEntry>();

        var root = NbtIo.Read(data);
        if (root["servers"] is not NbtList list) return new List<ServerEntry>();

        var result = new List<ServerEntry>();
        foreach (var item in list.Items)
        {
            if (item is not NbtCompound compound) continue;
            var ip = compound.String("ip");
            if (string.IsNullOrWhiteSpace(ip)) continue;

            result.Add(new ServerEntry
            {
                Name = compound.String("name") ?? string.Empty,
                Ip = ip,
                Icon = compound.String("icon"),
                AcceptTextures = compound.Byte("acceptTextures") is { } accept ? accept != 0 : null,
                Hidden = compound.Byte("hidden") is { } hidden ? hidden != 0 : null,
                Raw = compound
            });
        }
        return result;
    }

    /// <summary>写服务器列表：先备份原文件（只备份第一次），再临时文件 + rename 原子替换。</summary>
    public static void Write(string gameDir, IReadOnlyList<ServerEntry> servers, Action<string>? log = null)
    {
        var file = FileFor(gameDir);
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (File.Exists(file))
        {
            var backup = file + ".bak";
            if (!File.Exists(backup))
            {
                try
                {
                    File.Copy(file, backup);
                    log?.Invoke($"已备份原服务器列表：{backup}");
                }
                catch (Exception error)
                {
                    log?.Invoke("备份 servers.dat 失败：" + error.Message);
                }
            }
        }

        if (servers.Count == 0)
        {
            // 空列表就等于没有 servers.dat（和「首次保存才创建」对称）：删掉文件，避免留下空表
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    log?.Invoke("服务器列表已清空，servers.dat 已删除（备份见 servers.dat.bak）");
                }
            }
            catch (Exception error)
            {
                log?.Invoke("删除 servers.dat 失败：" + error.Message);
            }
            return;
        }

        var list = new NbtList(10);
        foreach (var server in servers)
        {
            var compound = server.Raw ?? new NbtCompound();
            compound["name"] = new NbtString(string.IsNullOrWhiteSpace(server.Name) ? server.Ip : server.Name);
            compound["ip"] = new NbtString(server.Ip);
            compound["icon"] = string.IsNullOrWhiteSpace(server.Icon) ? null : new NbtString(server.Icon!);
            compound["acceptTextures"] = server.AcceptTextures is { } accept ? new NbtByte((byte)(accept ? 1 : 0)) : null;
            compound["hidden"] = server.Hidden is { } hidden ? new NbtByte((byte)(hidden ? 1 : 0)) : null;
            server.Raw = compound;
            list.Items.Add(compound);
        }

        var root = new NbtCompound();
        root.Add("servers", list);

        // 新文件按 Minecraft 的写法定：gzip 压缩；已有文件则保持它原来的形态（老版本裸 NBT 不被改写）
        var gzip = true;
        if (File.Exists(file))
        {
            try
            {
                var head = new byte[2];
                using var stream = File.OpenRead(file);
                if (stream.Read(head, 0, 2) == 2) gzip = head[0] == 0x1f && head[1] == 0x8b;
            }
            catch (Exception)
            {
                // 读不到头就按裸 NBT 处理
            }
        }

        var bytes = NbtIo.Write(root, gzip);
        var tmp = file + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>校验一条用户输入；返回 null 表示通过，否则是给用户看的原因。</summary>
    public static string? Validate(string name, string ip)
    {
        var trimmedIp = (ip ?? string.Empty).Trim();
        var trimmedName = (name ?? string.Empty).Trim();

        if (trimmedIp.Length == 0) return "服务器地址不能为空";
        if (trimmedIp.Length > MaxIpLength) return "服务器地址过长";
        if (trimmedName.Length > MaxNameLength) return "服务器名称过长（最多 64 个字符）";
        if (trimmedIp.Any(char.IsWhiteSpace)) return "服务器地址不能包含空格";
        if (!IsValidAddress(trimmedIp)) return "服务器地址格式不对，示例：play.example.com 或 127.0.0.1:25565";

        var port = ParseAddress(trimmedIp).Port;
        if (port < 1 || port > 65535) return "端口必须在 1–65535 之间";
        return null;
    }

    /// <summary>拆 host / port，支持 <c>host</c>、<c>host:port</c>、<c>[ipv6]:port</c>。</summary>
    public static (string Host, int Port) ParseAddress(string ip)
    {
        var text = (ip ?? string.Empty).Trim();
        if (text.StartsWith("[", StringComparison.Ordinal))
        {
            var end = text.IndexOf(']');
            if (end > 0)
            {
                var host6 = text[1..end];
                var rest = text[(end + 1)..];
                if (rest.StartsWith(":", StringComparison.Ordinal) && int.TryParse(rest[1..], out var port6)) return (host6, port6);
                return (host6, 25565);
            }
        }

        var index = text.LastIndexOf(':');
        if (index > 0 && int.TryParse(text[(index + 1)..], out var port)) return (text[..index], port);
        return (text, 25565);
    }

    private static bool IsValidAddress(string ip)
    {
        if (ip.StartsWith("[", StringComparison.Ordinal))
        {
            var end = ip.IndexOf(']');
            if (end <= 1) return false;
            var inner = ip[1..end];
            foreach (var ch in inner)
            {
                if (!Uri.IsHexDigit(ch) && ch != ':') return false;
            }
            var rest = ip[(end + 1)..];
            return rest.Length == 0 || (rest[0] == ':' && int.TryParse(rest[1..], out _));
        }

        var parts = ip.Split(':');
        if (parts.Length > 2) return false;
        if (parts[0].Length == 0) return false;
        foreach (var ch in parts[0])
        {
            if (char.IsWhiteSpace(ch) || ch == '/' || ch == '\\') return false;
        }
        return parts.Length == 1 || (parts[1].Length is > 0 and <= 5 && int.TryParse(parts[1], out _));
    }

    /// <summary>
    /// Minecraft 服务器列表 ping：TCP 连上后发 Handshake(next state = 1) + Status Request，
    /// 再读回 JSON（version.name / players.online / players.max / description）。
    /// 超时 3 秒；任何失败都返回「离线」而不是抛异常。
    /// </summary>
    public static async Task<ServerPing> PingAsync(string ip, TimeSpan? timeout = null, CancellationToken token = default)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(3);
        var (host, port) = ParseAddress(ip);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutSource.CancelAfter(limit);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            using var client = new TcpClient();
            client.NoDelay = true;
            await client.ConnectAsync(host, port, timeoutSource.Token).ConfigureAwait(false);
            clock.Stop();

            var stream = client.GetStream();

            // Handshake: id 0x00, protocol, address, port, next state = 1 (status)
            using (var handshake = new MemoryStream())
            {
                WriteVarInt(handshake, 0x00);
                WriteVarInt(handshake, DefaultProtocol);
                WriteString(handshake, host);
                handshake.WriteByte((byte)(port >> 8));
                handshake.WriteByte((byte)port);
                WriteVarInt(handshake, 1);
                await WritePacketAsync(stream, handshake.ToArray(), timeoutSource.Token).ConfigureAwait(false);
            }

            // Status Request: 空载荷的 0x00 包
            await WritePacketAsync(stream, new byte[] { 0x00 }, timeoutSource.Token).ConfigureAwait(false);

            var json = await ReadStatusJsonAsync(stream, timeoutSource.Token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(json))
                return new ServerPing { Online = false, Error = "服务器没有返回状态数据" };

            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            var version = root.TryGetProperty("version", out var versionNode) && versionNode.TryGetProperty("name", out var versionName)
                ? versionName.GetString() ?? string.Empty
                : string.Empty;

            var online = 0;
            var max = 0;
            if (root.TryGetProperty("players", out var players))
            {
                if (players.TryGetProperty("online", out var onlineNode) && onlineNode.TryGetInt32(out var o)) online = o;
                if (players.TryGetProperty("max", out var maxNode) && maxNode.TryGetInt32(out var m)) max = m;
            }

            var motd = root.TryGetProperty("description", out var description) ? DescribeMotd(description) : string.Empty;

            return new ServerPing
            {
                Online = true,
                VersionName = version,
                OnlinePlayers = online,
                MaxPlayers = max,
                Motd = motd,
                LatencyMs = clock.ElapsedMilliseconds
            };
        }
        catch (OperationCanceledException)
        {
            return new ServerPing { Online = false, Error = "连接超时（3 秒）" };
        }
        catch (Exception error)
        {
            return new ServerPing { Online = false, Error = error.Message };
        }
    }

    /// <summary>description 可能是纯字符串，也可能是 {text, extra:[{text}]} 的聊天组件。</summary>
    private static string DescribeMotd(JsonElement description)
    {
        switch (description.ValueKind)
        {
            case JsonValueKind.String:
                return description.GetString() ?? string.Empty;
            case JsonValueKind.Object:
                var builder = new StringBuilder();
                AppendChat(builder, description);
                return builder.ToString().Replace("\n", " ").Trim();
            default:
                return string.Empty;
        }
    }

    private static void AppendChat(StringBuilder builder, JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.String)
        {
            builder.Append(node.GetString());
            return;
        }
        if (node.ValueKind != JsonValueKind.Object) return;

        if (node.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String) builder.Append(text.GetString());
        if (node.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in extra.EnumerateArray()) AppendChat(builder, child);
        }
    }

    // ---------- Minecraft 协议的小工具 ----------

    private static async Task WritePacketAsync(NetworkStream stream, byte[] payload, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        WriteVarInt(buffer, payload.Length);
        buffer.Write(payload, 0, payload.Length);
        await stream.WriteAsync(buffer.ToArray(), token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    /// <summary>读一个包（长度前缀 + 包体），跳过包 id 后把剩余字节当 UTF-8 状态 JSON。</summary>
    private static async Task<string> ReadStatusJsonAsync(NetworkStream stream, CancellationToken token)
    {
        var length = await ReadVarIntAsync(stream, token).ConfigureAwait(false);
        if (length <= 0 || length > 4 * 1024 * 1024) return string.Empty;

        var body = new byte[length];
        var read = 0;
        while (read < length)
        {
            var got = await stream.ReadAsync(body.AsMemory(read, length - read), token).ConfigureAwait(false);
            if (got <= 0) return string.Empty;
            read += got;
        }

        // body[0..] 是包 id（varint），状态包是 0x00，占 1 字节
        var offset = 0;
        ReadVarInt(body, ref offset);
        return Encoding.UTF8.GetString(body, offset, body.Length - offset);
    }

    private static async Task<int> ReadVarIntAsync(NetworkStream stream, CancellationToken token)
    {
        var result = 0;
        var shift = 0;
        var buffer = new byte[1];
        while (true)
        {
            var got = await stream.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false);
            if (got <= 0) throw new IOException("连接被服务器关闭");
            var value = buffer[0];
            result |= (value & 0x7f) << shift;
            if ((value & 0x80) == 0) return result;
            shift += 7;
            if (shift > 35) throw new InvalidDataException("VarInt 过长");
        }
    }

    private static void WriteVarInt(Stream stream, int value)
    {
        var remaining = (uint)value;
        do
        {
            var current = (byte)(remaining & 0x7f);
            remaining >>= 7;
            if (remaining != 0) current |= 0x80;
            stream.WriteByte(current);
        }
        while (remaining != 0);
    }

    private static void ReadVarInt(byte[] data, ref int offset)
    {
        var shift = 0;
        while (offset < data.Length)
        {
            var value = data[offset++];
            if ((value & 0x80) == 0) return;
            shift += 7;
            if (shift > 35) return;
        }
    }

    private static void WriteString(Stream stream, string value)
    {
        var raw = Encoding.UTF8.GetBytes(value);
        WriteVarInt(stream, raw.Length);
        stream.Write(raw, 0, raw.Length);
    }
}
