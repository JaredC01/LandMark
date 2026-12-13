namespace LandMark.Platform;

/// <summary>
/// The "Name · Active" bubble swap waiting for a client's next focus (see
/// <see cref="IWindowPlatform.ShowOverlayWithFocus"/>). Each platform takes it in the same step as it focuses
/// that client. A newer swap replaces one that hasn't been taken. Safe to use from any thread.
/// </summary>
public sealed class OverlaySwap
{
    private readonly object _lock = new();
    private (nint Client, nint Show, nint[] Hide)? _next;

    public void Set(nint client, nint show, IReadOnlyList<nint> hide)
    {
        lock (_lock) _next = (client, show, hide.ToArray());
    }

    /// <summary>Takes the swap waiting for <paramref name="client"/>; false if there's none for it.</summary>
    public bool TryTake(nint client, out nint show, out nint[] hide)
    {
        lock (_lock)
        {
            if (_next is { } s && s.Client == client)
            {
                _next = null;
                (show, hide) = (s.Show, s.Hide);
                return true;
            }
        }
        (show, hide) = (0, Array.Empty<nint>());
        return false;
    }

    /// <summary>Takes the swap waiting for <paramref name="client"/> and applies it with <paramref name="setShown"/>: others hidden, then the bubble shown.</summary>
    public void Apply(nint client, Action<nint, bool> setShown)
    {
        if (!TryTake(client, out var show, out var hide)) return;
        foreach (var o in hide) setShown(o, false);
        setShown(show, true);
    }
}
