namespace MailArch.App.Services;

/// <summary>
/// Keeps one copy of MailArch per Windows user. A second launch signals the first to show its window and exits.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly RegisteredWaitHandle? _wait;
    public bool IsFirst { get; }

    public SingleInstance(Action onActivate)
    {
        var id = Environment.UserName.GetHashCode().ToString("x8");
        _mutex = new Mutex(true, $@"Local\MailArch.Instance.{id}", out var created);
        IsFirst = created;
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\MailArch.Activate.{id}");
        if (IsFirst)
            _wait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) => onActivate(), null, Timeout.Infinite, false);
    }

    public void SignalFirstInstance() => _activate.Set();

    public void Dispose()
    {
        _wait?.Unregister(null);
        _activate.Dispose();
        if (IsFirst) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
