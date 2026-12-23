using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace ExplorerPlus.App.Infrastructure;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

public sealed class RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute()) { }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => execute(parameter);
}

public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    // a reset rebuilds every row; when few items come or go, the rows that stay keep theirs (I36)
    /// <returns>False when it took a reset.</returns>
    public bool Update(IReadOnlyList<T> target, int limit)
    {
        var wanted = new HashSet<T>(target);
        var had = new HashSet<T>(Items);
        var removed = Items.Count(i => !wanted.Contains(i));
        var added = target.Count - (Items.Count - removed);
        if (removed + added > limit || !SameOrder(target, wanted, had))
        {
            ReplaceAll(target);
            return false;
        }
        for (var i = Count - 1; i >= 0; i--)
            if (!wanted.Contains(this[i])) RemoveAt(i);
        for (var j = 0; j < target.Count; j++)
            if (j >= Count || !EqualityComparer<T>.Default.Equals(this[j], target[j])) Insert(j, target[j]);
        return true;
    }

    // the items that stay must keep their order, or inserting alone can't reach the target
    private bool SameOrder(IReadOnlyList<T> target, HashSet<T> wanted, HashSet<T> had)
    {
        var n = 0;
        foreach (var item in Items)
        {
            if (!wanted.Contains(item)) continue;
            while (n < target.Count && !had.Contains(target[n])) n++;
            if (n == target.Count || !EqualityComparer<T>.Default.Equals(target[n], item)) return false;
            n++;
        }
        return true;
    }
}
