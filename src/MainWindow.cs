using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FlashNote
{
    internal sealed class MainWindow : IDisposable
    {
        public const string WindowClassName = "FlashNoteMainWindow";

        private const int IdSearchEdit = 1001;
        private const int IdEditor = 1002;

        private const int TimerSaveId = 1;
        private const int TimerSearchBodyId = 2;
        private const int HotkeyWakeId = 1;
        private const uint TrayIconId = 1;

        private const int CmdCtxPin = 2001;
        private const int CmdCtxDuplicate = 2002;
        private const int CmdCtxExport = 2003;
        private const int CmdCtxTrashOrRestore = 2004;
        private const int CmdCtxPurge = 2005;

        private const int CmdMoreMono = 3001;
        private const int CmdMoreZoomIn = 3002;
        private const int CmdMoreZoomOut = 3003;
        private const int CmdMoreZoomReset = 3004;
        private const int CmdMoreSortRecent = 3005;
        private const int CmdMoreSortTitle = 3006;
        private const int CmdMoreImport = 3007;
        private const int CmdMoreExport = 3008;
        private const int CmdMoreOpenFolder = 3009;
        private const int CmdMoreRebuildIndex = 3010;
        private const int CmdMoreEmptyTrash = 3011;
        private const int CmdMoreQuit = 3012;

        private const int CmdTrayOpen = 4001;
        private const int CmdTrayNew = 4002;
        private const int CmdTrayToggleMode = 4003;
        private const int CmdTrayQuit = 4004;

        private enum ButtonId
        {
            None = 0,
            NewNote,
            Pin,
            TrashOrRestore,
            FilterAll,
            FilterPinned,
            FilterTrash,
            Zen,
            Tray,
            Theme,
            More,
            ClearSearch
        }

        private struct UiButton
        {
            public ButtonId Id;
            public Win32.RECT Rect;
            public string Label;
            public bool Active;
            public bool Danger;
            public bool Enabled;
        }

        private static MainWindow _instance;
        private static Win32.WndProcDelegate _staticProc;

        private readonly NoteStore _store;
        private readonly AppSettings _settings;
        private readonly Theme _theme;
        private readonly Stopwatch _launchSw;

        private IntPtr _hwnd;
        private IntPtr _searchHwnd;
        private IntPtr _editorHwnd;
        private IntPtr _appIcon;
        private VirtualNoteList _list;

        private int _clientW;
        private int _clientH;
        private int _headerH;
        private int _statusH;
        private int _splitterW;
        private int _splitterX;
        private Win32.RECT _searchBoxRect;
        private Win32.RECT _splitterRect;

        private readonly List<UiButton> _buttons = new List<UiButton>(12);
        private int _headerDividerX = -1;
        private ButtonId _hoverButton = ButtonId.None;
        private bool _trackingLeave;
        private bool _draggingSplitter;
        private int _dragStartX;
        private int _dragStartSidebarW;

        private ViewFilter _filter = ViewFilter.All;
        private List<NoteMeta> _visibleNotes = new List<NoteMeta>();
        private ulong _activeNoteId;
        private bool _isDraftNew;
        private bool _dirty;
        private bool _suppressEditorChange;
        private bool _suppressSearchChange;
        private bool _forceQuit;
        private bool _trayIconAdded;

        private int _wordCount;
        private int _charCount;
        private string _statusMessage = "Ready";
        private double _startupReadyMs;

        // Async Tier-2 full-body search state
        private int _searchGen;
        private CancellationTokenSource _searchCts;
        private readonly object _searchResultLock = new object();
        private int _pendingSearchGen;
        private List<NoteMeta> _pendingBodyMatches;

        // Double buffer for main window header + status + borders
        private IntPtr _backDc;
        private IntPtr _backBmp;
        private IntPtr _backOldBmp;
        private int _backW;
        private int _backH;

        public IntPtr Handle { get { return _hwnd; } }

        public MainWindow(NoteStore store, AppSettings settings, Stopwatch launchSw)
        {
            _store = store;
            _settings = settings;
            _launchSw = launchSw;
            _theme = new Theme(_settings.DarkMode, 96);
            _instance = this;
        }

        public bool Create(bool startNew, bool startMinimized)
        {
            Win32.LoadLibraryW("msftedit.dll");
            var icc = new Win32.INITCOMMONCONTROLSEX
            {
                dwSize = (uint)Marshal.SizeOf(typeof(Win32.INITCOMMONCONTROLSEX)),
                dwICC = Win32.ICC_STANDARD_CLASSES
            };
            Win32.InitCommonControlsEx(ref icc);

            IntPtr hInst = Win32.GetModuleHandleW(null);
            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            _appIcon = Win32.ExtractIconW(hInst, exePath, 0);

            _staticProc = StaticWndProc;
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf(typeof(Win32.WNDCLASSEXW)),
                style = Win32.CS_HREDRAW | Win32.CS_VREDRAW,
                lpfnWndProc = _staticProc,
                hInstance = hInst,
                hIcon = _appIcon,
                hIconSm = _appIcon,
                hCursor = Win32.LoadCursorW(IntPtr.Zero, Win32.IDC_ARROW),
                hbrBackground = IntPtr.Zero,
                lpszClassName = WindowClassName
            };
            Win32.RegisterClassExW(ref wc);

            int x = _settings.WinX >= 0 ? _settings.WinX : Win32.CW_USEDEFAULT;
            int y = _settings.WinY >= 0 ? _settings.WinY : Win32.CW_USEDEFAULT;

            _hwnd = Win32.CreateWindowExW(
                0,
                WindowClassName,
                "FlashNote",
                Win32.WS_OVERLAPPEDWINDOW | Win32.WS_CLIPCHILDREN,
                x, y, _settings.WinW, _settings.WinH,
                IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero) return false;

            uint dpi = Win32.GetDpiForWindow(_hwnd);
            if (dpi > 0) _theme.Apply(_settings.DarkMode, dpi);

            CreateChildControls(hInst);
            ApplyThemeToControls();

            // Register global quick-wake hotkey Ctrl+Alt+N
            Win32.RegisterHotKey(_hwnd, HotkeyWakeId, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, 'N');

            if (_settings.TrayMode)
            {
                UpdateTrayIcon(true);
            }

            // Load initial note selection (only 1 file read!)
            RefreshVisibleNotes(false);
            if (startNew)
            {
                StartNewDraftNote(false);
            }
            else if (_settings.LastNoteId != 0 && _store.GetMeta(_settings.LastNoteId) != null && !_store.GetMeta(_settings.LastNoteId).IsTrashed)
            {
                SelectNote(_settings.LastNoteId, false);
            }
            else if (_visibleNotes.Count > 0)
            {
                SelectNote(_visibleNotes[0].Id, false);
            }
            else
            {
                StartNewDraftNote(false);
            }

            LayoutControls();

            if (startMinimized && _settings.TrayMode)
            {
                Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
            }
            else
            {
                uint cmd = _settings.Maximized ? Win32.SW_SHOWMAXIMIZED : Win32.SW_SHOWNORMAL;
                Win32.ShowWindow(_hwnd, cmd);
                Win32.UpdateWindow(_hwnd);
                Win32.SetFocus(_editorHwnd);
            }

            if (_launchSw != null)
            {
                _startupReadyMs = _launchSw.Elapsed.TotalMilliseconds;
                _statusMessage = string.Format(CultureInfo.InvariantCulture, "Opened in {0:0.0} ms", _startupReadyMs);
                InvalidateStatus();
            }

            return true;
        }

        public int RunMessageLoop()
        {
            Win32.MSG msg;
            while (Win32.GetMessageW(out msg, IntPtr.Zero, 0, 0))
            {
                if (PreTranslateMessage(ref msg))
                    continue;

                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessageW(ref msg);
            }
            return (int)msg.wParam;
        }

        private bool PreTranslateMessage(ref Win32.MSG msg)
        {
            if (msg.message == Win32.WM_KEYDOWN || msg.message == Win32.WM_SYSKEYDOWN)
            {
                int vk = (int)msg.wParam;
                bool ctrl = Win32.IsCtrlDown();
                bool shift = Win32.IsShiftDown();
                bool alt = Win32.IsAltDown();

                if (ctrl && !alt)
                {
                    if (vk == 'N' && !shift) { StartNewDraftNote(true); return true; }
                    if ((vk == 'F' || vk == 'K') && !shift) { FocusSearch(); return true; }
                    if (vk == 'P' && !shift) { TogglePinActive(); return true; }
                    if (vk == 'S' && !shift) { ForceSaveAndCompact(); return true; }
                    if (vk == 'B' && !shift) { ToggleZenMode(); return true; }
                    if (vk == 'M' && !shift) { ToggleMonoFont(); return true; }
                    if (vk == 'D' && !shift) { ToggleTrashActive(); return true; }
                    if (vk == 'Q' && !shift) { QuitCompletely(); return true; }
                    if (vk == 'T' && shift) { ToggleTheme(); return true; }
                    if (vk == 0xBB /* VK_OEM_PLUS */) { AdjustFontSize(1); return true; }
                    if (vk == 0xBD /* VK_OEM_MINUS */) { AdjustFontSize(-1); return true; }
                    if (vk == '0') { ResetFontSize(); return true; }

                    // Ctrl+A / Ctrl+Backspace inside Win32 EDIT search box
                    if (msg.hwnd == _searchHwnd)
                    {
                        if (vk == 'A')
                        {
                            Win32.SendMessageW(_searchHwnd, Win32.EM_SETSEL, IntPtr.Zero, (IntPtr)(-1));
                            return true;
                        }
                        if (vk == Win32.VK_BACK)
                        {
                            DeletePreviousWordInSearch();
                            return true;
                        }
                    }
                }

                if (!ctrl && !alt)
                {
                    if (vk == Win32.VK_F11) { ToggleZenMode(); return true; }
                    if (vk == Win32.VK_F3) { FocusSearch(); return true; }
                    if (vk == Win32.VK_ESCAPE)
                    {
                        string q = Win32.GetControlText(_searchHwnd);
                        if (!string.IsNullOrEmpty(q))
                        {
                            ClearSearch();
                            Win32.SetFocus(_editorHwnd);
                            return true;
                        }
                        if (msg.hwnd == _searchHwnd)
                        {
                            Win32.SetFocus(_editorHwnd);
                            return true;
                        }
                        if (_settings.TrayMode)
                        {
                            HideToTray();
                            return true;
                        }
                    }
                    if (vk == Win32.VK_RETURN && msg.hwnd == _searchHwnd)
                    {
                        if (_visibleNotes.Count > 0)
                        {
                            SelectNote(_visibleNotes[0].Id, true);
                        }
                        Win32.SetFocus(_editorHwnd);
                        return true;
                    }
                }
            }
            return false;
        }

        private void CreateChildControls(IntPtr hInst)
        {
            _searchHwnd = Win32.CreateWindowExW(
                0, "EDIT", string.Empty,
                Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.ES_LEFT | Win32.ES_AUTOHSCROLL | Win32.WS_TABSTOP,
                0, 0, 160, 24,
                _hwnd, (IntPtr)IdSearchEdit, hInst, IntPtr.Zero);

            Win32.SendMessageW(_searchHwnd, Win32.EM_SETCUEBANNER, (IntPtr)1, "Search notes (Ctrl+F)");

            _list = new VirtualNoteList(_hwnd, _theme);
            _list.SelectionChanged += id => SelectNote(id, false);
            _list.NoteActivated += id =>
            {
                SelectNote(id, false);
                Win32.SetFocus(_editorHwnd);
            };
            _list.NoteContextMenu += ShowNoteContextMenu;
            _list.DeleteRequested += id =>
            {
                SelectNote(id, false);
                ToggleTrashActive();
            };

            _editorHwnd = Win32.CreateWindowExW(
                0, "RICHEDIT50W", string.Empty,
                Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_VSCROLL | Win32.WS_TABSTOP |
                Win32.ES_MULTILINE | Win32.ES_AUTOVSCROLL | Win32.ES_WANTRETURN | Win32.ES_NOHIDESEL,
                0, 0, 400, 400,
                _hwnd, (IntPtr)IdEditor, hInst, IntPtr.Zero);

            Win32.SendMessageW(_editorHwnd, Win32.EM_SETTEXTMODE,
                (IntPtr)(Win32.TM_PLAINTEXT | Win32.TM_MULTILEVELUNDO | Win32.TM_MULTICODEPAGE), IntPtr.Zero);
            Win32.SendMessageW(_editorHwnd, Win32.EM_EXLIMITTEXT, IntPtr.Zero, (IntPtr)(64 * 1024 * 1024));
            Win32.SendMessageW(_editorHwnd, Win32.EM_AUTOURLDETECT, (IntPtr)1, IntPtr.Zero);
            Win32.SendMessageW(_editorHwnd, Win32.EM_SETEVENTMASK, IntPtr.Zero,
                (IntPtr)(Win32.ENM_CHANGE | Win32.ENM_LINK));
        }

        private void ApplyThemeToControls()
        {
            int darkVal = _theme.IsDark ? 1 : 0;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, 4);
            int cornerPref = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, 4);

            Win32.SendMessageW(_searchHwnd, Win32.WM_SETFONT, _theme.FontUi, (IntPtr)1);
            Win32.SetWindowTheme(_editorHwnd, _theme.IsDark ? "DarkMode_Explorer" : "Explorer", null);
            Win32.SendMessageW(_editorHwnd, Win32.EM_SETBKGNDCOLOR, IntPtr.Zero, (IntPtr)_theme.EditorBg);
            ApplyEditorCharFormat();

            if (_list != null) _list.ApplyScrollbarTheme();
            Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
            Win32.InvalidateRect(_searchHwnd, IntPtr.Zero, true);
        }

        private void ApplyEditorCharFormat()
        {
            bool wasSuppress = _suppressEditorChange;
            bool wasModified = Win32.SendMessageW(_editorHwnd, Win32.EM_GETMODIFY, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero;
            _suppressEditorChange = true;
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
                if (!wasModified)
                    Win32.SendMessageW(_editorHwnd, Win32.EM_SETMODIFY, IntPtr.Zero, IntPtr.Zero);
            }
            finally
            {
                _suppressEditorChange = wasSuppress;
            }
        }

        private void LayoutControls()
        {
            if (_hwnd == IntPtr.Zero) return;
            Win32.RECT rc;
            Win32.GetClientRect(_hwnd, out rc);
            _clientW = rc.Width;
            _clientH = rc.Height;
            if (_clientW <= 0 || _clientH <= 0) return;

            uint dpi = _theme.Dpi;
            _headerH = Win32.Scale(42, dpi);
            _statusH = Win32.Scale(24, dpi);
            _splitterW = Win32.Scale(4, dpi);

            int bodyTop = _headerH;
            int bodyH = Math.Max(40, _clientH - _headerH - _statusH);

            int sidebarW = _settings.ZenMode ? 0 : Math.Min(_settings.SidebarWidth, Math.Max(160, _clientW - 240));
            _splitterX = sidebarW;

            // Search box in top-left (or narrower when Zen mode)
            int searchW = _settings.ZenMode ? Win32.Scale(200, dpi) : Math.Max(120, sidebarW - Win32.Scale(20, dpi));
            int searchH = Win32.Scale(26, dpi);
            int searchX = Win32.Scale(10, dpi);
            int searchY = (_headerH - searchH) / 2;
            _searchBoxRect = new Win32.RECT { Left = searchX, Top = searchY, Right = searchX + searchW, Bottom = searchY + searchH };

            bool hasQuery = !string.IsNullOrEmpty(Win32.GetControlText(_searchHwnd));
            int clearW = hasQuery ? Win32.Scale(20, dpi) : 0;
            int editPadX = Win32.Scale(8, dpi);
            int editPadY = Win32.Scale(4, dpi);
            Win32.MoveWindow(_searchHwnd,
                _searchBoxRect.Left + editPadX,
                _searchBoxRect.Top + editPadY,
                Math.Max(20, searchW - editPadX * 2 - clearW),
                Math.Max(16, searchH - editPadY * 2),
                true);

            // List & Splitter
            if (_settings.ZenMode)
            {
                Win32.ShowWindow(_list.Handle, Win32.SW_HIDE);
                _splitterRect = new Win32.RECT();
            }
            else
            {
                Win32.ShowWindow(_list.Handle, Win32.SW_SHOW);
                _list.SetBounds(0, bodyTop, sidebarW, bodyH);
                _splitterRect = new Win32.RECT
                {
                    Left = sidebarW,
                    Top = bodyTop,
                    Right = sidebarW + _splitterW,
                    Bottom = bodyTop + bodyH
                };
            }

            // Editor
            int editorX = _settings.ZenMode ? 0 : sidebarW + _splitterW;
            int editorW = Math.Max(100, _clientW - editorX);
            Win32.MoveWindow(_editorHwnd, editorX, bodyTop, editorW, bodyH, true);
            UpdateEditorMargins(editorW, bodyH, dpi);

            RebuildHeaderButtons(dpi);
            Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        private void UpdateEditorMargins(int editorW, int editorH, uint dpi)
        {
            int padX = _settings.ZenMode && editorW > Win32.Scale(820, dpi)
                ? (editorW - Win32.Scale(760, dpi)) / 2
                : Win32.Scale(22, dpi);
            int padY = Win32.Scale(16, dpi);
            var inner = new Win32.RECT
            {
                Left = padX,
                Top = padY,
                Right = Math.Max(padX + 40, editorW - padX - Win32.Scale(16, dpi)),
                Bottom = Math.Max(padY + 40, editorH - padY)
            };
            Win32.SendMessageW(_editorHwnd, Win32.EM_SETRECT, IntPtr.Zero, ref inner);
        }

        private void RebuildHeaderButtons(uint dpi)
        {
            _buttons.Clear();

            string q = Win32.GetControlText(_searchHwnd);
            if (!string.IsNullOrEmpty(q))
            {
                int cw = Win32.Scale(20, dpi);
                _buttons.Add(new UiButton
                {
                    Id = ButtonId.ClearSearch,
                    Rect = new Win32.RECT
                    {
                        Left = _searchBoxRect.Right - cw - 2,
                        Top = _searchBoxRect.Top + 2,
                        Right = _searchBoxRect.Right - 2,
                        Bottom = _searchBoxRect.Bottom - 2
                    },
                    Label = "×",
                    Enabled = true
                });
            }

            int btnH = Win32.Scale(26, dpi);
            int top = (_headerH - btnH) / 2;
            int bottom = top + btnH;
            int gap = Win32.Scale(6, dpi);

            int leftStart = _settings.ZenMode
                ? _searchBoxRect.Right + Win32.Scale(12, dpi)
                : _splitterX + _splitterW + Win32.Scale(12, dpi);

            NoteMeta activeMeta = _activeNoteId != 0 ? _store.GetMeta(_activeNoteId) : null;
            bool isPinned = activeMeta != null && activeMeta.IsPinned;
            bool inTrash = _filter == ViewFilter.Trash;

            // Right-aligned utility buttons first so we know max right boundary
            int rightCursor = _clientW - Win32.Scale(10, dpi);
            ButtonId[] rightIds = { ButtonId.More, ButtonId.Theme, ButtonId.Tray, ButtonId.Zen };
            string[] rightLabels =
            {
                "Menu",
                _settings.DarkMode ? "Light" : "Dark",
                "Tray",
                "Zen"
            };
            bool[] rightActive = { false, false, _settings.TrayMode, _settings.ZenMode };

            var rightButtons = new List<UiButton>(4);
            for (int i = 0; i < rightIds.Length; i++)
            {
                int w = MeasureButtonWidth(rightLabels[i], dpi);
                int r = rightCursor;
                int l = r - w;
                rightButtons.Add(new UiButton
                {
                    Id = rightIds[i],
                    Rect = new Win32.RECT { Left = l, Top = top, Right = r, Bottom = bottom },
                    Label = rightLabels[i],
                    Active = rightActive[i],
                    Enabled = true
                });
                rightCursor = l - gap;
            }

            // Left-aligned action buttons
            int x = leftStart;
            AddButtonIfFits(ref x, rightCursor, top, bottom, gap, dpi, ButtonId.NewNote, "+ New", false, false, true);
            AddButtonIfFits(ref x, rightCursor, top, bottom, gap, dpi, ButtonId.Pin, isPinned ? "\u2605 Pinned" : "\u2606 Pin", isPinned, false, _activeNoteId != 0 && !inTrash);
            AddButtonIfFits(ref x, rightCursor, top, bottom, gap, dpi, ButtonId.TrashOrRestore, inTrash ? "Restore" : "Delete", false, !inTrash, _activeNoteId != 0);

            _headerDividerX = x + Win32.Scale(2, dpi);
            x += Win32.Scale(10, dpi);
            AddButtonIfFits(ref x, rightCursor, top, bottom, gap, dpi, ButtonId.FilterAll, "All", _filter == ViewFilter.All, false, true);
            AddButtonIfFits(ref x, rightCursor, top, bottom, gap, dpi, ButtonId.FilterPinned, "Pinned", _filter == ViewFilter.Pinned, false, true);
            AddButtonIfFits(ref x, rightCursor, top, bottom, gap, dpi, ButtonId.FilterTrash, "Trash", _filter == ViewFilter.Trash, false, true);
            if (_headerDividerX >= rightCursor - Win32.Scale(6, dpi)) _headerDividerX = -1;

            for (int i = rightButtons.Count - 1; i >= 0; i--)
            {
                _buttons.Add(rightButtons[i]);
            }
        }

        private void AddButtonIfFits(ref int x, int maxRight, int top, int bottom, int gap, uint dpi,
            ButtonId id, string label, bool active, bool danger, bool enabled)
        {
            int w = MeasureButtonWidth(label, dpi);
            if (x + w > maxRight - Win32.Scale(6, dpi)) return;
            _buttons.Add(new UiButton
            {
                Id = id,
                Rect = new Win32.RECT { Left = x, Top = top, Right = x + w, Bottom = bottom },
                Label = label,
                Active = active,
                Danger = danger,
                Enabled = enabled
            });
            x += w + gap;
        }

        private int MeasureButtonWidth(string label, uint dpi)
        {
            IntPtr hdc = Win32.GetDC(_hwnd);
            try
            {
                IntPtr old = Win32.SelectObject(hdc, _theme.FontUiBold);
                Win32.SIZE sz;
                Win32.GetTextExtentPoint32W(hdc, label, label.Length, out sz);
                Win32.SelectObject(hdc, old);
                return sz.cx + Win32.Scale(18, dpi);
            }
            finally
            {
                Win32.ReleaseDC(_hwnd, hdc);
            }
        }

        private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (_instance != null && (_instance._hwnd == hWnd || _instance._hwnd == IntPtr.Zero))
            {
                return _instance.WndProc(hWnd, msg, wParam, lParam);
            }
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

                case Win32.WM_SIZE:
                    if (wParam != (IntPtr)1) // not SIZE_MINIMIZED
                    {
                        LayoutControls();
                    }
                    return IntPtr.Zero;

                case Win32.WM_GETMINMAXINFO:
                    {
                        var mmi = (Win32.MINMAXINFO)Marshal.PtrToStructure(lParam, typeof(Win32.MINMAXINFO));
                        mmi.ptMinTrackSize.X = Win32.Scale(480, _theme.Dpi);
                        mmi.ptMinTrackSize.Y = Win32.Scale(340, _theme.Dpi);
                        Marshal.StructureToPtr(mmi, lParam, false);
                        return IntPtr.Zero;
                    }

                case Win32.WM_DPICHANGED:
                    {
                        uint newDpi = (uint)Win32.LowWordU(wParam);
                        _theme.Apply(_settings.DarkMode, newDpi);
                        var suggested = (Win32.RECT)Marshal.PtrToStructure(lParam, typeof(Win32.RECT));
                        Win32.SetWindowPos(_hwnd, IntPtr.Zero,
                            suggested.Left, suggested.Top, suggested.Width, suggested.Height,
                            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                        ApplyThemeToControls();
                        LayoutControls();
                        return IntPtr.Zero;
                    }

                case Win32.WM_CTLCOLOREDIT:
                    if (lParam == _searchHwnd)
                    {
                        Win32.SetTextColor(wParam, _theme.TextPrimary);
                        Win32.SetBkMode(wParam, Win32.TRANSPARENT);
                        return _theme.BrushSearchBg;
                    }
                    break;

                case Win32.WM_COMMAND:
                    OnCommand(wParam, lParam);
                    return IntPtr.Zero;

                case Win32.WM_NOTIFY:
                    OnNotify(lParam);
                    return IntPtr.Zero;

                case Win32.WM_TIMER:
                    OnTimer((int)wParam);
                    return IntPtr.Zero;

                case Win32.WM_MOUSEMOVE:
                    OnMouseMove(Win32.LowWord(lParam), Win32.HighWord(lParam));
                    return IntPtr.Zero;

                case Win32.WM_MOUSELEAVE:
                    _trackingLeave = false;
                    if (_hoverButton != ButtonId.None)
                    {
                        _hoverButton = ButtonId.None;
                        InvalidateHeader();
                    }
                    return IntPtr.Zero;

                case Win32.WM_LBUTTONDOWN:
                    OnLButtonDown(Win32.LowWord(lParam), Win32.HighWord(lParam));
                    return IntPtr.Zero;

                case Win32.WM_LBUTTONUP:
                    OnLButtonUp(Win32.LowWord(lParam), Win32.HighWord(lParam));
                    return IntPtr.Zero;

                case Win32.WM_SETCURSOR:
                    if (Win32.LowWord(lParam) == 1) // HTCLIENT
                    {
                        Win32.POINT pt;
                        Win32.GetCursorPos(out pt);
                        Win32.ScreenToClient(_hwnd, ref pt);
                        if (!_settings.ZenMode && PointInRect(_splitterRect, pt.X, pt.Y))
                        {
                            Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, Win32.IDC_SIZEWE));
                            return (IntPtr)1;
                        }
                        if (HitButton(pt.X, pt.Y) != ButtonId.None)
                        {
                            Win32.SetCursor(Win32.LoadCursorW(IntPtr.Zero, Win32.IDC_HAND));
                            return (IntPtr)1;
                        }
                    }
                    break;

                case Win32.WM_HOTKEY:
                    if ((int)wParam == HotkeyWakeId)
                    {
                        WakeWindow(false);
                        return IntPtr.Zero;
                    }
                    break;

                case Win32.WM_APP_WAKE:
                    WakeWindow(wParam != IntPtr.Zero);
                    return IntPtr.Zero;

                case Win32.WM_APP_SEARCH_DONE:
                    OnBodySearchDone((int)wParam);
                    return IntPtr.Zero;

                case Win32.WM_APP_TRAY:
                    OnTrayCallback((uint)lParam);
                    return IntPtr.Zero;

                case Win32.WM_ACTIVATE:
                    if (Win32.LowWordU(wParam) == 0) // deactivated
                    {
                        FlushPendingSave();
                    }
                    break;

                case Win32.WM_CLOSE:
                    if (_settings.TrayMode && !_forceQuit)
                    {
                        FlushPendingSave();
                        HideToTray();
                        return IntPtr.Zero;
                    }
                    SaveWindowPlacement();
                    FlushPendingSave();
                    Win32.DestroyWindow(_hwnd);
                    return IntPtr.Zero;

                case Win32.WM_DESTROY:
                    Win32.UnregisterHotKey(_hwnd, HotkeyWakeId);
                    UpdateTrayIcon(false);
                    if (_searchCts != null) _searchCts.Cancel();
                    ReleaseBackBuffer();
                    if (_appIcon != IntPtr.Zero)
                    {
                        Win32.DestroyIcon(_appIcon);
                        _appIcon = IntPtr.Zero;
                    }
                    Win32.PostQuitMessage(0);
                    return IntPtr.Zero;
            }
            return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private void OnCommand(IntPtr wParam, IntPtr lParam)
        {
            int id = Win32.LowWordU(wParam);
            int code = Win32.HighWordU(wParam);

            if (id == IdEditor && code == Win32.EN_CHANGE && !_suppressEditorChange)
            {
                _dirty = true;
                _statusMessage = "Editing...";
                UpdateTextStats();
                InvalidateStatus();
                Win32.SetTimer(_hwnd, (UIntPtr)TimerSaveId, 350, IntPtr.Zero);
            }
            else if (id == IdSearchEdit && code == Win32.EN_CHANGE && !_suppressSearchChange)
            {
                OnSearchChanged();
            }
        }

        private void OnNotify(IntPtr lParam)
        {
            var hdr = (Win32.NMHDR)Marshal.PtrToStructure(lParam, typeof(Win32.NMHDR));
            if (hdr.hwndFrom == _editorHwnd && hdr.code == Win32.EN_LINK)
            {
                var link = (Win32.ENLINK)Marshal.PtrToStructure(lParam, typeof(Win32.ENLINK));
                if (link.msg == Win32.WM_LBUTTONUP)
                {
                    string url = ReadEditorRange(link.chrg);
                    if (!string.IsNullOrEmpty(url) &&
                        (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                         url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
                    {
                        Win32.ShellExecuteW(_hwnd, "open", url, null, null, (int)Win32.SW_SHOWNORMAL);
                    }
                }
            }
        }

        private string ReadEditorRange(Win32.CHARRANGE chrg)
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

        private void OnTimer(int timerId)
        {
            if (timerId == TimerSaveId)
            {
                Win32.KillTimer(_hwnd, (UIntPtr)TimerSaveId);
                FlushPendingSave();
            }
            else if (timerId == TimerSearchBodyId)
            {
                Win32.KillTimer(_hwnd, (UIntPtr)TimerSearchBodyId);
                TriggerAsyncBodySearch();
            }
        }

        private void OnSearchChanged()
        {
            if (_searchCts != null) _searchCts.Cancel();
            _searchGen++;

            Win32.KillTimer(_hwnd, (UIntPtr)TimerSearchBodyId);
            RefreshVisibleNotes(false);
            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();

            string q = Win32.GetControlText(_searchHwnd).Trim();
            if (q.Length >= 2)
            {
                Win32.SetTimer(_hwnd, (UIntPtr)TimerSearchBodyId, 60, IntPtr.Zero);
            }
            InvalidateStatus();
        }

        private void TriggerAsyncBodySearch()
        {
            string q = Win32.GetControlText(_searchHwnd).Trim();
            if (q.Length < 2) return;

            if (_searchCts != null) _searchCts.Cancel();
            _searchCts = new CancellationTokenSource();
            CancellationToken token = _searchCts.Token;
            int gen = _searchGen;
            ViewFilter filterSnap = _filter;

            var alreadyMatched = new HashSet<ulong>();
            for (int i = 0; i < _visibleNotes.Count; i++)
                alreadyMatched.Add(_visibleNotes[i].Id);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<NoteMeta> extra = _store.SearchFullBodies(filterSnap, q, alreadyMatched, token);
                if (token.IsCancellationRequested || extra.Count == 0) return;

                lock (_searchResultLock)
                {
                    _pendingSearchGen = gen;
                    _pendingBodyMatches = extra;
                }
                if (_hwnd != IntPtr.Zero)
                    Win32.PostMessageW(_hwnd, Win32.WM_APP_SEARCH_DONE, (IntPtr)gen, IntPtr.Zero);
            });
        }

        private void OnBodySearchDone(int gen)
        {
            if (gen != _searchGen) return;
            List<NoteMeta> extra;
            lock (_searchResultLock)
            {
                if (_pendingSearchGen != gen || _pendingBodyMatches == null) return;
                extra = _pendingBodyMatches;
                _pendingBodyMatches = null;
            }

            var existing = new HashSet<ulong>();
            for (int i = 0; i < _visibleNotes.Count; i++)
                existing.Add(_visibleNotes[i].Id);

            bool added = false;
            for (int i = 0; i < extra.Count; i++)
            {
                if (!existing.Contains(extra[i].Id))
                {
                    _visibleNotes.Add(extra[i]);
                    added = true;
                }
            }

            if (added)
            {
                NoteStore.SortList(_visibleNotes, _settings.Sort, _filter == ViewFilter.Trash);
                _list.SetItems(_visibleNotes, _activeNoteId, true);
                InvalidateStatus();
            }
        }

        private void FlushPendingSave()
        {
            Win32.KillTimer(_hwnd, (UIntPtr)TimerSaveId);
            if (!_dirty) return;

            string text = Win32.GetControlText(_editorHwnd);
            // Normalize RichEdit \r or \r\n to \n for clean UTF-8 markdown storage
            text = NormalizeNewlines(text);

            if (_activeNoteId == 0)
            {
                if (text.Length == 0)
                {
                    _dirty = false;
                    return;
                }
                NoteMeta created = _store.CreateNote(text, _filter == ViewFilter.Pinned);
                _activeNoteId = created.Id;
                _isDraftNew = false;
                _settings.LastNoteId = created.Id;
            }
            else
            {
                _store.UpdateNoteContent(_activeNoteId, text);
            }

            _dirty = false;
            Win32.SendMessageW(_editorHwnd, Win32.EM_SETMODIFY, IntPtr.Zero, IntPtr.Zero);
            _statusMessage = "Saved";

            RefreshVisibleNotes(true);
            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();
            InvalidateStatus();
        }

        private void ForceSaveAndCompact()
        {
            FlushPendingSave();
            _store.CompactIndex();
            _statusMessage = "Saved & compacted";
            InvalidateStatus();
        }

        private void StartNewDraftNote(bool focusEditor)
        {
            FlushPendingSave();
            if (_filter == ViewFilter.Trash)
                _filter = ViewFilter.All;

            _activeNoteId = 0;
            _isDraftNew = true;
            _dirty = false;

            SetEditorText(string.Empty);
            RefreshVisibleNotes(false);
            _list.SetSelectedId(0, false);
            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();
            _statusMessage = "New note";
            InvalidateStatus();

            if (focusEditor) Win32.SetFocus(_editorHwnd);
        }

        private void SelectNote(ulong id, bool focusEditor)
        {
            if (id == _activeNoteId && !_isDraftNew)
            {
                if (focusEditor) Win32.SetFocus(_editorHwnd);
                return;
            }

            FlushPendingSave();
            NoteMeta meta = _store.GetMeta(id);
            if (meta == null) return;

            _activeNoteId = id;
            _isDraftNew = false;
            _dirty = false;
            _settings.LastNoteId = id;

            string body = _store.LoadBody(id);
            SetEditorText(body);
            _list.SetSelectedId(id, true);
            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();
            _statusMessage = "Ready";
            InvalidateStatus();

            if (focusEditor) Win32.SetFocus(_editorHwnd);
        }

        private void SetEditorText(string text)
        {
            _suppressEditorChange = true;
            try
            {
                Win32.SetWindowTextW(_editorHwnd, text ?? string.Empty);
                ApplyEditorCharFormat();
                Win32.SendMessageW(_editorHwnd, Win32.EM_SETSEL, IntPtr.Zero, IntPtr.Zero);
                Win32.SendMessageW(_editorHwnd, Win32.EM_SETMODIFY, IntPtr.Zero, IntPtr.Zero);
                Win32.SendMessageW(_editorHwnd, Win32.EM_EMPTYUNDOBUFFER, IntPtr.Zero, IntPtr.Zero);
                UpdateTextStats(text ?? string.Empty);
            }
            finally
            {
                _suppressEditorChange = false;
            }
        }

        private void RefreshVisibleNotes(bool preserveScroll)
        {
            string query = Win32.GetControlText(_searchHwnd);
            _visibleNotes = _store.Query(_filter, _settings.Sort, query);
            _list.SetItems(_visibleNotes, _activeNoteId, preserveScroll);
        }

        private void TogglePinActive()
        {
            if (_activeNoteId == 0 || _filter == ViewFilter.Trash) return;
            FlushPendingSave();
            NoteMeta m = _store.GetMeta(_activeNoteId);
            if (m == null) return;
            _store.SetPinned(_activeNoteId, !m.IsPinned);
            RefreshVisibleNotes(true);
            _list.SetSelectedId(_activeNoteId, true);
            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();
            _statusMessage = m.IsPinned ? "Pinned" : "Unpinned";
            InvalidateStatus();
        }

        private void ToggleTrashActive()
        {
            if (_activeNoteId == 0) return;
            FlushPendingSave();

            int oldIdx = _list.GetIndexById(_activeNoteId);
            bool restore = (_filter == ViewFilter.Trash);
            _store.SetTrashed(_activeNoteId, !restore);
            ulong movedId = _activeNoteId;

            RefreshVisibleNotes(true);
            if (_visibleNotes.Count > 0)
            {
                int nextIdx = Math.Min(Math.Max(0, oldIdx), _visibleNotes.Count - 1);
                _activeNoteId = 0; // force reload next
                SelectNote(_visibleNotes[nextIdx].Id, false);
            }
            else
            {
                _activeNoteId = 0;
                _isDraftNew = true;
                SetEditorText(string.Empty);
            }

            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();
            _statusMessage = restore ? "Restored from Trash" : "Moved to Trash";
            InvalidateStatus();
        }

        private void PurgeNoteById(ulong id)
        {
            if (id == 0) return;
            int res = Win32.MessageBoxW(_hwnd,
                "Permanently delete this note? This cannot be undone.",
                "FlashNote", Win32.MB_YESNO | Win32.MB_ICONWARNING);
            if (res != Win32.IDYES) return;

            int oldIdx = _list.GetIndexById(id);
            _store.PurgeNote(id);
            if (_activeNoteId == id) _activeNoteId = 0;

            RefreshVisibleNotes(true);
            if (_activeNoteId == 0 && _visibleNotes.Count > 0)
            {
                int nextIdx = Math.Min(Math.Max(0, oldIdx), _visibleNotes.Count - 1);
                SelectNote(_visibleNotes[nextIdx].Id, false);
            }
            else if (_visibleNotes.Count == 0)
            {
                _isDraftNew = true;
                SetEditorText(string.Empty);
            }
            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();
            _statusMessage = "Deleted permanently";
            InvalidateStatus();
        }

        private void SetFilter(ViewFilter filter)
        {
            if (_filter == filter) return;
            FlushPendingSave();
            _filter = filter;
            RefreshVisibleNotes(false);
            if (_visibleNotes.Count > 0)
            {
                _activeNoteId = 0;
                SelectNote(_visibleNotes[0].Id, false);
            }
            else
            {
                _activeNoteId = 0;
                _isDraftNew = (filter != ViewFilter.Trash);
                SetEditorText(string.Empty);
            }
            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();
            InvalidateStatus();
        }

        private void ToggleZenMode()
        {
            _settings.ZenMode = !_settings.ZenMode;
            LayoutControls();
            _store.SaveSettings(_settings);
        }

        private void ToggleTrayMode()
        {
            _settings.TrayMode = !_settings.TrayMode;
            UpdateTrayIcon(_settings.TrayMode);
            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();
            _statusMessage = _settings.TrayMode ? "Instant Tray Mode ON (Close hides to tray)" : "Tray Mode OFF";
            InvalidateStatus();
            _store.SaveSettings(_settings);
        }

        private void ToggleTheme()
        {
            _settings.DarkMode = !_settings.DarkMode;
            _theme.Apply(_settings.DarkMode, _theme.Dpi);
            ApplyThemeToControls();
            RebuildHeaderButtons(_theme.Dpi);
            InvalidateHeader();
            InvalidateStatus();
            _store.SaveSettings(_settings);
        }

        private void ToggleMonoFont()
        {
            _settings.MonoFont = !_settings.MonoFont;
            ApplyEditorCharFormat();
            _store.SaveSettings(_settings);
        }

        private void AdjustFontSize(int delta)
        {
            _settings.FontSizePt = Math.Max(8, Math.Min(28, _settings.FontSizePt + delta));
            ApplyEditorCharFormat();
            _store.SaveSettings(_settings);
        }

        private void ResetFontSize()
        {
            _settings.FontSizePt = 11;
            ApplyEditorCharFormat();
            _store.SaveSettings(_settings);
        }

        private void FocusSearch()
        {
            Win32.SetFocus(_searchHwnd);
            Win32.SendMessageW(_searchHwnd, Win32.EM_SETSEL, IntPtr.Zero, (IntPtr)(-1));
        }

        private void ClearSearch()
        {
            _suppressSearchChange = true;
            Win32.SetWindowTextW(_searchHwnd, string.Empty);
            _suppressSearchChange = false;
            OnSearchChanged();
        }

        private void DeletePreviousWordInSearch()
        {
            string text = Win32.GetControlText(_searchHwnd);
            if (text.Length == 0) return;
            IntPtr sel = Win32.SendMessageW(_searchHwnd, Win32.EM_GETSEL, IntPtr.Zero, IntPtr.Zero);
            int start = Win32.LowWord(sel);
            int end = Win32.HighWord(sel);
            if (end > start)
            {
                string next = text.Remove(start, end - start);
                Win32.SetWindowTextW(_searchHwnd, next);
                Win32.SendMessageW(_searchHwnd, Win32.EM_SETSEL, (IntPtr)start, (IntPtr)start);
                return;
            }
            if (start <= 0) return;
            int cut = start;
            while (cut > 0 && char.IsWhiteSpace(text[cut - 1])) cut--;
            while (cut > 0 && !char.IsWhiteSpace(text[cut - 1])) cut--;
            string updated = text.Remove(cut, start - cut);
            Win32.SetWindowTextW(_searchHwnd, updated);
            Win32.SendMessageW(_searchHwnd, Win32.EM_SETSEL, (IntPtr)cut, (IntPtr)cut);
        }

        private void WakeWindow(bool createNew)
        {
            if (!Win32.IsWindowVisible(_hwnd))
                Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
            if (Win32.IsIconic(_hwnd))
                Win32.ShowWindow(_hwnd, Win32.SW_RESTORE);
            Win32.SetForegroundWindow(_hwnd);
            if (createNew) StartNewDraftNote(true);
            else Win32.SetFocus(_editorHwnd);
        }

        private void HideToTray()
        {
            if (!_trayIconAdded) UpdateTrayIcon(true);
            Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        }

        private void QuitCompletely()
        {
            _forceQuit = true;
            Win32.PostMessageW(_hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        private void UpdateTrayIcon(bool show)
        {
            var nid = new Win32.NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf(typeof(Win32.NOTIFYICONDATAW)),
                hWnd = _hwnd,
                uID = TrayIconId,
                uFlags = Win32.NIF_MESSAGE | Win32.NIF_ICON | Win32.NIF_TIP,
                uCallbackMessage = Win32.WM_APP_TRAY,
                hIcon = _appIcon,
                szTip = "FlashNote — Click or Ctrl+Alt+N to open"
            };

            if (show && !_trayIconAdded)
            {
                _trayIconAdded = Win32.Shell_NotifyIconW(Win32.NIM_ADD, ref nid);
            }
            else if (!show && _trayIconAdded)
            {
                Win32.Shell_NotifyIconW(Win32.NIM_DELETE, ref nid);
                _trayIconAdded = false;
            }
        }

        private void OnTrayCallback(uint mouseMsg)
        {
            if (mouseMsg == Win32.WM_LBUTTONUP || mouseMsg == Win32.WM_LBUTTONDBLCLK)
            {
                WakeWindow(false);
            }
            else if (mouseMsg == Win32.WM_RBUTTONUP)
            {
                IntPtr hMenu = Win32.CreatePopupMenu();
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdTrayOpen, "Open FlashNote");
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdTrayNew, "New Note");
                Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
                Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_settings.TrayMode ? Win32.MF_CHECKED : 0),
                    (UIntPtr)CmdTrayToggleMode, "Keep in Tray on Close");
                Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdTrayQuit, "Exit Completely");

                Win32.POINT pt;
                Win32.GetCursorPos(out pt);
                Win32.SetForegroundWindow(_hwnd);
                int cmd = Win32.TrackPopupMenuEx(hMenu, Win32.TPM_RIGHTBUTTON | Win32.TPM_RETURNCMD, pt.X, pt.Y, _hwnd, IntPtr.Zero);
                Win32.DestroyMenu(hMenu);

                if (cmd == CmdTrayOpen) WakeWindow(false);
                else if (cmd == CmdTrayNew) WakeWindow(true);
                else if (cmd == CmdTrayToggleMode) ToggleTrayMode();
                else if (cmd == CmdTrayQuit) QuitCompletely();
            }
        }

        private void ShowNoteContextMenu(ulong id, int screenX, int screenY)
        {
            NoteMeta m = _store.GetMeta(id);
            if (m == null) return;

            IntPtr hMenu = Win32.CreatePopupMenu();
            if (!m.IsTrashed)
            {
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdCtxPin, m.IsPinned ? "Unpin Note" : "Pin to Top");
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdCtxDuplicate, "Duplicate Note");
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdCtxExport, "Export to .md / .txt...");
                Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdCtxTrashOrRestore, "Move to Trash");
            }
            else
            {
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdCtxTrashOrRestore, "Restore Note");
                Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdCtxPurge, "Delete Permanently");
            }

            int cmd = Win32.TrackPopupMenuEx(hMenu, Win32.TPM_RIGHTBUTTON | Win32.TPM_RETURNCMD, screenX, screenY, _hwnd, IntPtr.Zero);
            Win32.DestroyMenu(hMenu);

            if (cmd == CmdCtxPin) TogglePinActive();
            else if (cmd == CmdCtxDuplicate) DuplicateNote(id);
            else if (cmd == CmdCtxExport) ExportNote(id);
            else if (cmd == CmdCtxTrashOrRestore) ToggleTrashActive();
            else if (cmd == CmdCtxPurge) PurgeNoteById(id);
        }

        private void ShowMoreMenu()
        {
            UiButton btn;
            if (!TryGetButton(ButtonId.More, out btn)) return;

            var pt = new Win32.POINT { X = btn.Rect.Right, Y = btn.Rect.Bottom + 2 };
            Win32.ClientToScreen(_hwnd, ref pt);

            IntPtr hMenu = Win32.CreatePopupMenu();
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_settings.MonoFont ? Win32.MF_CHECKED : 0),
                (UIntPtr)CmdMoreMono, "Monospace Font (Ctrl+M)");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdMoreZoomIn, "Increase Font Size (Ctrl++)");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdMoreZoomOut, "Decrease Font Size (Ctrl+-)");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdMoreZoomReset, "Reset Font Size (Ctrl+0)");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_settings.Sort == SortOrder.UpdatedDesc ? Win32.MF_CHECKED : 0),
                (UIntPtr)CmdMoreSortRecent, "Sort by Recently Updated");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_settings.Sort == SortOrder.TitleAsc ? Win32.MF_CHECKED : 0),
                (UIntPtr)CmdMoreSortTitle, "Sort by Title (A-Z)");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdMoreImport, "Import .md / .txt File...");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING | (_activeNoteId == 0 ? Win32.MF_GRAYED : 0),
                (UIntPtr)CmdMoreExport, "Export Current Note...");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdMoreOpenFolder, "Open Notes Folder");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdMoreRebuildIndex, "Rebuild Index");
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdMoreEmptyTrash, "Empty Trash");
            Win32.AppendMenuW(hMenu, Win32.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32.AppendMenuW(hMenu, Win32.MF_STRING, (UIntPtr)CmdMoreQuit, "Quit Completely (Ctrl+Q)");

            int cmd = Win32.TrackPopupMenuEx(hMenu, Win32.TPM_RIGHTBUTTON | Win32.TPM_RETURNCMD, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            Win32.DestroyMenu(hMenu);

            switch (cmd)
            {
                case CmdMoreMono: ToggleMonoFont(); break;
                case CmdMoreZoomIn: AdjustFontSize(1); break;
                case CmdMoreZoomOut: AdjustFontSize(-1); break;
                case CmdMoreZoomReset: ResetFontSize(); break;
                case CmdMoreSortRecent:
                    _settings.Sort = SortOrder.UpdatedDesc;
                    RefreshVisibleNotes(true);
                    _store.SaveSettings(_settings);
                    break;
                case CmdMoreSortTitle:
                    _settings.Sort = SortOrder.TitleAsc;
                    RefreshVisibleNotes(true);
                    _store.SaveSettings(_settings);
                    break;
                case CmdMoreImport: ImportNoteFile(); break;
                case CmdMoreExport: ExportNote(_activeNoteId); break;
                case CmdMoreOpenFolder:
                    Win32.ShellExecuteW(_hwnd, "open", _store.NotesDir, null, null, (int)Win32.SW_SHOWNORMAL);
                    break;
                case CmdMoreRebuildIndex:
                    FlushPendingSave();
                    int n = _store.ReconcileDiskFiles();
                    RefreshVisibleNotes(false);
                    _statusMessage = "Index rebuilt (" + n.ToString(CultureInfo.InvariantCulture) + " changes)";
                    InvalidateStatus();
                    break;
                case CmdMoreEmptyTrash:
                    if (Win32.MessageBoxW(_hwnd, "Permanently delete all notes in Trash?", "FlashNote",
                        Win32.MB_YESNO | Win32.MB_ICONWARNING) == Win32.IDYES)
                    {
                        _store.EmptyTrash();
                        if (_filter == ViewFilter.Trash)
                        {
                            _activeNoteId = 0;
                            SetEditorText(string.Empty);
                        }
                        RefreshVisibleNotes(false);
                        _statusMessage = "Trash emptied";
                        InvalidateStatus();
                    }
                    break;
                case CmdMoreQuit: QuitCompletely(); break;
            }
        }

        private void DuplicateNote(ulong id)
        {
            FlushPendingSave();
            string body = _store.LoadBody(id);
            NoteMeta copy = _store.CreateNote(body);
            RefreshVisibleNotes(false);
            SelectNote(copy.Id, true);
        }

        private void ImportNoteFile()
        {
            IntPtr buf = Marshal.AllocHGlobal(520 * 2);
            try
            {
                Marshal.WriteInt16(buf, 0, 0);
                var ofn = new Win32.OPENFILENAMEW
                {
                    lStructSize = Marshal.SizeOf(typeof(Win32.OPENFILENAMEW)),
                    hwndOwner = _hwnd,
                    lpstrFilter = "Markdown & Text (*.md;*.txt)\0*.md;*.txt\0All Files (*.*)\0*.*\0\0",
                    lpstrFile = buf,
                    nMaxFile = 520,
                    lpstrTitle = "Import Note",
                    Flags = 0x00081808 // OFN_EXPLORER | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                };
                if (Win32.GetOpenFileNameW(ref ofn))
                {
                    string path = Marshal.PtrToStringUni(buf);
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        string content = File.ReadAllText(path, Encoding.UTF8);
                        NoteMeta created = _store.CreateNote(content);
                        if (_filter == ViewFilter.Trash) _filter = ViewFilter.All;
                        RefreshVisibleNotes(false);
                        SelectNote(created.Id, true);
                        _statusMessage = "Imported " + Path.GetFileName(path);
                        InvalidateStatus();
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private void ExportNote(ulong id)
        {
            if (id == 0) return;
            FlushPendingSave();
            NoteMeta m = _store.GetMeta(id);
            string body = _store.LoadBody(id);
            string suggested = MakeSafeFileName(m != null ? m.Title : "note") + ".md";

            IntPtr buf = Marshal.AllocHGlobal(520 * 2);
            try
            {
                byte[] initBytes = Encoding.Unicode.GetBytes(suggested + "\0");
                for (int i = 0; i < 520 * 2; i++) Marshal.WriteByte(buf, i, 0);
                Marshal.Copy(initBytes, 0, buf, Math.Min(initBytes.Length, 518 * 2));

                var ofn = new Win32.OPENFILENAMEW
                {
                    lStructSize = Marshal.SizeOf(typeof(Win32.OPENFILENAMEW)),
                    hwndOwner = _hwnd,
                    lpstrFilter = "Markdown (*.md)\0*.md\0Text File (*.txt)\0*.txt\0All Files (*.*)\0*.*\0\0",
                    lpstrFile = buf,
                    nMaxFile = 520,
                    lpstrTitle = "Export Note",
                    lpstrDefExt = "md",
                    Flags = 0x0000080A // OFN_OVERWRITEPROMPT | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                };
                if (Win32.GetSaveFileNameW(ref ofn))
                {
                    string path = Marshal.PtrToStringUni(buf);
                    if (!string.IsNullOrEmpty(path))
                    {
                        File.WriteAllText(path, body, new UTF8Encoding(false));
                        _statusMessage = "Exported " + Path.GetFileName(path);
                        InvalidateStatus();
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        private void OnMouseMove(int x, int y)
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

            if (_draggingSplitter)
            {
                int newW = _dragStartSidebarW + (x - _dragStartX);
                int maxW = Math.Max(200, _clientW - 240);
                _settings.SidebarWidth = Math.Max(170, Math.Min(maxW, newW));
                LayoutControls();
                return;
            }

            ButtonId hit = HitButton(x, y);
            if (hit != _hoverButton)
            {
                _hoverButton = hit;
                InvalidateHeader();
            }
        }

        private void OnLButtonDown(int x, int y)
        {
            if (!_settings.ZenMode && PointInRect(_splitterRect, x, y))
            {
                _draggingSplitter = true;
                _dragStartX = x;
                _dragStartSidebarW = _settings.SidebarWidth;
                Win32.SetCapture(_hwnd);
                return;
            }

            ButtonId hit = HitButton(x, y);
            switch (hit)
            {
                case ButtonId.NewNote: StartNewDraftNote(true); break;
                case ButtonId.Pin: TogglePinActive(); break;
                case ButtonId.TrashOrRestore: ToggleTrashActive(); break;
                case ButtonId.FilterAll: SetFilter(ViewFilter.All); break;
                case ButtonId.FilterPinned: SetFilter(ViewFilter.Pinned); break;
                case ButtonId.FilterTrash: SetFilter(ViewFilter.Trash); break;
                case ButtonId.Zen: ToggleZenMode(); break;
                case ButtonId.Tray: ToggleTrayMode(); break;
                case ButtonId.Theme: ToggleTheme(); break;
                case ButtonId.More: ShowMoreMenu(); break;
                case ButtonId.ClearSearch:
                    ClearSearch();
                    Win32.SetFocus(_searchHwnd);
                    break;
            }
        }

        private void OnLButtonUp(int x, int y)
        {
            if (_draggingSplitter)
            {
                _draggingSplitter = false;
                Win32.ReleaseCapture();
                _store.SaveSettings(_settings);
            }
        }

        private ButtonId HitButton(int x, int y)
        {
            for (int i = 0; i < _buttons.Count; i++)
            {
                if (_buttons[i].Enabled && PointInRect(_buttons[i].Rect, x, y))
                    return _buttons[i].Id;
            }
            return ButtonId.None;
        }

        private bool TryGetButton(ButtonId id, out UiButton btn)
        {
            for (int i = 0; i < _buttons.Count; i++)
            {
                if (_buttons[i].Id == id) { btn = _buttons[i]; return true; }
            }
            btn = default(UiButton);
            return false;
        }

        private void UpdateTextStats()
        {
            UpdateTextStats(Win32.GetControlText(_editorHwnd));
        }

        private void UpdateTextStats(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                _wordCount = 0;
                _charCount = 0;
                return;
            }

            int chars = 0;
            int words = 0;
            bool inWord = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c != '\r' && c != '\n') chars++;
                if (char.IsWhiteSpace(c))
                {
                    inWord = false;
                }
                else if (!inWord)
                {
                    inWord = true;
                    words++;
                }
            }
            _charCount = chars;
            _wordCount = words;
        }

        private void SaveWindowPlacement()
        {
            var wp = new Win32.WINDOWPLACEMENT { length = (uint)Marshal.SizeOf(typeof(Win32.WINDOWPLACEMENT)) };
            if (Win32.GetWindowPlacement(_hwnd, ref wp))
            {
                _settings.Maximized = (wp.showCmd == Win32.SW_SHOWMAXIMIZED);
                _settings.WinX = wp.rcNormalPosition.Left;
                _settings.WinY = wp.rcNormalPosition.Top;
                _settings.WinW = Math.Max(480, wp.rcNormalPosition.Width);
                _settings.WinH = Math.Max(340, wp.rcNormalPosition.Height);
            }
            _store.SaveSettings(_settings);
        }

        private void InvalidateHeader()
        {
            Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        private void InvalidateStatus()
        {
            Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        private void EnsureBackBuffer(IntPtr hdc, int w, int h)
        {
            if (_backDc != IntPtr.Zero && _backW == w && _backH == h)
                return;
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
                if (_backOldBmp != IntPtr.Zero)
                {
                    Win32.SelectObject(_backDc, _backOldBmp);
                    _backOldBmp = IntPtr.Zero;
                }
                if (_backBmp != IntPtr.Zero)
                {
                    Win32.DeleteObject(_backBmp);
                    _backBmp = IntPtr.Zero;
                }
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
                int w = rc.Width;
                int h = rc.Height;
                if (w <= 0 || h <= 0) return;

                EnsureBackBuffer(hdc, w, h);
                IntPtr mem = _backDc;

                Win32.FillRect(mem, ref rc, _theme.BrushWindowBg);

                // Header background
                var headerRc = new Win32.RECT { Left = 0, Top = 0, Right = w, Bottom = _headerH };
                Win32.FillRect(mem, ref headerRc, _theme.BrushHeaderBg);
                var headerSep = new Win32.RECT { Left = 0, Top = _headerH - 1, Right = w, Bottom = _headerH };
                Win32.FillRect(mem, ref headerSep, _theme.BrushBorder);

                // Search pill border + fill
                Win32.SelectObject(mem, _theme.BrushSearchBg);
                Win32.SelectObject(mem, _theme.PenBorder);
                Win32.RoundRect(mem, _searchBoxRect.Left, _searchBoxRect.Top, _searchBoxRect.Right, _searchBoxRect.Bottom,
                    Win32.Scale(6, _theme.Dpi), Win32.Scale(6, _theme.Dpi));

                // Header buttons
                Win32.SetBkMode(mem, Win32.TRANSPARENT);
                Win32.SelectObject(mem, _theme.FontUiBold);
                for (int i = 0; i < _buttons.Count; i++)
                {
                    UiButton b = _buttons[i];
                    bool hovered = b.Enabled && b.Id == _hoverButton;

                    if (b.Id == ButtonId.ClearSearch)
                    {
                        Win32.SetTextColor(mem, hovered ? _theme.TextPrimary : _theme.TextMuted);
                        var tr = b.Rect;
                        Win32.DrawTextW(mem, b.Label, -1, ref tr, Win32.DT_CENTER | Win32.DT_VCENTER | Win32.DT_SINGLELINE | Win32.DT_NOPREFIX);
                        continue;
                    }

                    if (b.Active || hovered)
                    {
                        IntPtr fill = b.Active ? _theme.BrushSelectedBg : _theme.BrushHoverBg;
                        IntPtr pen = b.Active ? _theme.PenAccent : _theme.PenBorder;
                        Win32.SelectObject(mem, fill);
                        Win32.SelectObject(mem, pen);
                        Win32.RoundRect(mem, b.Rect.Left, b.Rect.Top, b.Rect.Right, b.Rect.Bottom,
                            Win32.Scale(5, _theme.Dpi), Win32.Scale(5, _theme.Dpi));
                    }

                    uint textColor = !b.Enabled
                        ? _theme.TextMuted
                        : (b.Active ? _theme.Accent : (b.Danger && hovered ? _theme.Danger : _theme.TextPrimary));
                    Win32.SetTextColor(mem, textColor);
                    var labelRc = b.Rect;
                    Win32.DrawTextW(mem, b.Label, -1, ref labelRc,
                        Win32.DT_CENTER | Win32.DT_VCENTER | Win32.DT_SINGLELINE | Win32.DT_NOPREFIX);
                }

                // Vertical divider between action buttons and filter tabs
                if (_headerDividerX > 0)
                {
                    var divRc = new Win32.RECT
                    {
                        Left = _headerDividerX,
                        Top = Win32.Scale(11, _theme.Dpi),
                        Right = _headerDividerX + 1,
                        Bottom = _headerH - Win32.Scale(11, _theme.Dpi)
                    };
                    Win32.FillRect(mem, ref divRc, _theme.BrushBorder);
                }

                // Vertical splitter line
                if (!_settings.ZenMode)
                {
                    var splitLine = new Win32.RECT
                    {
                        Left = _splitterX,
                        Top = _headerH,
                        Right = _splitterX + _splitterW,
                        Bottom = h - _statusH
                    };
                    Win32.FillRect(mem, ref splitLine, _theme.BrushWindowBg);
                    var splitHair = new Win32.RECT
                    {
                        Left = _splitterX,
                        Top = _headerH,
                        Right = _splitterX + 1,
                        Bottom = h - _statusH
                    };
                    Win32.FillRect(mem, ref splitHair, _theme.BrushBorder);
                }

                // Status bar
                int statusTop = h - _statusH;
                var statusRc = new Win32.RECT { Left = 0, Top = statusTop, Right = w, Bottom = h };
                Win32.FillRect(mem, ref statusRc, _theme.BrushHeaderBg);
                var statusSep = new Win32.RECT { Left = 0, Top = statusTop, Right = w, Bottom = statusTop + 1 };
                Win32.FillRect(mem, ref statusSep, _theme.BrushBorder);

                Win32.SelectObject(mem, _theme.FontSmall);
                Win32.SetTextColor(mem, _theme.TextMuted);

                string leftStatus = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} notes  |  {1}",
                    _visibleNotes.Count,
                    _statusMessage);
                var leftRc = new Win32.RECT
                {
                    Left = Win32.Scale(12, _theme.Dpi),
                    Top = statusTop + 1,
                    Right = w / 2 + Win32.Scale(40, _theme.Dpi),
                    Bottom = h
                };
                Win32.DrawTextW(mem, leftStatus, -1, ref leftRc,
                    Win32.DT_LEFT | Win32.DT_VCENTER | Win32.DT_SINGLELINE | Win32.DT_END_ELLIPSIS | Win32.DT_NOPREFIX);

                string rightStatus = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} words · {1} chars  |  Ctrl+N New · Ctrl+Alt+N Wake",
                    _wordCount,
                    _charCount);
                var rightRc = new Win32.RECT
                {
                    Left = w / 2 - Win32.Scale(40, _theme.Dpi),
                    Top = statusTop + 1,
                    Right = w - Win32.Scale(12, _theme.Dpi),
                    Bottom = h
                };
                Win32.DrawTextW(mem, rightStatus, -1, ref rightRc,
                    Win32.DT_RIGHT | Win32.DT_VCENTER | Win32.DT_SINGLELINE | Win32.DT_END_ELLIPSIS | Win32.DT_NOPREFIX);

                Win32.BitBlt(hdc, 0, 0, w, h, mem, 0, 0, Win32.SRCCOPY);
            }
            finally
            {
                Win32.EndPaint(_hwnd, ref ps);
            }
        }

        private static bool PointInRect(Win32.RECT r, int x, int y)
        {
            return x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
        }

        private static string NormalizeNewlines(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        private static string MakeSafeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "note";
            char[] bad = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length && sb.Length < 48; i++)
            {
                char c = name[i];
                bool invalid = false;
                for (int j = 0; j < bad.Length; j++)
                {
                    if (c == bad[j]) { invalid = true; break; }
                }
                sb.Append(invalid ? '_' : c);
            }
            string res = sb.ToString().Trim();
            return res.Length == 0 ? "note" : res;
        }

        public void Dispose()
        {
            ReleaseBackBuffer();
            if (_list != null)
            {
                _list.Dispose();
                _list = null;
            }
            if (_theme != null) _theme.Dispose();
        }
    }
}
