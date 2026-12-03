using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace FlashNote
{
    internal sealed class VirtualNoteList : IDisposable
    {
        private const string ClassName = "FlashNoteVirtualList";
        private static bool _classRegistered;
        private static Win32.WndProcDelegate _staticProc;

        private readonly Theme _theme;
        private IntPtr _hwnd;
        private IntPtr _parent;
        private int _width;
        private int _height;
        private int _scrollY;
        private int _hoverIndex = -1;
        private bool _trackingLeave;

        private List<NoteMeta> _items = new List<NoteMeta>();
        private ulong _selectedId;

        private IntPtr _backDc;
        private IntPtr _backBmp;
        private IntPtr _backOldBmp;
        private int _backW;
        private int _backH;

        public event Action<ulong> SelectionChanged;
        public event Action<ulong> NoteActivated;
        public event Action<ulong, int, int> NoteContextMenu;
        public event Action<ulong> DeleteRequested;

        public IntPtr Handle { get { return _hwnd; } }
        public ulong SelectedId { get { return _selectedId; } }
        public int Count { get { return _items.Count; } }

        public VirtualNoteList(IntPtr parent, Theme theme)
        {
            _parent = parent;
            _theme = theme;
            EnsureClassRegistered();

            _hwnd = Win32.CreateWindowExW(
                0, ClassName, string.Empty,
                Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_VSCROLL | Win32.WS_CLIPSIBLINGS,
                0, 0, 200, 400,
                parent, IntPtr.Zero, Win32.GetModuleHandleW(null), IntPtr.Zero);

            if (_hwnd != IntPtr.Zero)
            {
                _instances[_hwnd] = this;
                ApplyScrollbarTheme();
            }
        }

        private static readonly Dictionary<IntPtr, VirtualNoteList> _instances =
            new Dictionary<IntPtr, VirtualNoteList>();

        private static void EnsureClassRegistered()
        {
            if (_classRegistered) return;
            _staticProc = StaticWndProc;
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf(typeof(Win32.WNDCLASSEXW)),
                style = Win32.CS_HREDRAW | Win32.CS_VREDRAW | Win32.CS_DBLCLKS,
                lpfnWndProc = _staticProc,
                hInstance = Win32.GetModuleHandleW(null),
                hCursor = Win32.LoadCursorW(IntPtr.Zero, Win32.IDC_ARROW),
                hbrBackground = IntPtr.Zero,
                lpszClassName = ClassName
            };
            Win32.RegisterClassExW(ref wc);
            _classRegistered = true;
        }

        private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            VirtualNoteList list;
            if (_instances.TryGetValue(hWnd, out list))
            {
                return list.WndProc(hWnd, msg, wParam, lParam);
            }
            return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        public void ApplyScrollbarTheme()
        {
            if (_hwnd == IntPtr.Zero) return;
            Win32.SetWindowTheme(_hwnd, _theme.IsDark ? "DarkMode_Explorer" : "Explorer", null);
            Invalidate();
        }

        public void SetBounds(int x, int y, int w, int h)
        {
            _width = Math.Max(0, w);
            _height = Math.Max(0, h);
            if (_hwnd != IntPtr.Zero)
            {
                Win32.MoveWindow(_hwnd, x, y, _width, _height, true);
                UpdateScrollBar();
            }
        }

        public void SetItems(List<NoteMeta> items, ulong selectedId, bool preserveScroll = true)
        {
            _items = items ?? new List<NoteMeta>();
            _selectedId = selectedId;
            if (!preserveScroll) _scrollY = 0;
            ClampScroll();
            UpdateScrollBar();
            Invalidate();
        }

        public void SetSelectedId(ulong id, bool ensureVisible)
        {
            _selectedId = id;
            if (ensureVisible) EnsureSelectedVisible();
            Invalidate();
        }

        public int GetIndexById(ulong id)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Id == id) return i;
            }
            return -1;
        }

        public void EnsureSelectedVisible()
        {
            int idx = GetIndexById(_selectedId);
            if (idx < 0 || _height <= 0) return;

            int rowH = GetRowHeight();
            int top = idx * rowH;
            int bottom = top + rowH;
            if (top < _scrollY)
            {
                _scrollY = top;
                UpdateScrollBar();
            }
            else if (bottom > _scrollY + _height)
            {
                _scrollY = bottom - _height;
                UpdateScrollBar();
            }
        }

        public void Invalidate()
        {
            if (_hwnd != IntPtr.Zero)
                Win32.InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        private int GetRowHeight()
        {
            return Win32.Scale(58, _theme.Dpi);
        }

        private void ClampScroll()
        {
            int rowH = GetRowHeight();
            int totalH = _items.Count * rowH;
            int maxScroll = Math.Max(0, totalH - _height);
            if (_scrollY > maxScroll) _scrollY = maxScroll;
            if (_scrollY < 0) _scrollY = 0;
        }

        private void UpdateScrollBar()
        {
            if (_hwnd == IntPtr.Zero) return;
            ClampScroll();
            int rowH = GetRowHeight();
            int totalH = _items.Count * rowH;

            var si = new Win32.SCROLLINFO
            {
                cbSize = (uint)Marshal.SizeOf(typeof(Win32.SCROLLINFO)),
                fMask = Win32.SIF_RANGE | Win32.SIF_PAGE | Win32.SIF_POS,
                nMin = 0,
                nMax = Math.Max(0, totalH - 1),
                nPage = (uint)Math.Max(1, _height),
                nPos = _scrollY
            };
            Win32.SetScrollInfo(_hwnd, Win32.SB_VERT, ref si, true);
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
                    _width = Win32.LowWord(lParam);
                    _height = Win32.HighWord(lParam);
                    UpdateScrollBar();
                    return IntPtr.Zero;

                case Win32.WM_MOUSEMOVE:
                    OnMouseMove(Win32.HighWord(lParam));
                    return IntPtr.Zero;

                case Win32.WM_MOUSELEAVE:
                    _trackingLeave = false;
                    if (_hoverIndex != -1)
                    {
                        _hoverIndex = -1;
                        Invalidate();
                    }
                    return IntPtr.Zero;

                case Win32.WM_LBUTTONDOWN:
                    Win32.SetFocus(_hwnd);
                    SelectAtY(Win32.HighWord(lParam), false);
                    return IntPtr.Zero;

                case Win32.WM_LBUTTONDBLCLK:
                    SelectAtY(Win32.HighWord(lParam), true);
                    return IntPtr.Zero;

                case Win32.WM_RBUTTONUP:
                    {
                        int y = Win32.HighWord(lParam);
                        int idx = IndexFromY(y);
                        if (idx >= 0 && idx < _items.Count)
                        {
                            ulong id = _items[idx].Id;
                            if (id != _selectedId)
                            {
                                _selectedId = id;
                                Invalidate();
                                if (SelectionChanged != null) SelectionChanged(id);
                            }
                            var pt = new Win32.POINT { X = Win32.LowWord(lParam), Y = y };
                            Win32.ClientToScreen(_hwnd, ref pt);
                            if (NoteContextMenu != null) NoteContextMenu(id, pt.X, pt.Y);
                        }
                        return IntPtr.Zero;
                    }

                case Win32.WM_MOUSEWHEEL:
                    {
                        int delta = Win32.HighWord(wParam);
                        int step = GetRowHeight() * 2;
                        _scrollY -= (delta * step) / 120;
                        UpdateScrollBar();
                        Invalidate();
                        return IntPtr.Zero;
                    }

                case Win32.WM_VSCROLL:
                    OnVScroll(Win32.LowWordU(wParam));
                    return IntPtr.Zero;

                case Win32.WM_KEYDOWN:
                    OnKeyDown((int)wParam);
                    return IntPtr.Zero;

                case Win32.WM_NCDESTROY:
                    _instances.Remove(hWnd);
                    ReleaseBackBuffer();
                    break;
            }
            return Win32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private void OnMouseMove(int y)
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

            int idx = IndexFromY(y);
            if (idx != _hoverIndex)
            {
                _hoverIndex = idx;
                Invalidate();
            }
        }

        private int IndexFromY(int y)
        {
            if (y < 0 || _items.Count == 0) return -1;
            int idx = (_scrollY + y) / GetRowHeight();
            return (idx >= 0 && idx < _items.Count) ? idx : -1;
        }

        private void SelectAtY(int y, bool doubleClick)
        {
            int idx = IndexFromY(y);
            if (idx < 0 || idx >= _items.Count) return;

            ulong id = _items[idx].Id;
            if (id != _selectedId)
            {
                _selectedId = id;
                EnsureSelectedVisible();
                Invalidate();
                if (SelectionChanged != null) SelectionChanged(id);
            }
            if (doubleClick && NoteActivated != null)
                NoteActivated(id);
        }

        private void OnVScroll(int code)
        {
            int rowH = GetRowHeight();
            switch (code)
            {
                case Win32.SB_LINEUP: _scrollY -= rowH; break;
                case Win32.SB_LINEDOWN: _scrollY += rowH; break;
                case Win32.SB_PAGEUP: _scrollY -= Math.Max(rowH, _height - rowH); break;
                case Win32.SB_PAGEDOWN: _scrollY += Math.Max(rowH, _height - rowH); break;
                case Win32.SB_TOP: _scrollY = 0; break;
                case Win32.SB_BOTTOM: _scrollY = _items.Count * rowH; break;
                case Win32.SB_THUMBTRACK:
                case Win32.SB_THUMBPOSITION:
                    {
                        var si = new Win32.SCROLLINFO
                        {
                            cbSize = (uint)Marshal.SizeOf(typeof(Win32.SCROLLINFO)),
                            fMask = Win32.SIF_TRACKPOS
                        };
                        if (Win32.GetScrollInfo(_hwnd, Win32.SB_VERT, ref si))
                            _scrollY = si.nTrackPos;
                        break;
                    }
            }
            UpdateScrollBar();
            Invalidate();
        }

        private void OnKeyDown(int vk)
        {
            if (_items.Count == 0) return;
            int idx = GetIndexById(_selectedId);
            if (idx < 0) idx = 0;

            int pageRows = Math.Max(1, _height / GetRowHeight());
            int nextIdx = idx;

            switch (vk)
            {
                case Win32.VK_UP: nextIdx = Math.Max(0, idx - 1); break;
                case Win32.VK_DOWN: nextIdx = Math.Min(_items.Count - 1, idx + 1); break;
                case Win32.VK_PRIOR: nextIdx = Math.Max(0, idx - pageRows); break;
                case Win32.VK_NEXT: nextIdx = Math.Min(_items.Count - 1, idx + pageRows); break;
                case Win32.VK_HOME: nextIdx = 0; break;
                case Win32.VK_END: nextIdx = _items.Count - 1; break;
                case Win32.VK_RETURN:
                    if (NoteActivated != null) NoteActivated(_items[idx].Id);
                    return;
                case Win32.VK_DELETE:
                    if (DeleteRequested != null) DeleteRequested(_items[idx].Id);
                    return;
                default:
                    return;
            }

            if (nextIdx != idx || _items[nextIdx].Id != _selectedId)
            {
                _selectedId = _items[nextIdx].Id;
                EnsureSelectedVisible();
                Invalidate();
                if (SelectionChanged != null) SelectionChanged(_selectedId);
            }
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
                Win32.FillRect(mem, ref rc, _theme.BrushSidebarBg);
                Win32.SetBkMode(mem, Win32.TRANSPARENT);

                if (_items.Count == 0)
                {
                    Win32.SelectObject(mem, _theme.FontUi);
                    Win32.SetTextColor(mem, _theme.TextMuted);
                    Win32.DrawTextW(mem, "No notes to show", -1, ref rc,
                        Win32.DT_CENTER | Win32.DT_VCENTER | Win32.DT_SINGLELINE | Win32.DT_NOPREFIX);
                    Win32.BitBlt(hdc, 0, 0, w, h, mem, 0, 0, Win32.SRCCOPY);
                    return;
                }

                int rowH = GetRowHeight();
                int first = Math.Max(0, _scrollY / rowH);
                int last = Math.Min(_items.Count - 1, (_scrollY + h) / rowH);

                uint dpi = _theme.Dpi;
                int padX = Win32.Scale(12, dpi);
                int padY = Win32.Scale(8, dpi);
                int accentW = Win32.Scale(3, dpi);
                int timeColW = Win32.Scale(52, dpi);
                int titleH = Win32.Scale(20, dpi);
                long nowTicks = DateTime.UtcNow.Ticks;

                for (int i = first; i <= last; i++)
                {
                    NoteMeta item = _items[i];
                    int top = i * rowH - _scrollY;
                    int bottom = top + rowH;
                    var rowRc = new Win32.RECT { Left = 0, Top = top, Right = w, Bottom = bottom };

                    bool isSelected = item.Id == _selectedId;
                    bool isHover = !isSelected && i == _hoverIndex;

                    if (isSelected)
                    {
                        Win32.FillRect(mem, ref rowRc, _theme.BrushSelectedBg);
                        var barRc = new Win32.RECT { Left = 0, Top = top + 4, Right = accentW, Bottom = bottom - 4 };
                        Win32.FillRect(mem, ref barRc, _theme.BrushAccent);
                    }
                    else if (isHover)
                    {
                        Win32.FillRect(mem, ref rowRc, _theme.BrushHoverBg);
                    }

                    // Bottom hairline divider
                    var sepRc = new Win32.RECT { Left = padX, Top = bottom - 1, Right = w - padX, Bottom = bottom };
                    Win32.FillRect(mem, ref sepRc, _theme.BrushBorder);

                    // Time label (right-aligned)
                    string timeLabel = FormatRelativeTime(nowTicks, item.UpdatedUtcTicks);
                    var timeRc = new Win32.RECT
                    {
                        Left = Math.Max(padX, w - padX - timeColW),
                        Top = top + padY + Win32.Scale(2, dpi),
                        Right = w - padX,
                        Bottom = top + padY + titleH
                    };
                    Win32.SelectObject(mem, _theme.FontSmall);
                    Win32.SetTextColor(mem, isSelected ? _theme.Accent : _theme.TextMuted);
                    Win32.DrawTextW(mem, timeLabel, -1, ref timeRc,
                        Win32.DT_RIGHT | Win32.DT_SINGLELINE | Win32.DT_NOPREFIX);

                    // Pin badge if pinned
                    int titleLeft = padX;
                    if (item.IsPinned)
                    {
                        Win32.SelectObject(mem, _theme.FontSmallBold);
                        Win32.SetTextColor(mem, _theme.PinColor);
                        var pinRc = new Win32.RECT
                        {
                            Left = titleLeft,
                            Top = top + padY + Win32.Scale(2, dpi),
                            Right = titleLeft + Win32.Scale(14, dpi),
                            Bottom = top + padY + titleH
                        };
                        Win32.DrawTextW(mem, "\u2605", -1, ref pinRc,
                            Win32.DT_LEFT | Win32.DT_SINGLELINE | Win32.DT_NOPREFIX);
                        titleLeft += Win32.Scale(14, dpi);
                    }

                    // Title
                    var titleRc = new Win32.RECT
                    {
                        Left = titleLeft,
                        Top = top + padY,
                        Right = Math.Max(titleLeft + 20, timeRc.Left - Win32.Scale(6, dpi)),
                        Bottom = top + padY + titleH
                    };
                    Win32.SelectObject(mem, _theme.FontTitle);
                    Win32.SetTextColor(mem, _theme.TextPrimary);
                    Win32.DrawTextW(mem, item.Title ?? "Untitled Note", -1, ref titleRc,
                        Win32.DT_LEFT | Win32.DT_SINGLELINE | Win32.DT_END_ELLIPSIS | Win32.DT_NOPREFIX);

                    // Preview
                    string preview = string.IsNullOrEmpty(item.Preview) ? "No additional text" : item.Preview;
                    var prevRc = new Win32.RECT
                    {
                        Left = padX,
                        Top = top + padY + titleH + Win32.Scale(2, dpi),
                        Right = w - padX,
                        Bottom = bottom - Win32.Scale(6, dpi)
                    };
                    Win32.SelectObject(mem, _theme.FontSmall);
                    Win32.SetTextColor(mem, string.IsNullOrEmpty(item.Preview) ? _theme.TextMuted : _theme.TextSecondary);
                    Win32.DrawTextW(mem, preview, -1, ref prevRc,
                        Win32.DT_LEFT | Win32.DT_SINGLELINE | Win32.DT_END_ELLIPSIS | Win32.DT_NOPREFIX);
                }

                Win32.BitBlt(hdc, 0, 0, w, h, mem, 0, 0, Win32.SRCCOPY);
            }
            finally
            {
                Win32.EndPaint(_hwnd, ref ps);
            }
        }

        private static string FormatRelativeTime(long nowUtcTicks, long updatedUtcTicks)
        {
            long diffTicks = nowUtcTicks - updatedUtcTicks;
            if (diffTicks < 0) diffTicks = 0;
            long secs = diffTicks / TimeSpan.TicksPerSecond;
            if (secs < 60) return "now";
            long mins = secs / 60;
            if (mins < 60) return mins.ToString(CultureInfo.InvariantCulture) + "m";
            long hrs = mins / 60;
            if (hrs < 24) return hrs.ToString(CultureInfo.InvariantCulture) + "h";
            long days = hrs / 24;
            if (days < 7) return days.ToString(CultureInfo.InvariantCulture) + "d";

            var local = new DateTime(updatedUtcTicks, DateTimeKind.Utc).ToLocalTime();
            return local.ToString("MMM d", CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            ReleaseBackBuffer();
            if (_hwnd != IntPtr.Zero)
            {
                Win32.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }
    }
}
