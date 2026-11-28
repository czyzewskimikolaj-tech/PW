using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PhotoWeaving.App.ViewModels;

/// <summary>Minimal <see cref="INotifyPropertyChanged"/> base for view models.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Current value of a property, then a new value after each change (bindings set up in code).</summary>
    public IObservable<T> ObserveProperty<T>(string name, Func<T> getter) => new PropertyObservable<T>(this, name, getter);

    private sealed class PropertyObservable<T>(ObservableObject owner, string name, Func<T> getter) : IObservable<T>
    {
        public IDisposable Subscribe(IObserver<T> observer)
        {
            void OnChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName == name) observer.OnNext(getter());
            }
            owner.PropertyChanged += OnChanged;
            observer.OnNext(getter());
            return new Unsubscriber(() => owner.PropertyChanged -= OnChanged);
        }
    }

    private sealed class Unsubscriber(Action action) : IDisposable
    {
        private Action? _action = action;
        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }
}
