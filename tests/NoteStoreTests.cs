using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using FlashNote;

internal static class NoteStoreTests
{
    private static int _passed;

    private static int Main()
    {
        string root = Path.Combine(Path.GetTempPath(), "FlashNoteTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            TestCreateUpdateUnicodeAndCache(Path.Combine(root, "t1"));
            TestPinSortTrashRestoreAndPurge(Path.Combine(root, "t2"));
            TestWalCompactionAndTornWriteRecovery(Path.Combine(root, "t3"));
            TestExternalReconcileAndSearch(Path.Combine(root, "t4"));
            TestTagsAndDailyNote(Path.Combine(root, "t6"));
            TestTenThousandNotesPerformance(Path.Combine(root, "t5"));

            Console.WriteLine("ALL_TESTS_PASSED=" + _passed);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("TEST_FAILED: " + ex);
            return 1;
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("Assertion failed: " + msg);
        _passed++;
    }

    private static void TestCreateUpdateUnicodeAndCache(string dir)
    {
        using (var store = new NoteStore(dir))
        {
            store.Initialize();
            Assert(store.TotalNoteCount == 0, "Empty store starts with 0 notes");

            NoteMeta n1 = store.CreateNote("# Shopping List \u26A1\nDoodh, Chai, Bread\nNamaste duniya!");
            Assert(n1.Title == "Shopping List \u26A1", "Title strips markdown # and trims");
            Assert(n1.Preview.Contains("Doodh, Chai, Bread"), "Preview captures body");
            Assert(File.Exists(store.GetNoteFilePath(n1.Id)), "Markdown file created on disk");

            store.UpdateNoteContent(n1.Id, "Updated Title\nLine two content\nLine three");
            Assert(store.GetMeta(n1.Id).Title == "Updated Title", "Title updates on edit");
            Assert(store.LoadBody(n1.Id).Contains("Line three"), "Body readable from cache");
        }

        // Reopen cleanly from disk
        using (var store2 = new NoteStore(dir))
        {
            store2.Initialize();
            Assert(store2.TotalNoteCount == 1, "Reopen loads 1 note from WAL");
            List<NoteMeta> list = store2.Query(ViewFilter.All, SortOrder.UpdatedDesc, null);
            Assert(list.Count == 1 && list[0].Title == "Updated Title", "Reopened title matches");
            Assert(store2.LoadBody(list[0].Id).Contains("Line three"), "Reopened body loads from disk");
        }
    }

    private static void TestPinSortTrashRestoreAndPurge(string dir)
    {
        using (var store = new NoteStore(dir))
        {
            store.Initialize();
            NoteMeta a = store.CreateNote("Alpha note\nfirst");
            Thread.Sleep(5);
            NoteMeta b = store.CreateNote("Beta note\nsecond");
            Thread.Sleep(5);
            NoteMeta c = store.CreateNote("Gamma note\nthird");

            store.SetPinned(a.Id, true);

            List<NoteMeta> all = store.Query(ViewFilter.All, SortOrder.UpdatedDesc, null);
            Assert(all.Count == 3, "Three active notes");
            Assert(all[0].Id == a.Id, "Pinned note sorts first regardless of timestamp");
            Assert(all[1].Id == c.Id, "Newest unpinned note sorts second");

            List<NoteMeta> pinnedOnly = store.Query(ViewFilter.Pinned, SortOrder.UpdatedDesc, null);
            Assert(pinnedOnly.Count == 1 && pinnedOnly[0].Id == a.Id, "Pinned filter returns only pinned");

            store.SetTrashed(a.Id, true);
            Assert(store.Query(ViewFilter.All, SortOrder.UpdatedDesc, null).Count == 2, "Trashed note hidden from All");
            Assert(store.Query(ViewFilter.Trash, SortOrder.UpdatedDesc, null).Count == 1, "Trashed note visible in Trash");

            store.SetTrashed(a.Id, false);
            Assert(store.Query(ViewFilter.All, SortOrder.UpdatedDesc, null).Count == 3, "Restored note back in All");

            store.SetTrashed(b.Id, true);
            store.EmptyTrash();
            Assert(store.TotalNoteCount == 2, "EmptyTrash purges trashed notes");
            Assert(!File.Exists(store.GetNoteFilePath(b.Id)), "Purged note file removed from disk");
        }
    }

    private static void TestWalCompactionAndTornWriteRecovery(string dir)
    {
        using (var store = new NoteStore(dir))
        {
            store.Initialize();
            for (int i = 0; i < 256; i++)
            {
                store.CreateNote("Batch Note " + i + "\nBody text " + i);
            }
            string walPath = Path.Combine(dir, "index.wal");
            string idxPath = Path.Combine(dir, "index.bin");
            Assert(File.Exists(idxPath), "Compacted index.bin exists after 256 WAL writes");
            Assert(new FileInfo(walPath).Length == 0, "index.wal truncated right at compaction threshold");

            for (int i = 256; i < 270; i++)
            {
                store.CreateNote("Batch Note " + i + "\nBody text " + i);
            }
            Assert(new FileInfo(walPath).Length > 0, "Subsequent writes append to fresh WAL");

            NoteMeta afterCompact = store.CreateNote("After Compact\nFresh WAL entry");
            Assert(afterCompact.Id > 0, "Created note after compaction");
        }

        // Append torn/corrupt bytes to tail of WAL
        string wal = Path.Combine(dir, "index.wal");
        using (var fs = new FileStream(wal, FileMode.Append, FileAccess.Write))
        {
            byte[] garbage = new byte[] { 0x40, 0x00, 0x00, 0x00, 0x01, 0xFF, 0x12, 0x34, 0x56 };
            fs.Write(garbage, 0, garbage.Length);
        }

        using (var store2 = new NoteStore(dir))
        {
            store2.Initialize();
            Assert(store2.TotalNoteCount == 271, "Torn WAL tail ignored cleanly without losing any valid note");
        }
    }

    private static void TestExternalReconcileAndSearch(string dir)
    {
        using (var store = new NoteStore(dir))
        {
            store.Initialize();
            string padding = new string('x', 2500);
            NoteMeta deep = store.CreateNote("Meeting Notes\nAgenda items\n" + padding + "\nSecretToken999 inside deep body");
            store.CreateNote("Fast Launch Ideas\nKeep startup under 200ms");

            // External .md file dropped into notes/
            File.WriteAllText(Path.Combine(store.NotesDir, "external_note.md"), "External Note\nDropped manually", new UTF8Encoding(false));
            int changed = store.ReconcileDiskFiles();
            Assert(changed >= 1, "External .md adopted by reconcile");
            Assert(store.TotalNoteCount == 3, "Total count updated to 3 after external adoption");

            List<NoteMeta> tier1 = store.Query(ViewFilter.All, SortOrder.UpdatedDesc, "Fast Launch");
            Assert(tier1.Count == 1, "Tier 1 search matches title/preview");

            List<NoteMeta> tier1Miss = store.Query(ViewFilter.All, SortOrder.UpdatedDesc, "SecretToken999");
            Assert(tier1Miss.Count == 0, "Deep token beyond preview is deferred to Tier 2");

            List<NoteMeta> tier2 = store.SearchFullBodies(ViewFilter.All, "SecretToken999", new Dictionary<ulong, bool>(), CancellationToken.None);
            Assert(tier2.Count == 1 && tier2[0].Id == deep.Id, "Tier 2 search finds deep body match");
        }
    }

    private static void TestTagsAndDailyNote(string dir)
    {
        using (var store = new NoteStore(dir))
        {
            store.Initialize();
            NoteMeta t1 = store.CreateNote("# Work Sprint\nFinish #backend and #api-v2 tasks #todo\nIgnore #123 numeric");
            NoteMeta t2 = store.CreateNote("Home List\nBuy milk #todo");
            Assert(NoteStore.NoteHasTag(t1, "backend") && NoteStore.NoteHasTag(t1, "todo"), "Extracted #backend and #todo tags");
            Assert(!NoteStore.NoteHasTag(t1, "123"), "Numeric #123 ignored as tag");

            Dictionary<string, int> counts = store.GetTagCounts();
            Assert(counts["todo"] == 2 && counts["backend"] == 1, "Tag counts aggregated accurately");

            List<NoteMeta> todoNotes = store.Query(ViewFilter.All, SortOrder.UpdatedDesc, null, "todo");
            Assert(todoNotes.Count == 2, "Explicit tagFilter returns matching notes");

            List<NoteMeta> hashSearch = store.Query(ViewFilter.All, SortOrder.UpdatedDesc, "#backend", null);
            Assert(hashSearch.Count == 1 && hashSearch[0].Id == t1.Id, "Inline #tag search matches tag metadata");

            bool created1, created2;
            DateTime day = new DateTime(2026, 12, 3, 9, 30, 0);
            NoteMeta d1 = store.OpenOrCreateDailyNote(day, out created1);
            NoteMeta d2 = store.OpenOrCreateDailyNote(day, out created2);
            Assert(created1 && !created2 && d1.Id == d2.Id, "Daily note created once and reused on second call");

            var stickies = new List<StickyNoteState>
            {
                new StickyNoteState { NoteId = t1.Id, X = 120, Y = 140, Width = 280, Height = 240, TopMost = true, AccentIndex = 2 }
            };
            store.SaveStickyStates(stickies);
            List<StickyNoteState> loadedStickies = store.LoadStickyStates();
            Assert(loadedStickies.Count == 1 && loadedStickies[0].NoteId == t1.Id && loadedStickies[0].AccentIndex == 2, "Sticky states persisted and restored");
            store.SaveStickyStates(null);
            Assert(store.LoadStickyStates().Count == 0, "Clearing sticky states removes sticky.ini");
        }
    }

    private static void TestTenThousandNotesPerformance(string dir)
    {
        const int Count = 10000;
        ulong targetId;
        using (var store = new NoteStore(dir))
        {
            store.Initialize();
            for (int i = 0; i < Count; i++)
            {
                string title = (i == 7777) ? "Needle In Haystack #7777" : ("Note #" + i + " Daily Log");
                NoteMeta m = store.CreateNote(title + "\nQuick lightweight note body entry number " + i);
                if (i == 7777) targetId = m.Id;
            }
            store.CompactIndex();
        }

        // Measure cold load of 10,000-note index + Query + 1 note body read
        var sw = Stopwatch.StartNew();
        using (var coldStore = new NoteStore(dir))
        {
            coldStore.Initialize();
            List<NoteMeta> all = coldStore.Query(ViewFilter.All, SortOrder.UpdatedDesc, null);
            string body = coldStore.LoadBody(all[0].Id);
            sw.Stop();

            double coldMs = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine("BENCH_10K_INIT_MS=" + coldMs.ToString("0.00"));
            Assert(all.Count == Count, "Loaded all 10,000 notes");
            Assert(body.Length > 0, "Loaded active note body");
            Assert(coldMs < 1500.0, "10k init + query + body load well under budget");

            // Measure instant search across 10,000 notes
            sw.Restart();
            List<NoteMeta> hits = coldStore.Query(ViewFilter.All, SortOrder.UpdatedDesc, "Needle In Haystack");
            sw.Stop();
            double searchMs = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine("BENCH_10K_SEARCH_MS=" + searchMs.ToString("0.00"));
            Assert(hits.Count == 1, "Found exact match among 10k notes");
            Assert(searchMs < 100.0, "10k instant search well under budget");

            // Measure O(1) single-note save with 10,000 notes present
            sw.Restart();
            coldStore.UpdateNoteContent(hits[0].Id, "Needle In Haystack #7777\nUpdated cleanly in O(1)!");
            sw.Stop();
            double saveMs = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine("BENCH_10K_SAVE1_MS=" + saveMs.ToString("0.00"));

            sw.Restart();
            coldStore.UpdateNoteContent(hits[0].Id, "Needle In Haystack #7777\nUpdated cleanly in O(1) steady-state!");
            sw.Stop();
            double save2Ms = sw.Elapsed.TotalMilliseconds;
            Console.WriteLine("BENCH_10K_SAVE2_MS=" + save2Ms.ToString("0.00"));
            Assert(save2Ms < 50.0, "10k single-note steady-state WAL save under 50ms");
        }
    }
}
