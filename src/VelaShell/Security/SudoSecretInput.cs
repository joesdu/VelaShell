using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using VelaShell.Core.Ssh;

namespace VelaShell.Security;

/// <summary>
/// sudo 密码输入框的零明文字符串接管器：
/// <list type="bullet">
///   <item>拦截 <see cref="InputElement.TextInputEvent" /> 与退格/删除/粘贴按键，使 <see cref="TextBox.Text" /> 始终只承载等长掩码字符（<c>'●'</c>），杜绝逐键拼接不可变托管 <see cref="string" />。</item>
///   <item>完整支持任意 UTF-8 字符（含中日韩与代理对 Emoji）：按 Unicode <see cref="Rune" /> 1:1 对应掩码位，光标与选区原生对齐且不会劈裂代理对。</item>
///   <item>每个码点在键入当下即与非托管锁定页上的一次性随机掩码异或（<c>stored[i] = rune ⊕ otp[i]</c>）存入 Pinned Object Heap，即便弹窗开着期间被扫描堆内存也不暴露明文。</item>
///   <item>兼容单元测试对 <c>TextBox.Text</c> 的直接赋值：捕获外部写入后立即编码进异或缓冲并将控件文本替换为掩码。</item>
/// </list>
/// </summary>
internal sealed class SudoSecretInput : IDisposable
{
    private const char MaskChar = '●';
    private const int MaxRunes = 4096;

    private readonly TextBox _textBox;
    private readonly int[] _maskedRunes = GC.AllocateArray<int>(MaxRunes, pinned: true);
    private readonly NativeSecretPage _otpPage = new(MaxRunes * sizeof(int));
    private int _count;
    private bool _suppressTextObserver;
    private bool _disposed;

    public SudoSecretInput(TextBox textBox)
    {
        _textBox = textBox ?? throw new ArgumentNullException(nameof(textBox));
        RandomNumberGenerator.Fill(_otpPage.AsSpan());

        _textBox.AddHandler(InputElement.TextInputEvent, OnTextInput, RoutingStrategies.Tunnel);
        _textBox.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        _textBox.PropertyChanged += OnTextBoxPropertyChanged;
    }

    public int Length => _count;

    /// <summary>
    /// 直接从异或码点缓冲解码为固定内存 <see cref="SudoPassword" />，全程不生成任何 <see cref="string" />。
    /// </summary>
    public SudoPassword CreatePassword()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_count == 0)
        {
            return SudoPassword.FromUtf8([]);
        }

        int maxUtf8Bytes = _count * 4;
        byte[]? rented = maxUtf8Bytes > 512 ? GC.AllocateArray<byte>(maxUtf8Bytes, pinned: true) : null;
        Span<byte> utf8Buffer = rented is not null ? rented : stackalloc byte[maxUtf8Bytes];
        ReadOnlySpan<int> otp = MemoryMarshal.Cast<byte, int>(_otpPage.AsSpan());

        try
        {
            int written = 0;
            for (int i = 0; i < _count; i++)
            {
                int rawValue = _maskedRunes[i] ^ otp[i];
                if (!Rune.TryCreate(rawValue, out Rune rune))
                {
                    throw new ArgumentException("Password contains invalid Unicode scalar value.");
                }
                written += rune.EncodeToUtf8(utf8Buffer[written..]);
            }
            return SudoPassword.FromUtf8(utf8Buffer[..written]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8Buffer);
        }
    }

    public void Clear()
    {
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(_maskedRunes.AsSpan()));
        _count = 0;
        if (!_disposed)
        {
            RandomNumberGenerator.Fill(_otpPage.AsSpan());
            RenderMask(0);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _textBox.RemoveHandler(InputElement.TextInputEvent, OnTextInput);
        _textBox.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        _textBox.PropertyChanged -= OnTextBoxPropertyChanged;

        CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(_maskedRunes.AsSpan()));
        _count = 0;
        _otpPage.Dispose();

        _suppressTextObserver = true;
        _textBox.Text = string.Empty;
        _suppressTextObserver = false;
    }

    private void OnTextBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_disposed || _suppressTextObserver || e.Property != TextBox.TextProperty)
        {
            return;
        }

        string? incoming = e.NewValue as string;
        if (string.IsNullOrEmpty(incoming))
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(_maskedRunes.AsSpan()));
            _count = 0;
            RandomNumberGenerator.Fill(_otpPage.AsSpan());
            return;
        }

        // 兼容测试或自动化直接对 TextBox.Text 赋值：立即吸入加密缓冲并把控件文本覆盖为等长掩码。
        ReplaceRange(0, _count, incoming.AsSpan(), stripLineBreaks: false);
    }

    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (_disposed || string.IsNullOrEmpty(e.Text))
        {
            return;
        }
        e.Handled = true;
        (int start, int length) = GetClampedSelection();
        ReplaceRange(start, length, e.Text.AsSpan(), stripLineBreaks: true);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        bool commandModifier = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (commandModifier)
        {
            switch (e.Key)
            {
                case Key.C:
                case Key.X:
                    e.Handled = true;
                    return;
                case Key.V:
                    e.Handled = true;
                    _ = PasteFromClipboardAsync();
                    return;
            }
            return;
        }

        if (e.Key == Key.Insert && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            _ = PasteFromClipboardAsync();
            return;
        }

        switch (e.Key)
        {
            case Key.Back:
                {
                    e.Handled = true;
                    (int start, int length) = GetClampedSelection();
                    if (length > 0)
                    {
                        RemoveRange(start, length, start);
                    }
                    else if (start > 0)
                    {
                        RemoveRange(start - 1, 1, start - 1);
                    }
                    return;
                }
            case Key.Delete:
                {
                    e.Handled = true;
                    (int start, int length) = GetClampedSelection();
                    if (length > 0)
                    {
                        RemoveRange(start, length, start);
                    }
                    else if (start < _count)
                    {
                        RemoveRange(start, 1, start);
                    }
                    return;
                }
        }
    }

    private async Task PasteFromClipboardAsync()
    {
        if (_disposed)
        {
            return;
        }
        IClipboard? clipboard = TopLevel.GetTopLevel(_textBox)?.Clipboard;
        if (clipboard is null)
        {
            return;
        }
        string? pasted = await clipboard.TryGetTextAsync();
        if (_disposed || string.IsNullOrEmpty(pasted))
        {
            return;
        }
        (int start, int length) = GetClampedSelection();
        ReplaceRange(start, length, pasted.AsSpan(), stripLineBreaks: true);
    }

    private void ReplaceRange(int start, int removeCount, ReadOnlySpan<char> insertChars, bool stripLineBreaks)
    {
        int available = MaxRunes - (_count - removeCount);
        int insertRunes = 0;
        Span<int> tempRunes = stackalloc int[Math.Min(Math.Max(1, available), 4096)];

        foreach (Rune rune in insertChars.EnumerateRunes())
        {
            if (stripLineBreaks && rune.Value is '\r' or '\n')
            {
                continue;
            }
            if (insertRunes >= available || insertRunes >= tempRunes.Length)
            {
                break;
            }
            tempRunes[insertRunes++] = rune.Value;
        }

        try
        {
            ReadOnlySpan<int> otp = MemoryMarshal.Cast<byte, int>(_otpPage.AsSpan());
            int tailCount = _count - (start + removeCount);
            int nextCount = _count - removeCount + insertRunes;

            if (tailCount > 0 && insertRunes != removeCount)
            {
                if (insertRunes > removeCount)
                {
                    for (int i = tailCount - 1; i >= 0; i--)
                    {
                        int srcIdx = start + removeCount + i;
                        int dstIdx = start + insertRunes + i;
                        int raw = _maskedRunes[srcIdx] ^ otp[srcIdx];
                        _maskedRunes[dstIdx] = raw ^ otp[dstIdx];
                    }
                }
                else
                {
                    for (int i = 0; i < tailCount; i++)
                    {
                        int srcIdx = start + removeCount + i;
                        int dstIdx = start + insertRunes + i;
                        int raw = _maskedRunes[srcIdx] ^ otp[srcIdx];
                        _maskedRunes[dstIdx] = raw ^ otp[dstIdx];
                    }
                }
            }

            for (int i = 0; i < insertRunes; i++)
            {
                int dstIdx = start + i;
                _maskedRunes[dstIdx] = tempRunes[i] ^ otp[dstIdx];
            }

            if (nextCount < _count)
            {
                CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(_maskedRunes.AsSpan(nextCount, _count - nextCount)));
            }

            _count = nextCount;
            RenderMask(start + insertRunes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(tempRunes));
        }
    }

    private void RemoveRange(int start, int removeCount, int nextCaret) =>
        ReplaceRange(start, removeCount, [], stripLineBreaks: false);

    private (int Start, int Length) GetClampedSelection()
    {
        int a = Math.Clamp(_textBox.SelectionStart, 0, _count);
        int b = Math.Clamp(_textBox.SelectionEnd, 0, _count);
        int min = Math.Min(a, b);
        int len = Math.Abs(b - a);
        if (len > 0)
        {
            return (min, len);
        }
        return (Math.Clamp(_textBox.CaretIndex, 0, _count), 0);
    }

    private void RenderMask(int caret)
    {
        _suppressTextObserver = true;
        try
        {
            _textBox.Text = _count == 0 ? string.Empty : new string(MaskChar, _count);
            int clamped = Math.Clamp(caret, 0, _count);
            _textBox.CaretIndex = clamped;
            _textBox.SelectionStart = clamped;
            _textBox.SelectionEnd = clamped;
        }
        finally
        {
            _suppressTextObserver = false;
        }
    }
}
