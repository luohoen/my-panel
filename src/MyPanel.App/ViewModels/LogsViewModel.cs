using System.Collections.ObjectModel;
using System.Diagnostics;
using MyPanel.Core.Engine;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;
using MyPanel.Localization;

namespace MyPanel.App.ViewModels;

public sealed record LogSource(string Key, string Label);

public sealed class LogsViewModel : ObservableObject
{
    private readonly PanelEngine _engine;
    private LogSource? _selected;
    private string _logText = "";
    private bool _autoScroll = true;

    public LogsViewModel(PanelEngine engine)
    {
        _engine = engine;
        RefreshSources();
        RefreshCommand = new RelayCommand(Refresh);
        ClearCommand = new RelayCommand(Clear);
        OpenFolderCommand = new RelayCommand(() =>
        {
            try { Process.Start("explorer.exe", _engine.Paths.LogsDir); } catch { }
        });
    }

    public ObservableCollection<LogSource> Sources { get; } = [];
    public LogSource? Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) Refresh(); }
    }
    public string LogText { get => _logText; set => Set(ref _logText, value); }
    public bool AutoScroll { get => _autoScroll; set => Set(ref _autoScroll, value); }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ClearCommand { get; }
    public RelayCommand OpenFolderCommand { get; }

    public void RefreshSources()
    {
        var previous = _selected?.Key;
        var list = new List<LogSource> { new("panel", L.T("面板主日志")) };
        foreach (var kind in Enum.GetValues<ServiceKind>())
            list.Add(new LogSource(PanelEngine.SvcKey(kind), L.T(KindText.Service(kind))));
        foreach (var site in _engine.Config.Sites)
            list.Add(new LogSource(PanelEngine.SiteKey(site), L.T("站点 · ") + site.Name));
        foreach (var php in _engine.Config.Sites.Where(s => s.Kind == SiteKind.Php)
                     .Select(s => s.RuntimeVersion).Distinct())
            list.Add(new LogSource(PanelEngine.PhpKey(php), "PHP-CGI · " + php));
        Sources.ReplaceWith(list);
        _selected = Sources.FirstOrDefault(s => s.Key == previous) ?? Sources.FirstOrDefault();
        OnPropertyChanged(nameof(Selected));
        Refresh();
    }

    public void Refresh()
    {
        if (_selected is null) return;
        LogText = _selected.Key == "panel"
            ? string.Join(Environment.NewLine, PanelLog.Snapshot())
            : PanelLog.Tail(_engine.LogPath(_selected.Key), 300);
    }

    private void Clear()
    {
        if (_selected is null) return;
        try
        {
            if (_selected.Key == "panel")
            {
                PanelLog.Clear();
            }
            else if (!PanelLog.ClearFile(_engine.LogPath(_selected.Key)))
            {
                PanelLog.Warn("Failed to clear log: " + _selected.Key);
                return;
            }
            LogText = "";
        }
        catch (Exception ex) { PanelLog.Warn("Failed to clear log: " + L.En(ex.Message)); }
    }
}
