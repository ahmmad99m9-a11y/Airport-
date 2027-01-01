using TrainBooking.Core;

namespace TrainBooking.Server;

/// <summary>
/// نقطة الدخول. الأوضاع:
///   (افتراضي)            تشغيل الخادم + الواجهة على المنفذ 8080
///   --bots=60             تشغيل الخادم + محاكاة عملاء متزامنين 60 ثانية
///   --stress              اختبار إجهاد HTTP (يتطلب خادماً يعمل: شغّل نافذة أخرى أولاً)
/// خيارات: --port=8080 --max-concurrency=100 --hold-seconds=120
/// </summary>
internal static class Program
{
    private static string ArgValue(string[] args, string name, string fallback)
    {
        foreach (var a in args)
            if (a.StartsWith(name + "=")) return a[(name.Length + 1)..];
        return fallback;
    }

    private static string ResolveWwwroot(string[] args)
    {
        var explicitPath = ArgValue(args, "--wwwroot", "");
        if (explicitPath.Length > 0) return explicitPath;
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"),
            Path.Combine(Directory.GetCurrentDirectory(), "src", "TrainBooking.Server", "wwwroot"),
            Path.Combine(Directory.GetCurrentDirectory(), "TrainBooking.Server", "wwwroot")
        };
        foreach (var c in candidates)
            if (Directory.Exists(c)) return c;
        return candidates[0];
    }

    private static async Task Main(string[] args)
    {
        int port = int.Parse(ArgValue(args, "--port", "8080"));
        int maxConcurrency = int.Parse(ArgValue(args, "--max-concurrency", "100"));
        int holdSeconds = int.Parse(ArgValue(args, "--hold-seconds", "120"));
        string mode = ArgValue(args, "--mode", args.Contains("--stress") ? "stress" : "serve");

        if (mode == "stress")
        {
            Console.WriteLine("⚠️ اختبار الإجهاد يحتاج خادماً يعمل. شغّل في نافذة أخرى:");
            Console.WriteLine($"   dotnet run --project src/TrainBooking.Server");
            Console.WriteLine($"   ثم: dotnet run --project src/TrainBooking.Server -- --stress");
            try
            {
                await HttpStressTest.RunAsync($"http://localhost:{port}",
                    ArgValue(args, "--train", "T1"), ArgValue(args, "--klass", "third"),
                    int.Parse(ArgValue(args, "--attempts", "200")),
                    int.Parse(ArgValue(args, "--concurrency", "20")));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ تعذر الاتصال بالخادم: {ex.Message}");
            }
            return;
        }

        var stats = new Statistics();
        var events = new EventPipeline(stats);
        var service = new BookingService(SeedData.Create(), stats, events,
            holdLifetime: TimeSpan.FromSeconds(holdSeconds));

        var watchdog = new Watchdog(stats, maxConcurrency, msg =>
        {
            Console.WriteLine(msg);
            events.TryPublish("watchdog", msg);
        });

        var server = new WebServer(port, maxConcurrency, service, stats, events,
            watchdog, ResolveWwwroot(args));

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("يتم الإيقاف الآمن (CancellationToken)...");
            server.Stop();
        };

        var serverTask = server.StartAsync();

        if (args.Any(a => a.StartsWith("--bots")))
        {
            int seconds = int.Parse(ArgValue(args, "--bots", "60"));
            Console.WriteLine($"🤖 بدء محاكاة العملاء المتزامنين لمدة {seconds} ثانية...");
            _ = Task.Run(() => SimulatedClients.RunAsync(service,
                TimeSpan.FromSeconds(seconds), CancellationToken.None));
        }

        await serverTask;
        await events.StopAsync();
        Console.WriteLine("انتهى الخادم بشكل آمن.");
    }
}
