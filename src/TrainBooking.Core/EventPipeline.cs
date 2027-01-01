using System.Threading.Channels;
using System.Collections.Concurrent;

namespace TrainBooking.Core;

public sealed record BookingEvent(DateTimeOffset Ts, string Type, string Message);

/// <summary>
/// خط أنابيب أحداث (Producer/Consumer) عبر Channel محدودة السعة.
/// المنتجون = عمليات الحجز/الإلغاء/الـ Watchdog (خيوط كثيرة).
/// المستهلك = مهمة واحدة خلفية تكتب سجل التدقيق (Audit Log) وتعرضه في لوحة الخادم.
/// السعة المحدودة + FullMode.Wait تطبق ضغطاً خلفياً (Backpressure):
/// عند امتلاء القناة لا نغرق الذاكرة، و TryWrite الفاشل يُحتسب في _droppedEvents.
/// مقارنة البديل BlockingCollection: القناة تدعم async/await أصلياً وأداء أعلى.
/// </summary>
public sealed class EventPipeline : IDisposable
{
    private readonly Channel<BookingEvent> _channel;
    private readonly ConcurrentQueue<BookingEvent> _audit = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _consumer;
    private readonly Statistics _stats;
    private const int AuditCapacity = 300;

    public EventPipeline(Statistics stats, int capacity = 1000)
    {
        _stats = stats;
        _channel = Channel.CreateBounded<BookingEvent>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
        _consumer = Task.Run(ConsumeAsync);
    }

    /// <summary>نشر غير حاجب: لا ينتظر أبداً داخل المنطقة الحرجة للحجز.</summary>
    public bool TryPublish(string type, string message)
    {
        var ev = new BookingEvent(DateTimeOffset.Now, type, message);
        if (_channel.Writer.TryWrite(ev)) return true;
        _stats.EventDropped();
        return false;
    }

    private async Task ConsumeAsync()
    {
        try
        {
            await foreach (var ev in _channel.Reader.ReadAllAsync(_cts.Token))
            {
                _audit.Enqueue(ev);
                while (_audit.Count > AuditCapacity) _audit.TryDequeue(out _);
                Console.WriteLine($"[{ev.Type}] {ev.Message}");
            }
        }
        catch (OperationCanceledException) { /* إيقاف طبيعي */ }
    }

    /// <summary>أحدث الأحداث أولاً (للوحة الخادم).</summary>
    public List<BookingEvent> Recent(int limit)
    {
        var all = _audit.ToArray();
        var result = new List<BookingEvent>();
        for (int i = all.Length - 1; i >= 0 && result.Count < limit; i--)
            result.Add(all[i]);
        return result;
    }

    public async Task StopAsync()
    {
        _channel.Writer.TryComplete();
        _cts.Cancel();
        try { await _consumer; } catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
