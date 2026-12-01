using System;
using Avalonia.Controls;
using CmcAvalonia.Core;

namespace CmcAvalonia.Views.Pages;

/// <summary>
/// 设置页：读写 CMC/settings.json（与 Electron 版共用同一份配置）。
/// 构造函数注入路径、设置快照、日志回调与保存后的回调，避免页面去碰全局单例。
/// </summary>
public partial class SettingsPage : UserControl, ILauncherPage
{
    private CmcPaths? _paths;
    private CmcSettings? _settings;
    private Action<string> _log = _ => { };
    private Action _onSaved = () => { };

    public SettingsPage()
    {
        InitializeComponent();
    }

    public SettingsPage(CmcPaths paths, CmcSettings settings, Action<string> log, Action onSaved) : this()
    {
        _paths = paths;
        _settings = settings;
        _log = log;
        _onSaved = onSaved;
        OnActivated();
    }

    public void OnActivated()
    {
        var paths = _paths;
        var settings = _settings;
        if (paths is null || settings is null) return;

        RootText.Text = "配置文件：" + System.IO.Path.Combine(paths.DataDir, "settings.json");
        MemoryText.Text = $"当前内存：{settings.MemoryMb} MB";
        JavaText.Text = string.IsNullOrWhiteSpace(settings.JavaPath) ? "Java：自动" : "Java：" + settings.JavaPath;
        WindowText.Text = $"窗口：{settings.WindowWidth}×{settings.WindowHeight}";
    }
}
