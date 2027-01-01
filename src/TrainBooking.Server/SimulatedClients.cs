using TrainBooking.Core;

namespace TrainBooking.Server;

/// <summary>
/// عملاء محاكاة (Bots): مسافرون افتراضيون يتصرفون بتوازٍ لعرض النظام حياً。
/// يستخدمون WaitForPromotion (Monitor.Wait) عند امتلاء الدرجة — النمط المتزامن
/// الحقيقي الذي يدرّسه المقرر، بدل الاستطلاع.
/// </summary>
public static class SimulatedClients
{
    public static async Task RunAsync(BookingService svc, TimeSpan duration, CancellationToken ct)
    {
        var trains = svc.GetTrains();
        string[] names =
        {
            "مريم الحداد","خالد العمري","سارة بنت يحيى","محمد الشيباني","فاطمة الزهراء",
            "عبدالله المطري","نور الهدى","يوسف الحوثي","ريم القباطي","أحمد السقاف",
            "هند العولقي","عمر با حمدان","ليلى المشرقي","سامي الحضرمي","آية النجار"
        };
        var classOptions = new[] { TrainClass.First, TrainClass.Second, TrainClass.Third };
        var deadline = DateTimeOffset.Now + duration;
        int[] botIdBox = { 0 };   // حامل عدّاد: async لا يقبل معاملات ref

        // عدة عملاء متزامنين — كل واحد Task مستقلة (Parallelism حقيقي)
        var workers = new List<Task>();
        for (int w = 0; w < 6; w++)
        {
            int worker = w;
            workers.Add(Task.Run(async () =>
            {
                var rnd = new Random(1000 + worker * 131);
                while (DateTimeOffset.Now < deadline && !ct.IsCancellationRequested)
                {
                    try { await OnePassengerAsync(svc, trains, names, classOptions, rnd, botIdBox, ct); }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { Console.WriteLine($"[Bot] {ex.Message}"); }
                    try { await Task.Delay(rnd.Next(300, 1200), ct); }
                    catch (OperationCanceledException) { break; }
                }
            }, ct));
        }
        await Task.WhenAll(workers);
    }

    private static async Task OnePassengerAsync(BookingService svc,
        List<TrainSummaryDto> trains, string[] names, TrainClass[] classes,
        Random rnd, int[] botIdBox, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref botIdBox[0]);
        string name = $"{names[rnd.Next(names.Length)]}-{id}";
        var trainSummary = trains[rnd.Next(trains.Count)];
        var klass = classes[rnd.Next(classes.Length)];

        // جرّب حجزاً مباشراً لعدد من المقاعد الحرة (من لقطة حديثة)
        var detail = svc.GetTrainDetail(trainSummary.Id);
        var car = detail.Carriages.First(c => c.Klass == klass.ToApi());
        var free = car.Seats.Where(s => s.State == "free").Select(s => s.Id).ToList();
        if (free.Count == 0)
        {
            await JoinWaitlistAndWaitAsync(svc, trainSummary.Id, klass, name, rnd, ct);
            return;
        }
        int party = rnd.Next(1, Math.Min(3, free.Count) + 1);
        var chosen = free.OrderBy(_ => rnd.Next()).Take(party).ToList();
        try
        {
            var hold = svc.PlaceHold(trainSummary.Id, klass, chosen, name);
            if (rnd.Next(100) < 80)
                svc.ConfirmHold(hold.Id);          // غالباً يؤكد
            else
                svc.CancelHold(hold.Id);           // وأحياناً يتراجع
        }
        catch (BookingConflictException) { /* سبقنا إليها مسافر آخر — سيناريو طبيعي */ }
        catch (WaitlistAheadException)
        {
            await JoinWaitlistAndWaitAsync(svc, trainSummary.Id, klass, name, rnd, ct);
        }
    }

    private static async Task JoinWaitlistAndWaitAsync(BookingService svc, string trainId,
        TrainClass klass, string name, Random rnd, CancellationToken ct)
    {
        var entry = svc.JoinWaitlist(trainId, klass, 1, name);
        // انتظار Monitor حقيقي (بداخل Task.Run كي لا نحجز خيط Pool الرئيسي)
        bool promoted = await Task.Run(
            () => svc.WaitForPromotion(entry.Id, TimeSpan.FromSeconds(25)), ct);
        if (promoted)
        {
            var current = svc.GetWaitlistEntry(entry.Id);
            if (current?.PromotedHoldId is not null)
            {
                try { svc.ConfirmHold(current.PromotedHoldId); }
                catch (Exception) { /* انتهت المهلة أو تغيّرت الحالة */ }
            }
        }
    }
}
