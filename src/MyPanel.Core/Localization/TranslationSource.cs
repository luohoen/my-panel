using System.Collections.Generic;
using System.ComponentModel;

namespace MyPanel.Localization;

/// <summary>
/// XAML 本地化绑定源：每个 key 对应一个 <see cref="TranslationEntry"/>，
/// 切换语言时通知所有条目刷新，{loc:Loc 中文原文} 绑定随之即时更新。
/// </summary>
public sealed class TranslationSource : INotifyPropertyChanged
{
    public static readonly TranslationSource Instance = new();

    private readonly Dictionary<string, TranslationEntry> _entries = new(StringComparer.Ordinal);

    private TranslationSource()
    {
        // 任何一次 L.Apply 引起的语言切换都自动刷新所有 XAML 文案，调用方无需手动 Refresh。
        L.Changed += Refresh;
    }

    public string this[string key] => L.T(key);

    /// <summary>取得某个文案 key 对应的可通知绑定源（同一个 key 复用同一个对象）。</summary>
    public TranslationEntry Entry(string key)
    {
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new TranslationEntry(key);
                _entries[key] = entry;
            }
            return entry;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>语言切换后调用，刷新所有 {loc:Loc} 绑定。</summary>
    public void Refresh()
    {
        TranslationEntry[] snapshot;
        lock (_entries) snapshot = new List<TranslationEntry>(_entries.Values).ToArray();
        foreach (var entry in snapshot) entry.Notify();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

/// <summary>单个文案 key 的绑定源：Value 永远返回当前语言的译文。</summary>
public sealed class TranslationEntry : INotifyPropertyChanged
{
    private readonly string _key;

    public TranslationEntry(string key) => _key = key;

    public string Value => L.T(_key);

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
}
