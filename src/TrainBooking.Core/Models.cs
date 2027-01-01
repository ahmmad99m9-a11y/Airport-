namespace TrainBooking.Core;

/// <summary>درجة المقطورة (العربة) في القطار.</summary>
public enum TrainClass { First, Second, Third }

/// <summary>حالة المقعد. الانتقالات تتم فقط داخل قفل المقطورة (Carriage.Sync).</summary>
public enum SeatState { Free, Held, Booked }

public enum HoldStatus { Active, Confirmed, Released, Expired }

public enum WaitStatus { Waiting, Promoted, Cancelled, Expired }

public static class TrainClassExt
{
    public static string ToApi(this TrainClass k) => k switch
    {
        TrainClass.First => "first",
        TrainClass.Second => "second",
        _ => "third"
    };

    public static string LabelAr(this TrainClass k) => k switch
    {
        TrainClass.First => "الدرجة الأولى",
        TrainClass.Second => "الدرجة الثانية",
        _ => "الدرجة الثالثة"
    };

    public static TrainClass Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) throw new ArgumentException("الدرجة مطلوبة");
        return s.Trim().ToLowerInvariant() switch
        {
            "first" => TrainClass.First,
            "second" => TrainClass.Second,
            "third" => TrainClass.Third,
            _ => throw new ArgumentException($"درجة غير معروفة: {s}"),
        };
    }
}

/// <summary>
/// مقعد داخل مقطورة. الحقول الداخلية (HoldId / BookingCode) لا تُقرأ ولا تُكتب
/// إلا والخيط يمتلك قفل المقطورة — هذا هو جوهر منع الحجز المزدوج.
/// </summary>
public sealed class Seat
{
    public Seat(string id, int row, string col)
    {
        Id = id; Row = row; Col = col;
    }

    public string Id { get; }          // مثال: "3B"
    public int Row { get; }
    public string Col { get; }         // A | B | C | D
    public SeatState State { get; internal set; } = SeatState.Free;

    internal string? HoldId { get; set; }
    internal string? BookingCode { get; set; }

    public static string StateApi(SeatState s) => s switch
    {
        SeatState.Free => "free",
        SeatState.Held => "held",
        _ => "booked"
    };
}

/// <summary>
/// مقطورة من درجة واحدة داخل قطار.
/// لكل مقطورة كائن قفل مستقل (Sync) وقائمة انتظار مستقلة:
/// الحجوزات لا تلمس إلا مقطورة واحدة، لذا القفل الدقيق (Fine-grained)
/// يقلّل التنافس مقارنة بقفل عام واحد لكل النظام.
/// </summary>
public sealed class Carriage
{
    public Carriage(TrainClass klass, decimal price)
    {
        Klass = klass; Price = price;
    }

    public TrainClass Klass { get; }
    public string LabelAr => Klass.LabelAr();
    public decimal Price { get; }              // سعر المقعد الواحد
    public List<Seat> Seats { get; } = new();
    public int Capacity => Seats.Count;

    /// <summary>قفل هذه المقطورة فقط (lock) + إشارة Monitor لقائمة الانتظار.</summary>
    internal readonly object Sync = new object();

    /// <summary>طابور الانتظار FIFO — يُحمى بـ Sync حصراً.</summary>
    internal readonly List<WaitlistEntry> Waitlist = new();

    public Seat? FindSeat(string seatId)
    {
        foreach (var s in Seats)
            if (s.Id == seatId) return s;
        return null;
    }
}

public sealed class Train
{
    public Train(string id, string code, string name, string from, string to,
                 string depart, string arrive, int durationMin)
    {
        Id = id; Code = code; Name = name; From = from; To = to;
        Depart = depart; Arrive = arrive; DurationMin = durationMin;
    }

    public string Id { get; }        // داخلي: "T1"
    public string Code { get; }      // معروض: "TR-101"
    public string Name { get; }
    public string From { get; }
    public string To { get; }
    public string Depart { get; }    // "07:00"
    public string Arrive { get; }    // "13:30"
    public int DurationMin { get; }
    public List<Carriage> Carriages { get; } = new();

    public Carriage GetCarriage(TrainClass klass)
    {
        foreach (var c in Carriages)
            if (c.Klass == klass) return c;
        throw new ArgumentException($"القطار {Id} لا يحتوي مقطورة {klass}");
    }
}

/// <summary>حجز مؤقت (Hold): المقاعد محجوزة مؤقتاً لحين التأكيد أو انتهاء المهلة.</summary>
public sealed class Hold
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string TrainId { get; init; } = "";
    public string TrainCode { get; init; } = "";   // مخزّن لتجنب أخذ قفل الكتالوج داخل قفل المقطورة
    public TrainClass Klass { get; init; }
    public List<string> SeatIds { get; init; } = new();
    public string PassengerName { get; init; } = "";
    public DateTimeOffset ExpiresAt { get; init; }
    public HoldStatus Status { get; internal set; } = HoldStatus.Active;
    public string? BookingCode { get; internal set; }

    internal Carriage CarriageRef { get; init; } = null!;
    internal bool IsPromotedHold { get; init; }   // هل أُنشئ من ترقية قائمة الانتظار؟

    /// <summary>سعر المقعد (واجهة عامة آمنة لطبقة العرض دون كشف كائن المقطورة الداخلي).</summary>
    public decimal PricePerSeat => CarriageRef.Price;
}

/// <summary>حجز مؤكد نهائي (Booking) ناتج عن تأكيد Hold.</summary>
public sealed class Booking
{
    public string Code { get; init; } = "";
    public string HoldId { get; init; } = "";
    public string TrainId { get; init; } = "";
    public string TrainCode { get; init; } = "";
    public TrainClass Klass { get; init; }
    public List<string> SeatIds { get; init; } = new();
    public string PassengerName { get; init; } = "";
    public decimal TotalPrice { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public bool Cancelled { get; internal set; }

    internal Carriage CarriageRef { get; init; } = null!;
}

/// <summary>عنصر في طابور الانتظار FIFO الخاص بمقطورة ما.</summary>
public sealed class WaitlistEntry
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string TrainId { get; init; } = "";
    public string TrainCode { get; init; } = "";
    public TrainClass Klass { get; init; }
    public int PartySize { get; init; }
    public string PassengerName { get; init; } = "";
    public WaitStatus Status { get; internal set; } = WaitStatus.Waiting;
    public DateTimeOffset EnqueuedAt { get; init; }
    public DateTimeOffset? PromotedUntil { get; internal set; }
    public string? PromotedHoldId { get; internal set; }

    internal int Promotions { get; set; }   // عدد مرات الترقية (حد أقصى 3)
    internal Carriage CarriageRef { get; init; } = null!;
}

// ---------- استثناءات مجال تُترجمها طبقة HTTP إلى أكواد حالة ----------
public sealed class BookingConflictException : Exception
{
    public List<string> TakenSeats { get; }
    public BookingConflictException(List<string> taken)
        : base("المقاعد التالية محجوزة مسبقاً: " + string.Join(", ", taken)) => TakenSeats = taken;
}

public sealed class WaitlistAheadException : Exception
{
    public WaitlistAheadException()
        : base("يوجد منتظرون في الدرجة — العدالة تمنع تخطي الطابور (Anti-Barging)") { }
}

public sealed class HoldExpiredException : Exception
{
    public HoldExpiredException() : base("انتهت مهلة الحجز المؤقت") { }
}

public sealed class NotFoundDomainException : Exception
{
    public NotFoundDomainException(string what) : base($"غير موجود: {what}") { }
}

// ---------- DTOs للواجهة (JSON) ----------
public sealed record SeatDto(string Id, int Row, string Col, string State);
public sealed record CarriageSummaryDto(string Klass, string LabelAr, int SeatsTotal, int SeatsFree, decimal Price);
public sealed record TrainSummaryDto(string Id, string Code, string Name, string From, string To,
    string Depart, string Arrive, int DurationMin, List<CarriageSummaryDto> Carriages);
public sealed record CarriageMapDto(string Klass, string LabelAr, decimal Price, List<SeatDto> Seats);
public sealed record TrainDetailDto(string Id, string Code, string Name, string From, string To,
    string Depart, string Arrive, int DurationMin, List<CarriageMapDto> Carriages);
