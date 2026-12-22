namespace ExplorerPlus.App.Services;

public sealed class SpringState
{
    // physical pixels
    public const int Slack = 6;

    private readonly List<(object Key, Action Undo)> _undo = [];
    private object? _target;
    private Action? _open;
    private (int X, int Y)? _restedAt;

    /// <summary>Goes up when a drag ends, so an opening still being resolved can tell it is too late.</summary>
    public int Session { get; private set; }

    /// <summary>Something just opened and the pointer hasn't moved since.</summary>
    public bool IsResting => _restedAt is not null;

    public bool IsCounting => _target is not null;

    /// <summary>Tells what the pointer is over. True when the countdown has to start again (or stop, see <see cref="IsCounting"/>).</summary>
    public bool Over(object? target, Action? open, int x, int y)
    {
        // what just opened may have put another folder under a still pointer
        if (_restedAt is { } at)
        {
            if (Math.Abs(x - at.X) <= Slack && Math.Abs(y - at.Y) <= Slack) target = null;
            else _restedAt = null;
        }
        if (Equals(target, _target)) return false;
        _target = target;
        _open = target is null ? null : open;
        return true;
    }

    public void Fire(int x, int y)
    {
        if (_target is null) return;
        var open = _open;
        _target = null;
        _open = null;
        _restedAt = (x, y);
        open?.Invoke();
    }

    /// <summary>Keeps how to put something back; the first note for a key wins, since it holds the state before the drag.</summary>
    public void Remember(object key, Action undo)
    {
        if (!_undo.Exists(u => Equals(u.Key, key))) _undo.Add((key, undo));
    }

    public void End(bool keep)
    {
        Session++;
        _target = null;
        _open = null;
        _restedAt = null;
        var undo = _undo.ToArray();
        _undo.Clear();
        if (keep) return;
        for (var i = undo.Length - 1; i >= 0; i--) undo[i].Undo();
    }
}
