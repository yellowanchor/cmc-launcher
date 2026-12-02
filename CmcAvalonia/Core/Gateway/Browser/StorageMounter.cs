using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using CmcAvalonia.Core.Gateway;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Gateway.Browser;

/// <summary>
/// OpenList 驱动附加字段（driver/info 的 <c>data.additional</c> 里的一项）。
/// 只保留自动填充需要的部分：字段名、类型、默认值、是否必填、枚举选项。
/// </summary>
public sealed class DriverField
{
    public string Name { get; init; } = "";
    public string Type { get; init; } = "string";
    public string Default { get; init; } = "";
    public bool Required { get; init; }
    public IReadOnlyList<string> Options { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 一个驱动的附加字段模板。
///
/// 正常路径是从 <c>GET /api/admin/driver/info?driver=&lt;Driver&gt;</c> 读（以网关实际值为准，
/// 不硬编码字段名）；接口 404 / 形状不符时用 <see cref="Fallback"/> 里的内置模板兜底。
/// 内置模板是 2026-12 在 OpenList v4.2.10 上实测的字段子集。
/// </summary>
public sealed class DriverTemplate
{
    public string Driver { get; init; } = "";
    public bool FromApi { get; init; }
    public IReadOnlyList<DriverField> Fields { get; init; } = Array.Empty<DriverField>();

    /// <summary>该驱动是否用 Cookie 认证（夸克是，百度/迅雷不是）。</summary>
    public bool SupportsCookie => Fields.Any(f => string.Equals(f.Name, "cookie", StringComparison.Ordinal));

    /// <summary>该驱动实际用什么认证（用于给用户解释为什么不能自动挂 Cookie）。</summary>
    public string CredentialHint
    {
        get
        {
            if (SupportsCookie) return "Cookie";
            if (Fields.Any(f => f.Name == "refresh_token")) return "refresh_token（需要浏览器授权后获取）";
            if (Fields.Any(f => f.Name == "username") && Fields.Any(f => f.Name == "password")) return "账号 + 密码";
            return "该驱动自有的凭据字段";
        }
    }

    /// <summary>
    /// 按模板默认值拼 addition JSON，只把 cookie 换成抓到的串。
    /// bool 必须写成 JSON 布尔（传字符串会被后端 <c>ReadBool</c> 拒绝，实测报错
    /// <c>ReadBool: expect t or f, but found "</c>）。
    /// </summary>
    public JsonObject BuildAddition(string? cookie)
    {
        var obj = new JsonObject();
        foreach (var field in Fields)
        {
            if (string.IsNullOrWhiteSpace(field.Name)) continue;
            if (string.Equals(field.Name, "AdditionVersion", StringComparison.Ordinal)) continue;

            if (string.Equals(field.Name, "cookie", StringComparison.Ordinal))
            {
                obj["cookie"] = cookie ?? "";
                continue;
            }

            switch (field.Type)
            {
                case "bool":
                    obj[field.Name] = IsTruthy(field.Default);
                    break;
                case "number":
                    obj[field.Name] = long.TryParse(field.Default, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                        ? n
                        : 0L;
                    break;
                case "array":
                    // 空数组默认值不写，避免把「未配置」误当成「空列表」提交。
                    if (!string.IsNullOrWhiteSpace(field.Default)) obj[field.Name] = field.Default;
                    break;
                default:
                    obj[field.Name] = field.Default;
                    break;
            }
        }

        if (cookie is not null && !obj.ContainsKey("cookie") && SupportsCookie) obj["cookie"] = cookie;
        return obj;
    }

    internal static bool IsTruthy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return value.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on";
    }

    internal static DriverTemplate Parse(string driver, JsonObject additional)
    {
        var fields = new List<DriverField>();
        foreach (var pair in additional)
        {
            if (pair.Value is not JsonObject meta) continue;
            var type = Str(meta["type"]) ?? "string";
            var options = new List<string>();
            if (meta["options"] is JsonArray optionArray)
            {
                foreach (var option in optionArray)
                {
                    var value = Str(option);
                    if (value is not null) options.Add(value);
                }
            }

            fields.Add(new DriverField
            {
                Name = pair.Key,
                Type = type,
                Default = DefaultText(meta["default"]),
                Required = Bool(meta["required"]),
                Options = options,
            });
        }

        return new DriverTemplate { Driver = driver, FromApi = true, Fields = fields };
    }

    /// <summary>
    /// 内置兜底模板（接口不可用时）。字段以 OpenList v4.2.10 实测为准：
    /// 夸克用 cookie；百度用 refresh_token；迅雷用账号密码——后两个没有 cookie 字段。
    /// </summary>
    public static DriverTemplate Fallback(string driver)
    {
        var quark = new List<DriverField>
        {
            new() { Name = "cookie", Type = "string", Required = true },
            new() { Name = "root_folder_id", Type = "string", Default = "0", Required = true },
            new() { Name = "use_transcoding_address", Type = "bool", Default = "false" },
            new() { Name = "only_list_video_file", Type = "bool", Default = "false" },
        };
        var baidu = new List<DriverField>
        {
            new() { Name = "root_folder_path", Type = "string", Default = "/", Required = true },
            new() { Name = "refresh_token", Type = "string", Required = true },
            new() { Name = "custom_crack_ua", Type = "string", Default = "netdisk", Required = true },
        };
        var thunder = new List<DriverField>
        {
            new() { Name = "username", Type = "string", Required = true },
            new() { Name = "password", Type = "string", Required = true },
            new() { Name = "captcha_token", Type = "string" },
        };

        IReadOnlyList<DriverField> fields;
        if (string.Equals(driver, "Quark", StringComparison.Ordinal) || driver.StartsWith("Quark", StringComparison.Ordinal))
        {
            fields = quark;
        }
        else if (string.Equals(driver, "BaiduNetdisk", StringComparison.Ordinal))
        {
            fields = baidu;
        }
        else if (driver.StartsWith("Thunder", StringComparison.Ordinal))
        {
            fields = thunder;
        }
        else
        {
            fields = new List<DriverField> { new() { Name = "cookie", Type = "string" } };
        }

        return new DriverTemplate { Driver = driver, FromApi = false, Fields = fields };
    }

    private static string? Str(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue value) return value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
        return null;
    }

    private static bool Bool(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            return value.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.String => IsTruthy(value.GetValue<string>()),
                _ => false,
            };
        }
        return false;
    }

    private static string DefaultText(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value)
        {
            return value.GetValueKind() switch
            {
                JsonValueKind.String => value.GetValue<string>(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => value.ToJsonString(),
                JsonValueKind.Null => "",
                _ => value.ToJsonString(),
            };
        }
        return node.ToJsonString();
    }
}

/// <summary>storage/list 里的一条存储（只取本模块关心的字段，原始 JSON 留着做 update 的整对象提交）。</summary>
public sealed class MountedStorage
{
    public int Id { get; init; }
    public string Driver { get; init; } = "";
    public string MountPath { get; init; } = "";
    public string Status { get; init; } = "";
    public bool Disabled { get; init; }
    public string Addition { get; init; } = "";
    public int Order { get; init; }

    /// <summary>原始对象（update 必须整对象回传，只发 id+addition 会被 400 拒绝）。</summary>
    public JsonObject? Raw { get; init; }

    public bool IsWork => string.Equals(Status, "work", StringComparison.OrdinalIgnoreCase);

    /// <summary>界面用的中文状态：正常 / 异常 / 停用。</summary>
    public string StateText => Disabled ? "停用" : IsWork ? "正常" : "异常";

    public string ZhName => DriverNames.Zh.TryGetValue(Driver, out var zh) ? zh : Driver;
}

public sealed class StorageListResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public List<MountedStorage> Items { get; set; } = new();
}

public sealed class ApiResponse
{
    public bool TransportOk { get; set; }
    public int HttpStatus { get; set; }
    public int Code { get; set; } = -1;
    public string Message { get; set; } = "";
    public JsonNode? Data { get; set; }
    public string Raw { get; set; } = "";

    public bool Ok => Code == 200;
}

/// <summary>一次「抓 Cookie → 建/更新存储」的结果，界面只读它。</summary>
public sealed class MountOutcome
{
    public bool Attempted { get; set; }
    public bool Success { get; set; }
    public bool Unsupported { get; set; }
    public bool AlreadyExisted { get; set; }
    public bool Updated { get; set; }

    public string DriveId { get; set; } = "";
    public string DriveName { get; set; } = "";
    public string Driver { get; set; } = "";
    public string MountPath { get; set; } = "";
    public string State { get; set; } = "";
    public int StorageId { get; set; }

    /// <summary>一句中文结论，直接显示（例如「已挂载到 /夸克网盘（状态：异常）」）。</summary>
    public string Message { get; set; } = "";

    /// <summary>失败时原样保留的 <c>{"code":..,"message":".."}</c>，方便用户复制反馈。</summary>
    public string Raw { get; set; } = "";

    /// <summary>打码后的 addition（不把 cookie 明文写进日志/截图）。</summary>
    public string AdditionMasked { get; set; } = "";
}

/// <summary>
/// OpenList 管理 API 的最小客户端 + 「Cookie 自动挂载」编排。
///
/// 只做四件事：登录后的 admin token 由 <see cref="GatewaySession"/> 提供，本类负责
/// <list type="number">
///   <item>拉一次 <c>/api/admin/driver/list</c> 并用实际驱动名做映射（夸克 Quark / 百度 BaiduNetdisk / 迅雷 Thunder）；</item>
///   <item>拉 <c>/api/admin/driver/info</c> 的附加字段模板（失败回退内置模板）；</item>
///   <item><c>storage/create</c> 或幂等的 <c>storage/update</c>（同 driver + 同 mount_path 视为已挂载）；</item>
///   <item>把状态回读成「正常 / 异常 / 停用」。</item>
/// </list>
/// HTTP 全部走 127.0.0.1，显式关掉系统代理（低权限会话里代理设置经常不可用）。
/// </summary>
public sealed class StorageMounter
{
    private static readonly HttpClient Http = CreateHttp();

    private readonly GatewayService _gateway;
    private readonly Func<bool, Task<string?>> _tokenProvider;
    private readonly Dictionary<string, string> _driverMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DriverTemplate> _templates = new(StringComparer.Ordinal);
    private bool _driversLoaded;

    public StorageMounter(GatewayService gateway, Func<bool, Task<string?>> tokenProvider)
    {
        _gateway = gateway;
        _tokenProvider = tokenProvider;
    }

    public string BaseUrl => _gateway.AdminUrl.TrimEnd('/');

    /// <summary>添加存储页（手动填写兜底用）。</summary>
    public string StorageManageUrl => BaseUrl + "/@manage/storages";

    // ---------- 驱动映射 ----------

    /// <summary>网盘 id → OpenList 驱动候选名（按优先级）。以 driver/list 实际返回为准再确认一次。</summary>
    public static IReadOnlyList<string> CandidateDrivers(string driveId) => driveId switch
    {
        "quark" => new[] { "Quark", "QuarkOpen", "QuarkTV" },
        "baidu" => new[] { "BaiduNetdisk" },
        "xunlei" => new[] { "Thunder", "ThunderExpert", "ThunderX" },
        _ => Array.Empty<string>(),
    };

    /// <summary>OpenList 驱动名 → 网盘 id（用于「已挂载网盘」列表反查登录页）。</summary>
    public static string? DriveIdForDriver(string driver)
    {
        if (string.IsNullOrWhiteSpace(driver)) return null;
        if (driver.StartsWith("Quark", StringComparison.Ordinal)) return "quark";
        if (string.Equals(driver, "BaiduNetdisk", StringComparison.Ordinal)) return "baidu";
        if (driver.StartsWith("Thunder", StringComparison.Ordinal)) return "xunlei";
        return null;
    }

    public static bool IsSupportedDriver(string driver) => DriveIdForDriver(driver) is not null;

    /// <summary>按网盘 id 找网关里实际存在的驱动名；网关没运行/驱动缺失时返回 null。</summary>
    public async Task<string?> ResolveDriverAsync(string driveId)
    {
        if (!_driversLoaded) await LoadDriverListAsync();
        foreach (var candidate in CandidateDrivers(driveId))
        {
            if (_driverMap.TryGetValue(candidate, out var actual)) return actual;
        }
        return null;
    }

    /// <summary>网关里所有驱动（英文名 → 实际名），用于日志与排错。</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetDriverMapAsync()
    {
        if (!_driversLoaded) await LoadDriverListAsync();
        return _driverMap;
    }

    private async Task LoadDriverListAsync()
    {
        var response = await CallAsync(HttpMethod.Get, "/api/admin/driver/list");
        if (!response.Ok)
        {
            _driverMap.Clear();
            _driversLoaded = false;
            return;
        }

        _driverMap.Clear();
        if (response.Data is JsonObject obj)
        {
            foreach (var pair in obj) _driverMap[pair.Key] = pair.Key;
        }
        else if (response.Data is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonValue value && value.GetValueKind() == JsonValueKind.String)
                {
                    var name = value.GetValue<string>();
                    _driverMap[name] = name;
                }
            }
        }
        _driversLoaded = _driverMap.Count > 0;
    }

    // ---------- 模板 ----------

    /// <summary>取驱动附加字段模板：优先 driver/info，接口失败用内置模板。</summary>
    public async Task<DriverTemplate> GetTemplateAsync(string driver)
    {
        if (_templates.TryGetValue(driver, out var cached)) return cached;

        var response = await CallAsync(HttpMethod.Get, "/api/admin/driver/info?driver=" + Uri.EscapeDataString(driver));
        DriverTemplate? template = null;
        if (response.Ok && response.Data is JsonObject data && data["additional"] is JsonObject additional && additional.Count > 0)
        {
            template = DriverTemplate.Parse(driver, additional);
        }

        template ??= DriverTemplate.Fallback(driver);
        _templates[driver] = template;
        return template;
    }

    // ---------- 存储 ----------

    public async Task<StorageListResult> ListStoragesAsync()
    {
        var result = new StorageListResult();
        var response = await CallAsync(HttpMethod.Get, "/api/admin/storage/list");
        if (!response.Ok)
        {
            result.Error = string.IsNullOrWhiteSpace(response.Message) ? "storage/list 调用失败" : response.Message;
            return result;
        }

        if (response.Data is JsonObject data && data["content"] is JsonArray array)
        {
            foreach (var node in array)
            {
                if (node is not JsonObject item) continue;
                var id = Int(item["id"]);
                if (id <= 0) continue;
                result.Items.Add(new MountedStorage
                {
                    Id = id,
                    Driver = Str(item["driver"]),
                    MountPath = Str(item["mount_path"]),
                    Status = Str(item["status"]),
                    Disabled = item["disabled"] is JsonValue dv && dv.GetValueKind() == JsonValueKind.True,
                    Addition = Str(item["addition"]),
                    Order = Int(item["order"]),
                    Raw = (JsonObject)item.DeepClone(),
                });
            }
            result.Ok = true;
            return result;
        }

        result.Error = "storage/list 返回形状不符（没有 data.content 数组）";
        return result;
    }

    /// <summary>只返回夸克 / 百度 / 迅雷三类驱动的挂载。</summary>
    public async Task<StorageListResult> ListMountedStoragesAsync()
    {
        var result = await ListStoragesAsync();
        if (result.Ok) result.Items = result.Items.Where(x => IsSupportedDriver(x.Driver)).ToList();
        return result;
    }

    /// <summary>
    /// 抓完 Cookie 后的主流程：建新存储，或对同 driver + 同 mount_path 的已有存储做 update。
    /// <paramref name="updateStorageId"/> 非空时按 id 更新（「更新 Cookie」入口），且不改 mount_path。
    /// </summary>
    public async Task<MountOutcome> MountCookieAsync(CookieDrive drive, string cookieHeader, string? mountPathOverride, int? updateStorageId)
    {
        var outcome = new MountOutcome { Attempted = true, DriveId = drive.Id, DriveName = drive.Name };
        var driver = await ResolveDriverAsync(drive.Id);
        if (driver is null)
        {
            outcome.Message = "网关的驱动列表里没有找到 " + drive.Name + " 对应驱动（候选：" +
                              string.Join(" / ", CandidateDrivers(drive.Id)) + "）。请确认网关已启动、版本支持该驱动。";
            return outcome;
        }
        outcome.Driver = driver;

        var template = await GetTemplateAsync(driver);
        if (!template.SupportsCookie)
        {
            outcome.Unsupported = true;
            outcome.Message = driver + "（" + (DriverNames.Zh.TryGetValue(driver, out var zh) ? zh : driver) + "）在 OpenList 里不使用 Cookie 认证，而是 " +
                              template.CredentialHint + "，所以没有自动建存储。Cookie 已复制到剪贴板，可在添加页手动使用。";
            return outcome;
        }

        var list = await ListStoragesAsync();
        if (!list.Ok)
        {
            outcome.Message = "读取已挂载存储失败：" + list.Error;
            return outcome;
        }

        MountedStorage? existing = null;
        if (updateStorageId is int id)
        {
            existing = list.Items.FirstOrDefault(x => x.Id == id);
            if (existing is null)
            {
                outcome.Message = "要更新的存储（id=" + id + "）已经不在列表里，请刷新后重试。";
                return outcome;
            }
        }
        else
        {
            var mountPathWanted = NormalizeMountPath(mountPathOverride ?? "/" + drive.Name);
            existing = list.Items.FirstOrDefault(x =>
                string.Equals(x.Driver, driver, StringComparison.Ordinal) &&
                PathsEqual(x.MountPath, mountPathWanted));
        }

        var mountPath = existing?.MountPath ?? NormalizeMountPath(mountPathOverride ?? "/" + drive.Name);
        outcome.MountPath = mountPath;
        var addition = template.BuildAddition(cookieHeader);
        outcome.AdditionMasked = MaskAddition(addition);

        ApiResponse response;
        if (existing is not null)
        {
            outcome.AlreadyExisted = true;
            outcome.Updated = true;
            response = await UpdateStorageAsync(existing, addition);
            if (!response.Ok && !IsInitOnlyFailure(response))
            {
                outcome.Message = "更新已有挂载失败：" + TranslateError(response);
                outcome.Raw = response.Raw;
                return outcome;
            }
        }
        else
        {
            response = await CreateStorageAsync(driver, mountPath, addition, list.Items.Count);
            if (!response.Ok && CreatedId(response) <= 0 && template.FromApi)
            {
                // driver/info 的模板可能比后端结构体更严（多了字段/枚举对不上）：用内置最小模板再试一次。
                var fallback = DriverTemplate.Fallback(driver).BuildAddition(cookieHeader);
                response = await CreateStorageAsync(driver, mountPath, fallback, list.Items.Count);
                if (response.Ok || CreatedId(response) > 0) outcome.AdditionMasked = MaskAddition(fallback);
            }

            var createdId = CreatedId(response);
            if (!response.Ok && createdId <= 0)
            {
                outcome.Message = "自动挂载失败：" + TranslateError(response);
                outcome.Raw = response.Raw;
                return outcome;
            }
            if (createdId > 0) outcome.StorageId = createdId;
        }

        // 无论 create 返回 200 还是「已创建但初始化失败」，都以 storage/list 的实际状态为准。
        var fresh = await ListStoragesAsync();
        MountedStorage? item = fresh.Ok
            ? fresh.Items.FirstOrDefault(x => outcome.StorageId > 0
                ? x.Id == outcome.StorageId
                : string.Equals(x.Driver, driver, StringComparison.Ordinal) && PathsEqual(x.MountPath, mountPath))
            : null;
        if (item is not null) outcome.StorageId = item.Id;
        outcome.State = item?.StateText ?? "未知";
        outcome.Success = true;
        outcome.Raw = response.Raw;
        outcome.Message = (existing is not null ? "已有同名挂载，已更新 Cookie" : "已挂载到 " + mountPath) +
                          "（状态：" + outcome.State + "）";
        if (!response.Ok) outcome.Raw = response.Raw;
        return outcome;
    }

    private async Task<ApiResponse> CreateStorageAsync(string driver, string mountPath, JsonObject addition, int order)
    {
        var body = new JsonObject
        {
            ["mount_path"] = mountPath,
            ["order"] = order,
            ["driver"] = driver,
            ["cache_expiration"] = 30,
            ["status"] = "work",
            ["addition"] = addition.ToJsonString(JsonOpts),
            ["remark"] = "由 CMC 启动器自动挂载",
            ["order_by"] = "name",
            ["order_direction"] = "asc",
            ["extract_folder"] = "",
            ["web_proxy"] = false,
            ["webdav_policy"] = "native_proxy",
            ["down_proxy_url"] = "",
        };
        return await CallAsync(HttpMethod.Post, "/api/admin/storage/create", body);
    }

    /// <summary>
    /// update 必须回传整对象：只发 id+addition 会被后端 400（MountPath required）。
    /// 这里从 storage/list 的原始 JSON 复制，去掉 status/modified/disabled（只读字段），只换 addition。
    /// </summary>
    private async Task<ApiResponse> UpdateStorageAsync(MountedStorage existing, JsonObject addition)
    {
        if (existing.Raw is null)
        {
            return new ApiResponse { Code = -1, Message = "缺少 storage/list 原始对象，无法整对象提交 update" };
        }

        var body = (JsonObject)existing.Raw.DeepClone();
        body.Remove("status");
        body.Remove("modified");
        body.Remove("disabled");
        body["addition"] = addition.ToJsonString(JsonOpts);
        return await CallAsync(HttpMethod.Post, "/api/admin/storage/update", body);
    }

    public async Task<ApiResponse> DeleteStorageAsync(int id)
    {
        return await CallAsync(HttpMethod.Post, "/api/admin/storage/delete?id=" + id);
    }

    // ---------- HTTP 基础 ----------

    private static HttpClient CreateHttp()
    {
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = true };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private async Task<ApiResponse> CallAsync(HttpMethod method, string path, JsonNode? body = null, bool retryAuth = true)
    {
        var response = new ApiResponse();
        string? token = null;
        try
        {
            token = await _tokenProvider(false);
        }
        catch (Exception ex)
        {
            response.Message = "获取管理 token 失败：" + ex.Message;
            return response;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            response.Message = "拿不到管理 token（网关可能没启动，或 admin 账号未初始化）";
            return response;
        }

        try
        {
            using var request = new HttpRequestMessage(method, BaseUrl + path);
            request.Headers.TryAddWithoutValidation("Authorization", token);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(JsonOpts), Encoding.UTF8, "application/json");
            }

            using var http = await Http.SendAsync(request);
            response.HttpStatus = (int)http.StatusCode;
            response.TransportOk = true;
            var text = await http.Content.ReadAsStringAsync();
            response.Raw = text;
            ParseBody(response, text);

            if (response.HttpStatus == 401 && retryAuth)
            {
                // token 过期：强刷一次再重试（force=true）。
                var refreshed = await _tokenProvider(true);
                if (!string.IsNullOrWhiteSpace(refreshed))
                {
                    using var retry = new HttpRequestMessage(method, BaseUrl + path);
                    retry.Headers.TryAddWithoutValidation("Authorization", refreshed);
                    if (body is not null)
                    {
                        retry.Content = new StringContent(body.ToJsonString(JsonOpts), Encoding.UTF8, "application/json");
                    }
                    using var second = await Http.SendAsync(retry);
                    response.HttpStatus = (int)second.StatusCode;
                    var retryText = await second.Content.ReadAsStringAsync();
                    response.Raw = retryText;
                    ParseBody(response, retryText);
                }
            }
        }
        catch (Exception ex)
        {
            response.Code = -1;
            response.Message = "请求网关失败：" + ex.Message;
        }

        return response;
    }

    private static void ParseBody(ApiResponse response, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var node = JsonNode.Parse(text);
            if (node is JsonObject obj)
            {
                response.Code = Int(obj["code"]);
                response.Message = Str(obj["message"]);
                response.Data = obj["data"];
            }
        }
        catch (JsonException)
        {
            // 非 JSON（例如 404 的 HTML 页）：Code 保持 -1，Raw 里原样留给用户看。
        }
    }

    private static bool IsInitOnlyFailure(ApiResponse response)
    {
        return response.Message?.IndexOf("failed init storage", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string TranslateError(ApiResponse response)
    {
        if (!string.IsNullOrWhiteSpace(response.Message)) return response.Message;
        if (response.HttpStatus >= 400) return "HTTP " + response.HttpStatus + "（" + Shorten(response.Raw) + "）";
        return "未知错误（" + Shorten(response.Raw) + "）";
    }

    private static int CreatedId(ApiResponse response)
    {
        return response.Data is JsonObject data ? Int(data["id"]) : 0;
    }

    /// <summary>只用于日志/界面的打码 JSON：cookie、refresh_token、password 等一律只留前 4 位。</summary>
    public static string MaskAddition(JsonObject addition)
    {
        var clone = (JsonObject)addition.DeepClone();
        foreach (var key in clone.Select(p => p.Key).ToList())
        {
            if (!IsSecretField(key)) continue;
            var value = Str(clone[key]);
            clone[key] = MaskValue(value);
        }
        return clone.ToJsonString(JsonOpts);
    }

    public static string MaskAddition(string? additionJson)
    {
        if (string.IsNullOrWhiteSpace(additionJson)) return "";
        try
        {
            return additionJson.TrimStart().StartsWith("{", StringComparison.Ordinal) && JsonNode.Parse(additionJson) is JsonObject obj
                ? MaskAddition(obj)
                : additionJson;
        }
        catch (JsonException)
        {
            return "（addition 不是合法 JSON）";
        }
    }

    private static bool IsSecretField(string name)
    {
        return name.Contains("cookie", StringComparison.OrdinalIgnoreCase)
               || name.Contains("token", StringComparison.OrdinalIgnoreCase)
               || name.Contains("password", StringComparison.OrdinalIgnoreCase)
               || name.Contains("secret", StringComparison.OrdinalIgnoreCase);
    }

    private static string MaskValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Length <= 8) return "****";
        return value[..4] + "****（" + value.Length + " 字符）";
    }

    private static string Shorten(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "空响应";
        var oneLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return oneLine.Length <= 300 ? oneLine : oneLine[..300] + "…";
    }

    /// <summary>
    /// 「在添加页手动填写」的注入脚本（best-effort）。分三相执行，因为 WebView2 的
    /// <c>ExecuteScriptAsync</c> 不会等待 Promise 结果：
    /// <list type="bullet">
    ///   <item><c>open</c>：点「添加」按钮；</item>
    ///   <item><c>driver</c>：在驱动卡片里点夸克 / 百度 / 迅雷；</item>
    ///   <item><c>fill</c>：按 label 关键词找 Cookie 与挂载路径输入框，用原生 setter 写值并派发 input/change 事件。</item>
    /// </list>
    /// 返回一个同步对象（WebView2 会序列化成 JSON），选不到元素时对应字段为 false，由调用方给文字提示。
    /// </summary>
    public static string BuildManualFillScript(string phase, string driver, string driveName, string mountPath, string cookie)
    {
        var context = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["phase"] = phase,
            ["driver"] = driver,
            ["zh"] = driveName,
            ["mount"] = mountPath,
            ["cookie"] = cookie,
        }, JsonOpts);

        return
            "(function () {\n" +
            "  var C = " + context + ";\n" +
            "  function norm(s) { return (s || '').replace(/\\s+/g, '').toLowerCase(); }\n" +
            "  function visible(el) {\n" +
            "    if (!el || !el.getBoundingClientRect) return false;\n" +
            "    var r = el.getBoundingClientRect();\n" +
            "    var st = getComputedStyle(el);\n" +
            "    return r.width > 0 && r.height > 0 && st.visibility !== 'hidden' && st.display !== 'none';\n" +
            "  }\n" +
            "  function clickAdd() {\n" +
            "    var els = [].slice.call(document.querySelectorAll('button,a,[role=button],.hope-button'));\n" +
            "    for (var i = 0; i < els.length; i++) {\n" +
            "      var t = (els[i].innerText || '').trim();\n" +
            "      if ((t === '添加' || /^add$/i.test(t)) && visible(els[i])) { els[i].click(); return true; }\n" +
            "    }\n" +
            "    return false;\n" +
            "  }\n" +
            "  function clickDriver() {\n" +
            "    var nodes = [].slice.call(document.querySelectorAll('div,button,li,span,a'));\n" +
            "    var hits = [];\n" +
            "    for (var i = 0; i < nodes.length; i++) {\n" +
            "      var el = nodes[i];\n" +
            "      var t = norm(el.innerText);\n" +
            "      if (t !== norm(C.driver) && t !== norm(C.zh)) continue;\n" +
            "      if (!visible(el)) continue;\n" +
            "      hits.push(el);\n" +
            "    }\n" +
            "    hits.sort(function (a, b) { return a.querySelectorAll('*').length - b.querySelectorAll('*').length; });\n" +
            "    if (!hits.length) return false;\n" +
            "    var target = hits[0].closest('button,[role=button],a,.hope-card,.hope-list-item') || hits[0];\n" +
            "    target.click();\n" +
            "    return true;\n" +
            "  }\n" +
            "  function labelOf(el) {\n" +
            "    var node = el;\n" +
            "    for (var i = 0; i < 5 && node; i++) {\n" +
            "      var t = node.innerText || '';\n" +
            "      if (t && t.length < 400) return norm(t);\n" +
            "      node = node.parentElement;\n" +
            "    }\n" +
            "    return '';\n" +
            "  }\n" +
            "  function setValue(el, val) {\n" +
            "    var proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;\n" +
            "    var desc = Object.getOwnPropertyDescriptor(proto, 'value');\n" +
            "    if (desc && desc.set) desc.set.call(el, val); else el.value = val;\n" +
            "    el.dispatchEvent(new Event('input', { bubbles: true }));\n" +
            "    el.dispatchEvent(new Event('change', { bubbles: true }));\n" +
            "  }\n" +
            "  function fill(keywords, val) {\n" +
            "    var inputs = [].slice.call(document.querySelectorAll('input,textarea'));\n" +
            "    for (var i = 0; i < inputs.length; i++) {\n" +
            "      var el = inputs[i];\n" +
            "      if (!visible(el)) continue;\n" +
            "      if (el.type === 'checkbox' || el.type === 'radio' || el.type === 'password') continue;\n" +
            "      var lab = labelOf(el);\n" +
            "      for (var k = 0; k < keywords.length; k++) {\n" +
            "        if (lab.indexOf(keywords[k]) >= 0) { setValue(el, val); return true; }\n" +
            "      }\n" +
            "    }\n" +
            "    return false;\n" +
            "  }\n" +
            "  var out = { phase: C.phase, href: location.href, addClicked: false, driverClicked: false, cookieFilled: false, mountFilled: false };\n" +
            "  if (C.phase === 'open') out.addClicked = clickAdd();\n" +
            "  else if (C.phase === 'driver') out.driverClicked = clickDriver();\n" +
            "  else if (C.phase === 'fill') {\n" +
            "    out.cookieFilled = fill(['cookie', 'cookies'], C.cookie);\n" +
            "    out.mountFilled = fill(['挂载路径', 'mountpath', 'mount_path', 'mount path'], C.mount);\n" +
            "  }\n" +
            "  return out;\n" +
            "})();";
    }

    public static string NormalizeMountPath(string? path)
    {
        var value = (path ?? "").Trim().Replace('\\', '/');
        if (value.Length == 0) value = "/";
        if (!value.StartsWith("/", StringComparison.Ordinal)) value = "/" + value;
        while (value.Length > 1 && value.EndsWith("/", StringComparison.Ordinal)) value = value[..^1];
        return value;
    }

    private static bool PathsEqual(string? a, string? b)
    {
        return string.Equals(NormalizeMountPath(a), NormalizeMountPath(b), StringComparison.OrdinalIgnoreCase);
    }

    private static int Int(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            switch (value.GetValueKind())
            {
                case JsonValueKind.Number:
                    return value.TryGetValue<int>(out var number) ? number : 0;
                case JsonValueKind.String:
                    return int.TryParse(value.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            }
        }
        return 0;
    }

    private static string Str(JsonNode? node)
    {
        if (node is null) return "";
        if (node is JsonValue value)
        {
            return value.GetValueKind() switch
            {
                JsonValueKind.String => value.GetValue<string>(),
                JsonValueKind.Null => "",
                _ => value.ToJsonString(),
            };
        }
        return "";
    }
}
