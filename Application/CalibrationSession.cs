using AcerHelper.Domain;

namespace AcerHelper.Application;

/// <summary>Own the idle-sleep request for the firmware cycle, independently
/// of the lifetime of the battery page and its confirmation dialog.</summary>
internal sealed class CalibrationSession(
    Func<BatteryState> power, Func<bool?> read, Func<bool, (bool ok, string? error)> write,
    Func<IDisposable?> preventSleep, bool initiallyActive = false) : IDisposable
{
    private readonly Lock _gate = new();
    private IDisposable? _request = initiallyActive ? preventSleep() : null;
    private bool _active = initiallyActive, _disposed;

    public bool Read()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            Observe(read());
            return _active;
        }
    }

    public (bool ok, string? error) Set(bool on)
    {
        lock (_gate)
        {
            if (_disposed) return (false, null);
            if (on)
            {
                // The adapter may have been removed while confirmation was open.
                if (!Battery.CanStartCalibration(power())) return (false, null);
                if ((_request ??= preventSleep()) == null) return (false, null);
            }
            try
            {
                var result = write(on);
                if (!result.ok) return result;
                var actual = read();
                Observe(actual);
                return (actual == on, null);
            }
            finally
            {
                if (!_active) Release();
            }
        }
    }

    private void Observe(bool? active)
    {
        // A missing WMI response is not evidence that a running cycle ended.
        if (active is not bool value) return;
        _active = value;
        if (value) _request ??= preventSleep();
        else Release();
    }

    private void Release()
    {
        _request?.Dispose();
        _request = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Release();
        }
    }
}
