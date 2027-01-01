namespace TrainBooking.Core;

/// <summary>
/// بيانات تجريبية: 5 رحلات، لكل قطار 3 مقطورات (درجة أولى/ثانية/ثالثة).
/// الدرجة الأولى: 6 صفوف × 4 = 24 مقعداً (مساحة أوسع، سعر أعلى)
/// الدرجة الثانية: 10 صفوف × 4 = 40 مقعداً
/// الدرجة الثالثة: 14 صفوف × 4 = 56 مقعداً
/// </summary>
public static class SeedData
{
    public static Carriage MakeCarriage(TrainClass klass, int rows, decimal price)
    {
        var c = new Carriage(klass, price);
        string[] cols = { "A", "B", "C", "D" };   // B | ممر | C
        for (int r = 1; r <= rows; r++)
            foreach (var col in cols)
                c.Seats.Add(new Seat($"{r}{col}", r, col));
        return c;
    }

    public static Train MakeTrain(string id, string code, string name, string from, string to,
        string depart, string arrive, int durationMin,
        decimal p1, decimal p2, decimal p3)
    {
        var t = new Train(id, code, name, from, to, depart, arrive, durationMin);
        t.Carriages.Add(MakeCarriage(TrainClass.First, 6, p1));
        t.Carriages.Add(MakeCarriage(TrainClass.Second, 10, p2));
        t.Carriages.Add(MakeCarriage(TrainClass.Third, 14, p3));
        return t;
    }

    /// <summary>قطار صغير للاختبارات الوحدوية (صفّان في كل درجة).</summary>
    public static Train MakeTestTrain()
    {
        var t = new Train("TX", "TR-X", "قطار الاختبار", "أ", "ب", "08:00", "10:00", 120);
        t.Carriages.Add(MakeCarriage(TrainClass.First, 2, 100));
        t.Carriages.Add(MakeCarriage(TrainClass.Second, 2, 60));
        t.Carriages.Add(MakeCarriage(TrainClass.Third, 2, 30));
        return t;
    }

    public static List<Train> Create()
    {
        return new List<Train>
        {
            MakeTrain("T1","TR-101","قطار السلام السريع","صنعاء","عدن","07:00","13:30",390,15000,9000,5000),
            MakeTrain("T2","TR-102","قطار السلام السريع","عدن","صنعاء","08:00","14:30",390,15000,9000,5000),
            MakeTrain("T3","TR-103","قطار الحديدة الساحلي","صنعاء","الحديدة","09:00","12:00",180,9000,5500,3000),
            MakeTrain("T4","TR-104","قطار الحديدة الساحلي","الحديدة","صنعاء","15:00","18:00",180,9000,5500,3000),
            MakeTrain("T5","TR-105","قطار حضرموت","عدن","المكلا","06:30","11:00",270,12000,7000,4000),
        };
    }
}
