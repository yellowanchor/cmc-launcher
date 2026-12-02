using System;
using System.Collections.Generic;
using System.Text.Json;

namespace CmcAvalonia.Core.Gateway.Browser;

/// <summary>
/// OpenList 驱动名的中文对照表 + 注入到管理页的「界面汉化」脚本。
///
/// 驱动名来自 OpenList 的驱动元数据（英文，例如 <c>Quark</c>、<c>BaiduNetdisk</c>），
/// 前端 SPA 直接把它当显示文本用。这里只替换 <b>显示文本</b>，绝不改 option 的
/// <c>value</c>/<c>data-*</c> 属性——提交时后端拿到的仍然是英文驱动 id。
///
/// 字典单独放在这里，以后新增驱动只要补一行；键必须与 OpenList <c>/api/admin/driver/list</c>
/// 返回的键完全一致（大小写敏感）。2026-12 实测 OpenList v4.2.9 共 94 个驱动。
/// </summary>
public static class DriverNames
{
    /// <summary>英文驱动名 → 中文显示名。故意保留 OneDrive/WebDAV/S3 等品牌名。</summary>
    public static readonly IReadOnlyDictionary<string, string> Zh = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["115 Cloud"] = "115 网盘（Cookie）",
        ["115 Open"] = "115 网盘",
        ["115 Share"] = "115 网盘分享",
        ["123 Open"] = "123 网盘（开放接口）",
        ["123Pan"] = "123 网盘",
        ["123PanLink"] = "123 网盘秒传链接",
        ["123PanShare"] = "123 网盘分享",
        ["139Yun"] = "移动云盘（139）",
        ["189Cloud"] = "天翼云盘（189）",
        ["189CloudPC"] = "天翼云盘（189 PC）",
        ["189CloudTV"] = "天翼云盘（189 TV）",
        ["AList V3"] = "AList V3",
        ["AliDoc"] = "阿里文档",
        ["Alias"] = "别名目录",
        ["Aliyundrive"] = "阿里云盘（旧版）",
        ["AliyundriveOpen"] = "阿里云盘",
        ["AliyundriveShare"] = "阿里云盘分享",
        ["AutoIndex"] = "自动索引",
        ["Azure Blob Storage"] = "Azure Blob 存储",
        ["BaiduNetdisk"] = "百度网盘",
        ["BaiduPhoto"] = "百度相册",
        ["Bunny Storage"] = "Bunny 存储",
        ["CNB Releases"] = "CNB 发行版",
        ["ChaoXingGroupDrive"] = "超星群组盘",
        ["Chunk"] = "分片存储（Chunk）",
        ["Cloudreve"] = "Cloudreve",
        ["Cloudreve V4"] = "Cloudreve V4",
        ["Crypt"] = "加密目录（Crypt）",
        ["CtFile"] = "城通网盘",
        ["Degoo"] = "Degoo",
        ["Doge"] = "Doge 网盘",
        ["Doubao"] = "豆包",
        ["DoubaoNew"] = "豆包（新版）",
        ["DoubaoShare"] = "豆包分享",
        ["Dropbox"] = "Dropbox",
        ["Emby"] = "Emby",
        ["FTP"] = "FTP",
        ["FebBox"] = "FebBox",
        ["FeijiPan"] = "飞机盘",
        ["GitHub API"] = "GitHub API",
        ["GitHub Releases"] = "GitHub 发行版",
        ["GoogleDrive"] = "Google 云端硬盘",
        ["GooglePhoto"] = "Google 相册",
        ["GuangYaPan"] = "光雅盘",
        ["HalalCloud"] = "清真云",
        ["HalalCloudOpen"] = "清真云（开放接口）",
        ["ILanZou"] = "蓝奏云（iLanzou）",
        ["IPFS API"] = "IPFS API",
        ["KodBox"] = "可道云（KodBox）",
        ["Lanzou"] = "蓝奏云",
        ["LenovoNasShare"] = "联想 NAS 分享",
        ["Local"] = "本机存储",
        ["MediaFire"] = "MediaFire",
        ["MediaTrack"] = "MediaTrack",
        ["Mega_nz"] = "MEGA",
        ["Misskey"] = "Misskey",
        ["MoPan"] = "魔盘",
        ["NeteaseMusic"] = "网易云音乐",
        ["Onedrive"] = "OneDrive",
        ["Onedrive Sharelink"] = "OneDrive 分享链接",
        ["OnedriveAPP"] = "OneDrive 应用",
        ["OpenList"] = "OpenList",
        ["OpenListShare"] = "OpenList 分享",
        ["PikPak"] = "PikPak",
        ["PikPakShare"] = "PikPak 分享",
        ["ProtonDrive"] = "Proton Drive",
        ["Quark"] = "夸克网盘",
        ["QuarkOpen"] = "夸克网盘（开放接口）",
        ["QuarkTV"] = "夸克 TV",
        ["S3"] = "S3 对象存储",
        ["SFTP"] = "SFTP",
        ["SMB"] = "SMB",
        ["Seafile"] = "Seafile",
        ["Strm"] = "Strm 列表",
        ["Teambition"] = "Teambition",
        ["Teldrive"] = "Telegram 网盘（Teldrive）",
        ["Terabox"] = "Terabox",
        ["Thunder"] = "迅雷云盘",
        ["ThunderBrowser"] = "迅雷浏览器",
        ["ThunderBrowserExpert"] = "迅雷浏览器（专家）",
        ["ThunderExpert"] = "迅雷云盘（专家）",
        ["ThunderX"] = "迅雷云盘 X",
        ["ThunderXExpert"] = "迅雷云盘 X（专家）",
        ["UC"] = "UC 网盘",
        ["UCTV"] = "UC TV",
        ["USS"] = "USS",
        ["UrlTree"] = "URL 树",
        ["Virtual"] = "虚拟目录",
        ["WPS"] = "WPS 云文档",
        ["WebDav"] = "WebDAV",
        ["WeiYun"] = "微云",
        ["WoPan"] = "联通网盘",
        ["YandexDisk"] = "Yandex 磁盘",
        ["cloudflare_imgbed"] = "Cloudflare 图床",

        // 下面几个是用户口语/旧版文档里常见的写法，OpenList 当前版本不会返回，
        // 但页面 title 或旧版前端里可能以这些拼写出现，一并兼容。
        ["OneDrive"] = "OneDrive",
        ["WebDAV"] = "WebDAV",
        ["Google Photos"] = "Google 相册",
        ["Baidu Netdisk"] = "百度网盘",
    };

    /// <summary>
    /// 生成「文档创建前」执行的汉化脚本：SPA 切页/弹窗动态插入的节点也要翻译，
    /// 所以 MutationObserver + 800ms setInterval 双保险；翻译是幂等的（重复跑不会叠加）。
    /// </summary>
    public static string BuildScript()
    {
        var json = JsonSerializer.Serialize(Zh);
        return
            "(function () {\n" +
            "  if (window.__CMC_DRIVER_ZH__) return;\n" +
            "  window.__CMC_DRIVER_ZH__ = true;\n" +
            "  var map = " + json + ";\n" +
            "  var keys = Object.keys(map).sort(function (a, b) { return b.length - a.length; });\n" +
            "  var SKIP = { SCRIPT: 1, STYLE: 1, CODE: 1, PRE: 1, TEXTAREA: 1, INPUT: 1, NOSCRIPT: 1 };\n" +
            "  function translate(raw) {\n" +
            "    if (!raw) return raw;\n" +
            "    var m = /^(\\s*)([\\s\\S]*?)(\\s*)$/.exec(raw);\n" +
            "    if (!m) return raw;\n" +
            "    var core = m[2];\n" +
            "    if (!core || core.length > 120) return raw;\n" +
            "    if (Object.prototype.hasOwnProperty.call(map, core)) return m[1] + map[core] + m[3];\n" +
            "    var out = core;\n" +
            "    for (var i = 0; i < keys.length; i++) {\n" +
            "      var k = keys[i];\n" +
            "      if (k.length < 4) continue;\n" +
            "      if (out.indexOf(map[k]) >= 0) continue;\n" +
            "      var idx = out.indexOf(k);\n" +
            "      while (idx >= 0) {\n" +
            "        var before = idx === 0 ? '' : out.charAt(idx - 1);\n" +
            "        var after = idx + k.length >= out.length ? '' : out.charAt(idx + k.length);\n" +
            "        var okBefore = before === '' || /[\\s(\\[\\{（【,，、/|:：]/.test(before);\n" +
            "        var okAfter = after === '' || /[\\s)\\]\\}）】,，、/|:：]/.test(after);\n" +
            "        if (okBefore && okAfter) {\n" +
            "          out = out.slice(0, idx) + map[k] + out.slice(idx + k.length);\n" +
            "          idx = out.indexOf(k, idx + map[k].length);\n" +
            "        } else {\n" +
            "          idx = out.indexOf(k, idx + k.length);\n" +
            "        }\n" +
            "      }\n" +
            "    }\n" +
            "    return out === core ? raw : (m[1] + out + m[3]);\n" +
            "  }\n" +
            "  function translateTextNode(node) {\n" +
            "    if (!node || node.nodeType !== 3) return;\n" +
            "    var parent = node.parentElement;\n" +
            "    if (parent && (SKIP[parent.tagName] || parent.isContentEditable)) return;\n" +
            "    var next = translate(node.nodeValue);\n" +
            "    if (next !== node.nodeValue) node.nodeValue = next;\n" +
            "  }\n" +
            "  function scan(root) {\n" +
            "    if (!root) return;\n" +
            "    if (root.nodeType === 3) { translateTextNode(root); return; }\n" +
            "    if (root.nodeType !== 1 && root.nodeType !== 9 && root.nodeType !== 11) return;\n" +
            "    if (root.nodeType === 1 && (SKIP[root.tagName] || root.isContentEditable)) return;\n" +
            "    var walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT, null);\n" +
            "    var node;\n" +
            "    while ((node = walker.nextNode())) translateTextNode(node);\n" +
            "  }\n" +
            "  function scanAll() { scan(document.body || document.documentElement); }\n" +
            "  if (document.readyState === 'loading') {\n" +
            "    document.addEventListener('DOMContentLoaded', scanAll, { once: true });\n" +
            "  } else {\n" +
            "    scanAll();\n" +
            "  }\n" +
            "  var timer = 0;\n" +
            "  var observer = new MutationObserver(function (mutations) {\n" +
            "    for (var i = 0; i < mutations.length; i++) {\n" +
            "      var mu = mutations[i];\n" +
            "      if (mu.type === 'characterData') { translateTextNode(mu.target); continue; }\n" +
            "      for (var j = 0; j < mu.addedNodes.length; j++) scan(mu.addedNodes[j]);\n" +
            "    }\n" +
            "  });\n" +
            "  function attach() {\n" +
            "    if (!document.documentElement) { setTimeout(attach, 100); return; }\n" +
            "    observer.observe(document.documentElement, { childList: true, subtree: true, characterData: true });\n" +
            "  }\n" +
            "  attach();\n" +
            "  setInterval(function () {\n" +
            "    if (timer) return;\n" +
            "    timer = setTimeout(function () { timer = 0; scanAll(); }, 0);\n" +
            "  }, 800);\n" +
            "})();";
    }
}
