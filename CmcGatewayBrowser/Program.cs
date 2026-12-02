using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CmcGatewayBrowser;

/// <summary>
/// 启动器的内置浏览器宿主：一个极小的 WinForms 窗口 + WebView2，
/// 被 CmcAvalonia 以 <c>CmcGatewayBrowser.exe --url "http://127.0.0.1:5244/"</c> 拉起，
/// 用来在启动器内直接打开 OpenList（网盘网关）的管理页，不依赖系统默认浏览器。
/// </summary>
internal static class Program
{
    private const string MutexName = "Local\\CmcGatewayBrowser";

    [STAThread]
    private static void Main(string[] args)
    {
        var url = Value(args, "--url");
        var data = Value(args, "--data") ?? Path.Combine(AppContext.BaseDirectory, "tmp", "webview2");

        using var mutex = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // 已经有一个宿主窗口：把地址转给它的做法太复杂，这里简单退出，
            // 启动器会认为「已打开」，用户直接看已有窗口即可。
            return;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new BrowserForm(string.IsNullOrWhiteSpace(url) ? "http://127.0.0.1:5244/" : url!, data));
    }

    private static string? Value(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        if (index >= 0 && index + 1 < args.Length) return args[index + 1];

        var inline = args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
        return inline is null ? null : inline[(name.Length + 1)..];
    }
}

internal sealed class BrowserForm : Form
{
    private readonly string _dataRoot;
    private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new()
    {
        Dock = DockStyle.Bottom,
        Height = 26,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(10, 0, 10, 0),
        Text = "正在初始化浏览器…",
    };

    private bool _ready;

    public BrowserForm(string url, string dataRoot)
    {
        _dataRoot = dataRoot;

        Text = "CMC · 网盘网关管理页";
        Width = 1200;
        Height = 830;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(780, 540);
        BackColor = Color.FromArgb(7, 11, 16);
        ForeColor = Color.FromArgb(230, 237, 246);

        Controls.Add(_webView);
        Controls.Add(_status);
        Load += async (_, _) => await InitializeAsync(url);
    }

    private async System.Threading.Tasks.Task InitializeAsync(string url)
    {
        try
        {
            // WebView2 的用户数据目录必须可写；主程序会把数据根下的 tmp 传进来。
            Directory.CreateDirectory(_dataRoot);
            var env = await CoreWebView2Environment.CreateAsync(null, _dataRoot);
            await _webView.EnsureCoreWebView2Async(env);

            _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _webView.CoreWebView2.Settings.AreDevToolsEnabled = true;
            _webView.CoreWebView2.NavigationStarting += (_, e) => _status.Text = "正在打开 " + e.Uri;
            _webView.CoreWebView2.NavigationCompleted += (_, e) =>
            {
                _status.Text = e.IsSuccess
                    ? "已打开：" + _webView.Source
                    : "打开失败（" + e.WebErrorStatus + "）：" + _webView.Source;
            };
            _webView.CoreWebView2.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                _webView.CoreWebView2.Navigate(e.Uri);
            };
            _webView.CoreWebView2.ProcessFailed += (_, e) =>
            {
                _status.Text = "浏览器进程异常：" + e.ProcessFailedKind;
            };

            _ready = true;
            _webView.CoreWebView2.Navigate(url);
        }
        catch (Exception ex)
        {
            _status.Text = "内置浏览器不可用：" + ex.Message;
            try { Clipboard.SetText(url); } catch { /* 剪贴板被占用 */ }

            var hint = new Label
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(24),
                ForeColor = Color.FromArgb(230, 237, 246),
                Text = "内置浏览器初始化失败（可能缺少 WebView2 运行时）。\n\n" +
                       "地址已复制到剪贴板：\n" + url + "\n\n错误信息：" + ex.Message,
            };
            Controls.Add(hint);
            hint.BringToFront();
        }
    }
}
