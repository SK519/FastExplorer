using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace FastExplorer.Helpers
{
    public static class StartupProfiler
    {
        private static readonly long _startTs = Stopwatch.GetTimestamp();
        private static readonly object _lock = new();
        private static readonly List<(string Stage, double ElapsedMs)> _marks = new(16);
        private static int _flushed;

        public static bool IsEnabled { get; private set; }

        public static void Initialize(string[]? args)
        {
            bool enabled = string.Equals(Environment.GetEnvironmentVariable("FASTEXPLORER_PROFILE_STARTUP"), "1", StringComparison.Ordinal);
            if (!enabled && args != null)
            {
                foreach (var arg in args)
                {
                    if (!string.IsNullOrWhiteSpace(arg) &&
                        arg.Trim('"', '\'', ' ').Equals("--profile-startup", StringComparison.OrdinalIgnoreCase))
                    {
                        enabled = true;
                        break;
                    }
                }
            }

            IsEnabled = enabled;
            if (!enabled) return;

            lock (_lock)
            {
                _marks.Clear();
                _marks.Add(("Process.Main", 0.0));
            }
        }

        public static void Mark(string stage)
        {
            if (!IsEnabled) return;
            double ms = Stopwatch.GetElapsedTime(_startTs).TotalMilliseconds;
            lock (_lock)
            {
                _marks.Add((stage, ms));
            }
        }

        public static void FlushToLog()
        {
            if (!IsEnabled) return;
            if (System.Threading.Interlocked.Exchange(ref _flushed, 1) != 0) return;

            List<(string Stage, double ElapsedMs)> snapshot;
            lock (_lock)
            {
                snapshot = new List<(string Stage, double ElapsedMs)>(_marks);
            }

            var sb = new StringBuilder();
            sb.AppendLine($"=== FastExplorer Startup Profile ({DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}) ===");
            double prev = 0.0;
            foreach (var (stage, elapsed) in snapshot)
            {
                double delta = elapsed - prev;
                sb.AppendLine($"  {elapsed,8:F2} ms (+{delta,7:F2} ms)  {stage}");
                prev = elapsed;
            }
            sb.AppendLine();

            string text = sb.ToString();
            Debug.WriteLine(text);

            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FastExplorer");
                Directory.CreateDirectory(dir);
                string logPath = Path.Combine(dir, "startup-profile.log");
                File.AppendAllText(logPath, text, Encoding.UTF8);
            }
            catch
            {
                // ignored
            }
        }
    }
}
