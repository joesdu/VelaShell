using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Search;
using Microsoft.Extensions.DependencyInjection;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Services;
using VelaShell.Services.Syntax;

namespace VelaShell.Views;

/// <summary>
/// SFTP「打开」的内置快速文本编辑器(AvaloniaEdit)。文件已由 FileBrowserViewModel 下载到
/// 本地临时副本;保存 = 按原编码写回临时文件 + 通过回调上传到服务器。窗口关闭时删除临时副本。
/// </summary>
public partial class RemoteFileEditorView : Window
{
    /// <summary>初次加载和自动刷新共用的文件大小上限。</summary>
    private const long LargeFileThresholdBytes = 5L * 1024 * 1024;

    private readonly string _localPath = string.Empty;
    private readonly Func<Task>? _uploadAsync;
    private IDisposable? _directoryLease;

    /// <summary>主题服务:语法配色取当前界面主题,主题切换时重新着色。无服务(设计器/单测)时按明暗兜底。</summary>
    private readonly IThemeService? _themeService;

    /// <summary>编辑修订号:每次内容变化 +1。</summary>
    /// <remarks>
    /// 脏状态曾经是一个 <c>bool</c>,保存成功就无条件清掉 —— 而"保存"是<b>异步</b>的:
    /// 保存文本 A(上传要几秒)→ 期间接着敲出 B → A 上传成功 → <c>_dirty = false</c>,
    /// B 于是被当成已保存,关窗不再提示,改动直接没了。改成修订号之后,上传成功只确认
    /// <b>它自己那一份快照的号</b>,号在此期间又涨过就仍然是脏的。
    /// </remarks>
    private long _revision;

    /// <summary>已确认落到远端的修订号。<c>_revision</c> 与它相等即为干净。</summary>
    private long _savedRevision;

    private Encoding _encoding = new UTF8Encoding(false);

    /// <summary>UTF-8 严格解码失败时的回落编码(当前会话的终端编码)。</summary>
    private readonly Encoding? _sessionEncoding;
    private bool _forceClose;
    private bool _saving;

    /// <summary>内容是否已载入(主题切换时只对已载入的内容重新着色)。</summary>
    private bool _loaded;

    /// <summary>保存进行中又按了一次保存:等这一轮结束再补一轮,而不是把这次请求丢掉。</summary>
    private bool _resaveRequested;

    /// <summary>当前在跑的保存任务;关窗要等它落地(临时副本正被上传读着,不能先删)。</summary>
    private Task? _saveTask;

    /// <summary>内容是否有未落到远端的改动。</summary>
    private bool IsDirty => _revision != _savedRevision;

    /// <summary>脏状态(回归用例读它:"保存 A 期间敲出 B" 之后必须仍为脏)。</summary>
    internal bool IsDirtyForTest => IsDirty;

    /// <summary>发起一次保存并把任务交出去,便于回归用例按受控顺序推进。</summary>
    internal Task SaveForTestAsync()
    {
        BeginSave();
        return _saveTask ?? Task.CompletedTask;
    }

    /// <summary>
    /// 供设计器/XAML 使用的无参构造函数;带参构造也经由它初始化组件并按平台装外框
    /// (最大化时卡片铺满、右下角手柄让位也由 <see cref="WindowChrome" /> 管)。
    /// </summary>
    public RemoteFileEditorView()
    {
        InitializeComponent();
        Editor.Options.HighlightCurrentLine = true;
        Editor.TextArea.TextView.Bind(AvaloniaEdit.Rendering.TextView.CurrentLineBackgroundProperty,
            this.GetResourceObservable("VelaAccentDim"));
        WindowChrome.Apply(this, WindowChromeKind.Tool, ResizeGrip);
        InitializeAutoRefresh();
    }

    /// <summary>
    /// 创建编辑器窗口并加载本地临时副本内容。
    /// </summary>
    /// <param name="fileName">文件名,用于窗口标题显示。</param>
    /// <param name="remotePath">文件在服务器上的远程路径。</param>
    /// <param name="localPath">已下载到本地的临时副本路径。</param>
    /// <param name="uploadAsync">保存时用于将临时文件上传回服务器的回调。</param>
    /// <param name="sessionEncoding">
    /// UTF-8 严格解码失败时的回落编码(当前会话的终端编码);null 表示仍按 UTF-8 处理。
    /// </param>
    /// <param name="downloadAsync">重新从远端下载到指定暂存路径的回调。</param>
    /// <param name="sourceLifetime">来源文件面板的生命周期,结束后停止刷新。</param>
    public RemoteFileEditorView(
        string fileName,
        string remotePath,
        string localPath,
        Func<Task> uploadAsync,
        Encoding? sessionEncoding = null,
        Func<string, CancellationToken, Task>? downloadAsync = null,
        CancellationToken sourceLifetime = default)
        : this()
    {
        _localPath = localPath;
        _uploadAsync = uploadAsync;
        _sessionEncoding = sessionEncoding;
        _downloadAsync = downloadAsync;
        _sourceLifetime = sourceLifetime;
        _sourceLifetimeRegistration = sourceLifetime.Register(() => Dispatcher.UIThread.Post(OnRefreshSourceEnded));
        Title = fileName;
        TitleText.Text = fileName;
        PathText.Text = remotePath;
        // AvaloniaEdit 自带查找/替换面板(Ctrl+F / Ctrl+H),只是默认没装。
        // 编辑远端配置时"找一处改一处"是最常做的事,没有它只能靠肉眼翻。
        SearchPanel.Install(Editor);

        // EffectiveThemeChanged 在新令牌贴到应用资源之后才触发(见 IThemeService),
        // 此时解析出来的主题与界面上的底色是同一套。
        _themeService = (Application.Current as App)?.Services?.GetService<IThemeService>();
        _themeService?.EffectiveThemeChanged += OnEffectiveThemeChanged;

        _loadTask = LoadFileAsync();
        Editor.TextChanged += (_, _) =>
        {
            _revision++;
            if (_applyingRefresh)
            {
                return;
            }
            StatusText.Text = Strings.Get("Editor_Unsaved");
            RefreshSaveIndicator();
            UpdateCaretStatus();
        };
        Editor.TextArea.Caret.PositionChanged += Caret_PositionChanged;
        UpdateCaretStatus();
    }

    /// <summary>标题栏的保存图标:有未保存的改动时挂 <c>dirty</c> 类转强调色(修订号每次变动后调一次)。</summary>
    private void RefreshSaveIndicator() => SaveButton.Classes.Set("dirty", IsDirty);

    private void Caret_PositionChanged(object? sender, EventArgs e) => UpdateCaretStatus();

    private void UpdateCaretStatus()
    {
        TextViewPosition position = Editor.TextArea.Caret.Position;
        CaretStatusText.Text = Strings.Format("Editor_CaretStatus", position.Line, position.Column);
    }

    private void WordWrap_Click(object? sender, RoutedEventArgs e) => Editor.WordWrap = WordWrapToggle.IsChecked == true;

    private async Task LoadFileAsync()
    {
        // 磁盘读取放后台线程:同步 ReadAllBytes 在构造(UI 线程)里读大文件会卡住
        // 窗口打开;读完回 UI 线程装配编辑器。修订号基线取在赋值之后(赋值自己也会
        // 触发一次 TextChanged)。
        // 保留原文件的 BOM/编码:UTF-8(无 BOM)为缺省,识别 UTF-8 BOM 与 UTF-16 LE/BE。
        byte[] bytes;
        // 读盘期间锁住编辑器。窗口是先显示、后台再读文件的,这中间用户完全可以开始打字,
        // 而读完那一下 `Editor.Text = …` 会把敲进去的内容整段冲掉 —— 且不留痕迹。
        // 读失败时**保持只读**:内容压根没进来,让人编辑再保存等于拿空白覆盖远端文件。
        Editor.IsReadOnly = true;
        try
        {
            // 大文件保护:整份读进内存 + 交给 AvaloniaEdit 建文档,几十 MB 的日志能把
            // 窗口卡住半分钟,而"用内置编辑器打开一个 200MB 的 access.log"多半是误点。
            // 超过阈值就只提示、不加载,让用户改用外部编辑器。
            var info = new FileInfo(_localPath);
            if (info.Exists && info.Length > LargeFileThresholdBytes)
            {
                Editor.IsReadOnly = true;
                StatusText.Text = Strings.Format(
                    "Editor_TooLarge",
                    (info.Length / (1024.0 * 1024)).ToString("F1"),
                    (LargeFileThresholdBytes / (1024.0 * 1024)).ToString("F0"));
                return;
            }
            bytes = await Task.Run(() => File.ReadAllBytes(_localPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = ex.Message;
            return;
        }
        if (_closed)
        {
            return;
        }
        EditorEncodingDetector.Result detected = EditorEncodingDetector.Detect(bytes, _sessionEncoding);
        _encoding = detected.Encoding;
        Editor.Text = EditorEncodingDetector.Decode(bytes, detected);
        // 赋值本身会触发 TextChanged 把修订号推上去,所以基线在赋值之后才能取。
        _savedRevision = _revision;
        RefreshSaveIndicator();
        Editor.IsReadOnly = false;
        _loaded = true;
        AutoRefreshCheckBox.IsEnabled = _downloadAsync is not null && !_sourceLifetime.IsCancellationRequested;
        ApplySyntaxHighlighting();
        StatusText.Text = detected.FellBackToSessionEncoding
            // 明说回落到了哪个编码:猜错时用户得看得见,才知道该怎么办
            // (而不是保存之后才发现整篇中文变成了 �)。
            ? Strings.Format("Editor_LoadedStatusFallback", bytes.Length.ToString("N0"), _encoding.WebName)
            : Strings.Format("Editor_LoadedStatus", bytes.Length.ToString("N0"));
    }

    /// <summary>
    /// 按文件类型着色。类型判定要用**远端路径**而不是本地临时副本的名字 ——
    /// 临时副本可能没有扩展名,而 /etc/nginx/conf.d/ 这类只有目录才说明类型的配置也要靠路径。
    /// 首行同时交给判定器,以便识别没有扩展名的脚本(那种情况只有 shebang 能说明它是什么)。
    /// </summary>
    private void ApplySyntaxHighlighting()
    {
        try
        {
            string? path = string.IsNullOrEmpty(PathText.Text) ? Title : PathText.Text;
            AvaloniaEdit.Highlighting.IHighlightingDefinition? definition =
                SyntaxHighlightingService.Resolve(path, FirstLineOf(Editor.Text), ActiveUiTheme());
            // 先置空再赋值:定义是全局单例,主题切换后它本身已被重着色,但同一个实例
            // 重复赋值是空操作,编辑器不会丢弃已缓存的着色行,屏幕上还是旧主题的颜色。
            Editor.SyntaxHighlighting = null;
            Editor.SyntaxHighlighting = definition;
        }
        catch (Exception)
        {
            // 高亮只是锦上添花:定义有问题时退化为纯文本,绝不能让文件打不开。
            Editor.SyntaxHighlighting = null;
        }
    }

    /// <summary>当前生效的界面主题:「跟随系统」按实际明暗落到 VelaDark / VelaLight。</summary>
    private UiTheme ActiveUiTheme() =>
        UiThemeCatalog.Resolve(_themeService?.CurrentTheme, ActualThemeVariant != ThemeVariant.Light);

    private void OnEffectiveThemeChanged() =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_loaded)
            {
                ApplySyntaxHighlighting();
            }
        });

    private static string? FirstLineOf(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        int end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end];
    }

    /// <summary>发起一次保存并记住这个任务(关窗要等它)。</summary>
    private void BeginSave()
    {
        if (!_loaded || _closed || Editor.IsReadOnly)
        {
            return;
        }
        if (_saving)
        {
            _resaveRequested = true;
            return; // 保留真正的在途任务,关窗仍要等到它完成。
        }
        CancelRefresh();
        _saveTask = SaveAsync();
    }

    private async Task SaveAsync()
    {
        if (_uploadAsync is null)
        {
            return;
        }
        if (_saving)
        {
            // 上传途中又按了保存:记下来,等这轮走完再补一轮。直接返回等于把这次
            // Ctrl+S 静静吃掉 —— 用户以为存上了,其实没有。
            _resaveRequested = true;
            return;
        }
        _saving = true;
        try
        {
            do
            {
                _resaveRequested = false;
                // 快照与它的修订号必须在同一刻取:上传成功后只确认这一号,
                // 期间敲出来的新内容仍然算脏。
                long snapshot = _revision;
                string text = Editor.Text;
                StatusText.Text = Strings.Get("Editor_Saving");
                try
                {
                    await File.WriteAllTextAsync(_localPath, text, _encoding);
                    await _uploadAsync();
                }
                catch (Exception ex)
                {
                    StatusText.Text = Strings.Format("Editor_SaveFailed", ex.Message);
                    return; // 失败不自动重试:改动还在编辑器里,由用户决定下一步。
                }
                _savedRevision = snapshot;
                RefreshSaveIndicator();
                StatusText.Text = IsDirty
                    // 存上的是快照那一份,而之后又改过 —— 状态栏必须照实说"还有未保存的"。
                    ? Strings.Get("Editor_Unsaved")
                    : Strings.Format("Editor_SavedStatus", DateTime.Now.ToString("HH:mm:ss"));
            } while (_resaveRequested);
        }
        finally
        {
            _saving = false;
            ScheduleRefresh();
        }
    }

    /// <summary>
    /// 处理键盘输入:Ctrl+S 触发保存;Esc 关闭窗口(编辑器搜索面板等内层控件先消费
    /// 各自的 Esc,冒泡到这里才关窗;未保存改动由 <see cref="OnClosing" /> 确认守卫兜底)。
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.S && e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control))
        {
            BeginSave();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            // 推迟关闭:同步 Close 会让本轮按键的后续路由(KeyUp)打到已销毁的窗口刷
            // "PlatformImpl is null" 警告。OnClosing 的未保存守卫在推迟后的 Close 里照常触发。
            this.PostClose();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    /// <summary>
    /// 默认尺寸加大到 1160×820(编辑远端配置时一屏能看到的行数与列宽都更舒服);
    /// 但小屏(1366×768 的笔记本、150% 缩放)放不下,打开时按工作区夹一次,并摆回中央。
    /// </summary>
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        FitIntoWorkArea();
        _directoryLease = BuiltInEditTempFiles.TakeOwnership(_localPath);
    }

    private void FitIntoWorkArea()
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen)
        {
            return;
        }
        // WorkingArea 是物理像素,窗口尺寸按 DIP 计 —— 高 DPI 下不换算会算出"放得下"的假结论。
        double scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        double availableWidth = screen.WorkingArea.Width / scaling;
        double availableHeight = screen.WorkingArea.Height / scaling;
        const double margin = 16;
        double width = Math.Clamp(Width, MinWidth, Math.Max(MinWidth, availableWidth - margin));
        double height = Math.Clamp(Height, MinHeight, Math.Max(MinHeight, availableHeight - margin));
        if (Math.Abs(width - Width) < 0.5 && Math.Abs(height - Height) < 0.5)
        {
            return; // 放得下,保持 CenterOwner 定好的位置。
        }
        Width = width;
        Height = height;
        // 尺寸变了,CenterOwner 算出来的位置就不再居中(还可能把标题栏顶出屏幕外)。
        Position = new PixelPoint(
            screen.WorkingArea.X + (int)Math.Max(0, (screen.WorkingArea.Width - (width * scaling)) / 2),
            screen.WorkingArea.Y + (int)Math.Max(0, (screen.WorkingArea.Height - (height * scaling)) / 2));
    }

    /// <summary>
    /// 窗口关闭时若存在未保存改动,取消关闭并弹出确认丢弃对话框。
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _closingRequested = true;
        CancelRefresh();
        if (_forceClose)
        {
            base.OnClosing(e);
            return;
        }
        if (_saving)
        {
            // 保存还在跑就关窗有两重问题:OnClosed 会删掉整个临时目录,而上传正读着
            // 那个文件;上传即便成功,结果也没人再看得到。先等它落地,再走正常的脏检查。
            e.Cancel = true;
            StatusText.Text = Strings.Get("Editor_Saving");
            if (!_waitingToClose)
            {
                _waitingToClose = true;
                _ = WaitForSaveThenCloseAsync();
            }
            base.OnClosing(e);
            return;
        }
        if (IsDirty)
        {
            e.Cancel = true;
            if (!_closeConfirmationOpen)
            {
                _closeConfirmationOpen = true;
                _ = ConfirmDiscardAndCloseAsync();
            }
        }
        base.OnClosing(e);
    }

    private async Task WaitForSaveThenCloseAsync()
    {
        if (_saveTask is { } task)
        {
            try
            {
                await task;
            }
            catch (Exception)
            {
                // SaveAsync 自己已经把失败写进状态栏了;这里只是等它结束。
            }
        }
        // 推迟一拍再关:此刻仍在被取消的那次 Close 的调用栈上。
        this.PostClose();
        _waitingToClose = false;
    }

    private async Task ConfirmDiscardAndCloseAsync()
    {
        bool discard = await MessageDialog.ConfirmAsync(this, Strings.Get("Editor_UnsavedTitle"),
                           Strings.Get("Editor_UnsavedBody"), Strings.Get("Editor_DiscardAndClose"),
                           kind: MessageDialogKind.Warning, danger: true);
        _closeConfirmationOpen = false;
        if (discard)
        {
            _forceClose = true;
            Close();
        }
        else
        {
            _closingRequested = false;
            ScheduleRefresh();
        }
    }

    /// <summary>
    /// 窗口关闭后清理本地临时副本所在的独占子目录。
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        CancelRefresh();
        _sourceLifetimeRegistration.Dispose();
        // 先退订:主题服务活得比窗口久,悬着的委托会把已关闭的窗口一直吊在内存里。
        _themeService?.EffectiveThemeChanged -= OnEffectiveThemeChanged;
        Editor.TextArea.Caret.PositionChanged -= Caret_PositionChanged;

        // 后端可能忽略取消并继续写暂存文件。保留租约到实际读取结束,再清理目录。
        _ = CleanupAfterReadsAsync();
        base.OnClosed(e);
    }

    private async Task CleanupAfterReadsAsync()
    {
        try
        {
            await Task.WhenAll(_loadTask ?? Task.CompletedTask, _refreshTask ?? Task.CompletedTask);
        }
        catch (Exception)
        {
            // 读取路径已负责显示错误,这里仅确保最后清理。
        }

        // 清理本地临时副本(整个独占子目录)。
        try
        {
            string? dir = Path.GetDirectoryName(_localPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                RemoteEditSessionManager.TryDeleteDirectory(dir, _directoryLease);
            }
        }
        catch
        {
            // 尽力而为;残留交给下次启动清理。
        }
        finally
        {
            _directoryLease?.Dispose();
            _directoryLease = null;
        }
    }

    private void Save_Click(object? sender, RoutedEventArgs e) => BeginSave();

    // 推迟关闭:同步 Close 会让本轮点击的后续路由打到已销毁的窗口刷 "PlatformImpl is null"
    // 警告(见 WindowCloseExtensions)。OnClosing 的未保存守卫照常触发。
    private void Close_Click(object? sender, RoutedEventArgs e) => this.PostClose();

    private void Maximize_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>双击标题栏空白处切换最大化;落在按钮上的双击不算(连点两下保存不该顺手最大化,理由同回放中心)。</summary>
    private void Header_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Header_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            this.BeginWindowMoveDrag(e);
        }
    }

    private void ResizeGrip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginResizeDrag(WindowEdge.SouthEast, e);
        }
    }
}
