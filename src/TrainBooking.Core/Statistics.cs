namespace TrainBooking.Core;

/// <summary>
/// إحصاءات النظام — Thread-Safe.
/// العدادات البسيطة بـ Interlocked (ذرية على مستوى العتاد، أسرع من lock)،
/// ومتوسط زمن المعالجة (عملية مركّبة: جمع + حساب) تحت lock واحد كما في النموذج.
/// </summary>
public sealed class Statistics
{
    private readonly object _statsLock = new object();
    private int _totalRequests;
    private int _activeRequests;
    private long _totalTicks;
    private int _bookings;
    private int _holds;
    private int _conflicts;       // محاولات حجز مقعد مشغول (تم منعها)
    private int _cancellations;
    private int _waitlistJoins;
    private int _promotions;
    private int _droppedEvents;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;

    public void RequestStarted()
    {
        Interlocked.Increment(ref _totalRequests);
        Interlocked.Increment(ref _activeRequests);
    }

    public void RequestCompleted(long elapsedTicks)
    {
        Interlocked.Decrement(ref _activeRequests);
        lock (_statsLock) { _totalTicks += elapsedTicks; }
    }

    public void BookingConfirmed() => Interlocked.Increment(ref _bookings);
    public void HoldCreated() => Interlocked.Increment(ref _holds);
    public void ConflictBlocked() => Interlocked.Increment(ref _conflicts);
    public void BookingCancelled() => Interlocked.Increment(ref _cancellations);
    public void WaitlistJoined() => Interlocked.Increment(ref _waitlistJoins);
    public void PromotionMade() => Interlocked.Increment(ref _promotions);
    public void EventDropped() => Interlocked.Increment(ref _droppedEvents);

    public sealed record Snapshot(
        int TotalRequests, int ActiveRequests, double AvgLatencyMs,
        int Bookings, int Holds, int ConflictsBlocked, int Cancellations,
        int WaitlistJoins, int Promotions, int DroppedEvents, double UptimeSec);

    public Snapshot GetSnapshot()
    {
        lock (_statsLock)
        {
            int total = Volatile.Read(ref _totalRequests);
            double avgMs = total == 0 ? 0
                : _totalTicks / (double)total / TimeSpan.TicksPerMillisecond;
            return new Snapshot(
                TotalRequests: total,
                ActiveRequests: Volatile.Read(ref _activeRequests),
                AvgLatencyMs: avgMs,
                Bookings: Volatile.Read(ref _bookings),
                Holds: Volatile.Read(ref _holds),
                ConflictsBlocked: Volatile.Read(ref _conflicts),
                Cancellations: Volatile.Read(ref _cancellations),
                WaitlistJoins: Volatile.Read(ref _waitlistJoins),
                Promotions: Volatile.Read(ref _promotions),
                DroppedEvents: Volatile.Read(ref _droppedEvents),
                UptimeSec: (DateTimeOffset.Now - _startedAt).TotalSeconds);
        }
    }
}
