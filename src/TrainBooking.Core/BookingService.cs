using System.Collections.Concurrent;

namespace TrainBooking.Core;

/// <summary>
/// خدمة الحجز — قلب النظام المتزامن.
///
/// سياسة الأقفال (Lock Discipline) — مفتاح منع الجمود:
///  1) ترتيب عام ثابت للأقفال: قفل الكتالوج (ReaderWriterLockSlim) ثم قفل المقطورة.
///     لا يوجد أي مسار يأخذ قفل المقطورة ثم يطلب قفل الكتالوج ⟹ لا انتظار دائري.
///  2) كل عملية تمسك قفلاً واحداً فقط في كل لحظة (لا احتفاظ متداخل بأقفال).
///  3) لا يوجد await داخل أي lock (Monitor مرتبط بالخيط) — كل المناطق الحرجة متزامنة قصيرة.
/// النتيجة: لا استبعاد متبادل مميت، لا احتفاظ وانتظار ⟹ الجمود مستحيل بالتصميم (شروط Coffman).
///
/// منع الحجز المزدوج: فحص "المقعد حر؟" وتغييره إلى Held يتم في العملية الذرية نفسها
/// داخل lock المقطورة (Check-Then-Act آمن لأن لا خيط آخر يلمس هذه المقطورة).
/// </summary>
public sealed class BookingService
{
    private readonly ReaderWriterLockSlim _catalogLock = new ReaderWriterLockSlim();
    private Dictionary<string, Train> _trains;
    private ConcurrentDictionary<string, Hold> _holds = new();
    private ConcurrentDictionary<string, Booking> _bookings = new();
    private ConcurrentDictionary<string, WaitlistEntry> _waitlistById = new();

    private readonly Statistics _stats;
    private readonly EventPipeline _events;
    private readonly TimeSpan _holdLifetime;
    private readonly TimeSpan _promotionWindow;
    private long _bookingSeq;   // Interlocked

    public BookingService(IEnumerable<Train> seed, Statistics stats, EventPipeline events,
        TimeSpan? holdLifetime = null, TimeSpan? promotionWindow = null)
    {
        _trains = seed.ToDictionary(t => t.Id);
        _stats = stats;
        _events = events;
        _holdLifetime = holdLifetime ?? TimeSpan.FromMinutes(2);
        _promotionWindow = promotionWindow ?? TimeSpan.FromSeconds(60);
    }

    // ---------- الكتالوج (قراءة كثيرة / كتابة نادرة ⟹ ReaderWriterLockSlim) ----------

    private Train ResolveTrain(string trainId)
    {
        _catalogLock.EnterReadLock();
        try
        {
            if (_trains.TryGetValue(trainId, out var t)) return t;
            throw new NotFoundDomainException($"القطار {trainId}");
        }
        finally { _catalogLock.ExitReadLock(); }
    }

    public List<TrainSummaryDto> GetTrains()
    {
        _catalogLock.EnterReadLock();
        try
        {
            var result = new List<TrainSummaryDto>();
            foreach (var t in _trains.Values)
            {
                var cars = new List<CarriageSummaryDto>();
                foreach (var c in t.Carriages)
                {
                    // لقطة متسقة لحالة المقاعد تحت قفل المقطورة
                    lock (c.Sync)
                    {
                        int free = 0;
                        foreach (var s in c.Seats) if (s.State == SeatState.Free) free++;
                        cars.Add(new CarriageSummaryDto(c.Klass.ToApi(), c.LabelAr, c.Capacity, free, c.Price));
                    }
                }
                result.Add(new TrainSummaryDto(t.Id, t.Code, t.Name, t.From, t.To,
                    t.Depart, t.Arrive, t.DurationMin, cars));
            }
            return result;
        }
        finally { _catalogLock.ExitReadLock(); }
    }

    public TrainDetailDto GetTrainDetail(string trainId)
    {
        var t = ResolveTrain(trainId);
        var cars = new List<CarriageMapDto>();
        foreach (var c in t.Carriages)
        {
            lock (c.Sync)
            {
                var seats = c.Seats.Select(s =>
                    new SeatDto(s.Id, s.Row, s.Col, Seat.StateApi(s.State))).ToList();
                cars.Add(new CarriageMapDto(c.Klass.ToApi(), c.LabelAr, c.Price, seats));
            }
        }
        return new TrainDetailDto(t.Id, t.Code, t.Name, t.From, t.To,
            t.Depart, t.Arrive, t.DurationMin, cars);
    }

    /// <summary>إعادة تعيين للعرض التجريبي (كتابة نادرة ⟹ Write Lock).</summary>
    public void Reseed(IEnumerable<Train> seed)
    {
        _catalogLock.EnterWriteLock();
        try
        {
            _trains = seed.ToDictionary(t => t.Id);
            _holds = new ConcurrentDictionary<string, Hold>();
            _bookings = new ConcurrentDictionary<string, Booking>();
            _waitlistById = new ConcurrentDictionary<string, WaitlistEntry>();
        }
        finally { _catalogLock.ExitWriteLock(); }
    }

    // ---------- الحجز المؤقت (Hold) ----------

    /// <summary>
    /// حجز ذري لمجموعة مقاعد: إما تُحجز كلها، أو لا شيء (All-or-Nothing).
    /// يتم كاملاً داخل lock المقطورة ⟹ يستحيل أن يسبق خيطٌ خيطاً آخر بين الفحص والتغيير.
    /// </summary>
    public Hold PlaceHold(string trainId, TrainClass klass, IReadOnlyList<string> seatIds, string passengerName)
    {
        if (seatIds is null || seatIds.Count == 0)
            throw new ArgumentException("يجب اختيار مقعد واحد على الأقل");
        if (seatIds.Distinct().Count() != seatIds.Count)
            throw new ArgumentException("قائمة المقاعد تحتوي تكراراً");

        var train = ResolveTrain(trainId);
        var car = train.GetCarriage(klass);

        lock (car.Sync)
        {
            // عدالة FIFO: إن كان هناك منتظرون فلا يجوز التخطي (Anti-Barging)
            foreach (var w in car.Waitlist)
                if (w.Status == WaitStatus.Waiting || w.Status == WaitStatus.Promoted)
                    throw new WaitlistAheadException();

            var seats = new List<Seat>();
            var taken = new List<string>();
            foreach (var id in seatIds)
            {
                var seat = car.FindSeat(id)
                    ?? throw new NotFoundDomainException($"المقعد {id}");
                seats.Add(seat);
                if (seat.State != SeatState.Free) taken.Add(id);
            }
            if (taken.Count > 0)
            {
                _stats.ConflictBlocked();
                _events.TryPublish("conflict",
                    $"منع حجز مزدوج: {passengerName} حاول المقاعد [{string.Join(",", taken)}] في {train.Code}/{klass.LabelAr()}");
                throw new BookingConflictException(taken);
            }

            var hold = new Hold
            {
                TrainId = trainId,
                TrainCode = train.Code,
                Klass = klass,
                SeatIds = seatIds.ToList(),
                PassengerName = passengerName,
                ExpiresAt = DateTimeOffset.Now + _holdLifetime,
                CarriageRef = car
            };
            foreach (var s in seats) { s.State = SeatState.Held; s.HoldId = hold.Id; }
            _holds[hold.Id] = hold;
            _stats.HoldCreated();
            _events.TryPublish("hold",
                $"حجز مؤقت {hold.Id} بواسطة {passengerName}: [{string.Join(",", seatIds)}] {train.Code} {klass.LabelAr()}");
            return hold;
        }
    }

    /// <summary>تأكيد الحجز: Held ⟹ Booked داخل قفل المقطورة، مع فحص انتهاء المهلة.</summary>
    public Booking ConfirmHold(string holdId)
    {
        if (!_holds.TryGetValue(holdId, out var hold))
            throw new NotFoundDomainException($"الحجز المؤقت {holdId}");
        var car = hold.CarriageRef;

        lock (car.Sync)
        {
            if (hold.Status == HoldStatus.Expired)
                throw new HoldExpiredException();
            if (hold.Status != HoldStatus.Active)
                throw new InvalidOperationException($"الحجز المؤقت في حالة {hold.Status}");
            if (DateTimeOffset.Now > hold.ExpiresAt)
            {
                ReleaseHoldLocked(hold, expired: true);
                PromoteHeadLocked(car);   // المقاعد حُرّرت ⟸ رقِّ رأس الطابور فوراً
                throw new HoldExpiredException();
            }

            long seq = Interlocked.Increment(ref _bookingSeq);
            string code = $"TRN-{100000 + seq}";
            foreach (var seatId in hold.SeatIds)
            {
                var seat = car.FindSeat(seatId)!;
                seat.State = SeatState.Booked;
                seat.HoldId = null;
                seat.BookingCode = code;
            }
            hold.Status = HoldStatus.Confirmed;
            hold.BookingCode = code;

            var booking = new Booking
            {
                Code = code,
                HoldId = hold.Id,
                TrainId = hold.TrainId,
                TrainCode = hold.TrainCode,
                Klass = hold.Klass,
                SeatIds = hold.SeatIds.ToList(),
                PassengerName = hold.PassengerName,
                TotalPrice = car.Price * hold.SeatIds.Count,
                CreatedAt = DateTimeOffset.Now,
                CarriageRef = car
            };
            _bookings[code] = booking;
            _stats.BookingConfirmed();

            // إن كان هذا Hold ناتجاً عن ترقية انتظار: أخرج صاحبه من الطابور نهائياً
            if (hold.IsPromotedHold) RemoveWaitlistByPromotedHoldLocked(car, hold.Id);

            _events.TryPublish("confirm",
                $"تأكيد حجز {code} لـ {booking.PassengerName}: [{string.Join(",", booking.SeatIds)}] {hold.TrainCode} — الإجمالي {booking.TotalPrice:0} ر.ي");
            return booking;
        }
    }

    /// <summary>إلغاء حجز مؤقت وتحرير مقاعده ثم ترقية رأس الطابور إن أمكن.</summary>
    public bool CancelHold(string holdId)
    {
        if (!_holds.TryGetValue(holdId, out var hold)) return false;
        var car = hold.CarriageRef;
        lock (car.Sync)
        {
            if (hold.Status != HoldStatus.Active) return false;
            ReleaseHoldLocked(hold, expired: false);
            _events.TryPublish("cancel",
                $"إلغاء الحجز المؤقت {hold.Id} ({hold.PassengerName}) {hold.TrainCode} {hold.Klass.LabelAr()}");
            PromoteHeadLocked(car);
            return true;
        }
    }

    /// <summary>إلغاء حجز مؤكد وتحرير مقاعده + ترقية الطابور.</summary>
    public bool CancelBooking(string code)
    {
        if (!_bookings.TryGetValue(code, out var booking) || booking.Cancelled) return false;
        var car = booking.CarriageRef;
        lock (car.Sync)
        {
            booking.Cancelled = true;
            foreach (var seatId in booking.SeatIds)
            {
                var seat = car.FindSeat(seatId)!;
                if (seat.State == SeatState.Booked && seat.BookingCode == code)
                {
                    seat.State = SeatState.Free;
                    seat.BookingCode = null;
                }
            }
            _stats.BookingCancelled();
            _events.TryPublish("cancel",
                $"إلغاء الحجز {code} ({booking.PassengerName}): حُرّرت المقاعد [{string.Join(",", booking.SeatIds)}]");
            PromoteHeadLocked(car);
            return true;
        }
    }

    /// <summary>يُستدعى دورياً من مهمة الكنّاس (Sweeper): يحرر الـ Holds المنتهية.</summary>
    public int SweepExpired()
    {
        int released = 0;
        var now = DateTimeOffset.Now;
        foreach (var hold in _holds.Values)
        {
            if (hold.Status != HoldStatus.Active || now <= hold.ExpiresAt) continue;
            var car = hold.CarriageRef;
            lock (car.Sync)
            {
                if (hold.Status != HoldStatus.Active) continue;   // إعادة فحص داخل القفل
                ReleaseHoldLocked(hold, expired: true);
                released++;
                _events.TryPublish("expire",
                    $"انتهاء مهلة الحجز المؤقت {hold.Id} ({hold.PassengerName}) وتحرير مقاعده");
                PromoteHeadLocked(car);
            }
        }
        return released;
    }

    // ---------- قائمة الانتظار FIFO + Monitor ----------

    public WaitlistEntry JoinWaitlist(string trainId, TrainClass klass, int partySize, string passengerName)
    {
        if (partySize < 1 || partySize > 8)
            throw new ArgumentException("حجم المجموعة يجب أن يكون بين 1 و 8");
        var train = ResolveTrain(trainId);
        var car = train.GetCarriage(klass);
        var entry = new WaitlistEntry
        {
            TrainId = trainId, TrainCode = train.Code, Klass = klass, PartySize = partySize,
            PassengerName = passengerName, EnqueuedAt = DateTimeOffset.Now,
            CarriageRef = car
        };
        lock (car.Sync)
        {
            car.Waitlist.Add(entry);
            _waitlistById[entry.Id] = entry;
            _stats.WaitlistJoined();
            _events.TryPublish("waitlist",
                $"{passengerName} انضم لطابور {train.Code}/{klass.LabelAr()} (مجموعة {partySize}) — الموضع #{car.Waitlist.Count(w => w.Status == WaitStatus.Waiting || w.Status == WaitStatus.Promoted)}");
            PromoteHeadLocked(car);   // قد تكون هناك مقاعد حرة أصلاً ⟹ ترقية فورية للرأس
        }
        return entry;
    }

    public WaitlistEntry? GetWaitlistEntry(string id) =>
        _waitlistById.TryGetValue(id, out var e) ? e : null;

    /// <summary>موضع العنصر الحالي في الطابور (1 = الرأس). للعرض في الواجهة.</summary>
    public int GetWaitlistPosition(WaitlistEntry entry)
    {
        var car = entry.CarriageRef;
        lock (car.Sync)
        {
            int pos = 0;
            foreach (var w in car.Waitlist)
            {
                if (w.Status == WaitStatus.Cancelled || w.Status == WaitStatus.Expired) continue;
                pos++;
                if (w.Id == entry.Id) return pos;
            }
            return pos;
        }
    }

    public bool LeaveWaitlist(string id)
    {
        if (!_waitlistById.TryGetValue(id, out var entry)) return false;
        var car = entry.CarriageRef;
        lock (car.Sync)
        {
            if (entry.Status == WaitStatus.Promoted && entry.PromotedHoldId is not null
                && _holds.TryGetValue(entry.PromotedHoldId, out var h)
                && h.Status == HoldStatus.Active)
                ReleaseHoldLocked(h, expired: false);
            entry.Status = WaitStatus.Cancelled;
            car.Waitlist.Remove(entry);
            _events.TryPublish("waitlist", $"{entry.PassengerName} غادر طابور الانتظار");
            PromoteHeadLocked(car);
            return true;
        }
    }

    /// <summary>
    /// انتظار الترقية عبر Monitor.Wait — الواجهة المتزامنة المخصصة للعملاء
    /// المحاكاين في الكونسول (الخادم HTTP يستخدم الاستطلاع Polling بدل حجز خيط).
    /// نستخدم while وليس if حول Wait للحماية من الاستيقاظ الكاذب (Spurious Wakeup)
    /// ومن سبق خيط آخر للاستحواذ على المورد.
    /// </summary>
    public bool WaitForPromotion(string waitlistId, TimeSpan timeout)
    {
        if (!_waitlistById.TryGetValue(waitlistId, out var entry)) return false;
        var car = entry.CarriageRef;
        lock (car.Sync)
        {
            var deadline = DateTimeOffset.Now + timeout;
            while (entry.Status == WaitStatus.Waiting)
            {
                var remaining = deadline - DateTimeOffset.Now;
                if (remaining <= TimeSpan.Zero) return false;
                if (!Monitor.Wait(car.Sync, remaining)) return false;   // انقضت المهلة
            }
            return entry.Status == WaitStatus.Promoted;
        }
    }

    // ---------- دوال داخلية: تُستدعى دائماً والخيط يمتلك car.Sync ----------

    private void ReleaseHoldLocked(Hold hold, bool expired)
    {
        var car = hold.CarriageRef;
        foreach (var seatId in hold.SeatIds)
        {
            var seat = car.FindSeat(seatId)!;
            if (seat.State == SeatState.Held && seat.HoldId == hold.Id)
            {
                seat.State = SeatState.Free;
                seat.HoldId = null;
            }
        }
        hold.Status = expired ? HoldStatus.Expired : HoldStatus.Released;

        if (hold.IsPromotedHold)
        {
            // صاحب الترقية لم يؤكد: يعود منتظراً في موضعه (يحتفظ بأولويته FIFO)
            foreach (var w in car.Waitlist)
            {
                if (w.PromotedHoldId == hold.Id && w.Status == WaitStatus.Promoted)
                {
                    w.PromotedHoldId = null;
                    w.PromotedUntil = null;
                    if (w.Promotions >= 3)
                    {
                        w.Status = WaitStatus.Expired;
                        car.Waitlist.Remove(w);
                        _events.TryPublish("waitlist",
                            $"انتهت فرص {w.PassengerName} في طابور الانتظار بعد 3 ترقيات دون تأكيد");
                    }
                    else w.Status = WaitStatus.Waiting;
                    break;
                }
            }
        }
    }

    private void RemoveWaitlistByPromotedHoldLocked(Carriage car, string holdId)
    {
        for (int i = 0; i < car.Waitlist.Count; i++)
        {
            if (car.Waitlist[i].PromotedHoldId == holdId)
            {
                car.Waitlist.RemoveAt(i);
                return;
            }
        }
    }

    /// <summary>
    /// ترقية رأس الطابور فقط (Strict FIFO — لا قفز): إن وُجدت له مقاعد حرة كافية
    /// تُحجز له مؤقتاً (Hold داخلي) ويُستيقظ منتظروه بـ PulseAll.
    /// تُستدعى حصراً من داخل lock المقطورة، لذا الفحص والحجز ذريان معاً.
    /// </summary>
    private void PromoteHeadLocked(Carriage car)
    {
        // احترام وضع "Promoted" قائم: لا نرقّي من بعده حتى يُحسم أمره
        WaitlistEntry? head = null;
        foreach (var w in car.Waitlist)
        {
            if (w.Status == WaitStatus.Promoted) return;
            if (w.Status == WaitStatus.Waiting) { head = w; break; }
        }
        if (head is null) return;

        var freeSeats = car.Seats.Where(s => s.State == SeatState.Free).ToList();
        if (freeSeats.Count < head.PartySize) return;   // لا مقاعد كافية للرأس ⟹ ينتظر الجميع (عدالة صارمة)

        var chosen = freeSeats.Take(head.PartySize).Select(s => s.Id).ToList();
        var hold = new Hold
        {
            TrainId = head.TrainId,
            TrainCode = head.TrainCode,
            Klass = head.Klass,
            SeatIds = chosen,
            PassengerName = head.PassengerName,
            ExpiresAt = DateTimeOffset.Now + _promotionWindow,
            CarriageRef = car,
            IsPromotedHold = true
        };
        foreach (var seatId in chosen)
        {
            var seat = car.FindSeat(seatId)!;
            seat.State = SeatState.Held;
            seat.HoldId = hold.Id;
        }
        _holds[hold.Id] = hold;
        head.Status = WaitStatus.Promoted;
        head.PromotedHoldId = hold.Id;
        head.PromotedUntil = hold.ExpiresAt;
        head.Promotions++;
        _stats.HoldCreated();
        _stats.PromotionMade();

        _events.TryPublish("promote",
            $"ترقية من الطابور: {head.PassengerName} حصل على [{string.Join(",", chosen)}] في {head.TrainCode} {car.Klass.LabelAr()} (مهلة {(_promotionWindow.TotalSeconds):0} ث)");
        Monitor.PulseAll(car.Sync);   // أيقظ منتظري WaitForPromotion
    }

    // ---------- التحقق من الثوابت (Invariant) — لإثبات غياب السباقات ----------

    public (bool Ok, List<string> Problems) VerifyInvariants()
    {
        var problems = new List<string>();
        _catalogLock.EnterReadLock();
        try
        {
            foreach (var train in _trains.Values)
            foreach (var car in train.Carriages)
            {
                lock (car.Sync)
                {
                    foreach (var seat in car.Seats)
                    {
                        // كل مقعد مُحتسب مرة واحدة كحد أقصى في الحجوزات الفعالة
                        int bookings = _bookings.Values.Count(b =>
                            !b.Cancelled && b.CarriageRef == car && b.SeatIds.Contains(seat.Id));
                        int holds = _holds.Values.Count(h =>
                            h.Status == HoldStatus.Active && h.CarriageRef == car && h.SeatIds.Contains(seat.Id));
                        if (seat.State == SeatState.Booked && bookings != 1)
                            problems.Add($"{train.Id}/{car.Klass} مقعد {seat.Id}: Booked لكن bookings={bookings}");
                        if (seat.State == SeatState.Held && holds != 1)
                            problems.Add($"{train.Id}/{car.Klass} مقعد {seat.Id}: Held لكن holds={holds}");
                        if (seat.State == SeatState.Free && (bookings > 0 || holds > 0))
                            problems.Add($"{train.Id}/{car.Klass} مقعد {seat.Id}: Free لكن له booking/hold");
                        if (bookings > 1)
                            problems.Add($"{train.Id}/{car.Klass} مقعد {seat.Id}: حجز مزدوج! bookings={bookings}");
                    }
                }
            }
        }
        finally { _catalogLock.ExitReadLock(); }
        return (problems.Count == 0, problems);
    }

    // ---------- اختبار إجهاد داخل العملية (يُستخدم من API الإدارة) ----------

    public sealed record StressResult(
        int Attempts, int Succeeded, int Conflicts, long ElapsedMs, double Rps,
        double AvgMs, double P95Ms, double SequentialRps, double Speedup,
        bool InvariantsOk, List<string> Problems);

    /// <summary>
    /// مرحلة تسلسلية (خط أساس): تأكيد حجوزات متتالية على مقاعد مختلفة،
    /// ثم مرحلة متوازية: محاولات متزامنة عبر Task.WhenAll محكومة بـ SemaphoreSlim.
    /// في كلتا المرحلتين كل محاولة = PlaceHold + ConfirmHold.
    /// </summary>
    public async Task<StressResult> RunStressAsync(string trainId, TrainClass klass,
        int attempts, int concurrency, CancellationToken ct = default)
    {
        var train = ResolveTrain(trainId);
        var car = train.GetCarriage(klass);

        // اختيار مقاعد حرة مبدئياً (للمرحلة التسلسلية أولاً)
        List<string> freeIds;
        lock (car.Sync) freeIds = car.Seats.Where(s => s.State == SeatState.Free).Select(s => s.Id).ToList();

        // --- المرحلة التسلسلية (Baseline) ---
        int seqAttempts = Math.Min(30, freeIds.Count);
        int seqOk = 0;
        var swSeq = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < seqAttempts; i++)
        {
            try
            {
                var h = PlaceHold(trainId, klass, new[] { freeIds[i] }, $"Seq-{i}");
                ConfirmHold(h.Id);
                seqOk++;
            }
            catch (BookingConflictException) { /* مقعد استُهلك */ }
            catch (WaitlistAheadException) { break; }
        }
        swSeq.Stop();
        double seqRps = swSeq.Elapsed.TotalSeconds > 0 ? seqOk / swSeq.Elapsed.TotalSeconds : 0;

        // --- المرحلة المتوازية ---
        // ملاحظة: كائن Random واحد غير آمن خيطياً! كل مهمة تبني بذرتها من رقم المحاولة.
        var latencies = new ConcurrentBag<double>();
        int succeeded = 0, conflicts = 0;
        using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var tasks = new Task[attempts];
        for (int i = 0; i < attempts; i++)
        {
            int idx = i;
            tasks[i] = Task.Run(async () =>
            {
                await gate.WaitAsync(ct);
                var opSw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var rnd = new Random(12345 + idx * 7919);
                    string seatId;
                    lock (car.Sync)
                    {
                        var currentlyFree = car.Seats.Where(s => s.State == SeatState.Free).ToList();
                        seatId = currentlyFree.Count == 0
                            ? car.Seats[rnd.Next(car.Seats.Count)].Id
                            : currentlyFree[rnd.Next(currentlyFree.Count)].Id;
                    }
                    var h = PlaceHold(trainId, klass, new[] { seatId }, $"Stress-{idx}");
                    ConfirmHold(h.Id);
                    Interlocked.Increment(ref succeeded);
                }
                catch (BookingConflictException) { Interlocked.Increment(ref conflicts); }
                catch (WaitlistAheadException) { Interlocked.Increment(ref conflicts); }
                catch (HoldExpiredException) { Interlocked.Increment(ref conflicts); }
                finally
                {
                    opSw.Stop();
                    latencies.Add(opSw.Elapsed.TotalMilliseconds);
                    gate.Release();
                }
            }, ct);
        }
        await Task.WhenAll(tasks);
        sw.Stop();

        var sorted = latencies.OrderBy(x => x).ToArray();
        double avg = sorted.Length == 0 ? 0 : sorted.Average();
        double p95 = sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
        double rps = sw.Elapsed.TotalSeconds > 0 ? attempts / sw.Elapsed.TotalSeconds : 0;

        var (ok, problems) = VerifyInvariants();
        _events.TryPublish("stress",
            $"اختبار إجهاد {train.Code}/{klass.LabelAr()}: {attempts} محاولة، نجاح {succeeded}، منع مزدوج {conflicts}، RPS={rps:0}، سلامة الثوابت={ok}");
        return new StressResult(attempts, succeeded, conflicts, sw.ElapsedMilliseconds, rps,
            avg, p95, seqRps, seqRps > 0 ? rps / seqRps : 0, ok, problems);
    }
}
