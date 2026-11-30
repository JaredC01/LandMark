using Avalonia.Threading;
using LandMark.Platform;

namespace LandMark;

/// <summary>UI-thread timers for the engine, on Avalonia's dispatcher.</summary>
internal sealed class AvaloniaScheduler : IScheduler
{
    public IUiTimer CreateTimer(int intervalMs, Action tick) => new UiTimer(intervalMs, tick);

    public void Delay(int ms, Action action) =>
        DispatcherTimer.RunOnce(() =>
        {
            try { action(); } catch (Exception ex) { Log.Write(ex); }
        }, TimeSpan.FromMilliseconds(Math.Max(1, ms)));

    private sealed class UiTimer : IUiTimer
    {
        private readonly DispatcherTimer _timer;

        public UiTimer(int intervalMs, Action tick)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, intervalMs)) };
            _timer.Tick += (_, _) =>
            {
                try { tick(); } catch (Exception ex) { Log.Write(ex); }
            };
        }

        public void Start() => _timer.Start();
        public void Stop() => _timer.Stop();
        public void Dispose() => _timer.Stop();
    }
}
