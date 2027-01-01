using TrainBooking.Core;
using Xunit;

namespace TrainBooking.Tests;

/// <summary>
/// اختبارات وحدوية لقلب النظام المتزامن.
/// الهدف عند الدكتور: إثبات غياب السباقات (Race Tests) والجمود والجوع — لا مجرد "يعمل".
/// </summary>
public class BookingServiceTests
{
    private static BookingService NewService(TimeSpan? holdLifetime = null)
    {
        var stats = new Statistics();
        var events = new EventPipeline(stats);
        return new BookingService(new[] { SeedData.MakeTestTrain() }, stats, events, holdLifetime);
    }

    [Fact]
    public async Task ParallelHold_SameSeat_ExactlyOneSucceeds()
    {
        var svc = NewService();
        int success = 0, conflicts = 0;
        var tasks = Enumerable.Range(0, 200).Select(i => Task.Run(() =>
        {
            try
            {
                svc.PlaceHold("TX", TrainClass.Third, new[] { "1A" }, $"P{i}");
                Interlocked.Increment(ref success);
            }
            catch (BookingConflictException) { Interlocked.Increment(ref conflicts); }
        })).ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(1, success);             // مقعد واحد ⟹ فائز واحد فقط
        Assert.Equal(199, conflicts);
        var (ok, _) = svc.VerifyInvariants();
        Assert.True(ok);
    }

    [Fact]
    public async Task ParallelMultiSeatHold_IsAtomic_AllOrNothing()
    {
        var svc = NewService();
        // مجموعتان متداخلتان في مقعد مشترك (2A): لا يجب أن ينجحتا معاً جزئياً أبداً
        var tasks = Enumerable.Range(0, 50).Select(i => Task.Run(() =>
        {
            var seats = i % 2 == 0 ? new[] { "1A", "2A" } : new[] { "2A", "2B" };
            try { svc.PlaceHold("TX", TrainClass.Third, seats, $"P{i}"); }
            catch (BookingConflictException) { }
        })).ToArray();
        await Task.WhenAll(tasks);

        var (ok, problems) = svc.VerifyInvariants();
        Assert.True(ok, string.Join(" | ", problems));
    }

    [Fact]
    public void Confirm_Twice_SecondThrowsInvalidState()
    {
        var svc = NewService();
        var hold = svc.PlaceHold("TX", TrainClass.First, new[] { "1A" }, "أحمد");
        var booking = svc.ConfirmHold(hold.Id);
        Assert.False(string.IsNullOrEmpty(booking.Code));
        Assert.Throws<InvalidOperationException>(() => svc.ConfirmHold(hold.Id));
    }

    [Fact]
    public void CancelHold_FreesSeat_ThenRebookSucceeds()
    {
        var svc = NewService();
        var hold = svc.PlaceHold("TX", TrainClass.Second, new[] { "1C" }, "سارة");
        Assert.True(svc.CancelHold(hold.Id));
        var hold2 = svc.PlaceHold("TX", TrainClass.Second, new[] { "1C" }, "خالد");   // لا استثناء
        Assert.NotNull(hold2);
    }

    [Fact]
    public async Task HoldExpiry_SweepReleases_ConfirmAfterExpiryThrows()
    {
        var svc = NewService(TimeSpan.FromMilliseconds(60));
        var hold = svc.PlaceHold("TX", TrainClass.Third, new[] { "1D" }, "مريم");
        await Task.Delay(120);
        Assert.Equal(1, svc.SweepExpired());
        Assert.Throws<HoldExpiredException>(() => svc.ConfirmHold(hold.Id));
        var again = svc.PlaceHold("TX", TrainClass.Third, new[] { "1D" }, "ليلى");   // المقعد حر مجدداً
        Assert.NotNull(again);
    }

    [Fact]
    public void Waitlist_FifoPromotion_NoBarging()
    {
        var svc = NewService();
        // املأ الدرجة الثالثة كاملة (صفان × 4 = 8 مقاعد) بحجوزات مؤكدة
        var detail = svc.GetTrainDetail("TX");
        var third = detail.Carriages.First(c => c.Klass == "third");
        var codes = new List<string>();
        foreach (var seat in third.Seats)
        {
            var h = svc.PlaceHold("TX", TrainClass.Third, new[] { seat.Id }, "ممتلئ");
            codes.Add(svc.ConfirmHold(h.Id).Code);
        }

        var first = svc.JoinWaitlist("TX", TrainClass.Third, 1, "الأول");
        var second = svc.JoinWaitlist("TX", TrainClass.Third, 1, "الثاني");
        Assert.Equal(WaitStatus.Waiting, first.Status);
        Assert.Equal(1, svc.GetWaitlistPosition(first));
        Assert.Equal(2, svc.GetWaitlistPosition(second));

        // Anti-Barging: حجز مباشر ممنوع والمقاعد ممتلئة/المنتظرون موجودون
        Assert.Throws<WaitlistAheadException>(() =>
            svc.PlaceHold("TX", TrainClass.Third, new[] { "1A" }, "متسلل"));

        // إلغاء حجز واحد ⟹ ترقية رأس الطابور فقط (الأول)، والثاني ما يزال منتظراً
        Assert.True(svc.CancelBooking(codes[0]));
        Assert.Equal(WaitStatus.Promoted, svc.GetWaitlistEntry(first.Id)!.Status);
        Assert.Equal(WaitStatus.Waiting, svc.GetWaitlistEntry(second.Id)!.Status);
        Assert.NotNull(svc.GetWaitlistEntry(first.Id)!.PromotedHoldId);

        // الثاني لا يُرقّى قبل تأكيد الأول (Strict FIFO)
        var promotedHold = svc.GetWaitlistEntry(first.Id)!.PromotedHoldId!;
        svc.ConfirmHold(promotedHold);
        Assert.Equal(WaitStatus.Waiting, svc.GetWaitlistEntry(second.Id)!.Status);

        // إلغاء آخر ⟹ دور الثاني الآن
        Assert.True(svc.CancelBooking(codes[1]));
        Assert.Equal(WaitStatus.Promoted, svc.GetWaitlistEntry(second.Id)!.Status);

    }

    [Fact]
    public async Task WaitForPromotion_Monitor_WakesUpOnCancel()
    {
        var svc = NewService();
        var detail = svc.GetTrainDetail("TX");
        var third = detail.Carriages.First(c => c.Klass == "third");
        string? firstCode = null;
        foreach (var seat in third.Seats)
        {
            var h = svc.PlaceHold("TX", TrainClass.Third, new[] { seat.Id }, "ممتلئ");
            var b = svc.ConfirmHold(h.Id);
            firstCode ??= b.Code;
        }
        var entry = svc.JoinWaitlist("TX", TrainClass.Third, 1, "منتظر");
        var waitTask = Task.Run(() => svc.WaitForPromotion(entry.Id, TimeSpan.FromSeconds(10)));
        await Task.Delay(150);                    // تأكد أن الخيط نائم داخل Monitor.Wait
        Assert.True(svc.CancelBooking(firstCode!));
        bool promoted = await waitTask.WaitAsync(TimeSpan.FromSeconds(5));   // لو حدث جمود لفشل الاختبار هنا
        Assert.True(promoted);
    }

    [Fact]
    public void Statistics_ConcurrentIncrements_NoLostUpdates()
    {
        var stats = new Statistics();
        Parallel.For(0, 10000, _ =>
        {
            stats.RequestStarted();
            stats.BookingConfirmed();
            stats.RequestCompleted(1000);
        });
        var s = stats.GetSnapshot();
        Assert.Equal(10000, s.TotalRequests);      // Interlocked: لا تحديث مفقود
        Assert.Equal(10000, s.Bookings);
        Assert.Equal(0, s.ActiveRequests);
    }

    [Fact]
    public async Task StressInProcess_InvariantsHold()
    {
        // قطار كامل (56 مقعداً في الثالثة): المرحلة التسلسلية تستهلك 30 ويبقى للمتوازية مقاعد
        var stats = new Statistics();
        var events = new EventPipeline(stats);
        var svc = new BookingService(SeedData.Create(), stats, events);
        var result = await svc.RunStressAsync("T1", TrainClass.Third, attempts: 150, concurrency: 15);
        Assert.True(result.InvariantsOk, string.Join(" | ", result.Problems));
        Assert.Equal(150, result.Succeeded + result.Conflicts);
        Assert.True(result.Succeeded >= 1);
        Assert.True(result.Rps > 0);
    }
}
