namespace TrainBooking.Core;

/// <summary>
/// كلب المراقبة (Watchdog): مهمة خلفية ترصد تقدم النظام دورياً.
/// يكشف: (1) التشبع — الطلبات النشطة بلغت حد السيمافور،
///       (2) التعليق المحتمل — نشاط موجود لكن إجمالي الطلبات لا يتقدم 3 فحوصات متتالية.
/// عند الإيقاف الآمن (CancellationToken) تنتهي المهمة بهدوء.
/// </summary>
public sealed class Watchdog
{
    private readonly Statistics _stats;
    private readonly int _maxConcurrency;
    private readonly Action<string> _log;

    public Watchdog(Statistics stats, int maxConcurrency, Action<string> log)
    {
        _stats = stats; _maxConcurrency = maxConcurrency; _log = log;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        int lastTotal = -1, staleStreak = 0;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) { break; }

            var s = _stats.GetSnapshot();
            _log($"[Watchdog] إجمالي={s.TotalRequests} | نشط={s.ActiveRequests} | متوسط={s.AvgLatencyMs:F1}ms | حجوزات={s.Bookings} | مزدوجة ممنوعة={s.ConflictsBlocked}");

            if (s.ActiveRequests >= _maxConcurrency)
                _log($"[Watchdog] ⚠️ تحذير: وصلنا للحد الأقصى من التزامن ({_maxConcurrency})");

            if (s.ActiveRequests > 0 && s.TotalRequests == lastTotal)
            {
                staleStreak++;
                if (staleStreak >= 3)
                    _log("[Watchdog] 🚨 اشتباه تعليق/جمود: نشاط موجود لكن لا تقدّم في إجمالي الطلبات!");
            }
            else staleStreak = 0;

            lastTotal = s.TotalRequests;
        }
    }
}
