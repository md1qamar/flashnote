using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace FlashNote
{
    internal sealed class StickyWindow : IDisposable
    {
        public const string WindowClassName = "FlashNoteStickyWindow";

        private const int IdEditor = 2001;
        private const int TimerSaveId = 1;
        private const int TimerBoundsId = 2;

        private const int CmdStickyTop = 5001;
        private const int CmdStickyMain = 5002;
        private const int CmdStickyClose = 5003;
        private const int CmdStickyColorBase = 5010; // 5010..5014

        private enum GripBtn
        {
            None = 0,
            Color,
            TopMost,
            OpenMain,
            Close
        }

        private struct BtnRect
        {
            public GripBtn Id;
            public Win32.RECT Rect;
            public string Label;
            public bool Active;
        }

        private static bool _classRegistered;
        private static Win32.WndProcDelegate _staticProc;
        private static StickyWindow _creatingInstance;
        private static readonly Dictionary<IntPtr, StickyWindow> _instances =
            new Dictionary<IntPtr, StickyWindow>();

        private readonly NoteStore _store;
        private readonly AppSettings _settings;
        private readonly StickyNoteState _state;
        private readonly Action<ulong> _onNoteSaved;
        private readonly Action<ulong> _onOpenMainRequested;
        private readonly Action<StickyWindow> _onClosed;
        private readonly Action _onBoundsChanged;

        private Theme _theme;
        private IntPtr _hwnd;
        private IntPtr _editorHwnd;
        private int _width;
        private int _height;
        private int _gripH;
        private bool _dirty;
        private bool _suppressChange;
        private bool _trackingLeave;
        private GripBtn _hoverBtn = GripBtn.None;
        private readonly List<BtnRect> _btns = new List<BtnRect>(4);

        private IntPtr _backDc;
        private IntPtr _backBmp;
        private IntPtr _backOldBmp;
        private int _backW;
        private int _backH;

        private static readonly uint[] DarkAccents =
        {
            Win32.RGB(245, 190, 79),  // Warm Amber
            Win32.RGB(77, 158, 255),  // Sky Blue
            Win32.RGB(86, 212, 160),  // Mint Emerald
            Win32.RGB(239, 107, 115), // Coral Rose
            Win32.RGB(187, 134, 252)  // Soft Violet
        };

        private static readonly uint[] LightAccents =
        {
            Win32.RGB(217, 146, 0),
            Win32.RGB(26, 115, 232),
            Win32.RGB(14, 138, 95),
            Win32.RGB(217, 48, 37),
            Win32.RGB(124, 58, 237)
        };

        private static readonly string[] AccentNames = { "Amber", "Blue", "Green", "Coral", "Violet" };

        public IntPtr Handle { get { return _hwnd; } }
        public ulong NoteId { get { return _state.NoteId; } }
        public StickyNoteState State { get { return _state; } }

        public StickyWindow(
            NoteStore store,
            AppSettings settings,
            StickyNoteState state,
            Action<ulong> onNoteSaved,
            Action<ulong> onOpenMainRequested,
            Action<StickyWindow> onClosed,
            Action onBoundsChanged)
        {
            _store = store;
            _settings = settings;
            _state = state;
            _onNoteSaved = onNoteSaved;
            _onOpenMainRequested = onOpenMainRequested;
            _onClosed = onClosed;
            _onBoundsChanged = onBoundsChanged;
            _theme = new Theme(_settings.DarkMode, 96);
        }

        public bool Create()
        {
            EnsureClassRegistered();
            IntPtr hInst = Win32.GetModuleHandleW(null);
            _creatingInstance = this;
            try
            {
                // Frameless WS_POPUP + WS_EX_TOOLWINDOW: no Windows titlebar, no taskbar clutter
                _hwnd = Win32.CreateWindowExW(
                    Win32.WS_EX_TOOLWINDOW,
                    WindowClassName,
                    string.Empty,
                    Win32.WS_POPUP | Win32.WS_CLIPCHILDREN,
                    _state.X, _state.Y, _state.Width, _state.Height,
                    IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            }
            finally
            {
                _creatingInstance = null;
            }

            if (_hwnd == IntPtr.Zero) return false;
            _instances[_hwnd] = this;

            uint dpi = Win32.GetDpiForWindow(_hwnd);
            if (dpi > 0) _theme.Apply(_settings.DarkMode, dpi);

            _editorHwnd = Win32.CreateWindowExW(
                0, "RICHEDIT50W", string.Empty,
                Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_VSCROLL | Win32.WS_TABSTOP |
                Win32.ES_MULTILINE | Win32.ES_AUTOVSCROLL | Win32.ES_WANTRETURN | Win32.ES_NOHIDESEL,
                0, 0, _state.Width, _state.Height,
                _hwnd, (IntPtr)IdEditor, hInst, IntPtr.Zero);

            Win32.SendMessageW(_editorHwnd, Win32.EM_SETTEXTMODE,
                (IntPtr)(Win32.TM_RICHTEXT | Win32.TM_MULTILEVELUNDO | Win32.TM_MULTICODEPAGE), IntPtr.Zero);
            Win32.SendMessageW(_editorHwnd, Win32.EM_EXLIMITTEXT, IntPtr.Zero, (IntPtr)(64 * 1024 * 1024));
            Win32.SendMessageW(_editorHwnd, Win32.EM_AUTOURLDETECT, (IntPtr)1, IntPtr.Zero);
            Win32.SendMessageW(_editorHwnd, Win32.EM_SETEVENTMASK, IntPtr.Zero,
                (IntPtr)(Win32.ENM_CHANGE | Win32.ENM_LINK));

            ApplyTheme();
            ApplyTopMost();
            ReloadFromStore();
            LayoutControls();

            Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
            Win32.UpdateWindow(_hwnd);
            Win32.SetFocus(_editorHwnd);
            return true;
        }

        public static bool TryPreTranslateAny(ref Win32.MSG msg)
        {
            if (_instances.Count == 0) return false;
            IntPtr root = Win32.GetAncestor(msg.hwnd, Win32.GA_ROOT);
            StickyWindow sw;
            if (root == IntPtr.Zero || !_instances.TryGetValue(root, out sw))
                return false;
            return sw.PreTranslate(ref msg);
        }

        private bool PreTranslate(ref Win32.MSG msg)
        {
            if (msg.message == Win32.WM_KEYDOWN || msg.message == Win32.WM_SYSKEYDOWN)
            {
                int vk = (int)msg.wParam;
                bool ctrl = Win32.IsCtrlDown();
                bool shift = Win32.IsShiftDown();
                bool alt = Win32.IsAltDown();

                if (ctrl && !alt)
                {
                    if (vk == 'W' && !shift)
                    {
                        Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        return true;
                    }
                    if (vk == 'S' && !shift)
                    {
                        FlushSave();
                        return true;
                    }
                    if (vk == 'V' && msg.hwnd == _editorHwnd)
                    {
                        Win32.SendMessageW(_editorHwnd, Win32.EM_PASTESPECIAL, (IntPtr)Win32.CF_UNICODETEXT, IntPtr.Zero);
                        return true;
                    }
                    if (vk == Win32.VK_RETURN && !shift && msg.hwnd == _editorHwnd)
                    {
                        ToggleChecklistCurrentLine();
                        return true;
                    }
                    if (vk == 'A' && shift)
                    {
                        ToggleTopMost();
                        return true;
                    }
                    if (vk == 0xBB) { AdjustFont(1); return true; }
                    if (vk == 0xBD) { AdjustFont(-1); return true; }
                }

                if (!ctrl && !alt && vk == Win32.VK_F5 && msg.hwnd == _editorHwnd)
                {
                    string ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm ", CultureInfo.InvariantCulture);
                    Win32.SendMessageW(_editorHwnd, Win32.EM_REPLACESEL, (IntPtr)1, ts);
                    return true;
                }
            }
            else if (msg.message == Win32.WM_LBUTTONUP && msg.hwnd == _editorHwnd)
            {
                TryToggleChecklistOnClick();
            }
            return false;
        }

        public void ApplyTheme()
        {
            if (_hwnd == IntPtr.Zero) return;
            uint dpi = Win32.GetDpiForWindow(_hwnd);
            _theme.Apply(_settings.DarkMode, dpi > 0 ? dpi : 96u);

            int cornerPref = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, 4);
            Win32.SetWindowTheme(_editorHwnd, _theme.IsDark ? "DarkMode_Explorer" : "Explorer", null);
            Win32.SendMessageW(_editorHwnd, Win32.EM_SETBKGNDCOLOR, IntPtr.Zero, (IntPtr)GetStickyBg());
            ApplyEditorFormat();
            Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        public void ApplyTopMost()
        {
            if (_hwnd == IntPtr.Zero) return;
            Win32.SetWindowPos(_hwnd,
                _state.TopMost ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST,
                0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
            Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        public void ReloadFromStore()
        {
            if (_editorHwnd == IntPtr.Zero) return;
            string current = MainWindow.NormalizeNewlinesStatic(Win32.GetControlText(_editorHwnd));
            string fromDisk = _store.LoadBody(_state.NoteId);
            if (string.Equals(current, fromDisk, StringComparison.Ordinal))
                return;

            _suppressChange = true;
            try
            {
                Win32.SetWindowTextW(_editorHwnd, fromDisk ?? string.Empty);
                ApplyEditorFormat();
                Win32.SendMessageW(_editorHwnd, Win32.EM_SETMODIFY, IntPtr.Zero, IntPtr.Zero);
                _dirty = false;
            }
            finally
            {
                _suppressChange = false;
            }
        }

        public void Wake()
        {
            if (!Win32.IsWindowVisible(_hwnd))
                Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
            Win32.SetForegroundWindow(_hwnd);
            Win32.SetFocus(_editorHwnd);
        }

        public void FlushSave()
        {
            if (_hwnd != IntPtr.Zero)
                Win32.KillTimer(_hwnd, (UIntPtr)TimerSaveId);
            if (!_dirty || _editorHwnd == IntPtr.Zero) return;

            string text = MainWindow.NormalizeNewlinesStatic(Win32.GetControlText(_editorHwnd));
            _store.UpdateNoteContent(_state.NoteId, text);
            _dirty = false;
            Win32.SendMessageW(_editorHwnd, Win32.EM_SETMODIFY, IntPtr.Zero, IntPtr.Zero);
            if (_onNoteSaved != null) _onNoteSaved(_state.NoteId);
        }

        public void CloseQuietly()
        {
            FlushSave();
            if (_hwnd != IntPtr.Zero)
                Win32.DestroyWindow(_hwnd);
        }

        private void ToggleTopMost()
        {
            _state.TopMost = !_state.TopMost;
            ApplyTopMost();
            RebuildButtons();
            if (_onBoundsChanged != null) _onBoundsChanged();
        }

        private void CycleAccent()
        {
            _state.AccentIndex = (_state.AccentIndex + 1) % DarkAccents.Length;
            Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
            if (_onBoundsChanged != null) _onBoundsChanged();
        }

        private void AdjustFont(int delta)
        {
            _settings.FontSizePt = Math.Max(8, Math.Min(28, _settings.FontSizePt + delta));
            ApplyEditorFormat();
        }

        private uint GetStickyBg()
        {
            return _theme.IsDark ? Win32.RGB(28, 31, 38) : Win32.RGB(255, 253, 244);
        }

        private uint GetStickyGripBg()
        {
            return _theme.IsDark ? Win32.RGB(23, 25, 31) : Win32.RGB(246, 241, 224);
        }

        private uint GetAccentColor()
        {
            int idx = Math.Abs(_state.AccentIndex) % DarkAccents.Length;
            return _theme.IsDark ? DarkAccents[idx] : LightAccents[idx];
        }

        private void ApplyEditorFormat()
        {
            bool wasSuppress = _suppressChange;
            bool wasMod = Win32.SendMessageW(_editorHwnd, Win32.EM_GETMODIFY, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero;
            _suppressChange = true;
            try
            {
                var cf = new Win32.CHARFORMAT2W
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(Win32.CHARFORMAT2W)),
                    dwMask = Win32.CFM_COLOR | Win32.CFM_FACE | Win32.CFM_SIZE,
                    crTextColor = _theme.TextPrimary,
                    yHeight = _settings.FontSizePt * 20,
                    szFaceName = _settings.MonoFont ? "Consolas" : "Segoe UI"
                };
                Win32.SendMessageW(_editorHwnd, Win32.EM_SETCHARFORMAT, (IntPtr)Win32.SCF_ALL, ref cf);
                if (!wasMod)
                    Win32.SendMessageW(_editorHwnd, Win32.EM_SETMODIFY, IntPtr.Zero, IntPtr.Zero);
            }
            finally
            {
                _suppressChange = wasSuppress;
            }
        }

        private void LayoutControls()
        {
            if (_hwnd == IntPtr.Zero) return;
            Win32.RECT rc;
            Win32.GetClientRect(_hwnd, out rc);
            _width = rc.Width;
            _height = rc.Height;
            if (_width <= 0 || _height <= 0) return;

            uint dpi = _theme.Dpi;
            _gripH = Win32.Scale(22, dpi);
            int pad = Win32.Scale(3, dpi);
            int edX = pad;
            int edY = _gripH;
            int edW = Math.Max(40, _width - pad * 2);
            int edH = Math.Max(40, _height - _gripH - pad);

            Win32.MoveWindow(_editorHwnd, edX, edY, edW, edH, true);
            int mx = Win32.Scale(12, dpi);
            int my = Win32.Scale(8, dpi);
            var inner = new Win32.RECT
            {
                Left = mx,
                Top = my,
                Right = Math.Max(mx + 20, edW - mx - Win32.Scale(10, dpi)),
                Bottom = Math.Max(my + 20, edH - my)
            };
            Win32.SendMessageW(_editorHwnd, Win32.EM_SETRECT, IntPtr.Zero, ref inner);

            RebuildButtons();
            Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        private void RebuildButtons()
        {
            _btns.Clear();
            uint dpi = _theme.Dpi;
            int bH = Win32.Scale(16, dpi);
            int bW = Win32.Scale(20, dpi);
            int top = Win32.Scale(4, dpi);
            int gap = Win32.Scale(2, dpi);

            // Color dot on left of grip
            _btns.Add(new BtnRect
            {
                Id = GripBtn.Color,
                Rect = new Win32.RECT { Left = Win32.Scale(6, dpi), Top = top, Right = Win32.Scale(22, dpi), Bottom = top + bH },
                Label = "\u25CF"
            });

            // Close, Open Main, Topmost on right of grip
            int r = _width - Win32.Scale(5, dpi);
            _btns.Add(new BtnRect
            {
                Id = GripBtn.Close,
                Rect = new Win32.RECT { Left = r - bW, Top = top, Right = r, Bottom = top + bH },
                Label = "×"
            });
            r -= (bW + gap);

            _btns.Add(new BtnRect
            {
                Id = GripBtn.OpenMain,
                Rect = new Win32.RECT { Left = r - bW, Top = top, Right = r, Bottom = top + bH },
                Label = "\u2197"
            });
            r -= (bW + gap);

            int pinW = Win32.Scale(28, dpi);
            _btns.Add(new BtnRect
            {
                Id = GripBtn.TopMost,
                Rect = new Win32.RECT { Left = r - pinW, Top = top, Right = r, Bottom = top + bH },
                Label = "Pin",
                Active = _state.TopMost
            });
        }

        private static void EnsureClassRegistered()
        {
            if (_classRegistered) return;
            _staticProc = StaticWndProc;
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf(typeof(Win32.WNDCLASSEXW)),
                style = Win32.CS_HREDRAW | Win32.CS_VREDRAW,
                lpfnWndProc = _staticProc,
                hInstance = Win32.GetModuleHandleW(null),
                hCursor = Win32.LoadCursorW(IntPtr.Zero, Win32.IDC_ARROW),
                hbrBackground = IntPtr.Zero,
                lpszClassName = WindowClassName
            };
            Win32.RegisterClassExW(ref wc);
            _classRegistered = true;
        }

        private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            StickyWindow inst;
            if (_instances.TryGetValue(hWnd, out inst))
                return inst.WndProc(hWnd, msg, wParam, lParam);
            if (_creatingInstance != null)
                return _creatingInstance.WndProc(hWnd, msg, wParam, lParam);
            return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case Win32.WM_ERASEBKGND:
                    return (IntPtr)1;

                case Win32.WM_PAINT:
                    OnPaint();
                    return IntPtr.Zero;

                case Win32.WM_GETMINMAXINFO:
                    {
                        var mmi = (Win32.MINMAXINFO)Marshal.PtrToStructure(lParam, typeof(Win32.MINMAXINFO));
                        mmi.ptMinTrackSize.X = Win32.Scale(170, _theme.Dpi);
                        mmi.ptMinTrackSize.Y = Win32.Scale(120, _theme.Dpi);
                        Marshal.StructureToPtr(mmi, lParam, false);
                        return IntPtr.Zero;
                    }

                case Win32.WM_NCHITTEST:
                    return (IntPtr)HitTest(Win32.LowWord(lParam), Win32.HighWord(lParam));

                case Win32.WM_SIZE:
                    LayoutControls();
                    CaptureBoundsDelayed();
                    return IntPtr.Zero;

                case Win32.WM_MOVE:
                    CaptureBoundsDelayed();
                    return IntPtr.Zero;

                case Win32.WM_DPICHANGED:
                    {
                        uint newDpi = (uint)Win32.LowWordU(wParam);
                        _theme.Apply(_settings.DarkMode, newDpi);
                        var sug = (Win32.RECT)Marshal.PtrToStructure(lParam, typeof(Win32.RECT));
                        Win32.SetWindowPos(_hwnd, IntPtr.Zero, sug.Left, sug.Top, sug.Width, sug.Height,
                            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                        ApplyTheme();
                        LayoutControls();
                        return IntPtr.Zero;
                    }

                case Win32.WM_COMMAND:
                    if (Win32.LowWordU(wParam) == IdEditor && Win32.HighWordU(wParam) == Win32.EN_CHANGE && !_suppressChange)
                    {
                        _dirty = true;
                        Win32.SetTimer(_hwnd, (UIntPtr)TimerSaveId, 300, IntPtr.Zero);
                    }
                    return IntPtr.Zero;

                case Win32.WM_NOTIFY:
                    {
                        var hdr = (Win32.NMHDR)Marshal.PtrToStructure(lParam, typeof(Win32.NMHDR));
                        if (hdr.hwndFrom == _editorHwnd && hdr.code == Win32.EN_LINK)
                        {
                            var link = (Win32.ENLINK)Marshal.PtrToStructure(lParam, typeof(Win32.ENLINK));
                            if (link.msg == Win32.WM_LBUTTONUP)
                            {
                                string url = ReadRange(link.chrg);
                                if (!string.IsNullOrEmpty(url) &&
                                    (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                     url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                                {
                                    Win32.ShellExecuteW(_hwnd, "open", url, null, null, (int)Win32.SW_SHOWNORMAL);
                                }
                            }
                        }
                        return IntPtr.Zero;
                    }

                case Win32.WM_TIMER:
                    if ((int)wParam == TimerSaveId)
                    {
                        Win32.KillTimer(_hwnd, (UIntPtr)TimerSaveId);
                        FlushSave();
                    }
                    else if ((int)wParam == TimerBoundsId)
                    {
                        Win32.KillTimer(_hwnd, (UIntPtr)TimerBoundsId);
                        UpdateBoundsState();
                        if (_onBoundsChanged != null) _onBoundsChanged();
                    }
                    return IntPtr.Zero;

                case Win32.WM_MOUSEMOVE:
                    {
                        if (!_trackingLeave)
                        {
                            var tme = new Win32.TRACKMOUSEEVENT
                            {
                                cbSize = (uint)Marshal.SizeOf(typeof(Win32.TRACKMOUSEEVENT)),
                                dwFlags = Win32.TME_LEAVE,
                                hwndTrack = _hwnd
                            };
                            Win32.TrackMouseEvent(ref tme);
                            _trackingLeave = true;
                        }
                        GripBtn hit = HitBtn(Win32.LowWord(lParam), Win32.HighWord(lParam));
                        if (hit != _hoverBtn)
                        {
                            _hoverBtn = hit;
                            Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
                        }
                        return IntPtr.Zero;
                    }

                case Win32.WM_MOUSELEAVE:
                    _trackingLeave = false;
                    if (_hoverBtn != GripBtn.None)
                    {
                        _hoverBtn = GripBtn.None;
                        Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
                    }
                    return IntPtr.Zero;

                case Win32.WM_LBUTTONUP:
                    {
                        GripBtn hit = HitBtn(Win32.LowWord(lParam), Win32.HighWord(lParam));
                        if (hit == GripBtn.Color) CycleAccent();
                        else if (hit == GripBtn.TopMost) ToggleTopMost();
                        else if (hit == GripBtn.OpenMain && _onOpenMainRequested != null) _onOpenMainRequested(_state.NoteId);
                        else if (hit == GripBtn.Close) Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        return IntPtr.Zero;
                    }

                case Win32.WM_RBUTTONUP:
                case 0x00A5: // WM_NCRBUTTONUP on grip
                    ShowGripContextMenu();
                    return IntPtr.Zero;

                case Win32.WM_SETCURSOR:
                    if (Win32.LowWord(lParam) == Win32.HTCLIENT)
                    {
                        Win32.POINT pt;
                        Win32.GetCursorPos(out pt);
                        Win32.ScreenToClient(_hwnd, ref pt);
                        if (HitBtn(pt.X, pt.Y) != GripBtn.None)
                        {
                            Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, Win32.IDC_HAND));
                            return (IntPtr)1;
                        }
                    }
                    break;

                case Win32.WM_ACTIVATE:
                    if (Win32.LowWordU(wParam) == 0)
                        FlushSave();
                    break;

                case Win32.WM_CLOSE:
                    FlushSave();
                    UpdateBoundsState();
                    Win32.DestroyWindow(_hwnd);
                    return IntPtr.Zero;

                case Win32.WM_NCDESTROY:
                    _instances.Remove(hWnd);
                    ReleaseBackBuffer();
                    if (_theme != null) _theme.Dispose();
                    _hwnd = IntPtr.Zero;
                    if (_onClosed != null) _onClosed(this);
                    break;
            }
            return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private int HitTest(int screenX, int screenY)
        {
            Win32.RECT wr;
            Win32.GetWindowRect(_hwnd, out wr);
            int edge = Win32.Scale(6, _theme.Dpi);
            int corner = Win32.Scale(12, _theme.Dpi);

            bool left = screenX < wr.Left + edge;
            bool right = screenX >= wr.Right - edge;
            bool top = screenY < wr.Top + edge;
            bool bottom = screenY >= wr.Bottom - edge;

            if (screenX < wr.Left + corner && screenY < wr.Top + corner) return Win32.HTTOPLEFT;
            if (screenX >= wr.Right - corner && screenY < wr.Top + corner) return Win32.HTTOPRIGHT;
            if (screenX < wr.Left + corner && screenY >= wr.Bottom - corner) return Win32.HTBOTTOMLEFT;
            if (screenX >= wr.Right - corner && screenY >= wr.Bottom - corner) return Win32.HTBOTTOMRIGHT;
            if (left) return Win32.HTLEFT;
            if (right) return Win32.HTRIGHT;
            if (top) return Win32.HTTOP;
            if (bottom) return Win32.HTBOTTOM;

            var pt = new Win32.POINT { X = screenX, Y = screenY };
            Win32.ScreenToClient(_hwnd, ref pt);
            if (pt.Y < _gripH)
            {
                if (HitBtn(pt.X, pt.Y) != GripBtn.None)
                    return Win32.HTCLIENT;
                return Win32.HTCAPTION;
            }
            return Win32.HTCLIENT;
        }

        private GripBtn HitBtn(int x, int y)
        {
            for (int i = 0; i < _btns.Count; i++)
            {
                Win32.RECT r = _btns[i].Rect;
                if (x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom)
                    return _btns[i].Id;
            }
            return GripBtn.None;
        }

        private void CaptureBoundsDelayed()
        {
            if (_hwnd != IntPtr.Zero)
                Win32.SetTimer(_hwnd, (UIntPtr)TimerBoundsId, 200, IntPtr.Zero);
        }

        private void UpdateBoundsState()
        {
            if (_hwnd == IntPtr.Zero) return;
            Win32.RECT r;
            if (Win32.GetWindowRect(_hwnd, out r))
            {
                _state.X = r.Left;
                _state.Y = r.Top;
                _state.Width = Math.Max(170, r.Width);
                _state.Height = Math.Max(120, r.Height);
            }
        }

        private void ShowGripContextMenu()
        {
            IntPtr hMenu = Win32.CreatePopupMenu();
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_state.TopMost ? Win32.MF_CHECKED : 0),
                (UIntPtr)CmdStickyTop, "Always on Top (Ctrl+Shift+A)");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
            for (int i = 0; i < AccentNames.Length; i++)
            {
                Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_state.AccentIndex == i ? Win32.MF_CHECKED : 0),
                    (UIntPtr)(CmdStickyColorBase + i), "Color: " + AccentNames[i]);
            }
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdStickyMain, "Open Main FlashNote");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdStickyClose, "Close Sticky (Ctrl+W)");

            Win32.POINT pt;
            Win32.GetCursorPos(out pt);
            Win32.SetForegroundWindow(_hwnd);
            int cmd = Win32.TrackPopupMenuEx(hMenu, Win32.TPM_RIGHTBUTTON | Win32.TPM_RETURNCMD, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            Win32.DestroyMenu(hMenu);

            if (cmd == CmdStickyTop) ToggleTopMost();
            else if (cmd == CmdStickyMain && _onOpenMainRequested != null) _onOpenMainRequested(_state.NoteId);
            else if (cmd == CmdStickyClose) Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            else if (cmd >= CmdStickyColorBase && cmd < CmdStickyColorBase + AccentNames.Length)
            {
                _state.AccentIndex = cmd - CmdStickyColorBase;
                Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
                if (_onBoundsChanged != null) _onBoundsChanged();
            }
        }

        private void TryToggleChecklistOnClick()
        {
            var sel = new Win32.CHARRANGE();
            Win32.SendMessageW(_editorHwnd, Win32.EM_EXGETSEL, IntPtr.Zero, ref sel);
            if (sel.cpMin != sel.cpMax) return;
            int lineIdx = (int)Win32.SendMessageW(_editorHwnd, Win32.EM_EXLINEFROMCHAR, IntPtr.Zero, (IntPtr)sel.cpMin);
            int lineStart = (int)Win32.SendMessageW(_editorHwnd, Win32.EM_LINEINDEX, (IntPtr)lineIdx, IntPtr.Zero);
            if (sel.cpMin - lineStart <= 8) ToggleChecklistAt(lineStart);
        }

        private void ToggleChecklistCurrentLine()
        {
            var sel = new Win32.CHARRANGE();
            Win32.SendMessageW(_editorHwnd, Win32.EM_EXGETSEL, IntPtr.Zero, ref sel);
            int lineIdx = (int)Win32.SendMessageW(_editorHwnd, Win32.EM_EXLINEFROMCHAR, IntPtr.Zero, (IntPtr)sel.cpMin);
            int lineStart = (int)Win32.SendMessageW(_editorHwnd, Win32.EM_LINEINDEX, (IntPtr)lineIdx, IntPtr.Zero);
            ToggleChecklistAt(lineStart);
        }

        private void ToggleChecklistAt(int lineStart)
        {
            int lineLen = (int)Win32.SendMessageW(_editorHwnd, Win32.EM_LINELENGTH, (IntPtr)lineStart, IntPtr.Zero);
            if (lineLen < 5) return;
            string line = ReadRange(new Win32.CHARRANGE { cpMin = lineStart, cpMax = lineStart + Math.Min(lineLen, 64) });
            int i = 0;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
            if (i + 5 > line.Length) return;
            if ((line[i] != '-' && line[i] != '*') || line[i + 1] != ' ' || line[i + 2] != '[' || line[i + 4] != ']')
                return;

            string repl = (line[i + 3] == 'x' || line[i + 3] == 'X') ? "[ ]" : "[x]";
            var oldSel = new Win32.CHARRANGE();
            Win32.SendMessageW(_editorHwnd, Win32.EM_EXGETSEL, IntPtr.Zero, ref oldSel);
            var box = new Win32.CHARRANGE { cpMin = lineStart + i + 2, cpMax = lineStart + i + 5 };
            Win32.SendMessageW(_editorHwnd, Win32.EM_EXSETSEL, IntPtr.Zero, ref box);
            Win32.SendMessageW(_editorHwnd, Win32.EM_REPLACESEL, (IntPtr)1, repl);
            Win32.SendMessageW(_editorHwnd, Win32.EM_EXSETSEL, IntPtr.Zero, ref oldSel);
        }

        private string ReadRange(Win32.CHARRANGE chrg)
        {
            int len = chrg.cpMax - chrg.cpMin;
            if (len <= 0 || len > 2048) return string.Empty;
            IntPtr buf = Marshal.AllocHGlobal((len + 1) * 2);
            try
            {
                var tr = new Win32.TEXTRANGEW { chrg = chrg, lpstrText = buf };
                Win32.SendMessageW(_editorHwnd, Win32.EM_GETTEXTRANGE, IntPtr.Zero, ref tr);
                return Marshal.PtrToStringUni(buf) ?? string.Empty;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private void EnsureBackBuffer(IntPtr hdc, int w, int h)
        {
            if (_backDc != IntPtr.Zero && _backW == w && _backH == h) return;
            ReleaseBackBuffer();
            _backDc = Win32.CreateCompatibleDC(hdc);
            _backBmp = Win32.CreateCompatibleBitmap(hdc, Math.Max(1, w), Math.Max(1, h));
            _backOldBmp = Win32.SelectObject(_backDc, _backBmp);
            _backW = w;
            _backH = h;
        }

        private void ReleaseBackBuffer()
        {
            if (_backDc != IntPtr.Zero)
            {
                if (_backOldBmp != IntPtr.Zero) { Win32.SelectObject(_backDc, _backOldBmp); _backOldBmp = IntPtr.Zero; }
                if (_backBmp != IntPtr.Zero) { Win32.DeleteObject(_backBmp); _backBmp = IntPtr.Zero; }
                Win32.DeleteDC(_backDc);
                _backDc = IntPtr.Zero;
            }
            _backW = 0;
            _backH = 0;
        }

        private void OnPaint()
        {
            Win32.PAINTSTRUCT ps;
            IntPtr hdc = Win32.BeginPaint(_hwnd, out ps);
            try
            {
                Win32.RECT rc;
                Win32.GetClientRect(_hwnd, out rc);
                if (rc.Width <= 0 || rc.Height <= 0) return;

                EnsureBackBuffer(hdc, rc.Width, rc.Height);
                IntPtr mem = _backDc;

                IntPtr bgBrush = Win32.CreateSolidBrush(GetStickyBg());
                IntPtr gripBrush = Win32.CreateSolidBrush(GetStickyGripBg());
                IntPtr accentBrush = Win32.CreateSolidBrush(GetAccentColor());
                try
                {
                    Win32.FillRect(mem, ref rc, bgBrush);

                    // Slim grip bar
                    var gripRc = new Win32.RECT { Left = 0, Top = 0, Right = rc.Width, Bottom = _gripH };
                    Win32.FillRect(mem, ref gripRc, gripBrush);

                    // Top 3px accent bar (no Windows title bar!)
                    int barH = Math.Max(2, Win32.Scale(3, _theme.Dpi));
                    var accentRc = new Win32.RECT { Left = 0, Top = 0, Right = rc.Width, Bottom = barH };
                    Win32.FillRect(mem, ref accentRc, accentBrush);

                    // Crisp 1px outer border
                    var bTop = new Win32.RECT { Left = 0, Top = 0, Right = rc.Width, Bottom = 1 };
                    var bBot = new Win32.RECT { Left = 0, Top = rc.Height - 1, Right = rc.Width, Bottom = rc.Height };
                    var bLft = new Win32.RECT { Left = 0, Top = 0, Right = 1, Bottom = rc.Height };
                    var bRgt = new Win32.RECT { Left = rc.Width - 1, Top = 0, Right = rc.Width, Bottom = rc.Height };
                    Win32.FillRect(mem, ref bTop, _theme.BrushBorder);
                    Win32.FillRect(mem, ref bBot, _theme.BrushBorder);
                    Win32.FillRect(mem, ref bLft, _theme.BrushBorder);
                    Win32.FillRect(mem, ref bRgt, _theme.BrushBorder);

                    // Subtle drag dots in center of grip
                    Win32.SetBkMode(mem, Win32.TRANSPARENT);
                    Win32.SelectObject(mem, _theme.FontSmallBold);
                    for (int i = 0; i < _btns.Count; i++)
                    {
                        BtnRect b = _btns[i];
                        bool hover = b.Id == _hoverBtn;
                        if (hover || b.Active)
                        {
                            var hRc = b.Rect;
                            Win32.FillRect(mem, ref hRc, b.Active ? _theme.BrushSelectedBg : _theme.BrushHoverBg);
                        }
                        uint tc = b.Id == GripBtn.Color
                            ? GetAccentColor()
                            : (b.Id == GripBtn.Close && hover
                                ? _theme.Danger
                                : (b.Active ? _theme.Accent : (hover ? _theme.TextPrimary : _theme.TextMuted)));
                        Win32.SetTextColor(mem, tc);
                        var tr = b.Rect;
                        Win32.DrawTextW(mem, b.Label, -1, ref tr, Win32.DT_CENTER | Win32.DT_VCENTER | Win32.DT_SINGLELINE | Win32.DT_NOPREFIX);
                    }
                }
                finally
                {
                    Win32.DeleteObject(bgBrush);
                    Win32.DeleteObject(gripBrush);
                    Win32.DeleteObject(accentBrush);
                }

                Win32.BitBlt(hdc, 0, 0, rc.Width, rc.Height, mem, 0, 0, Win32.SRCCOPY);
            }
            finally
            {
                Win32.EndPaint(_hwnd, ref ps);
            }
        }

        public void Dispose()
        {
            CloseQuietly();
        }
    }
}
