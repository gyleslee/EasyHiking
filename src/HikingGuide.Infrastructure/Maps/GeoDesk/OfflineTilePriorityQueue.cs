namespace HikingGuide.Infrastructure.Maps.GeoDesk;

internal sealed class OfflineTilePriorityQueue(int capacity)
{
    private readonly object sync = new();
    private readonly List<Waiter> waiting = [];
    private int running;
    private bool collecting;
    private (double X, double Y)? focus;

    public void SetFocus(double longitude, double latitude)
    {
        if (!double.IsFinite(longitude) || !double.IsFinite(latitude)) return;
        var radians = Math.Clamp(latitude, -85.05112878, 85.05112878) * Math.PI / 180;
        double x = (longitude % 360 + 180) / 360;
        lock (sync) focus = (x - Math.Floor(x), (1 - Math.Asinh(Math.Tan(radians)) / Math.PI) / 2);
    }

    public async Task WaitAsync(GeoDeskTile tile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var waiter = new Waiter(tile);
        lock (sync)
        {
            waiting.Add(waiter);
            if (running == 0 && !collecting)
            {
                collecting = true;
                _ = StartAfterBatchAsync();
            }
            else if (!collecting) Dispatch();
        }
        using var cancellation = token.Register(() =>
        {
            lock (sync)
                if (waiting.Remove(waiter)) waiter.Ready.TrySetCanceled(token);
        });
        await waiter.Ready.Task.ConfigureAwait(false);
    }

    public void Release()
    {
        lock (sync)
        {
            running--;
            if (!collecting) Dispatch();
        }
    }

    private async Task StartAfterBatchAsync()
    {
        // The renderer issues a burst of requests for a new viewport.
        await Task.Delay(16).ConfigureAwait(false);
        lock (sync)
        {
            collecting = false;
            Dispatch();
        }
    }

    private void Dispatch()
    {
        while (running < capacity && waiting.Count > 0)
        {
            int next = 0;
            if (focus is { } point)
            {
                double nearest = Distance(waiting[0].Tile, point);
                for (int i = 1; i < waiting.Count; i++)
                {
                    double distance = Distance(waiting[i].Tile, point);
                    if (distance >= nearest) continue;
                    nearest = distance;
                    next = i;
                }
            }
            var waiter = waiting[next];
            waiting.RemoveAt(next);
            running++;
            waiter.Ready.SetResult();
        }
    }

    private static double Distance(GeoDeskTile tile, (double X, double Y) point)
    {
        double scale = 1 << tile.Z;
        double dx = Math.Abs((tile.X + .5) / scale - point.X);
        dx = Math.Min(dx, 1 - dx);
        double dy = (tile.Y + .5) / scale - point.Y;
        return dx * dx + dy * dy;
    }

    private sealed class Waiter(GeoDeskTile tile)
    {
        public GeoDeskTile Tile { get; } = tile;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
