// Copyright (C) 2026 chgblog
// SPDX-License-Identifier: GPL-3.0
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace AIHelper.Services
{
    internal enum HotkeyCaptureAction
    {
        None,
        Preview,
        Commit,
        RestoreCommitted
    }

    internal struct HotkeyCaptureResult
    {
        public HotkeyCaptureAction Action;
        public string PreviewText;
        public string Modifiers;
        public string Key;
    }

    /// <summary>
    /// Pure state machine for hotkey recording with live modifier preview.
    /// </summary>
    internal sealed class HotkeyCaptureState
    {
        public const int VK_SHIFT = 0x10;
        public const int VK_CONTROL = 0x11;
        public const int VK_MENU = 0x12;
        public const int VK_LWIN = 0x5B;
        public const int VK_RWIN = 0x5C;
        public const int VK_LSHIFT = 0xA0;
        public const int VK_RSHIFT = 0xA1;
        public const int VK_LCONTROL = 0xA2;
        public const int VK_RCONTROL = 0xA3;
        public const int VK_LMENU = 0xA4;
        public const int VK_RMENU = 0xA5;
        public const int VK_PROCESSKEY = 0xE5;
        public const int VK_PACKET = 0xE7;

        public bool IsPreviewingModifiers { get; private set; }

        public void Reset()
        {
            IsPreviewingModifiers = false;
        }

        public static bool IsCtrlVk(int vk) => vk == VK_CONTROL || vk == VK_LCONTROL || vk == VK_RCONTROL;
        public static bool IsAltVk(int vk) => vk == VK_MENU || vk == VK_LMENU || vk == VK_RMENU;
        public static bool IsShiftVk(int vk) => vk == VK_SHIFT || vk == VK_LSHIFT || vk == VK_RSHIFT;
        public static bool IsWinVk(int vk) => vk == VK_LWIN || vk == VK_RWIN;
        public static bool IsSupportedModifierVk(int vk) => IsCtrlVk(vk) || IsAltVk(vk) || IsShiftVk(vk);

        public static string BuildModifiersString(bool ctrl, bool alt, bool shift)
        {
            var parts = new List<string>(3);
            if (ctrl) parts.Add("Ctrl");
            if (alt) parts.Add("Alt");
            if (shift) parts.Add("Shift");
            return string.Join("+", parts);
        }

        public static string FormatModifierPreview(bool ctrl, bool alt, bool shift)
        {
            var parts = new List<string>(3);
            if (ctrl) parts.Add("Ctrl");
            if (alt) parts.Add("Alt");
            if (shift) parts.Add("Shift");
            if (parts.Count == 0) return "";
            return string.Join(" + ", parts) + " + ...";
        }

        public static bool TryResolveMainKey(int vk, out Key key)
        {
            key = Key.None;
            if (vk <= 0 || vk == VK_PROCESSKEY || vk == VK_PACKET || IsSupportedModifierVk(vk) || IsWinVk(vk))
            {
                return false;
            }

            key = KeyInterop.KeyFromVirtualKey(vk);
            return key != Key.None &&
                   key != Key.LeftCtrl && key != Key.RightCtrl &&
                   key != Key.LeftAlt && key != Key.RightAlt &&
                   key != Key.LeftShift && key != Key.RightShift &&
                   key != Key.LWin && key != Key.RWin &&
                   key != Key.ImeProcessed && key != Key.DeadCharProcessed;
        }

        public HotkeyCaptureResult ProcessKeyDown(int vk, bool ctrl, bool alt, bool shift, bool isRepeat)
        {
            if (IsWinVk(vk) || vk <= 0 || vk == VK_PROCESSKEY || vk == VK_PACKET)
            {
                return new HotkeyCaptureResult { Action = HotkeyCaptureAction.None };
            }

            if (IsSupportedModifierVk(vk))
            {
                // Avoid overwriting a freshly committed hotkey if OS sends a key repeat for a held modifier
                if (isRepeat && !IsPreviewingModifiers)
                {
                    return new HotkeyCaptureResult { Action = HotkeyCaptureAction.None };
                }

                string preview = FormatModifierPreview(
                    ctrl || IsCtrlVk(vk),
                    alt || IsAltVk(vk),
                    shift || IsShiftVk(vk));

                if (string.IsNullOrEmpty(preview))
                {
                    return new HotkeyCaptureResult { Action = HotkeyCaptureAction.None };
                }

                IsPreviewingModifiers = true;
                return new HotkeyCaptureResult
                {
                    Action = HotkeyCaptureAction.Preview,
                    PreviewText = preview
                };
            }

            if (!TryResolveMainKey(vk, out Key resolvedKey))
            {
                return new HotkeyCaptureResult { Action = HotkeyCaptureAction.None };
            }

            if (isRepeat && !IsPreviewingModifiers)
            {
                return new HotkeyCaptureResult { Action = HotkeyCaptureAction.None };
            }

            IsPreviewingModifiers = false;
            return new HotkeyCaptureResult
            {
                Action = HotkeyCaptureAction.Commit,
                Modifiers = BuildModifiersString(ctrl, alt, shift),
                Key = resolvedKey.ToString()
            };
        }

        public HotkeyCaptureResult ProcessKeyUp(int vk, bool ctrl, bool alt, bool shift)
        {
            if (!IsPreviewingModifiers || !IsSupportedModifierVk(vk))
            {
                return new HotkeyCaptureResult { Action = HotkeyCaptureAction.None };
            }

            string preview = FormatModifierPreview(ctrl, alt, shift);
            if (!string.IsNullOrEmpty(preview))
            {
                return new HotkeyCaptureResult
                {
                    Action = HotkeyCaptureAction.Preview,
                    PreviewText = preview
                };
            }

            IsPreviewingModifiers = false;
            return new HotkeyCaptureResult { Action = HotkeyCaptureAction.RestoreCommitted };
        }
    }

    /// <summary>
    /// Attaches low-level WPF thread message capture to a read-only hotkey TextBox so that:
    /// 1) Third-party TSF/IMM32 IMEs (e.g. DoubaoIME) cannot intercept or swallow Ctrl/Alt/Shift combos;
    /// 2) AIHelper's own registered global hotkeys are temporarily suspended while editing;
    /// 3) Pressed modifier keys are previewed live (e.g. "Ctrl + Alt + ...") and reverted if released without a main key.
    /// </summary>
    internal sealed class HotkeyCaptureHelper : IDisposable
    {
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_CHAR = 0x0102;
        private const int WM_DEADCHAR = 0x0103;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;
        private const int WM_SYSCHAR = 0x0106;
        private const int WM_SYSDEADCHAR = 0x0107;
        private const uint GA_ROOT = 2;

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmAssociateContext(IntPtr hWnd, IntPtr hIMC);

        private readonly TextBox _textBox;
        private readonly Func<string> _getCommittedDisplay;
        private readonly Action<string, string> _onHotkeyCommitted;
        private readonly HotkeyCaptureState _state = new HotkeyCaptureState();

        private bool _isCapturing;
        private bool _isDisposed;
        private IntPtr _windowHwnd;
        private IntPtr _savedImc;
        private bool _immDetached;
        private Window _hostWindow;

        private HotkeyCaptureHelper(TextBox textBox, Func<string> getCommittedDisplay, Action<string, string> onHotkeyCommitted)
        {
            _textBox = textBox ?? throw new ArgumentNullException(nameof(textBox));
            _getCommittedDisplay = getCommittedDisplay ?? throw new ArgumentNullException(nameof(getCommittedDisplay));
            _onHotkeyCommitted = onHotkeyCommitted ?? throw new ArgumentNullException(nameof(onHotkeyCommitted));

            // Disable WPF/TSF IME on the hotkey input control itself
            InputMethod.SetIsInputMethodEnabled(_textBox, false);
            InputMethod.SetPreferredImeState(_textBox, InputMethodState.Off);

            _textBox.GotKeyboardFocus += TextBox_GotKeyboardFocus;
            _textBox.LostKeyboardFocus += TextBox_LostKeyboardFocus;
            _textBox.PreviewKeyDown += TextBox_PreviewKeyDownFallback;
            _textBox.PreviewKeyUp += TextBox_PreviewKeyUpFallback;
            _textBox.Unloaded += TextBox_Unloaded;
        }

        public static HotkeyCaptureHelper Attach(TextBox textBox, Func<string> getCommittedDisplay, Action<string, string> onHotkeyCommitted)
        {
            return new HotkeyCaptureHelper(textBox, getCommittedDisplay, onHotkeyCommitted);
        }

        private void TextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            BeginCapture();
        }

        private void TextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            EndCapture(restoreIfPreviewing: true);
        }

        private void TextBox_Unloaded(object sender, RoutedEventArgs e)
        {
            EndCapture(restoreIfPreviewing: false);
        }

        private void HostWindow_Closed(object sender, EventArgs e)
        {
            Dispose();
        }

        private void BeginCapture()
        {
            if (_isDisposed || _isCapturing) return;
            _isCapturing = true;
            _state.Reset();

            _hostWindow = Window.GetWindow(_textBox);
            if (_hostWindow != null)
            {
                _hostWindow.Closed -= HostWindow_Closed;
                _hostWindow.Closed += HostWindow_Closed;
                _windowHwnd = new WindowInteropHelper(_hostWindow).Handle;
            }
            else
            {
                _windowHwnd = IntPtr.Zero;
            }

            if (_windowHwnd != IntPtr.Zero)
            {
                try
                {
                    _savedImc = ImmAssociateContext(_windowHwnd, IntPtr.Zero);
                    _immDetached = true;
                }
                catch { }
            }

            HotkeyService.Instance.Suspend();
            ComponentDispatcher.ThreadPreprocessMessage += ComponentDispatcher_ThreadPreprocessMessage;
        }

        private void EndCapture(bool restoreIfPreviewing)
        {
            if (!_isCapturing) return;
            _isCapturing = false;

            ComponentDispatcher.ThreadPreprocessMessage -= ComponentDispatcher_ThreadPreprocessMessage;
            HotkeyService.Instance.Resume();

            if (_immDetached && _windowHwnd != IntPtr.Zero)
            {
                try
                {
                    ImmAssociateContext(_windowHwnd, _savedImc);
                }
                catch { }
                _immDetached = false;
                _savedImc = IntPtr.Zero;
            }

            if (restoreIfPreviewing && _state.IsPreviewingModifiers)
            {
                _state.Reset();
                _textBox.Text = _getCommittedDisplay();
            }
            else
            {
                _state.Reset();
            }
        }

        private void ComponentDispatcher_ThreadPreprocessMessage(ref MSG msg, ref bool handled)
        {
            if (handled || !_isCapturing || !_textBox.IsKeyboardFocused) return;

            int message = msg.message;
            if (message != WM_KEYDOWN && message != WM_SYSKEYDOWN &&
                message != WM_KEYUP && message != WM_SYSKEYUP &&
                message != WM_CHAR && message != WM_SYSCHAR &&
                message != WM_DEADCHAR && message != WM_SYSDEADCHAR)
            {
                return;
            }

            if (_windowHwnd != IntPtr.Zero && msg.hwnd != _windowHwnd && GetAncestor(msg.hwnd, GA_ROOT) != _windowHwnd)
            {
                return;
            }

            // Swallow character/dead-char messages so no stray text or beep is produced
            if (message == WM_CHAR || message == WM_SYSCHAR || message == WM_DEADCHAR || message == WM_SYSDEADCHAR)
            {
                handled = true;
                return;
            }

            int vk = (int)(msg.wParam.ToInt64() & 0xFFFF);
            long lParam = msg.lParam.ToInt64();

            // Do not hijack Win key itself so OS behavior stays intact
            if (HotkeyCaptureState.IsWinVk(vk))
            {
                return;
            }

            bool isRepeat = (lParam & 0x40000000L) != 0;

            if (message == WM_KEYDOWN || message == WM_SYSKEYDOWN)
            {
                bool ctrl = IsCtrlDown() || HotkeyCaptureState.IsCtrlVk(vk);
                bool alt = IsAltDown() || HotkeyCaptureState.IsAltVk(vk) || ((lParam & 0x20000000L) != 0);
                bool shift = IsShiftDown() || HotkeyCaptureState.IsShiftVk(vk);

                var result = _state.ProcessKeyDown(vk, ctrl, alt, shift, isRepeat);
                ApplyResult(result);
                handled = true;
            }
            else if (message == WM_KEYUP || message == WM_SYSKEYUP)
            {
                bool ctrl = IsCtrlDownAfterKeyUp(vk);
                bool alt = IsAltDownAfterKeyUp(vk);
                bool shift = IsShiftDownAfterKeyUp(vk);

                var result = _state.ProcessKeyUp(vk, ctrl, alt, shift);
                ApplyResult(result);
                handled = true;
            }
        }

        /// <summary>
        /// Fallback for synthetic WPF KeyEventArgs that bypass Win32 ThreadPreprocessMessage.
        /// </summary>
        private void TextBox_PreviewKeyDownFallback(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            Key key = ResolveWpfKey(e);
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk == 0) return;

            var mods = Keyboard.Modifiers;
            bool ctrl = (mods & ModifierKeys.Control) != 0 || Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);
            bool alt = (mods & ModifierKeys.Alt) != 0 || Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt);
            bool shift = (mods & ModifierKeys.Shift) != 0 || Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift);

            var result = _state.ProcessKeyDown(vk, ctrl, alt, shift, e.IsRepeat);
            ApplyResult(result);
        }

        private void TextBox_PreviewKeyUpFallback(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            Key key = ResolveWpfKey(e);
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk == 0) return;

            var mods = Keyboard.Modifiers;
            bool ctrl = (mods & ModifierKeys.Control) != 0 || Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);
            bool alt = (mods & ModifierKeys.Alt) != 0 || Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt);
            bool shift = (mods & ModifierKeys.Shift) != 0 || Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift);

            if (HotkeyCaptureState.IsCtrlVk(vk)) ctrl = false;
            if (HotkeyCaptureState.IsAltVk(vk)) alt = false;
            if (HotkeyCaptureState.IsShiftVk(vk)) shift = false;

            var result = _state.ProcessKeyUp(vk, ctrl, alt, shift);
            ApplyResult(result);
        }

        private static Key ResolveWpfKey(KeyEventArgs e)
        {
            if (e.Key == Key.System) return e.SystemKey;
            if (e.Key == Key.ImeProcessed) return e.ImeProcessedKey;
            if (e.Key == Key.DeadCharProcessed) return e.DeadCharProcessedKey;
            return e.Key;
        }

        private void ApplyResult(HotkeyCaptureResult result)
        {
            switch (result.Action)
            {
                case HotkeyCaptureAction.Preview:
                    if (_textBox.Text != result.PreviewText)
                    {
                        _textBox.Text = result.PreviewText;
                    }
                    break;

                case HotkeyCaptureAction.Commit:
                    _textBox.Text = HotkeyService.FormatHotkey(result.Modifiers, result.Key);
                    _onHotkeyCommitted(result.Modifiers, result.Key);
                    break;

                case HotkeyCaptureAction.RestoreCommitted:
                    _textBox.Text = _getCommittedDisplay();
                    break;
            }
        }

        private static bool IsKeyDown(int vk) => (GetKeyState(vk) & 0x8000) != 0;

        private static bool IsCtrlDown() =>
            IsKeyDown(HotkeyCaptureState.VK_CONTROL) ||
            IsKeyDown(HotkeyCaptureState.VK_LCONTROL) ||
            IsKeyDown(HotkeyCaptureState.VK_RCONTROL);

        private static bool IsAltDown() =>
            IsKeyDown(HotkeyCaptureState.VK_MENU) ||
            IsKeyDown(HotkeyCaptureState.VK_LMENU) ||
            IsKeyDown(HotkeyCaptureState.VK_RMENU);

        private static bool IsShiftDown() =>
            IsKeyDown(HotkeyCaptureState.VK_SHIFT) ||
            IsKeyDown(HotkeyCaptureState.VK_LSHIFT) ||
            IsKeyDown(HotkeyCaptureState.VK_RSHIFT);

        private static bool IsCtrlDownAfterKeyUp(int releasedVk)
        {
            if (releasedVk == HotkeyCaptureState.VK_LCONTROL) return IsKeyDown(HotkeyCaptureState.VK_RCONTROL);
            if (releasedVk == HotkeyCaptureState.VK_RCONTROL) return IsKeyDown(HotkeyCaptureState.VK_LCONTROL);
            if (releasedVk == HotkeyCaptureState.VK_CONTROL)
                return IsKeyDown(HotkeyCaptureState.VK_LCONTROL) || IsKeyDown(HotkeyCaptureState.VK_RCONTROL);
            return IsCtrlDown();
        }

        private static bool IsAltDownAfterKeyUp(int releasedVk)
        {
            if (releasedVk == HotkeyCaptureState.VK_LMENU) return IsKeyDown(HotkeyCaptureState.VK_RMENU);
            if (releasedVk == HotkeyCaptureState.VK_RMENU) return IsKeyDown(HotkeyCaptureState.VK_LMENU);
            if (releasedVk == HotkeyCaptureState.VK_MENU)
                return IsKeyDown(HotkeyCaptureState.VK_LMENU) || IsKeyDown(HotkeyCaptureState.VK_RMENU);
            return IsAltDown();
        }

        private static bool IsShiftDownAfterKeyUp(int releasedVk)
        {
            if (releasedVk == HotkeyCaptureState.VK_LSHIFT) return IsKeyDown(HotkeyCaptureState.VK_RSHIFT);
            if (releasedVk == HotkeyCaptureState.VK_RSHIFT) return IsKeyDown(HotkeyCaptureState.VK_LSHIFT);
            if (releasedVk == HotkeyCaptureState.VK_SHIFT)
                return IsKeyDown(HotkeyCaptureState.VK_LSHIFT) || IsKeyDown(HotkeyCaptureState.VK_RSHIFT);
            return IsShiftDown();
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            EndCapture(restoreIfPreviewing: false);
            _isDisposed = true;

            _textBox.GotKeyboardFocus -= TextBox_GotKeyboardFocus;
            _textBox.LostKeyboardFocus -= TextBox_LostKeyboardFocus;
            _textBox.PreviewKeyDown -= TextBox_PreviewKeyDownFallback;
            _textBox.PreviewKeyUp -= TextBox_PreviewKeyUpFallback;
            _textBox.Unloaded -= TextBox_Unloaded;

            if (_hostWindow != null)
            {
                _hostWindow.Closed -= HostWindow_Closed;
                _hostWindow = null;
            }
        }
    }
}
