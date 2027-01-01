using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TrainBooking.Core;

namespace TrainBooking.Server;

/// <summary>
/// خادم HTTP متعدد الخيوط فوق TcpListener (على نمط المشروع النموذجي في المقرر):
///  - SemaphoreSlim(_maxConcurrency) يحد من المعالجات المتزامنة (Backpressure على القبول نفسه).
///  - الإحصاءات عبر Statistics (Interlocked + lock).
///  - Watchdog + Sweeper كمهمتين خلفيتين، و CancellationTokenSource لإيقاف آمن.
///  - كل طلب يُعالج في Task مستقلة ولا يُمسك أي قفل أثناء await.
/// </summary>
public sealed class WebServer
{
    private readonly int _port;
    private readonly int _maxConcurrency;
    private readonly SemaphoreSlim _gate;
    private readonly CancellationTokenSource _cts = new();
    private readonly BookingService _svc;
    private readonly Statistics _stats;
    private readonly EventPipeline _events;
    private readonly Watchdog _watchdog;
    private readonly string _wwwroot;
    private TcpListener? _listener;
    private readonly List<Task> _botTasks = new();
    private readonly object _botLock = new();

    public int BotsActive
    {
        get { lock (_botLock) return _botTasks.Count(t => !t.IsCompleted); }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public WebServer(int port, int maxConcurrency, BookingService svc,
        Statistics stats, EventPipeline events, Watchdog watchdog, string wwwroot)
    {
        _port = port; _maxConcurrency = maxConcurrency;
        _gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        _svc = svc; _stats = stats; _events = events; _watchdog = watchdog; _wwwroot = wwwroot;
    }

    public async Task StartAsync()
    {
        _listener = new TcpListener(IPAddress.Any, _port);
        _listener.Start();
        Console.WriteLine($"✅ الخادم يعمل على المنفذ {_port} — افتح http://localhost:{_port}");
        _ = Task.Run(() => _watchdog.RunAsync(_cts.Token));
        _ = Task.Run(SweepLoopAsync);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { break; }
                // بوابة التزامن: إن امتلأت ننتظر هنا قبل القبول (يُخزَّن الزبائن في طابور TCP)
                await _gate.WaitAsync(_cts.Token);
                _ = HandleClientAsync(client);
            }
        }
        finally
        {
            _listener.Stop();
            Console.WriteLine("🛑 توقف الاستقبال");
        }
    }

    private async Task SweepLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(1000, _cts.Token); }
            catch (OperationCanceledException) { break; }
            try { _svc.SweepExpired(); }
            catch (Exception ex) { Console.WriteLine($"⚠️ خطأ في الكنّاس: {ex.Message}"); }
        }
    }

    public void Stop() => _cts.Cancel();

    // ---------- قراءة طلب HTTP (بايتات دقيقة الحجم لتفادي مشكلة UTF-8/العربية) ----------

    private sealed record HttpRequest(string Method, string Path,
        Dictionary<string, string> Query, Dictionary<string, string> Headers, string Body);

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        // قراءة الترويسات بايت-بايت حتى \r\n\r\n (الترويسات ASCII دائماً)
        var headerBytes = new List<byte>();
        int matched = 0; // طول أطول بادئة مطابقة لـ \r\n\r\n تمت رؤيتها
        byte[] pattern = { 13, 10, 13, 10 };
        var one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one, ct);
            if (n == 0) return null;
            byte b = one[0];
            headerBytes.Add(b);
            matched = (b == pattern[matched]) ? matched + 1 : (b == pattern[0] ? 1 : 0);
            if (matched == 4) break;
            if (headerBytes.Count > 64 * 1024) return null;
        }
        string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
        var lines = headerText.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        string method = first[0];
        string rawPath = first[1];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        string body = "";
        if (headers.TryGetValue("Content-Length", out var lenStr) && int.TryParse(lenStr, out int len) && len > 0)
        {
            var buffer = new byte[len];
            int read = 0;
            while (read < len)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(read, len - read), ct);
                if (n == 0) break;
                read += n;
            }
            body = Encoding.UTF8.GetString(buffer, 0, read);
        }

        string path = rawPath;
        var query = new Dictionary<string, string>();
        int q = rawPath.IndexOf('?');
        if (q >= 0)
        {
            path = rawPath[..q];
            foreach (var pair in rawPath[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                string key = Uri.UnescapeDataString(kv[0]);
                string val = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "";
                query[key] = val;
            }
        }
        return new HttpRequest(method, Uri.UnescapeDataString(path), query, headers, body);
    }

    // ---------- معالجة عميل ----------

    private async Task HandleClientAsync(TcpClient client)
    {
        var sw = Stopwatch.StartNew();
        _stats.RequestStarted();
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var req = await ReadRequestAsync(stream, _cts.Token);
                if (req is null) return;

                int status; string contentType; byte[] payload;
                if (req.Path.StartsWith("/api/"))
                {
                    (status, payload) = await HandleApiAsync(req);
                    contentType = "application/json; charset=utf-8";
                }
                else
                {
                    (status, contentType, payload) = ServeStatic(req.Path);
                }

                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status} {Reason(status)}\r\n" +
                    $"Content-Type: {contentType}\r\n" +
                    $"Content-Length: {payload.Length}\r\n" +
                    $"Connection: close\r\n\r\n");
                await stream.WriteAsync(head, _cts.Token);
                await stream.WriteAsync(payload, _cts.Token);
            }
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested)
                Console.WriteLine($"⚠️ خطأ في معالجة العميل: {ex.Message}");
        }
        finally
        {
            sw.Stop();
            _stats.RequestCompleted(sw.Elapsed.Ticks);
            _gate.Release();   // Release في finally دائماً (خطأ الاختبار القاتل #5)
        }
    }

    private static string Reason(int s) => s switch
    {
        200 => "OK", 201 => "Created", 400 => "Bad Request", 404 => "Not Found",
        409 => "Conflict", 410 => "Gone", _ => "Internal Server Error"
    };

    private (int Status, string ContentType, byte[] Payload) ServeStatic(string path)
    {
        if (path == "/") path = "/index.html";
        // حماية من Path Traversal: نلغي أي ".." ونبقى داخل wwwroot
        string relative = path.TrimStart('/').Replace("..", "");
        string full = Path.GetFullPath(Path.Combine(_wwwroot, relative));
        string root = Path.GetFullPath(_wwwroot);
        if (!(full == root || full.StartsWith(root + Path.DirectorySeparatorChar)) || !File.Exists(full))
        {
            var notFound = File.Exists(Path.Combine(_wwwroot, "index.html"))
                ? File.ReadAllBytes(Path.Combine(_wwwroot, "index.html"))
                : Encoding.UTF8.GetBytes("404");
            return (404, "text/html; charset=utf-8", notFound);
        }
        string ext = Path.GetExtension(full).ToLowerInvariant();
        string ct = ext switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "application/javascript; charset=utf-8",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream"
        };
        return (200, ct, File.ReadAllBytes(full));
    }

    // ---------- واجهة REST ----------

    public sealed record HoldRequest(string TrainId, string Klass, List<string> SeatIds, string PassengerName);
    public sealed record WaitlistRequest(string TrainId, string Klass, int PartySize, string PassengerName);
    public sealed record StressRequest(string TrainId, string Klass, int Attempts, int Concurrency);
    public sealed record BotsRequest(int Seconds);

    private static byte[] Json(object obj) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj, JsonOpts));

    private static byte[] Err(string code, string message, object? extra = null)
    {
        var map = new Dictionary<string, object?> { ["error"] = code, ["message"] = message };
        if (extra is not null)
        {
            if (extra is Dictionary<string, object?> d)
                foreach (var kv in d) map[kv.Key] = kv.Value;
        }
        return Json(map);
    }

    private async Task<(int, byte[])> HandleApiAsync(HttpRequest req)
    {
        var seg = req.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            // GET /api/trains  |  GET /api/trains/{id}
            if (req.Method == "GET" && seg.Length == 2 && seg[1] == "trains")
                return (200, Json(_svc.GetTrains()));
            if (req.Method == "GET" && seg.Length == 3 && seg[1] == "trains")
                return (200, Json(_svc.GetTrainDetail(seg[2])));

            // POST /api/holds
            if (req.Method == "POST" && seg.Length == 2 && seg[1] == "holds")
            {
                var body = JsonSerializer.Deserialize<HoldRequest>(req.Body, JsonOpts)
                    ?? throw new ArgumentException("جسم الطلب ناقص");
                var hold = _svc.PlaceHold(body.TrainId, TrainClassExt.Parse(body.Klass),
                    body.SeatIds, body.PassengerName);
                return (201, Json(new
                {
                    holdId = hold.Id, trainId = hold.TrainId, klass = hold.Klass.ToApi(),
                    seatIds = hold.SeatIds, passengerName = hold.PassengerName,
                    expiresAt = hold.ExpiresAt, totalPrice = hold.CarriageRef.Price * hold.SeatIds.Count
                }));
            }

            // POST /api/holds/{id}/confirm
            if (req.Method == "POST" && seg.Length == 4 && seg[1] == "holds" && seg[3] == "confirm")
            {
                var b = _svc.ConfirmHold(seg[2]);
                return (200, Json(BookingJson(b)));
            }

            // DELETE /api/holds/{id}
            if (req.Method == "DELETE" && seg.Length == 3 && seg[1] == "holds")
            {
                bool ok = _svc.CancelHold(seg[2]);
                return ok ? (200, Json(new { cancelled = true }))
                          : (404, Err("not_found", "الحجز المؤقت غير موجود أو منتهٍ"));
            }

            // POST|DELETE /api/bookings/{code}  أو  /api/bookings/{code}/cancel
            if ((req.Method == "POST" || req.Method == "DELETE") && seg.Length >= 2 && seg[1] == "bookings"
                && (seg.Length == 3 || (seg.Length == 4 && seg[3] == "cancel")))
            {
                bool ok = _svc.CancelBooking(seg[2]);
                return ok ? (200, Json(new { cancelled = true }))
                          : (404, Err("not_found", "الحجز غير موجود أو ملغى مسبقاً"));
            }

            // POST /api/waitlist
            if (req.Method == "POST" && seg.Length == 2 && seg[1] == "waitlist")
            {
                var body = JsonSerializer.Deserialize<WaitlistRequest>(req.Body, JsonOpts)
                    ?? throw new ArgumentException("جسم الطلب ناقص");
                var entry = _svc.JoinWaitlist(body.TrainId, TrainClassExt.Parse(body.Klass),
                    body.PartySize, body.PassengerName);
                return (201, Json(WaitlistJson(entry)));
            }

            // GET /api/waitlist/{id}
            if (req.Method == "GET" && seg.Length == 3 && seg[1] == "waitlist")
            {
                var entry = _svc.GetWaitlistEntry(seg[2])
                    ?? throw new NotFoundDomainException("عنصر الطابور");
                return (200, Json(WaitlistJson(entry)));
            }

            // DELETE /api/waitlist/{id}
            if (req.Method == "DELETE" && seg.Length == 3 && seg[1] == "waitlist")
            {
                bool ok = _svc.LeaveWaitlist(seg[2]);
                return ok ? (200, Json(new { left = true }))
                          : (404, Err("not_found", "عنصر الطابور غير موجود"));
            }

            // GET /api/stats
            if (req.Method == "GET" && seg.Length == 2 && seg[1] == "stats")
            {
                var s = _stats.GetSnapshot();
                return (200, Json(new
                {
                    totalRequests = s.TotalRequests,
                    activeRequests = s.ActiveRequests,
                    avgLatencyMs = Math.Round(s.AvgLatencyMs, 2),
                    bookings = s.Bookings,
                    holds = s.Holds,
                    conflictsBlocked = s.ConflictsBlocked,
                    cancellations = s.Cancellations,
                    waitlistJoins = s.WaitlistJoins,
                    promotions = s.Promotions,
                    droppedEvents = s.DroppedEvents,
                    uptimeSec = Math.Round(s.UptimeSec, 1),
                    maxConcurrency = _maxConcurrency,
                    semaphoreInUse = _maxConcurrency - _gate.CurrentCount,
                    botsActive = BotsActive
                }));
            }

            // GET /api/events?limit=50
            if (req.Method == "GET" && seg.Length == 2 && seg[1] == "events")
            {
                int limit = req.Query.TryGetValue("limit", out var lv) && int.TryParse(lv, out int l) ? l : 50;
                var evts = _events.Recent(Math.Clamp(limit, 1, 300)).Select(e => new
                {
                    ts = e.Ts.ToString("HH:mm:ss"),
                    type = e.Type,
                    message = e.Message
                });
                return (200, Json(new { events = evts }));
            }

            // POST /api/admin/stress
            if (req.Method == "POST" && seg.Length == 3 && seg[1] == "admin" && seg[2] == "stress")
            {
                var body = JsonSerializer.Deserialize<StressRequest>(req.Body, JsonOpts)
                    ?? throw new ArgumentException("جسم الطلب ناقص");
                var r = await _svc.RunStressAsync(body.TrainId, TrainClassExt.Parse(body.Klass),
                    Math.Clamp(body.Attempts, 1, 5000), Math.Clamp(body.Concurrency, 1, 500), _cts.Token);
                return (200, Json(new
                {
                    attempts = r.Attempts, succeeded = r.Succeeded, conflicts = r.Conflicts,
                    elapsedMs = r.ElapsedMs, rps = Math.Round(r.Rps, 1),
                    avgMs = Math.Round(r.AvgMs, 2), p95Ms = Math.Round(r.P95Ms, 2),
                    sequentialRps = Math.Round(r.SequentialRps, 1),
                    speedup = Math.Round(r.Speedup, 2),
                    invariantsOk = r.InvariantsOk, problems = r.Problems
                }));
            }

            // POST /api/admin/reset
            if (req.Method == "POST" && seg.Length == 3 && seg[1] == "admin" && seg[2] == "reset")
            {
                _svc.Reseed(SeedData.Create());
                _events.TryPublish("admin", "أُعيد تعيين بيانات العرض (Reseed) من لوحة الخادم");
                return (200, Json(new { reset = true }));
            }

            // POST /api/admin/bots
            if (req.Method == "POST" && seg.Length == 3 && seg[1] == "admin" && seg[2] == "bots")
            {
                var body = JsonSerializer.Deserialize<BotsRequest>(req.Body, JsonOpts);
                int seconds = body is null ? 30 : Math.Clamp(body.Seconds, 1, 600);
                var task = Task.Run(() => SimulatedClients.RunAsync(_svc, TimeSpan.FromSeconds(seconds), _cts.Token));
                lock (_botLock) { _botTasks.Add(task); }
                return (200, Json(new { started = true, seconds }));
            }

            return (404, Err("not_found", "المسار غير موجود"));
        }
        catch (BookingConflictException ex)
        {
            return (409, Err("taken", ex.Message,
                new Dictionary<string, object?> { ["takenSeats"] = ex.TakenSeats }));
        }
        catch (WaitlistAheadException ex)
        {
            return (409, Err("waitlist_ahead", ex.Message));
        }
        catch (HoldExpiredException ex)
        {
            return (410, Err("expired", ex.Message));
        }
        catch (NotFoundDomainException ex)
        {
            return (404, Err("not_found", ex.Message));
        }
        catch (ArgumentException ex)
        {
            return (400, Err("bad_request", ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            return (409, Err("invalid_state", ex.Message));
        }
        catch (JsonException)
        {
            return (400, Err("bad_request", "JSON غير صالح في جسم الطلب"));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"⚠️ خطأ داخلي: {ex}");
            return (500, Err("server_error", "خطأ داخلي في الخادم"));
        }
    }

    private object BookingJson(Booking b) => new
    {
        code = b.Code,
        holdId = b.HoldId,
        trainId = b.TrainId,
        trainCode = b.TrainCode,
        klass = b.Klass.ToApi(),
        seatIds = b.SeatIds,
        passengerName = b.PassengerName,
        totalPrice = b.TotalPrice,
        createdAt = b.CreatedAt.ToString("HH:mm:ss")
    };

    private object WaitlistJson(WaitlistEntry e)
    {
        string status = e.Status switch
        {
            WaitStatus.Waiting => "waiting",
            WaitStatus.Promoted => "promoted",
            WaitStatus.Cancelled => "cancelled",
            _ => "expired"
        };
        return new
        {
            waitlistId = e.Id,
            trainId = e.TrainId,
            trainCode = e.TrainCode,
            klass = e.Klass.ToApi(),
            partySize = e.PartySize,
            passengerName = e.PassengerName,
            status,
            position = _svc.GetWaitlistPosition(e),
            promotedHoldId = e.PromotedHoldId,
            promotedUntil = e.PromotedUntil
        };
    }
}
