using System.Reactive.Disposables;

namespace Beutl.Reactive;

public abstract class LightweightObservableBase<T> : IObservable<T>
{
    private List<IObserver<T>>? _observers = [];

    public IDisposable Subscribe(IObserver<T> observer)
    {
        _ = observer ?? throw new ArgumentNullException(nameof(observer));

        bool first = false;

        for (; ; )
        {
            if (Volatile.Read(ref _observers) == null)
            {
                observer.OnCompleted();
                return Disposable.Empty;
            }

            lock (this)
            {
                if (_observers == null)
                {
                    continue;
                }

                first = _observers.Count == 0;
                _observers.Add(observer);
                break;
            }
        }

        if (first)
        {
            Initialize();
        }

        Subscribed(observer, first);

        return new RemoveObserver(this, observer);
    }

    void Remove(IObserver<T> observer)
    {
        if (Volatile.Read(ref _observers) != null)
        {
            lock (this)
            {
