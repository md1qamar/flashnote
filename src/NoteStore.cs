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
    public sealed class NoteStore : IDisposable
    {
        private const ulong IndexMagic = 0x31444945544F4E46UL; // "FNOTEID1"
        private const int IndexVersion = 2;
        private const byte OpUpsert = 1;
        private const byte OpPurge = 2;
        private const int WalCompactThreshold = 256;
        private const int WalExitCompactThreshold = 8;
        private const int BodyCacheCapacity = 32;

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _dataDir;
        private readonly string _notesDir;
        private readonly string _indexPath;
        private readonly string _walPath;
        private readonly string _settingsPath;
        private readonly string _stickyPath;

        private readonly Dictionary<ulong, NoteMeta> _notesById = new Dictionary<ulong, NoteMeta>();
        private readonly List<NoteMeta> _allNotes = new List<NoteMeta>();

        // LRU body cache to avoid repeated disk reads when toggling between recent notes
        private readonly Dictionary<ulong, LinkedListNode<BodyCacheEntry>> _bodyCacheMap =
            new Dictionary<ulong, LinkedListNode<BodyCacheEntry>>();
        private readonly LinkedList<BodyCacheEntry> _bodyCacheLru = new LinkedList<BodyCacheEntry>();

        private readonly object _walLock = new object();
        private FileStream _walStream;
        private int _walRecordsSinceCompact;
        private ulong _nextId = 1;
        private bool _indexPresentOnInit;

        private sealed class BodyCacheEntry
        {
            public ulong Id;
            public string Text;
        }

        public string DataDir { get { return _dataDir; } }
        public string NotesDir { get { return _notesDir; } }
        public int TotalNoteCount { get { return _allNotes.Count; } }
        public bool IndexPresentOnInit { get { return _indexPresentOnInit; } }

        public NoteStore(string dataDir)
        {
            _dataDir = dataDir;
            _notesDir = Path.Combine(_dataDir, "notes");
            _indexPath = Path.Combine(_dataDir, "index.bin");
            _walPath = Path.Combine(_dataDir, "index.wal");
            _settingsPath = Path.Combine(_dataDir, "settings.ini");
            _stickyPath = Path.Combine(_dataDir, "sticky.ini");

            Directory.CreateDirectory(_dataDir);
            Directory.CreateDirectory(_notesDir);
        }

        public static string ResolveDefaultDataDir()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string portableFlag = Path.Combine(exeDir, "portable.flag");
            string portableData = Path.Combine(exeDir, "data");
            if (File.Exists(portableFlag) || Directory.Exists(portableData))
            {
                return portableData;
            }
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "FlashNote");
        }

        public void Initialize()
        {
            _notesById.Clear();
            _allNotes.Clear();
            _nextId = 1;
            _walRecordsSinceCompact = 0;

            bool hadIndex = File.Exists(_indexPath);
            _indexPresentOnInit = hadIndex;
            if (hadIndex)
            {
                LoadIndexFile();
            }

            if (File.Exists(_walPath))
            {
                ReplayWalFile();
            }

            // First launch with existing .md files but no index yet
            if (!hadIndex && !File.Exists(_walPath))
            {
                ReconcileDiskFiles();
            }
        }

        public AppSettings LoadSettings()
        {
            var s = new AppSettings();
            if (!File.Exists(_settingsPath)) return s;

            try
            {
                string[] lines = File.ReadAllLines(_settingsPath, Utf8NoBom);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();

                    int iv;
                    ulong uv;
                    switch (k)
                    {
                        case "darkMode": s.DarkMode = v == "1"; break;
                        case "sidebarWidth":
                            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                                s.SidebarWidth = Clamp(iv, 170, 520);
                            break;
                        case "zenMode": s.ZenMode = v == "1"; break;
                        case "trayMode": s.TrayMode = v == "1"; break;
                        case "alwaysOnTop": s.AlwaysOnTop = v == "1"; break;
                        case "monoFont": s.MonoFont = v == "1"; break;
                        case "fontSize":
                            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                                s.FontSizePt = Clamp(iv, 8, 28);
                            break;
                        case "lastNoteId":
                            if (ulong.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uv))
                                s.LastNoteId = uv;
                            break;
                        case "sort":
                            s.Sort = v == "1" ? SortOrder.TitleAsc : SortOrder.UpdatedDesc;
                            break;
                        case "winX":
                            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv)) s.WinX = iv;
                            break;
                        case "winY":
                            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv)) s.WinY = iv;
                            break;
                        case "winW":
                            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv)) s.WinW = Math.Max(480, iv);
                            break;
                        case "winH":
                            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv)) s.WinH = Math.Max(340, iv);
                            break;
                        case "maximized": s.Maximized = v == "1"; break;
                    }
                }
            }
            catch
            {
                // Keep defaults on malformed settings file
            }
            return s;
        }

        public void SaveSettings(AppSettings s)
        {
            try
            {
                var sb = new StringBuilder(256);
                sb.Append("darkMode=").Append(s.DarkMode ? "1" : "0").Append('\n');
                sb.Append("sidebarWidth=").Append(s.SidebarWidth.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("zenMode=").Append(s.ZenMode ? "1" : "0").Append('\n');
                sb.Append("trayMode=").Append(s.TrayMode ? "1" : "0").Append('\n');
                sb.Append("alwaysOnTop=").Append(s.AlwaysOnTop ? "1" : "0").Append('\n');
                sb.Append("monoFont=").Append(s.MonoFont ? "1" : "0").Append('\n');
                sb.Append("fontSize=").Append(s.FontSizePt.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("lastNoteId=").Append(s.LastNoteId.ToString("x16", CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("sort=").Append(s.Sort == SortOrder.TitleAsc ? "1" : "0").Append('\n');
                sb.Append("winX=").Append(s.WinX.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("winY=").Append(s.WinY.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("winW=").Append(s.WinW.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("winH=").Append(s.WinH.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("maximized=").Append(s.Maximized ? "1" : "0").Append('\n');

                string tmp = _settingsPath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
                ReplaceFile(tmp, _settingsPath);
            }
            catch
            {
                // Non-fatal
            }
        }

        public List<StickyNoteState> LoadStickyStates()
        {
            var list = new List<StickyNoteState>();
            if (!File.Exists(_stickyPath)) return list;
            try
            {
                string[] lines = File.ReadAllLines(_stickyPath, Utf8NoBom);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0) continue;
                    string[] p = line.Split(',');
                    if (p.Length < 7) continue;
                    ulong id;
                    int x, y, w, h, top, acc;
                    if (ulong.TryParse(p[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id) &&
                        int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out x) &&
                        int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out y) &&
                        int.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out w) &&
                        int.TryParse(p[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out h) &&
                        int.TryParse(p[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out top) &&
                        int.TryParse(p[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out acc))
                    {
                        list.Add(new StickyNoteState
                        {
                            NoteId = id,
                            X = x,
                            Y = y,
                            Width = Math.Max(180, w),
                            Height = Math.Max(130, h),
                            TopMost = top == 1,
                            AccentIndex = Math.Max(0, acc % 5)
                        });
                    }
                }
            }
            catch
            {
            }
            return list;
        }

        public void SaveStickyStates(IList<StickyNoteState> states)
        {
            try
            {
                if (states == null || states.Count == 0)
                {
                    if (File.Exists(_stickyPath)) File.Delete(_stickyPath);
                    return;
                }
                var sb = new StringBuilder(states.Count * 40);
                for (int i = 0; i < states.Count; i++)
                {
                    StickyNoteState st = states[i];
                    sb.Append(st.NoteId.ToString("x16", CultureInfo.InvariantCulture)).Append(',')
                      .Append(st.X.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(st.Y.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(st.Width.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(st.Height.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(st.TopMost ? "1" : "0").Append(',')
                      .Append(st.AccentIndex.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
                string tmp = _stickyPath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
                ReplaceFile(tmp, _stickyPath);
            }
            catch
            {
            }
        }

        public string GetNoteFilePath(ulong id)
        {
            return Path.Combine(_notesDir, id.ToString("x16", CultureInfo.InvariantCulture) + ".md");
        }

        public NoteMeta GetMeta(ulong id)
        {
            NoteMeta m;
            return _notesById.TryGetValue(id, out m) ? m : null;
        }

        public string LoadBody(ulong id)
        {
            LinkedListNode<BodyCacheEntry> cached;
            if (_bodyCacheMap.TryGetValue(id, out cached))
            {
                _bodyCacheLru.Remove(cached);
                _bodyCacheLru.AddFirst(cached);
                return cached.Value.Text;
            }

            string path = GetNoteFilePath(id);
            string text = File.Exists(path) ? File.ReadAllText(path, Utf8NoBom) : string.Empty;
            PutBodyCache(id, text);
            return text;
        }

        public NoteMeta CreateNote(string content, bool pinned = false)
        {
            ulong id = AllocateNextId();
            long now = DateTime.UtcNow.Ticks;
            string title, preview, tags;
            ExtractMeta(content, out title, out preview, out tags);

            byte[] bytes = Utf8NoBom.GetBytes(content ?? string.Empty);
            File.WriteAllBytes(GetNoteFilePath(id), bytes);

            var meta = new NoteMeta
            {
                Id = id,
                CreatedUtcTicks = now,
                UpdatedUtcTicks = now,
                Flags = pinned ? NoteFlags.Pinned : NoteFlags.None,
                ByteSize = bytes.Length,
                Title = title,
                Preview = preview,
                TagsCsv = tags
            };

            lock (_walLock)
            {
                _notesById[id] = meta;
                _allNotes.Add(meta);
            }
            PutBodyCache(id, content ?? string.Empty);
            AppendWalUpsert(meta);
            MaybeCompactWal();
            return meta;
        }

        public NoteMeta UpdateNoteContent(ulong id, string content)
        {
            NoteMeta meta;
            if (!_notesById.TryGetValue(id, out meta))
            {
                return CreateNote(content);
            }

            string safeContent = content ?? string.Empty;
            string title, preview, tags;
            ExtractMeta(safeContent, out title, out preview, out tags);

            byte[] bytes = Utf8NoBom.GetBytes(safeContent);
            string path = GetNoteFilePath(id);
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            ReplaceFile(tmp, path);

            meta.UpdatedUtcTicks = DateTime.UtcNow.Ticks;
            meta.ByteSize = bytes.Length;
            meta.Title = title;
            meta.Preview = preview;
            meta.TagsCsv = tags;

            PutBodyCache(id, safeContent);
            AppendWalUpsert(meta);
            MaybeCompactWal();
            return meta;
        }

        public void SetPinned(ulong id, bool pinned)
        {
            NoteMeta meta;
            if (!_notesById.TryGetValue(id, out meta)) return;
            if (meta.IsPinned == pinned) return;
            meta.IsPinned = pinned;
            AppendWalUpsert(meta);
            MaybeCompactWal();
        }

        public void SetTrashed(ulong id, bool trashed)
        {
            NoteMeta meta;
            if (!_notesById.TryGetValue(id, out meta)) return;
            if (meta.IsTrashed == trashed) return;
            meta.IsTrashed = trashed;
            if (trashed) meta.IsPinned = false;
            meta.UpdatedUtcTicks = DateTime.UtcNow.Ticks;
            AppendWalUpsert(meta);
            MaybeCompactWal();
        }

        public void PurgeNote(ulong id)
        {
            lock (_walLock)
            {
                NoteMeta meta;
                if (_notesById.TryGetValue(id, out meta))
                {
                    _notesById.Remove(id);
                    _allNotes.Remove(meta);
                }
            }

            LinkedListNode<BodyCacheEntry> cached;
            if (_bodyCacheMap.TryGetValue(id, out cached))
            {
                _bodyCacheLru.Remove(cached);
                _bodyCacheMap.Remove(id);
            }

            string path = GetNoteFilePath(id);
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }

            AppendWalPurge(id);
            MaybeCompactWal();
        }

        public void EmptyTrash()
        {
            var toPurge = new List<ulong>();
            for (int i = 0; i < _allNotes.Count; i++)
            {
                if (_allNotes[i].IsTrashed)
                    toPurge.Add(_allNotes[i].Id);
            }
            for (int i = 0; i < toPurge.Count; i++)
            {
                PurgeNote(toPurge[i]);
            }
            CompactIndex();
        }

        public NoteMeta OpenOrCreateDailyNote(DateTime localNow, out bool created)
        {
            string dateTitle = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            for (int i = 0; i < _allNotes.Count; i++)
            {
                NoteMeta m = _allNotes[i];
                if (!m.IsTrashed && string.Equals(m.Title, dateTitle, StringComparison.OrdinalIgnoreCase))
                {
                    created = false;
                    return m;
                }
            }
            created = true;
            return CreateNote("# " + dateTitle + "\n\n", false);
        }

        public Dictionary<string, int> GetTagCounts()
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _allNotes.Count; i++)
            {
                NoteMeta m = _allNotes[i];
                if (m.IsTrashed || string.IsNullOrEmpty(m.TagsCsv)) continue;
                string[] parts = m.TagsCsv.Split(',');
                for (int j = 0; j < parts.Length; j++)
                {
                    string t = parts[j];
                    if (t.Length == 0) continue;
                    int cur;
                    counts[t] = counts.TryGetValue(t, out cur) ? cur + 1 : 1;
                }
            }
            return counts;
        }

        public static bool NoteHasTag(NoteMeta m, string tag)
        {
            if (m == null || string.IsNullOrEmpty(m.TagsCsv) || string.IsNullOrEmpty(tag))
                return false;
            string t = tag.TrimStart('#');
            if (t.Length == 0) return false;
            int idx = 0;
            string csv = m.TagsCsv;
            while (idx <= csv.Length)
            {
                int comma = csv.IndexOf(',', idx);
                int end = comma >= 0 ? comma : csv.Length;
                if (end - idx == t.Length && string.Compare(csv, idx, t, 0, t.Length, StringComparison.OrdinalIgnoreCase) == 0)
                    return true;
                if (comma < 0) break;
                idx = comma + 1;
            }
            return false;
        }

        public List<NoteMeta> Query(ViewFilter filter, SortOrder sort, string searchQuery, string tagFilter = null)
        {
            bool hasQuery = !string.IsNullOrEmpty(searchQuery);
            string q = hasQuery ? searchQuery.Trim() : string.Empty;
            hasQuery = q.Length > 0;
            bool hasTagFilter = !string.IsNullOrEmpty(tagFilter);
            string inlineTag = (hasQuery && q.Length >= 2 && q[0] == '#' && q.IndexOf(' ') < 0) ? q.Substring(1) : null;

            var results = new List<NoteMeta>(_allNotes.Count > 64 ? 64 : _allNotes.Count);
            for (int i = 0; i < _allNotes.Count; i++)
            {
                NoteMeta m = _allNotes[i];
                if (filter == ViewFilter.Trash)
                {
                    if (!m.IsTrashed) continue;
                }
                else
                {
                    if (m.IsTrashed) continue;
                    if (filter == ViewFilter.Pinned && !m.IsPinned) continue;
                }

                if (hasTagFilter && !NoteHasTag(m, tagFilter))
                    continue;

                if (hasQuery)
                {
                    bool match =
                        (m.Title != null && m.Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (m.Preview != null && m.Preview.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (inlineTag != null && NoteHasTag(m, inlineTag));
                    if (!match) continue;
                }

                results.Add(m);
            }

            SortList(results, sort, filter == ViewFilter.Trash);
            return results;
        }

        public List<NoteMeta> SearchFullBodies(
            ViewFilter filter,
            string query,
            Dictionary<ulong, bool> alreadyMatchedIds,
            CancellationToken token,
            string tagFilter = null)
        {
            var extraMatches = new List<NoteMeta>();
            if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
                return extraMatches;

            string q = query.Trim();
            bool hasTag = !string.IsNullOrEmpty(tagFilter);

            // Snapshot list safely to avoid lock contention with UI edits
            List<NoteMeta> snapshot;
            lock (_walLock)
            {
                snapshot = new List<NoteMeta>(_allNotes);
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                if (token.IsCancellationRequested) break;
                NoteMeta m = snapshot[i];

                if (filter == ViewFilter.Trash)
                {
                    if (!m.IsTrashed) continue;
                }
                else
                {
                    if (m.IsTrashed) continue;
                    if (filter == ViewFilter.Pinned && !m.IsPinned) continue;
                }

                if (hasTag && !NoteHasTag(m, tagFilter))
                    continue;

                if (alreadyMatchedIds != null && alreadyMatchedIds.ContainsKey(m.Id))
                    continue;

                string path = GetNoteFilePath(m.Id);
                if (!File.Exists(path)) continue;

                try
                {
                    if (FileContainsIgnoreCase(path, q, token))
                    {
                        extraMatches.Add(m);
                    }
                }
                catch
                {
                    // Skip transient IO race
                }
            }

            return extraMatches;
        }

        public static void SortList(List<NoteMeta> list, SortOrder sort, bool isTrash)
        {
            list.Sort((a, b) =>
            {
                if (!isTrash)
                {
                    if (a.IsPinned != b.IsPinned)
                        return a.IsPinned ? -1 : 1;
                }
                if (sort == SortOrder.TitleAsc)
                {
                    int cmp = string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
                    if (cmp != 0) return cmp;
                }
                return b.UpdatedUtcTicks.CompareTo(a.UpdatedUtcTicks);
            });
        }

        public int ReconcileDiskFiles()
        {
            int changes = 0;
            if (!Directory.Exists(_notesDir)) return 0;

            string[] files = Directory.GetFiles(_notesDir, "*.md");
            var seenOnDisk = new Dictionary<ulong, bool>();

            for (int i = 0; i < files.Length; i++)
            {
                string file = files[i];
                string stem = Path.GetFileNameWithoutExtension(file);
                ulong id;
                if (stem.Length == 16 && ulong.TryParse(stem, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id) && id > 0)
                {
                    seenOnDisk[id] = true;
                    if (id >= _nextId) _nextId = id + 1;

                    if (!_notesById.ContainsKey(id))
                    {
                        var fi = new FileInfo(file);
                        string text = ReadHeadForMeta(file);
                        string title, preview, tags;
                        ExtractMeta(text, out title, out preview, out tags);
                        var meta = new NoteMeta
                        {
                            Id = id,
                            CreatedUtcTicks = fi.CreationTimeUtc.Ticks,
                            UpdatedUtcTicks = fi.LastWriteTimeUtc.Ticks,
                            Flags = NoteFlags.None,
                            ByteSize = (int)Math.Min(int.MaxValue, fi.Length),
                            Title = title,
                            Preview = preview,
                            TagsCsv = tags
                        };
                        _notesById[id] = meta;
                        _allNotes.Add(meta);
                        changes++;
                    }
                }
                else
                {
                    // Adopt externally dropped .md file by importing into canonical hex ID
                    try
                    {
                        string text = File.ReadAllText(file, Utf8NoBom);
                        NoteMeta imported = CreateNote(text);
                        seenOnDisk[imported.Id] = true;
                        File.Delete(file);
                        changes++;
                    }
                    catch { }
                }
            }

            // Remove index entries whose underlying file vanished externally
            for (int i = _allNotes.Count - 1; i >= 0; i--)
            {
                if (!seenOnDisk.ContainsKey(_allNotes[i].Id))
                {
                    _notesById.Remove(_allNotes[i].Id);
                    _allNotes.RemoveAt(i);
                    changes++;
                }
            }

            if (changes > 0 || !File.Exists(_indexPath))
            {
                CompactIndex();
            }
            return changes;
        }

        public void CompactIndex()
        {
            lock (_walLock)
            {
                string tmp = _indexPath + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var bw = new BinaryWriter(fs, Utf8NoBom))
                {
                    bw.Write(IndexMagic);
                    bw.Write(IndexVersion);
                    bw.Write(_allNotes.Count);

                    for (int i = 0; i < _allNotes.Count; i++)
                    {
                        WriteMetaRecord(bw, _allNotes[i]);
                    }
                    bw.Flush();
                }

                CloseWalStream();
                ReplaceFile(tmp, _indexPath);

                if (File.Exists(_walPath))
                {
                    using (var fs = new FileStream(_walPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        fs.SetLength(0);
                    }
                }
                _walRecordsSinceCompact = 0;
            }
        }

        public static void ExtractMeta(string content, out string title, out string preview)
        {
            string unusedTags;
            ExtractMeta(content, out title, out preview, out unusedTags);
        }

        public static void ExtractMeta(string content, out string title, out string preview, out string tagsCsv)
        {
            if (string.IsNullOrEmpty(content))
            {
                title = "Untitled Note";
                preview = string.Empty;
                tagsCsv = string.Empty;
                return;
            }

            int len = Math.Min(content.Length, 1024);
            int pos = 0;
            string firstLine = null;
            var previewSb = new StringBuilder(140);

            while (pos < len)
            {
                int lineEnd = pos;
                while (lineEnd < len && content[lineEnd] != '\n' && content[lineEnd] != '\r')
                    lineEnd++;

                string rawLine = content.Substring(pos, lineEnd - pos).Trim();
                if (rawLine.Length > 0)
                {
                    if (firstLine == null)
                    {
                        int h = 0;
                        while (h < rawLine.Length && rawLine[h] == '#') h++;
                        if (h > 0 && h < rawLine.Length && rawLine[h] == ' ')
                            rawLine = rawLine.Substring(h + 1).Trim();
                        firstLine = rawLine.Length > 80 ? rawLine.Substring(0, 80) : rawLine;
                    }
                    else if (previewSb.Length < 120)
                    {
                        if (previewSb.Length > 0) previewSb.Append(' ');
                        int take = Math.Min(rawLine.Length, 120 - previewSb.Length);
                        previewSb.Append(rawLine, 0, take);
                        if (previewSb.Length >= 120) break;
                    }
                }

                pos = lineEnd;
                while (pos < len && (content[pos] == '\r' || content[pos] == '\n'))
                    pos++;
            }

            title = string.IsNullOrEmpty(firstLine) ? "Untitled Note" : firstLine;
            preview = previewSb.ToString();
            tagsCsv = ExtractTagsCsv(content);
        }

        public static string ExtractTagsCsv(string content)
        {
            if (string.IsNullOrEmpty(content)) return string.Empty;
            int scanLen = Math.Min(content.Length, 16384);
            Dictionary<string, bool> seen = null;
            var sb = new StringBuilder(64);
            for (int i = 0; i < scanLen; i++)
            {
                if (content[i] != '#') continue;
                if (i > 0 && !char.IsWhiteSpace(content[i - 1])) continue;
                int start = i + 1;
                if (start >= scanLen) break;

                bool hasLetter = false;
                int end = start;
                while (end < scanLen && end - start < 32)
                {
                    char c = content[end];
                    if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
                    {
                        hasLetter = true;
                        end++;
                    }
                    else if ((c >= '0' && c <= '9') || c == '_' || c == '-')
                    {
                        end++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (hasLetter && end > start)
                {
                    string tag = content.Substring(start, end - start).ToLowerInvariant();
                    if (seen == null) seen = new Dictionary<string, bool>(StringComparer.Ordinal);
                    if (!seen.ContainsKey(tag))
                    {
                        seen[tag] = true;
                        if (sb.Length > 0) sb.Append(',');
                        sb.Append(tag);
                        if (seen.Count >= 16) break;
                    }
                }
                i = end;
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            lock (_walLock)
            {
                CloseWalStream();
            }
        }

        private ulong AllocateNextId()
        {
            while (_notesById.ContainsKey(_nextId) || _nextId == 0)
                _nextId++;
            return _nextId++;
        }

        private void PutBodyCache(ulong id, string text)
        {
            LinkedListNode<BodyCacheEntry> existing;
            if (_bodyCacheMap.TryGetValue(id, out existing))
            {
                existing.Value.Text = text;
                _bodyCacheLru.Remove(existing);
                _bodyCacheLru.AddFirst(existing);
                return;
            }

            if (_bodyCacheMap.Count >= BodyCacheCapacity && _bodyCacheLru.Last != null)
            {
                LinkedListNode<BodyCacheEntry> last = _bodyCacheLru.Last;
                _bodyCacheLru.RemoveLast();
                _bodyCacheMap.Remove(last.Value.Id);
            }

            var node = new LinkedListNode<BodyCacheEntry>(new BodyCacheEntry { Id = id, Text = text });
            _bodyCacheLru.AddFirst(node);
            _bodyCacheMap[id] = node;
        }

        public void CompactIfWalDirty()
        {
            if (_walRecordsSinceCompact >= WalExitCompactThreshold)
            {
                CompactIndex();
            }
        }

        private void LoadIndexFile()
        {
            byte[] data = File.ReadAllBytes(_indexPath);
            if (data.Length < 16) return;

            ulong magic = BitConverter.ToUInt64(data, 0);
            int version = BitConverter.ToInt32(data, 8);
            int count = BitConverter.ToInt32(data, 12);
            if (magic != IndexMagic || (version != IndexVersion && version != 1) || count < 0)
                return;

            _allNotes.Capacity = Math.Max(_allNotes.Capacity, count);
            int pos = 16;
            int end = data.Length;
            for (int i = 0; i < count && pos < end; i++)
            {
                NoteMeta meta = ReadMetaFromBuffer(data, ref pos, end, version);
                if (meta == null) break;
                _notesById[meta.Id] = meta;
                _allNotes.Add(meta);
                if (meta.Id >= _nextId) _nextId = meta.Id + 1;
            }
        }

        private void ReplayWalFile()
        {
            byte[] data = File.ReadAllBytes(_walPath);
            if (data.Length == 0) return;

            int offset = 0;
            while (offset + 8 <= data.Length)
            {
                int payloadLen = BitConverter.ToInt32(data, offset);
                offset += 4;
                if (payloadLen <= 0 || offset + payloadLen + 4 > data.Length)
                    break;

                uint expectedCrc = BitConverter.ToUInt32(data, offset + payloadLen);
                uint actualCrc = ComputeFnv1a(data, offset, payloadLen);
                if (expectedCrc != actualCrc)
                    break;

                int pos = offset;
                int end = offset + payloadLen;
                if (pos < end)
                {
                    byte op = data[pos++];
                    if (op == OpUpsert)
                    {
                        NoteMeta meta = ReadMetaFromBuffer(data, ref pos, end, IndexVersion);
                        if (meta != null)
                        {
                            NoteMeta existing;
                            if (_notesById.TryGetValue(meta.Id, out existing))
                            {
                                existing.CreatedUtcTicks = meta.CreatedUtcTicks;
                                existing.UpdatedUtcTicks = meta.UpdatedUtcTicks;
                                existing.Flags = meta.Flags;
                                existing.ByteSize = meta.ByteSize;
                                existing.Title = meta.Title;
                                existing.Preview = meta.Preview;
                                existing.TagsCsv = meta.TagsCsv;
                            }
                            else
                            {
                                _notesById[meta.Id] = meta;
                                _allNotes.Add(meta);
                            }
                            if (meta.Id >= _nextId) _nextId = meta.Id + 1;
                        }
                    }
                    else if (op == OpPurge && pos + 8 <= end)
                    {
                        ulong id = BitConverter.ToUInt64(data, pos);
                        NoteMeta existing;
                        if (_notesById.TryGetValue(id, out existing))
                        {
                            _notesById.Remove(id);
                            _allNotes.Remove(existing);
                        }
                    }
                }

                offset += payloadLen + 4;
                _walRecordsSinceCompact++;
            }
        }

        private static NoteMeta ReadMetaFromBuffer(byte[] data, ref int pos, int end, int version)
        {
            if (pos + 34 > end) return null;
            var m = new NoteMeta();
            m.Id = BitConverter.ToUInt64(data, pos); pos += 8;
            m.CreatedUtcTicks = BitConverter.ToInt64(data, pos); pos += 8;
            m.UpdatedUtcTicks = BitConverter.ToInt64(data, pos); pos += 8;
            m.Flags = (NoteFlags)BitConverter.ToUInt32(data, pos); pos += 4;
            m.ByteSize = BitConverter.ToInt32(data, pos); pos += 4;
            ushort tLen = BitConverter.ToUInt16(data, pos); pos += 2;
            if (pos + tLen + 2 > end) return null;
            m.Title = tLen > 0 ? Utf8NoBom.GetString(data, pos, tLen) : "Untitled Note";
            pos += tLen;
            ushort pLen = BitConverter.ToUInt16(data, pos); pos += 2;
            if (pos + pLen > end) return null;
            m.Preview = pLen > 0 ? Utf8NoBom.GetString(data, pos, pLen) : string.Empty;
            pos += pLen;
            if (version >= 2 && pos + 2 <= end)
            {
                ushort tagLen = BitConverter.ToUInt16(data, pos); pos += 2;
                if (pos + tagLen > end) tagLen = (ushort)Math.Max(0, end - pos);
                m.TagsCsv = tagLen > 0 ? Utf8NoBom.GetString(data, pos, tagLen) : string.Empty;
                pos += tagLen;
            }
            else
            {
                m.TagsCsv = string.Empty;
            }
            return m;
        }

        private void AppendWalUpsert(NoteMeta meta)
        {
            lock (_walLock)
            {
                EnsureWalStream();
                using (var ms = new MemoryStream(192))
                using (var bw = new BinaryWriter(ms, Utf8NoBom))
                {
                    bw.Write(OpUpsert);
                    WriteMetaRecord(bw, meta);
                    bw.Flush();
                    WriteWalFrame(ms.GetBuffer(), (int)ms.Length);
                }
            }
        }

        private void AppendWalPurge(ulong id)
        {
            lock (_walLock)
            {
                EnsureWalStream();
                using (var ms = new MemoryStream(16))
                using (var bw = new BinaryWriter(ms, Utf8NoBom))
                {
                    bw.Write(OpPurge);
                    bw.Write(id);
                    bw.Flush();
                    WriteWalFrame(ms.GetBuffer(), (int)ms.Length);
                }
            }
        }

        private void WriteWalFrame(byte[] payload, int len)
        {
            uint crc = ComputeFnv1a(payload, 0, len);
            byte[] lenBytes = BitConverter.GetBytes(len);
            byte[] crcBytes = BitConverter.GetBytes(crc);
            _walStream.Write(lenBytes, 0, 4);
            _walStream.Write(payload, 0, len);
            _walStream.Write(crcBytes, 0, 4);
            _walStream.Flush();
            _walRecordsSinceCompact++;
        }

        private void MaybeCompactWal()
        {
            if (_walRecordsSinceCompact >= WalCompactThreshold)
            {
                CompactIndex();
            }
        }

        private void EnsureWalStream()
        {
            if (_walStream == null)
            {
                _walStream = new FileStream(_walPath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096);
            }
        }

        private void CloseWalStream()
        {
            if (_walStream != null)
            {
                _walStream.Dispose();
                _walStream = null;
            }
        }

        private static void WriteMetaRecord(BinaryWriter bw, NoteMeta m)
        {
            byte[] titleBytes = Utf8NoBom.GetBytes(m.Title ?? string.Empty);
            byte[] prevBytes = Utf8NoBom.GetBytes(m.Preview ?? string.Empty);
            byte[] tagsBytes = Utf8NoBom.GetBytes(m.TagsCsv ?? string.Empty);
            ushort tLen = (ushort)Math.Min(ushort.MaxValue, titleBytes.Length);
            ushort pLen = (ushort)Math.Min(ushort.MaxValue, prevBytes.Length);
            ushort tagLen = (ushort)Math.Min(ushort.MaxValue, tagsBytes.Length);

            bw.Write(m.Id);
            bw.Write(m.CreatedUtcTicks);
            bw.Write(m.UpdatedUtcTicks);
            bw.Write((uint)m.Flags);
            bw.Write(m.ByteSize);
            bw.Write(tLen);
            if (tLen > 0) bw.Write(titleBytes, 0, tLen);
            bw.Write(pLen);
            if (pLen > 0) bw.Write(prevBytes, 0, pLen);
            bw.Write(tagLen);
            if (tagLen > 0) bw.Write(tagsBytes, 0, tagLen);
        }

        private static NoteMeta ReadMetaRecord(BinaryReader br, int version)
        {
            var m = new NoteMeta();
            m.Id = br.ReadUInt64();
            m.CreatedUtcTicks = br.ReadInt64();
            m.UpdatedUtcTicks = br.ReadInt64();
            m.Flags = (NoteFlags)br.ReadUInt32();
            m.ByteSize = br.ReadInt32();
            ushort tLen = br.ReadUInt16();
            m.Title = tLen > 0 ? Utf8NoBom.GetString(br.ReadBytes(tLen)) : "Untitled Note";
            ushort pLen = br.ReadUInt16();
            m.Preview = pLen > 0 ? Utf8NoBom.GetString(br.ReadBytes(pLen)) : string.Empty;
            if (version >= 2 && br.BaseStream.Position + 2 <= br.BaseStream.Length)
            {
                ushort tagLen = br.ReadUInt16();
                m.TagsCsv = tagLen > 0 ? Utf8NoBom.GetString(br.ReadBytes(tagLen)) : string.Empty;
            }
            else
            {
                m.TagsCsv = string.Empty;
            }
            return m;
        }

        private static uint ComputeFnv1a(byte[] data, int offset, int count)
        {
            const uint offsetBasis = 2166136261u;
            const uint prime = 16777619u;
            uint hash = offsetBasis;
            int end = offset + count;
            for (int i = offset; i < end; i++)
            {
                hash ^= data[i];
                hash *= prime;
            }
            return hash;
        }

        private static string ReadHeadForMeta(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs, Utf8NoBom, true, 1024))
            {
                char[] buf = new char[1024];
                int read = sr.Read(buf, 0, buf.Length);
                return read > 0 ? new string(buf, 0, read) : string.Empty;
            }
        }

        private static bool FileContainsIgnoreCase(string path, string query, CancellationToken token)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 16384))
            using (var sr = new StreamReader(fs, Utf8NoBom, true, 16384))
            {
                string carry = string.Empty;
                char[] buf = new char[8192];
                int qLen = query.Length;
                int read;
                while ((read = sr.Read(buf, 0, buf.Length)) > 0)
                {
                    if (token.IsCancellationRequested) return false;
                    string chunk = carry.Length > 0 ? carry + new string(buf, 0, read) : new string(buf, 0, read);
                    if (chunk.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;

                    int keep = Math.Min(chunk.Length, qLen - 1);
                    carry = keep > 0 ? chunk.Substring(chunk.Length - keep) : string.Empty;
                }
            }
            return false;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);

        private static void ReplaceFile(string srcTmp, string dst)
        {
            if (MoveFileExW(srcTmp, dst, 0x1)) // MOVEFILE_REPLACE_EXISTING
                return;

            if (File.Exists(dst))
            {
                File.Delete(dst);
            }
            File.Move(srcTmp, dst);
        }

        private static int Clamp(int val, int min, int max)
        {
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }
    }
}
