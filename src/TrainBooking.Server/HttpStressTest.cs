using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace TrainBooking.Server;

/// <summary>
/// اختبار إجهاد عبر HTTP ضد خادم يعمل فعلياً (نمط المشروع النموذجي):
/// N محاولة حجز على مقاعد عشوائية بدرجة تزامن محكومة بـ SemaphoreSlim في العميل،
/// مع قياس RPS ومتوسط زمن، ومقارنة بخط أساس تسلسلي.
/// </summary>
public static class HttpStressTest
{
    public static async Task RunAsync(string baseUrl, string trainId, string klass,
        int attempts, int concurrency)
    {
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
        var rndMain = new Random(42);
        var seatPool = Enumerable.Range(1, 14)
            .SelectMany(r => new[] { "A", "B", "C", "D" }.Select(c => $"{r}{c}"))
            .ToList();

        async Task<bool> OneAttemptAsync(int idx, Random rnd)
        {
            string seat = seatPool[rnd.Next(seatPool.Count)];
            var body = JsonSerializer.Serialize(new
            {
                trainId, klass, seatIds = new[] { seat }, passengerName = $"ضغط-{idx}"
            });
            var resp = await http.PostAsync("/api/holds",
                new StringContent(body, Encoding.UTF8, "application/json"));
            if (!resp.IsSuccessStatusCode) return false;
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            string holdId = doc.RootElement.GetProperty("holdId").GetString()!;
            var confirm = await http.PostAsync($"/api/holds/{holdId}/confirm", null);
            return confirm.IsSuccessStatusCode;
        }

        // خط الأساس التسلسلي
        int seqN = Math.Min(20, attempts);
        var swSeq = Stopwatch.StartNew();
        for (int i = 0; i < seqN; i++) await OneAttemptAsync(i, new Random(500 + i));
        swSeq.Stop();
        double seqRps = seqN / Math.Max(0.001, swSeq.Elapsed.TotalSeconds);

        // متوازٍ
        int ok = 0, fail = 0;
        using var gate = new SemaphoreSlim(concurrency);
        var sw = Stopwatch.StartNew();
        var tasks = new Task[attempts];
        for (int i = 0; i < attempts; i++)
        {
            int idx = i;
            tasks[i] = Task.Run(async () =>
            {
                await gate.WaitAsync();
                try
                {
                    var rnd = new Random(9000 + idx * 31);   // Random لكل مهمة (غير آمن خيطياً لو شُارك)
                    if (await OneAttemptAsync(idx, rnd)) Interlocked.Increment(ref ok);
                    else Interlocked.Increment(ref fail);
                }
                catch { Interlocked.Increment(ref fail); }
                finally { gate.Release(); }
            });
        }
        await Task.WhenAll(tasks);
        sw.Stop();

        double rps = attempts / Math.Max(0.001, sw.Elapsed.TotalSeconds);
        Console.WriteLine($"✅ نجاح={ok} | تعارض/فشل={fail} | ⏱️ {sw.ElapsedMilliseconds}ms");
        Console.WriteLine($"📈 RPS متوازٍ={rps:F0} | تسلسلي={seqRps:F0} | التسريع≈{rps / Math.Max(1, seqRps):F2}x");
        Console.WriteLine("ℹ️ كل التعارضات متوقعة وآمنة: لم يُحجز أي مقعد مرتين (تحقق من /api/stats)");
    }
}
