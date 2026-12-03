using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FlashNote
{
    internal static class Program
    {
        private static readonly IntPtr DpiAwarenessPerMonitorV2 = new IntPtr(-4);

        [STAThread]
        private static int Main(string[] args)
        {
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                Win32.SetProcessDpiAwarenessContext(DpiAwarenessPerMonitorV2);
            }
            catch
            {
                // Ignore on older Windows versions
            }

            string customDataDir = null;
            bool startNew = false;
            bool startMinimized = false;
            bool benchExit = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--data" && i + 1 < args.Length)
                {
                    customDataDir = args[++i];
                }
                else if (a == "--new")
                {
                    startNew = true;
                }
                else if (a == "--minimized")
                {
                    startMinimized = true;
                }
                else if (a == "--bench-exit")
                {
                    benchExit = true;
                }
            }

            string dataDir = !string.IsNullOrEmpty(customDataDir)
                ? customDataDir
                : NoteStore.ResolveDefaultDataDir();

            string mutexName = "Local\\FlashNote_" + ComputeMutexHash(dataDir);
            bool createdNew;
            using (var mutex = new Mutex(true, mutexName, out createdNew))
            {
                if (!createdNew && !benchExit && string.IsNullOrEmpty(customDataDir))
                {
                    // Instant wake of already-running instance (< 2ms)
                    IntPtr existing = Win32.FindWindowW(MainWindow.WindowClassName, null);
                    if (existing != IntPtr.Zero)
                    {
                        Win32.AllowSetForegroundWindow(-1);
                        Win32.SendMessageW(existing, Win32.WM_APP_WAKE, (IntPtr)(startNew ? 1 : 0), IntPtr.Zero);
                        return 0;
                    }
                }

                using (var store = new NoteStore(dataDir))
                {
                    store.Initialize();
                    AppSettings settings = store.LoadSettings();

                    using (var window = new MainWindow(store, settings, sw))
                    {
                        if (!window.Create(startNew, startMinimized))
                            return 1;

                        if (benchExit)
                        {
                            // For automated cold-start timing verification
                            sw.Stop();
                            Console.WriteLine(sw.Elapsed.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture));
                            return 0;
                        }

                        return window.RunMessageLoop();
                    }
                }
            }
        }

        private static string ComputeMutexHash(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes((text ?? string.Empty).ToLowerInvariant());
            uint hash = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= 16777619u;
            }
            return hash.ToString("x8", CultureInfo.InvariantCulture);
        }
    }
}
