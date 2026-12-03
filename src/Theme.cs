using System;

namespace FlashNote
{
    internal sealed class Theme : IDisposable
    {
        public bool IsDark { get; private set; }
        public uint Dpi { get; private set; }

        public uint WindowBg;
        public uint HeaderBg;
        public uint SidebarBg;
        public uint EditorBg;
        public uint SearchBg;
        public uint Border;
        public uint HoverBg;
        public uint SelectedBg;
        public uint Accent;
        public uint Danger;
        public uint TextPrimary;
        public uint TextSecondary;
        public uint TextMuted;
        public uint PinColor;
        public uint SyntaxHeading;
        public uint SyntaxCode;
        public uint SyntaxQuote;
        public uint SyntaxTag;
        public uint SyntaxDone;

        public IntPtr BrushWindowBg;
        public IntPtr BrushHeaderBg;
        public IntPtr BrushSidebarBg;
        public IntPtr BrushEditorBg;
        public IntPtr BrushSearchBg;
        public IntPtr BrushBorder;
        public IntPtr BrushHoverBg;
        public IntPtr BrushSelectedBg;
        public IntPtr BrushAccent;
        public IntPtr PenBorder;
        public IntPtr PenAccent;

        public IntPtr FontTitle;
        public IntPtr FontBody;
        public IntPtr FontSmall;
        public IntPtr FontSmallBold;
        public IntPtr FontUi;
        public IntPtr FontUiBold;

        public Theme(bool dark, uint dpi)
        {
            Apply(dark, dpi);
        }

        public void Apply(bool dark, uint dpi)
        {
            DisposeObjects();
            IsDark = dark;
            Dpi = dpi == 0 ? 96u : dpi;

            if (dark)
            {
                WindowBg = Win32.RGB(24, 26, 31);
                HeaderBg = Win32.RGB(20, 22, 27);
                SidebarBg = Win32.RGB(24, 26, 31);
                EditorBg = Win32.RGB(30, 33, 40);
                SearchBg = Win32.RGB(36, 40, 49);
                Border = Win32.RGB(45, 50, 61);
                HoverBg = Win32.RGB(35, 39, 48);
                SelectedBg = Win32.RGB(41, 52, 72);
                Accent = Win32.RGB(77, 158, 255);
                Danger = Win32.RGB(239, 107, 115);
                TextPrimary = Win32.RGB(232, 235, 242);
                TextSecondary = Win32.RGB(154, 163, 180);
                TextMuted = Win32.RGB(108, 117, 137);
                PinColor = Win32.RGB(245, 190, 79);
                SyntaxHeading = Win32.RGB(106, 176, 255);
                SyntaxCode = Win32.RGB(229, 192, 123);
                SyntaxQuote = Win32.RGB(142, 160, 184);
                SyntaxTag = Win32.RGB(86, 212, 160);
                SyntaxDone = Win32.RGB(108, 117, 137);
            }
            else
            {
                WindowBg = Win32.RGB(244, 245, 248);
                HeaderBg = Win32.RGB(235, 237, 242);
                SidebarBg = Win32.RGB(245, 246, 248);
                EditorBg = Win32.RGB(255, 255, 255);
                SearchBg = Win32.RGB(255, 255, 255);
                Border = Win32.RGB(218, 222, 230);
                HoverBg = Win32.RGB(234, 237, 242);
                SelectedBg = Win32.RGB(224, 237, 255);
                Accent = Win32.RGB(26, 115, 232);
                Danger = Win32.RGB(217, 48, 37);
                TextPrimary = Win32.RGB(27, 31, 38);
                TextSecondary = Win32.RGB(87, 96, 111);
                TextMuted = Win32.RGB(134, 143, 158);
                PinColor = Win32.RGB(214, 137, 16);
                SyntaxHeading = Win32.RGB(21, 88, 176);
                SyntaxCode = Win32.RGB(166, 92, 0);
                SyntaxQuote = Win32.RGB(92, 103, 115);
                SyntaxTag = Win32.RGB(14, 122, 85);
                SyntaxDone = Win32.RGB(154, 163, 180);
            }

            BrushWindowBg = Win32.CreateSolidBrush(WindowBg);
            BrushHeaderBg = Win32.CreateSolidBrush(HeaderBg);
            BrushSidebarBg = Win32.CreateSolidBrush(SidebarBg);
            BrushEditorBg = Win32.CreateSolidBrush(EditorBg);
            BrushSearchBg = Win32.CreateSolidBrush(SearchBg);
            BrushBorder = Win32.CreateSolidBrush(Border);
            BrushHoverBg = Win32.CreateSolidBrush(HoverBg);
            BrushSelectedBg = Win32.CreateSolidBrush(SelectedBg);
            BrushAccent = Win32.CreateSolidBrush(Accent);
            PenBorder = Win32.CreatePen(0, 1, Border);
            PenAccent = Win32.CreatePen(0, 1, Accent);

            FontTitle = MakeFont(10, Win32.FW_SEMIBOLD, "Segoe UI");
            FontBody = MakeFont(10, Win32.FW_NORMAL, "Segoe UI");
            FontSmall = MakeFont(8, Win32.FW_NORMAL, "Segoe UI");
            FontSmallBold = MakeFont(8, Win32.FW_SEMIBOLD, "Segoe UI");
            FontUi = MakeFont(9, Win32.FW_NORMAL, "Segoe UI");
            FontUiBold = MakeFont(9, Win32.FW_SEMIBOLD, "Segoe UI");
        }

        private IntPtr MakeFont(int pt, int weight, string face)
        {
            int height = -(int)((pt * Dpi + 36) / 72);
            return Win32.CreateFontW(
                height, 0, 0, 0, weight,
                0, 0, 0, Win32.DEFAULT_CHARSET,
                0, 0, Win32.CLEARTYPE_QUALITY, 0, face);
        }

        public void Dispose()
        {
            DisposeObjects();
        }

        private void DisposeObjects()
        {
            DeleteObj(ref BrushWindowBg);
            DeleteObj(ref BrushHeaderBg);
            DeleteObj(ref BrushSidebarBg);
            DeleteObj(ref BrushEditorBg);
            DeleteObj(ref BrushSearchBg);
            DeleteObj(ref BrushBorder);
            DeleteObj(ref BrushHoverBg);
            DeleteObj(ref BrushSelectedBg);
            DeleteObj(ref BrushAccent);
            DeleteObj(ref PenBorder);
            DeleteObj(ref PenAccent);
            DeleteObj(ref FontTitle);
            DeleteObj(ref FontBody);
            DeleteObj(ref FontSmall);
            DeleteObj(ref FontSmallBold);
            DeleteObj(ref FontUi);
            DeleteObj(ref FontUiBold);
        }

        private static void DeleteObj(ref IntPtr handle)
        {
            if (handle != IntPtr.Zero)
            {
                Win32.DeleteObject(handle);
                handle = IntPtr.Zero;
            }
        }
    }
}
