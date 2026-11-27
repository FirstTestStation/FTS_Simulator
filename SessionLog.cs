using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace FTS_Simulator
{
    /// <summary>
    /// Text log of one simulator session, like the OpenTAP log of a test plan run:
    /// one file per session (Logs\FTS_Simulator-yyyy-MM-dd_HH-mm-ss.txt next to the executable, or under
    /// %LOCALAPPDATA%\FTS_Simulator\Logs when that folder is read-only), one line per RX / TX / SYS / ERR
    /// entry with the time to the millisecond, the instrument, the direction and the text.
    ///
    /// The lines are queued and written by a background thread, so the serial worker threads that report
    /// the traffic are never slowed down by the disk. The file is flushed whenever the queue runs empty
    /// (at most a few lines are lost if the application is killed) and can be opened while it is written.
    /// Long texts (for example a CURVE? answer of several kB) are cut to MaxTextChars with their full length noted.
    /// </summary>
    public sealed class SessionLog : IDisposable
    {
        private const int MaxTextChars = 300;
        private const int QueueCapacity = 50000;     // beyond this (disk stalled) new lines are dropped, never blocking

        /// <summary>The file is closed once no SCPI command (RX) has been received for this long, after a
        /// "Log file closed" line; it is reopened (appended to) by the next line. Same delay as the Telecom / Analog read-outs.</summary>
        private static readonly TimeSpan IdleCloseAfter = TimeSpan.FromSeconds(10);

        // Queued by StartNewFile(): the writer thread closes the current file and opens a new one when it reaches it,
        // so every line queued before the marker stays in the old file and every line after it goes to the new one.
        private const string NewFileMarker = "\u0001NEW_FILE";

        private readonly BlockingCollection<string> _queue = new(QueueCapacity);
        private readonly string _title;
        private readonly int _keepFiles;
        private readonly Thread _writer;
        private StreamWriter? _file;                 // used by the writer thread only; null while the file is closed (idle)
        private long _lastRxTicks;                   // UTC ticks of the last RX line (0 = none yet)

        public string FilePath { get; private set; }
        public string Folder { get; }

        private SessionLog(string folder, string path, StreamWriter file, string title, int keepFiles)
        {
            Folder = folder;
            FilePath = path;
            _file = file;
            _title = title;
            _keepFiles = keepFiles;

            WriteHeader(file);

            _writer = new Thread(WriterLoop) { IsBackground = true, Name = "SessionLog writer" };
            _writer.Start();
        }

        /// <summary>Creates the session file, or returns null if no folder is writable (the simulator then runs without a file).</summary>
        public static SessionLog? TryCreate(string title, int keepFiles = 20)
        {
            foreach (string folder in CandidateFolders())
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    string path = Path.Combine(folder, $"FTS_Simulator-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
                    var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                    var file = new StreamWriter(stream, new UTF8Encoding(false));
                    Prune(folder, keepFiles);
                    return new SessionLog(folder, path, file, title, keepFiles);
                }
                catch (Exception)
                {
                    // read-only folder, disk error ...: try the next location
                }
            }
            return null;
        }

        private static IEnumerable<string> CandidateFolders()
        {
            yield return Path.Combine(AppContext.BaseDirectory, "Logs");
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FTS_Simulator", "Logs");
        }

        // Keeps the newest keepFiles session files (the one just created included).
        private static void Prune(string folder, int keepFiles)
        {
            try
            {
                foreach (var old in new DirectoryInfo(folder).GetFiles("FTS_Simulator-*.txt")
                             .OrderByDescending(f => f.CreationTimeUtc).Skip(Math.Max(1, keepFiles)))
                {
                    try { old.Delete(); } catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        private void WriteHeader(StreamWriter file)
        {
            file.WriteLine($"# {_title}");
            file.WriteLine($"# Session started {DateTime.Now:yyyy-MM-dd HH:mm:ss} on {Environment.MachineName}");
            file.WriteLine("# Time          Instrument     Dir  Text   (RX = command received, TX = response sent; the time is the end of the exchange)");
            file.Flush();
        }

        /// <summary>Closes the current log file and starts a new one in the same folder (Clear log button).
        /// Safe to call from any thread; never blocks. FilePath changes once the writer thread has switched.</summary>
        public void StartNewFile()
        {
            try { _queue.TryAdd(NewFileMarker); }
            catch (InvalidOperationException) { }    // completed while we were adding: session is closing
        }

        // Runs on the writer thread only.
        private void SwitchFile()
        {
            try
            {
                if (_file != null)
                {
                    _file.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  {"SessionLog",-14} SYS Log file closed (Clear log), a new log file follows");
                    _file.Flush();
                    _file.Dispose();
                    _file = null;
                }

                string stamp = $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";
                string path = Path.Combine(Folder, $"FTS_Simulator-{stamp}.txt");
                for (int i = 2; File.Exists(path); i++)      // several clicks within the same second
                    path = Path.Combine(Folder, $"FTS_Simulator-{stamp}_{i}.txt");

                var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                var file = new StreamWriter(stream, new UTF8Encoding(false));
                WriteHeader(file);
                _file = file;
                FilePath = path;
                Volatile.Write(ref _lastRxTicks, 0);         // idle-close again only after the first RX of the new file
                Prune(Folder, _keepFiles);
            }
            catch (Exception)
            {
                _file = null;                                // the next line reopens FilePath (the previous file) by append
            }
        }

        /// <summary>Queues one line. Safe to call from any thread; never blocks.</summary>
        public void Write(DateTime time, string instrument, string direction, string text)
        {
            if (_queue.IsAddingCompleted) return;

            if (direction == "RX") Volatile.Write(ref _lastRxTicks, DateTime.UtcNow.Ticks);

            string t = (text ?? "").Replace('\r', ' ').Replace('\n', ' ');
            if (t.Length > MaxTextChars)
                t = t.Substring(0, MaxTextChars) + $" … [{text!.Length} chars]";

            try { _queue.TryAdd($"{time:HH:mm:ss.fff}  {instrument,-14} {direction,-3} {t}"); }
            catch (InvalidOperationException) { }    // completed while we were adding: session is closing
        }

        private void WriterLoop()
        {
            try
            {
                while (!_queue.IsCompleted)
                {
                    if (!_queue.TryTake(out string? line, 1000))
                    {
                        CloseIfIdle();                    // nothing to write for a second: has the master gone silent?
                        continue;
                    }

                    if (line == NewFileMarker) { SwitchFile(); continue; }

                    if (_file == null && !Reopen()) continue;   // the file could not be reopened: this line is lost
                    _file!.WriteLine(line);
                    if (_queue.Count == 0) _file.Flush();
                }
            }
            catch (Exception)
            {
                // disk full / file removed: the simulator keeps running without its log
            }
            finally
            {
                try { _file?.Flush(); } catch (Exception) { }
            }
        }

        // No SCPI command for IdleCloseAfter: write the "closed" line, then close the file. Only after a first RX line,
        // so a simulator that has not been used yet keeps its file open.
        private void CloseIfIdle()
        {
            long last = Volatile.Read(ref _lastRxTicks);
            if (_file == null || last == 0 || DateTime.UtcNow.Ticks - last < IdleCloseAfter.Ticks) return;

            try
            {
                _file.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  {"SessionLog",-14} SYS Log file closed (no SCPI command received for {IdleCloseAfter.TotalSeconds:0} s)");
                _file.Flush();
                _file.Dispose();
            }
            catch (Exception) { }
            _file = null;
        }

        // A line arrived while the file is closed: append to the same session file again.
        private bool Reopen()
        {
            try
            {
                var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _file = new StreamWriter(stream, new UTF8Encoding(false));
                _file.WriteLine($"# Log file reopened {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                Volatile.Write(ref _lastRxTicks, DateTime.UtcNow.Ticks);   // a line just arrived: counts as activity
                return true;
            }
            catch (Exception)
            {
                _file = null;
                return false;
            }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _writer.Join(2000);
            try { _file?.Dispose(); } catch (Exception) { }
        }
    }
}