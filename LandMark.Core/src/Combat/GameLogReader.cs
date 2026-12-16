using System.Text;

namespace LandMark.Combat;

/// <summary>
/// Follows EVE's game logs: one file per character session in Documents/EVE/logs/Gamelogs, named
/// yyyyMMdd_HHmmss_&lt;id&gt;.txt (EVE time, UTC), with the character in the header ("Listener: Name").
/// Only each character's newest file is followed. All file access happens on one background thread. Files already there when reading starts are read from
/// their end, so old fights don't light anything up. Reading only; the files are opened shared.
/// </summary>
public sealed class GameLogReader
{
    private sealed class Tail
    {
        public required string Path;
        public required string Character;
        public long Position;
    }

    // Owned by the worker thread only.
    private readonly Dictionary<string, string?> _listeners = new(StringComparer.OrdinalIgnoreCase); // path → character (null: not a character log)
    private readonly Dictionary<string, Tail> _current = new(StringComparer.OrdinalIgnoreCase);      // character → newest file
    private DateTime _nextScan;
    private bool _firstScan = true;
    private int _workerGeneration = -1;

    // Shared with the UI thread, under _gate.
    private readonly object _gate = new();
    private readonly List<(string Character, string Line)> _pending = new();
    private string[] _characters = [];
    private int _generation;
    private Thread? _worker;
    private long _lastAskTicks;
    private volatile int _folderState; // 0 not checked yet, 1 found, 2 missing

    /// <summary>Reading stops this long after the last <see cref="ReadNew"/> (alerts turned off).</summary>
    private static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(2);

    public GameLogReader(string folder) => Folder = FolderOverride ?? folder;

    public string Folder { get; }

    /// <summary>Characters whose logs are being followed.</summary>
    public IReadOnlyCollection<string> Characters { get { lock (_gate) return _characters; } }

    /// <summary>
    /// Whether the folder was there at the worker's last look (true until it has looked). Never touches the disk:
    /// on a Mac the first look at Documents waits until the user answers macOS's access prompt.
    /// </summary>
    public bool FolderExists => _folderState != 2;

    /// <summary>Used instead of the real game log folder (the developer demo mode points it at an empty folder).</summary>
    public static string? FolderOverride { get; set; }

    /// <summary>EVE's game log folder inside a Documents folder: Documents/EVE/logs/Gamelogs.</summary>
    public static string InDocuments(string documents) => Path.Combine(documents, "EVE", "logs", "Gamelogs");

    /// <summary>Forgets everything (turning alerts off and on starts again from the ends of the files).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _generation++;
            _pending.Clear();
            _characters = [];
        }
    }

    /// <summary>
    /// New complete lines since the last call, with the character they belong to. The files are read on a
    /// background thread, so this never waits on the disk (or on a macOS privacy prompt); lines show up here
    /// within about a quarter second of being written.
    /// </summary>
    public List<(string Character, string Line)> ReadNew()
    {
        Interlocked.Exchange(ref _lastAskTicks, DateTime.UtcNow.Ticks);
        lock (_gate)
        {
            if (_worker == null)
            {
                _worker = new Thread(Work) { IsBackground = true, Name = "LandMark game logs" };
                _worker.Start();
            }
            var lines = new List<(string, string)>(_pending);
            _pending.Clear();
            return lines;
        }
    }

    private void Work()
    {
        while (true)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (now - new DateTime(Interlocked.Read(ref _lastAskTicks), DateTimeKind.Utc) > IdleAfter)
                {
                    Thread.Sleep(250);
                    continue;
                }
                int gen;
                lock (_gate) gen = _generation;
                if (gen != _workerGeneration)
                {
                    _listeners.Clear();
                    _current.Clear();
                    _firstScan = true;
                    _nextScan = default;
                    _workerGeneration = gen;
                }
                if (now >= _nextScan)
                {
                    _nextScan = now.AddSeconds(2);
                    Scan(now);
                }
                var lines = new List<(string, string)>();
                foreach (var t in _current.Values) Read(t, lines);
                lock (_gate)
                {
                    if (gen == _generation)
                    {
                        _pending.AddRange(lines);
                        _characters = _current.Keys.ToArray();
                    }
                }
            }
            catch (Exception ex) { Log.Write(ex); }
            Thread.Sleep(250);
        }
    }

    private void Scan(DateTime now)
    {
        bool exists;
        try { exists = Directory.Exists(Folder); } catch { exists = false; }
        _folderState = exists ? 1 : 2;
        if (!exists) return;
        // Today's and yesterday's files (EVE names them by UTC date), newest name last.
        var names = new List<string>();
        foreach (var day in new[] { now.AddDays(-1), now })
        {
            try { names.AddRange(Directory.EnumerateFiles(Folder, $"{day:yyyyMMdd}_*.txt")); }
            catch (Exception ex) { Log.Write($"Combat alerts: can't read {Folder}: {ex.Message}"); return; }
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        foreach (var path in names)
        {
            if (!_listeners.TryGetValue(path, out var who))
            {
                who = ReadListener(path);
                if (who == null && IsYoung(path, now)) continue; // header may not be written yet: try again next scan
                _listeners[path] = who;
            }
            if (who == null) continue;
            if (_current.TryGetValue(who, out var cur) && string.Compare(cur.Path, path, StringComparison.OrdinalIgnoreCase) >= 0) continue;
            // A newer session for this character. Files seen on the first scan start at their end; a new
            // session's file starts at its beginning (its backlog is only the session start).
            long start = _firstScan ? Length(path) : 0;
            _current[who] = new Tail { Path = path, Character = who, Position = start };
            Log.Write($"Combat alerts: following {Path.GetFileName(path)} for {who}.");
        }
        _firstScan = false;
    }

    private static bool IsYoung(string path, DateTime now)
    {
        try { return now - File.GetLastWriteTimeUtc(path) < TimeSpan.FromMinutes(2); } catch { return false; }
    }

    private static long Length(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static string? ReadListener(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            for (int i = 0; i < 8 && sr.ReadLine() is { } line; i++)
                if (GameLogParser.Listener(line) is { Length: > 0 } who) return who;
        }
        catch { }
        return null;
    }

    private static void Read(Tail t, List<(string, string)> lines)
    {
        try
        {
            using var fs = new FileStream(t.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < t.Position) t.Position = 0; // replaced or truncated
            if (fs.Length == t.Position) return;
            fs.Seek(t.Position, SeekOrigin.Begin);
            var buf = new byte[Math.Min(fs.Length - t.Position, 4 << 20)];
            int n = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
            if (n <= 0) return;
            // Take complete lines only; a line still being written is read next time.
            int last = Array.LastIndexOf(buf, (byte)'\n', n - 1);
            if (last < 0) return;
            t.Position += last + 1;
            var text = Encoding.UTF8.GetString(buf, 0, last);
            foreach (var line in text.Split('\n'))
            {
                var l = line.TrimEnd('\r');
                if (l.Length > 0) lines.Add((t.Character, l));
            }
        }
        catch { }
    }
}
