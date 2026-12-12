namespace ExplorerPlus.App.Services;

// any thread: the pipe listener and BusyOperations.Changed call in from their own
public sealed class EfficiencyMode(Func<bool> busy, Action<bool> apply)
{
    private readonly object _gate = new();
    private bool _background, _on;

    public bool IsOn
    {
        get { lock (_gate) return _on; }
    }

    public void Enter()
    {
        lock (_gate)
        {
            _background = true;
            Update();
        }
    }

    public void Leave()
    {
        lock (_gate)
        {
            _background = false;
            Update();
        }
    }

    public void BusyChanged()
    {
        lock (_gate) Update();
    }

    private void Update()
    {
        var on = _background && !busy();
        if (on == _on) return;
        _on = on;
        apply(on);
    }
}
