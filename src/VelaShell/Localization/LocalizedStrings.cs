using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using VelaShell.Core.Localization;
using WowUI.Reactive;

namespace VelaShell.Localization;

/// <summary>单个本地化键的实时值：换语言时 <see cref="Value" /> 触发属性与信号变更通知。</summary>
public sealed class LocalizedText(LocalizedStrings owner, string key) : INotifyPropertyChanged
{
    /// <summary>该键在当前语言下的实时值。</summary>
    public string Value => owner[key];

    /// <summary>标准属性变更通知；<see cref="Value" /> 变化时触发。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void NotifyChanged() => PropertyChanged?.Invoke(this, new(nameof(Value)));
}

/// <summary>
/// 响应式本地化取词源：兼容既有 INPC 订阅与 WowUI Signal 细粒度追踪，
/// 按 <see cref="ReactiveScheduler" /> 隔离版本信号以支持多窗口（每窗口独立调度器），
/// 语言切换时无需重启即刻刷新全部已挂载 `.wowui` 组件。
/// </summary>
public sealed class LocalizedStrings : INotifyPropertyChanged
{
    private readonly ConcurrentDictionary<string, LocalizedText> _entries = new();
    private readonly ConditionalWeakTable<ReactiveScheduler, Signal<int>> _versions = new();
    private readonly List<WeakReference<ReactiveScheduler>> _schedulers = [];
    private readonly Lock _gate = new();
    private int _currentVersion;
    private ILocalizationService _service = new LocalizationService();

    /// <summary>全局共享的取词源单例。</summary>
    public static LocalizedStrings Instance { get; } = new();

    /// <summary>当前窗口调度器对应的语言变更响应式版本号；在 `.wowui` 模板内读取取词方法时自动建立依赖。</summary>
    public IReadOnlySignal<int> Version => GetVersionSignal(ReactiveScheduler.Current);

    /// <summary>按键取当前语言下的字符串，并自动追踪当前调度器的语言变更信号。</summary>
    public string this[string key]
    {
        get
        {
            _ = GetVersionSignal(ReactiveScheduler.Current).Value;
            return _service.GetString(key);
        }
    }

    /// <summary>按键取当前语言下的字符串（等价于索引器）。</summary>
    public string Get(string key) => this[key];

    /// <summary>按键取格式化本地化字符串，并自动追踪当前调度器的语言变更信号。</summary>
    public string Format(string key, params object[] args)
    {
        _ = GetVersionSignal(ReactiveScheduler.Current).Value;
        string template = _service.GetString(key);
        return args.Length == 0 ? template : string.Format(template, args);
    }

    /// <summary>兼容用索引器变更通知；语言切换时以 "Item[]" 触发。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>取（或建）键的绑定条目；同键共享同一条目，通知一次全量生效。</summary>
    public LocalizedText GetEntry(string key) => _entries.GetOrAdd(key, k => new LocalizedText(this, k));

    /// <summary>注入 DI 提供的服务并挂接实时刷新（启动时调用一次）。</summary>
    public void Attach(ILocalizationService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        service.LanguageChanged += _ => NotifyLanguageChanged();
    }

    private Signal<int> GetVersionSignal(ReactiveScheduler scheduler)
    {
        if (_versions.TryGetValue(scheduler, out Signal<int>? existing))
        {
            return existing;
        }
        lock (_gate)
        {
            if (_versions.TryGetValue(scheduler, out existing))
            {
                return existing;
            }
            var created = new Signal<int>(_currentVersion, scheduler);
            _versions.Add(scheduler, created);
            _schedulers.Add(new WeakReference<ReactiveScheduler>(scheduler));
            return created;
        }
    }

    private void NotifyLanguageChanged()
    {
        int nextVersion;
        List<(ReactiveScheduler Scheduler, Signal<int> Signal)> targets = [];
        lock (_gate)
        {
            nextVersion = ++_currentVersion;
            for (int i = _schedulers.Count - 1; i >= 0; i--)
            {
                if (_schedulers[i].TryGetTarget(out ReactiveScheduler? scheduler)
                    && _versions.TryGetValue(scheduler, out Signal<int>? signal))
                {
                    targets.Add((scheduler, signal));
                }
                else
                {
                    _schedulers.RemoveAt(i);
                }
            }
        }

        foreach ((ReactiveScheduler scheduler, Signal<int> signal) in targets)
        {
            scheduler.PostToFrame(() =>
            {
                using (scheduler.EnterScope())
                {
                    signal.Value = nextVersion;
                }
            });
        }

        Services.VelaUiDispatcher.Post(() =>
        {
            foreach (LocalizedText entry in _entries.Values)
            {
                entry.NotifyChanged();
            }
            PropertyChanged?.Invoke(this, new("Item[]"));
        });
    }
}
