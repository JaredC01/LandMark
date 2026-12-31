namespace LandMark.Platform;

/// <summary>
/// After a press, whether the window that has the keyboard got it from LandMark or the system, or because the user went
/// there: LandMark may take it from the first, never from the second. Every rule for that is here, without a window in
/// it, so checks can play any order of events. Times are in ms, from any one clock. Used by one thread.
/// </summary>
/// <param name="before">Clients of presses that newer ones overtook, also those beside the focused one.</param>
/// <param name="coming">Those of them that were being brought back: they may still come up. The owner keeps both sets.</param>
public sealed class FocusWatch(IReadOnlySet<nint> before, IReadOnlySet<nint> coming)
{
    /// <summary>How long after it came up a client can still get the keyboard without the user. Nobody clicks on it this soon.</summary>
    public const int ByItselfMs = 150;

    /// <summary>In front for this long, a window isn't there in passing.</summary>
    public const int StaysMs = 20;

    private readonly HashSet<nint> _back = [];
    private readonly Dictionary<nint, long> _upAt = new();   // over presses: a new one doesn't make a client that's up any newer
    private nint _target, _from, _held, _candidate, _last;
    private long _candidateAt, _lastAt;
    private bool _fromLeft, _picked;

    /// <summary>The clients this press brings back.</summary>
    public IReadOnlySet<nint> Back => _back;

    /// <summary>A new press: the client to give focus, and the window in front at that moment.</summary>
    public void Press(nint target, nint from)
    {
        foreach (var w in _upAt.Keys.Where(w => !coming.Contains(w)).ToList()) _upAt.Remove(w);
        _back.Clear();
        (_target, _from, _held, _candidate, _last) = (target, from, 0, 0, 0);
        _fromLeft = _picked = false;
    }

    /// <summary>This press is about to ask a client to come back. False if it did already.</summary>
    public bool BringBack(nint window)
    {
        if (!_back.Add(window)) return false;
        _upAt.Remove(window);
        return true;
    }

    /// <summary>To be called often: notes when each client on its way back came up.</summary>
    public void Look(Func<nint, bool> isMinimized, long now)
    {
        foreach (var w in _back.Union(coming))
            if (isMinimized(w)) _upAt.Remove(w);
            else _upAt.TryAdd(w, now);
    }

    /// <summary>The window the user went to, or 0 if the one with the keyboard now got it otherwise.</summary>
    /// <param name="given">LandMark gave it focus for an earlier press, or hid it, so short ago that this can still be arriving.</param>
    /// <param name="systemPicks">The window that was in front is hidden or gone, so the system picks another by itself.</param>
    public nint User(nint window, bool given, bool systemPicks, long now)
    {
        if (window != 0 && window != _last) (_last, _lastAt) = (window, now);
        else if (window != 0 && window != _from && now - _lastAt >= StaysMs) _fromLeft = true;
        if (Expected(window, given, now))
        {
            _candidate = 0;   // another one didn't stay
            return 0;
        }
        if (_picked || !(window == _candidate || systemPicks)) return window;
        // Only once it stays: on the way there, others can be in front in passing.
        if (window != _candidate) (_candidate, _candidateAt) = (window, now);
        else if (now - _candidateAt >= StaysMs) (_picked, _held) = (true, window);
        return 0;
    }

    private bool Expected(nint window, bool given, long now)
    {
        if (window == 0) return true;   // in between
        if (window == _target)
        {
            _held = 0;
            return true;
        }
        if (window == _held) return true;   // for as long as it keeps it
        _held = 0;
        if (window == _from && !_fromLeft) return true;
        if (_back.Contains(window) || coming.Contains(window)) return ByItself(window, now);
        if (window == _from) return false;   // something else was in front since: the user went back
        // The client of an overtaken press. Not one beside it that was up already: LandMark never gives that one focus.
        if (given && before.Contains(window)) _held = window;
        return given;
    }

    /// <summary>Whether a client on its way back got the keyboard as it came up. That holds for as long as it keeps it.</summary>
    public bool ByItself(nint window, long now)
    {
        if (window == _held) return true;
        bool byItself = !_upAt.TryGetValue(window, out var up) || now - up < ByItselfMs;
        _held = byItself ? window : 0;
        return byItself;
    }

    /// <summary>The client it's meant for has the keyboard.</summary>
    public void Arrived() => _held = 0;
}
