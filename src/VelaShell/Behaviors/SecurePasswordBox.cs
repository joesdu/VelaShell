using System.Security;
using VelaShell.Security;
using VelaShell.Services;
using WowUI.Core;
using WowUI.Platform.Abstractions;

namespace VelaShell.Behaviors;

/// <summary>
/// 让一个 WowUI <see cref="ElementTag.Input" /> 节点以 <see cref="SecureString" /> 承载密码：
/// 常态仅向节点写入等长掩码字符（<c>'•'</c>），开启 <c>reveal</c> 时才临时还原明文，
/// 禁用复制/剪切（<c>Ctrl+C</c> / <c>Ctrl+X</c>）防止密码外泄到剪贴板，仅接受可打印 ASCII。
/// </summary>
public static class SecurePasswordBox
{
    /// <summary>密码掩码字符。</summary>
    public const char MaskChar = '•';

    /// <summary>把安全密码行为挂接到指定的 WowUI 输入节点。</summary>
    public static SecurePasswordController Attach(
        NodeArena arena,
        NodeId inputNode,
        Func<SecureString?> getPassword,
        Action<SecureString?> setPassword,
        Func<bool>? getReveal = null,
        IClipboard? clipboard = null)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(getPassword);
        ArgumentNullException.ThrowIfNull(setPassword);
        return new SecurePasswordController(arena, inputNode, getPassword, setPassword, getReveal, clipboard);
    }

    /// <summary>过滤为可打印 ASCII 字符（0x20..0x7E）。</summary>
    internal static string FilterAscii(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        Span<char> buffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        int n = 0;
        foreach (char c in text)
        {
            if (c is >= ' ' and <= '~')
            {
                buffer[n++] = c;
            }
        }
        return n == text.Length ? text : new string(buffer[..n]);
    }
}

/// <summary>单个密码输入框节点的运行期控制器，管理掩码渲染、选区编辑、剪贴板防泄漏与释放清理。</summary>
public sealed class SecurePasswordController : IDisposable
{
    private readonly NodeArena _arena;
    private readonly NodeId _inputNode;
    private readonly Func<SecureString?> _getPassword;
    private readonly Action<SecureString?> _setPassword;
    private readonly Func<bool>? _getReveal;
    private readonly IClipboard? _clipboard;

    private bool _revealOverride;
    private bool _hasRevealOverride;
    private int _caretIndex;
    private int _selectionStart;
    private int _selectionEnd;
    private bool _disposed;

    internal SecurePasswordController(
        NodeArena arena,
        NodeId inputNode,
        Func<SecureString?> getPassword,
        Action<SecureString?> setPassword,
        Func<bool>? getReveal,
        IClipboard? clipboard)
    {
        _arena = arena;
        _inputNode = inputNode;
        _getPassword = getPassword;
        _setPassword = setPassword;
        _getReveal = getReveal;
        _clipboard = clipboard;

        if (!_inputNode.IsNone && _arena.IsAlive(_inputNode))
        {
            _arena.AddEventListener(_inputNode, EventKind.TextInput, OnTextInput, useCapture: true);
            _arena.AddEventListener(_inputNode, EventKind.KeyDown, OnKeyDown, useCapture: true);
            SyncFromModel();
        }
    }

    /// <summary>当前是否处于明文显示状态。</summary>
    public bool IsRevealed => _hasRevealOverride ? _revealOverride : (_getReveal?.Invoke() ?? false);

    /// <summary>切换明文 / 掩码显示并重绘节点文本。</summary>
    public void SetReveal(bool reveal)
    {
        _hasRevealOverride = true;
        _revealOverride = reveal;
        Render(_getPassword(), _caretIndex);
    }

    /// <summary>从外部模型同步最新 <see cref="SecureString" /> 并刷新掩码文本与插入符。</summary>
    public void SyncFromModel()
    {
        SecureString? secure = _getPassword();
        Render(secure, secure?.Length ?? 0);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (!_inputNode.IsNone && _arena.IsAlive(_inputNode))
        {
            _arena.RemoveEventListener(_inputNode, EventKind.TextInput, OnTextInput, useCapture: true);
            _arena.RemoveEventListener(_inputNode, EventKind.KeyDown, OnKeyDown, useCapture: true);
        }
    }

    private void OnTextInput(RoutedEvent evt)
    {
        evt.PreventDefault();
        evt.StopPropagation();

        string text = SecurePasswordBox.FilterAscii(evt.Text);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (!evt.IsIncrementalTextInput)
        {
            int total = _getPassword()?.Length ?? 0;
            ApplyEdit(0, total, text, text.Length);
            return;
        }

        (int start, int len) = CurrentSelection();
        ApplyEdit(start, len, text, start + text.Length);
    }

    private void OnKeyDown(RoutedEvent evt)
    {
        VirtualKey key = (VirtualKey)evt.KeyCode;
        bool ctrl = (evt.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;

        if (ctrl)
        {
            switch (key)
            {
                case VirtualKey.C:
                case VirtualKey.X:
                    // 禁止复制与剪切，防止密码或掩码外泄到剪贴板。
                    evt.PreventDefault();
                    evt.StopPropagation();
                    return;

                case VirtualKey.V:
                    evt.PreventDefault();
                    evt.StopPropagation();
                    PasteFromClipboard();
                    return;

                case VirtualKey.A:
                {
                    evt.PreventDefault();
                    evt.StopPropagation();
                    int total = _getPassword()?.Length ?? 0;
                    _selectionStart = 0;
                    _selectionEnd = total;
                    _caretIndex = total;
                    SyncCaretState(total);
                    return;
                }
            }
            return;
        }

        int length = _getPassword()?.Length ?? 0;
        switch (key)
        {
            case VirtualKey.Backspace:
            {
                evt.PreventDefault();
                evt.StopPropagation();
                (int start, int len) = CurrentSelection();
                if (len > 0)
                {
                    ApplyEdit(start, len, null, start);
                }
                else if (start > 0)
                {
                    ApplyEdit(start - 1, 1, null, start - 1);
                }
                break;
            }
            case VirtualKey.Delete:
            {
                evt.PreventDefault();
                evt.StopPropagation();
                (int start, int len) = CurrentSelection();
                if (len > 0)
                {
                    ApplyEdit(start, len, null, start);
                }
                else if (start < length)
                {
                    ApplyEdit(start, 1, null, start);
                }
                break;
            }
            case VirtualKey.Left:
            {
                evt.PreventDefault();
                int next = Math.Max(0, _caretIndex - 1);
                MoveCaret(next, extend: evt.Modifiers.HasFlag(KeyModifiers.Shift));
                break;
            }
            case VirtualKey.Right:
            {
                evt.PreventDefault();
                int next = Math.Min(length, _caretIndex + 1);
                MoveCaret(next, extend: evt.Modifiers.HasFlag(KeyModifiers.Shift));
                break;
            }
            case VirtualKey.Home:
            {
                evt.PreventDefault();
                MoveCaret(0, extend: evt.Modifiers.HasFlag(KeyModifiers.Shift));
                break;
            }
            case VirtualKey.End:
            {
                evt.PreventDefault();
                MoveCaret(length, extend: evt.Modifiers.HasFlag(KeyModifiers.Shift));
                break;
            }
        }
    }

    private void PasteFromClipboard()
    {
        IClipboard clipboard = _clipboard ?? VelaUiHost.Clipboard;
        if (!clipboard.TryGetText(out string raw))
        {
            return;
        }
        string filtered = SecurePasswordBox.FilterAscii(raw);
        if (string.IsNullOrEmpty(filtered))
        {
            return;
        }
        (int start, int len) = CurrentSelection();
        ApplyEdit(start, len, filtered, start + filtered.Length);
    }

    private void ApplyEdit(int start, int removeLen, string? insert, int newCaret)
    {
        SecureString? current = _getPassword();
        SecureString next = current is null ? new SecureString() : current.Copy();

        for (int i = (start + removeLen) - 1; i >= start; i--)
        {
            if (i >= 0 && i < next.Length)
            {
                next.RemoveAt(i);
            }
        }
        if (!string.IsNullOrEmpty(insert))
        {
            int idx = Math.Clamp(start, 0, next.Length);
            foreach (char c in insert)
            {
                next.InsertAt(idx++, c);
            }
        }

        _setPassword(next);
        current?.Dispose();
        Render(next, newCaret);
    }

    private void Render(SecureString? secure, int caret)
    {
        if (_inputNode.IsNone || !_arena.IsAlive(_inputNode))
        {
            return;
        }

        int len = secure?.Length ?? 0;
        string display = IsRevealed && secure is not null
            ? SecureStringConvert.ToPlaintext(secure) ?? string.Empty
            : new string(SecurePasswordBox.MaskChar, len);

        _arena.SetText(_inputNode, display);
        _caretIndex = Math.Clamp(caret, 0, len);
        _selectionStart = _caretIndex;
        _selectionEnd = _caretIndex;
        SyncCaretState(len);
    }

    private void MoveCaret(int target, bool extend)
    {
        int len = _getPassword()?.Length ?? 0;
        int clamped = Math.Clamp(target, 0, len);
        if (!extend)
        {
            _selectionStart = clamped;
            _selectionEnd = clamped;
        }
        else
        {
            _selectionEnd = clamped;
        }
        _caretIndex = clamped;
        SyncCaretState(len);
    }

    private void SyncCaretState(int length)
    {
        if (_inputNode.IsNone || !_arena.IsAlive(_inputNode))
        {
            return;
        }
        TextInputStateTable.For(_arena).UpdateCaretAndSelection(
            _arena,
            _inputNode,
            caretIndex: Math.Clamp(_caretIndex, 0, length),
            selectionStart: Math.Min(_selectionStart, _selectionEnd),
            selectionEnd: Math.Max(_selectionStart, _selectionEnd),
            isShowingPlaceholder: length == 0);
    }

    private (int Start, int Length) CurrentSelection()
    {
        int min = Math.Min(_selectionStart, _selectionEnd);
        int max = Math.Max(_selectionStart, _selectionEnd);
        int len = max - min;
        return len > 0 ? (min, len) : (_caretIndex, 0);
    }
}
