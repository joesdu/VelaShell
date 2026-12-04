using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using VelaShell.Core.Resources;

namespace VelaShell.Views;

/// <summary>标题栏图标的语义分组:着色跟随主题令牌(info/成功/警告/错误/询问)。</summary>
public enum MessageDialogKind
{
    /// <summary>普通信息提示。</summary>
    Info,

    /// <summary>操作成功提示。</summary>
    Success,

    /// <summary>警告提示。</summary>
    Warning,

    /// <summary>错误提示。</summary>
    Error,

    /// <summary>需要用户确认的询问提示。</summary>
    Question
}

/// <summary>
/// 主题化的通用消息弹窗,替代原生 <see cref="Window" /> 消息框(原生框带系统标题栏,
/// 与设计的无边框圆角弹窗风格不符)。支持纯消息、确认、单行文本输入与自定义内容四种形态,
/// 通过静态方法调用。
/// </summary>
public partial class MessageDialog : Window
{
    /// <summary>供 XAML 加载器调用的无参构造:初始化可视化组件,按平台装上对话框外框。</summary>
    public MessageDialog()
    {
        InitializeComponent();
        WindowChrome.Apply(this, WindowChromeKind.Dialog);
    }

    /// <summary>纯消息:仅一个"确定"按钮。</summary>
    public static Task ShowMessageAsync(Window owner,
        string title,
        string message,
        MessageDialogKind kind = MessageDialogKind.Info)
    {
        var dialog = new MessageDialog();
        dialog.Configure(title, message, kind, Strings.OK, null, false);
        return dialog.ShowDialog(owner);
    }

    /// <summary>确认框:返回 true 表示用户点击了确认。danger 时确认按钮渲染为红色。</summary>
    public static Task<bool> ConfirmAsync(Window owner,
        string title,
        string message,
        string? confirmText = null,
        string? cancelText = null,
        MessageDialogKind kind = MessageDialogKind.Question,
        bool danger = false)
    {
        var dialog = new MessageDialog();
        dialog.Configure(title, message, kind, confirmText ?? Strings.OK, cancelText ?? Strings.Cancel, danger);
        return dialog.ShowDialog<bool>(owner);
    }

    /// <summary>单行文本输入(新建/重命名/移动等):返回输入内容,取消返回 null。</summary>
    public static async Task<string?> PromptAsync(Window owner,
        string title,
        string initialValue,
        string? message = null)
    {
        var dialog = new MessageDialog();
        dialog.Configure(title, message, MessageDialogKind.Question, Strings.OK, Strings.Cancel, false);
        dialog.InputBox.IsVisible = true;
        dialog.InputBox.Text = initialValue;
        dialog.Opened += (_, _) =>
        {
            dialog.InputBox.SelectAll();
            dialog.InputBox.Focus();
        };
        bool confirmed = await dialog.ShowDialog<bool>(owner);
        return confirmed ? dialog.InputBox.Text : null;
    }

    /// <summary>
    /// 多选按钮弹窗:按 <paramref name="choices" /> 顺序在按钮栏生成按钮,返回被点按钮的下标;
    /// 用户按 Esc 时返回 <paramref name="cancelResult" />。<paramref name="primaryIndex" />
    /// 指定的按钮以强调色渲染并作为默认(Enter)动作。用于“文件已存在:覆盖 / 全部覆盖 /
    /// 跳过 / 全部跳过”等超过两个选项的场景。
    /// </summary>
    public static async Task<int> ChooseAsync(Window owner,
        string title,
        string message,
        IReadOnlyList<string> choices,
        int primaryIndex = 0,
        int cancelResult = -1,
        MessageDialogKind kind = MessageDialogKind.Question,
        Control? body = null)
    {
        var dialog = new MessageDialog();
        dialog.Configure(title, message, kind, Strings.OK, null, false);
        if (body is not null)
        {
            // 正文之下的补充内容(如同名文件两边的大小与时间)。
            dialog.BodyHost.IsVisible = true;
            dialog.BodyHost.Content = body;
        }
        dialog._choiceMode = true;
        dialog._choiceCancelResult = cancelResult;
        // 复用同一按钮栏:隐去默认的确认/取消,按选项动态铺按钮(顺序即下标)。
        dialog.ConfirmButton.IsVisible = false;
        dialog.CancelButton.IsVisible = false;
        for (int i = 0; i < choices.Count; i++)
        {
            int choice = i;
            var button = new Button
            {
                Content = choices[i],
                Classes = { choice == primaryIndex ? "dlg-primary" : "dlg-outline" },
                IsDefault = choice == primaryIndex
            };
            button.Click += (_, _) => dialog.CloseDeferred(choice);
            dialog.ButtonBar.Children.Add(button);
        }
        // 不经按钮与 Esc 关掉(Alt+F4、属主窗口关闭)时结果是 null:按取消下标算。
        // 直接 ShowDialog<int> 会拿到 0,也就是第一个按钮 —— 冲突弹窗里那是「覆盖」。
        object? result = await dialog.ShowDialog<object?>(owner);
        return result is int index ? index : cancelResult;
    }

    /// <summary>自定义内容(属性表、权限矩阵等):返回 true 表示用户点击了确认。</summary>
    /// <remarks>
    /// <c>cancelIsDefault</c> 给高风险确认(如 root 命令)用:回车与初始焦点都落在取消上 ——
    /// 这类弹窗可能在用户正往终端里打字时弹出,顺手的一个回车只能是拒绝(与 agent 签名确认框同一约定)。
    /// <c>confirmDelay</c> 同为这类弹窗而设:窗口弹出后确认键先灰着这么久 —— 弹出那一瞬鼠标恰好落在确认键上,
    /// 原本要点别处的那一下不能变成批准(#616–#636 复审④)。
    /// <c>configureConfirm</c> 在弹窗显示前拿到确认键:表单类内容(如压缩的密码与确认密码)用它按输入启用 / 禁用确认键,
    /// 禁用时回车也不会确认。不要和 <c>confirmDelay</c> 同时用(两者都写 IsEnabled)。
    /// </remarks>
    public static Task<bool> ShowCustomAsync(Window owner,
        string title,
        Control content,
        string? confirmText = null,
        string? cancelText = null,
        bool showCancel = true,
        MessageDialogKind kind = MessageDialogKind.Info,
        bool cancelIsDefault = false,
        TimeSpan confirmDelay = default,
        Action<Button>? configureConfirm = null)
    {
        var dialog = new MessageDialog();
        dialog.Configure(title, null, kind, confirmText ?? Strings.OK,
            showCancel ? cancelText ?? Strings.Cancel : null, false);
        dialog.BodyHost.IsVisible = true;
        dialog.BodyHost.Content = content;
        if (cancelIsDefault && showCancel)
        {
            dialog.ConfirmButton.IsDefault = false;
            dialog.CancelButton.IsDefault = true;
            dialog.Opened += (_, _) => dialog.CancelButton.Focus();
        }
        if (confirmDelay > TimeSpan.Zero)
        {
            // 从窗口真正打开起算,不从构造起算:属主窗口忙时 ShowDialog 到 Opened 之间也可能隔着几拍
            dialog.ConfirmButton.IsEnabled = false;
            dialog.Opened += (_, _) => DispatcherTimer.RunOnce(() => dialog.ConfirmButton.IsEnabled = true, confirmDelay);
        }
        configureConfirm?.Invoke(dialog.ConfirmButton);
        return dialog.ShowDialog<bool>(owner);
    }

    private void Configure(string title,
        string? message,
        MessageDialogKind kind,
        string confirmText,
        string? cancelText,
        bool danger)
    {
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        MessageText.IsVisible = !string.IsNullOrEmpty(message);

        // 画刷经样式类 + DynamicResource 解析(代码里 FindResource 拿不到主题字典画刷)。
        (string iconKey, string kindClass) = kind switch
        {
            MessageDialogKind.Success => ("Icon.circle-check", "success"),
            MessageDialogKind.Warning => ("Icon.triangle-alert", "warning"),
            MessageDialogKind.Error => ("Icon.circle-alert", "error"),
            MessageDialogKind.Question => ("Icon.circle-help", "question"),
            _ => ("Icon.info", "info")
        };
        KindIcon.Data = this.FindResource(iconKey) as Geometry;
        KindIcon.Classes.Add(kindClass);
        ConfirmButton.Content = confirmText;
        if (danger)
        {
            ConfirmButton.Classes.Remove("dlg-primary");
            ConfirmButton.Classes.Add("dlg-danger");
        }
        if (cancelText is null)
        {
            CancelButton.IsVisible = false;
        }
        else
        {
            CancelButton.Content = cancelText;
        }
    }

    // 多选(ChooseAsync)模式:关闭结果为 int 下标而非 bool;Esc 返回取消下标。
    private bool _choiceMode;
    private int _choiceCancelResult;

    private void Confirm_Click(object? sender, RoutedEventArgs e) => CloseDeferred(true);

    private void Cancel_Click(object? sender, RoutedEventArgs e) => CloseDeferred(false);

    /// <summary>取消/关闭时的返回值:多选模式为取消下标(int),否则为 false(bool)。</summary>
    private object? CancelResult() => _choiceMode ? _choiceCancelResult : false;

    /// <summary>
    /// 输入事件处理器内不得同步 Close:窗口销毁后,本轮输入事件的剩余路由
    /// (PointerReleased 等)会打到已无 PlatformImpl 的窗口上,Avalonia 刷
    /// "PlatformImpl is null, couldn't handle input" 警告。推迟到当前事件出栈后再关
    /// (统一走 <see cref="WindowCloseExtensions.PostClose(Window, object?)" />)。
    /// </summary>
    private void CloseDeferred(object? result) => this.PostClose(result);

    /// <summary>拦截 Esc 键关闭弹窗:纯消息框(无取消按钮)时也能用 Esc 取消。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        // 无取消按钮的纯消息框也要能用 Esc 关闭(IsCancel 只在按钮可见时生效)。
        if (e.Key == Key.Escape)
        {
            CloseDeferred(CancelResult());
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    private void Header_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            this.BeginWindowMoveDrag(e);
        }
    }
}
