using System;

namespace FlashNote
{
    [Flags]
    public enum NoteFlags : uint
    {
        None = 0,
        Pinned = 1 << 0,
        Trashed = 1 << 1
    }

    public enum ViewFilter
    {
        All = 0,
        Pinned = 1,
        Trash = 2
    }

    public enum SortOrder
    {
        UpdatedDesc = 0,
        TitleAsc = 1
    }

    public sealed class NoteMeta
    {
        public ulong Id;
        public long CreatedUtcTicks;
        public long UpdatedUtcTicks;
        public NoteFlags Flags;
        public int ByteSize;
        public string Title;
        public string Preview;
        public string TagsCsv;

        public bool IsPinned
        {
            get { return (Flags & NoteFlags.Pinned) != 0; }
            set
            {
                if (value) Flags |= NoteFlags.Pinned;
                else Flags &= ~NoteFlags.Pinned;
            }
        }

        public bool IsTrashed
        {
            get { return (Flags & NoteFlags.Trashed) != 0; }
            set
            {
                if (value) Flags |= NoteFlags.Trashed;
                else Flags &= ~NoteFlags.Trashed;
            }
        }
    }

    public sealed class AppSettings
    {
        public bool DarkMode = true;
        public int SidebarWidth = 260;
        public bool ZenMode = false;
        public bool TrayMode = false;
        public bool AlwaysOnTop = false;
        public bool MonoFont = false;
        public int FontSizePt = 11;
        public ulong LastNoteId = 0;
        public SortOrder Sort = SortOrder.UpdatedDesc;
        public int WinX = -1;
        public int WinY = -1;
        public int WinW = 980;
        public int WinH = 660;
        public bool Maximized = false;
    }

    public sealed class StickyNoteState
    {
        public ulong NoteId;
        public int X;
        public int Y;
        public int Width = 290;
        public int Height = 260;
        public bool TopMost = true;
        public int AccentIndex = 0;
    }
}
