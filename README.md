# 🚆 قطارنا — نظام حجز تذاكر قطار متزامن (Train Booking System)

[![Build, Test & Smoke (.NET 8)](https://github.com/ahmmad99m9-a11y/Airport-/actions/workflows/build.yml/badge.svg?branch=arena%2Ff8118cdd-airport)](https://github.com/ahmmad99m9-a11y/Airport-/actions/workflows/build.yml)

> البناء والاختبارات الوحدوية واختبار التشغيل (Smoke) تعمل آلياً على **GitHub Actions** مع كل push — الشارة أعلاه تعكس حالة آخر تشغيل على هذا الفرع.

مشروع **البرمجة المتزامنة — الوحدة الخامسة (المشروع التطبيقي)**:
خادم C# (.NET 8) متعدد الخيوط + واجهة ويب عصرية عربية (مسافر / لوحة خادم)،
بثلاث درجات سفر (**الأولى / الثانية / الثالثة**) لكل قطار.

الفكرة المحورية التي يختبرها الدكتور: **عدة عملاء يحجزون في آنٍ واحد دون أي حجز مزدوج،
مع عدالة FIFO عند الامتلاء، وبدون جمود** — وكل ذلك بإثبات بالاختبار والقياس، لا بالادعاء.

---

## ▶ التشغيل (C# — النسخة الأصلية للتسليم)

يتطلب [.NET 8 SDK](https://dotnet.microsoft.com/download) (أو Visual Studio 2022):

```bash
# من جذر المستودع
dotnet run --project src/TrainBooking.Server
# ثم افتح: http://localhost:8080
```

أوضاع إضافية:

```bash
# خادم + مسافرون محاكون متزامنون لمدة 60 ثانية (رائع للعرض الحي)
dotnet run --project src/TrainBooking.Server -- --bots=60

# في نافذة ثانية: اختبار إجهاد HTTP ضد الخادم العامل
dotnet run --project src/TrainBooking.Server -- --stress --attempts=300 --concurrency=50

# خيارات: --port=8080 --max-concurrency=100 --hold-seconds=120
```

اختبارات الوحدة:

```bash
dotnet test TrainBookingSystem.sln
```

أو افتح `TrainBookingSystem.sln` في Visual Studio واضغط F5.

## ▶ نسخة المعاينة Node (للتجربة الفورية دون .NET)

`demo/server.js` مرآة مطابقة (نفس REST API ونفس منطق الحجز/العدالة، تخدم نفس `wwwroot`)
تعمل بـ Node 18+ فقط:

```bash
node demo/server.js     # http://localhost:8080
```

> المشروع الأصلي المقدَّم للدكتور هو نسخة C# في `src/`. نسخة Node بديل عرض/معاينة فقط
> لأن بيئة التطوير الأولى لم تحوِ .NET SDK — المنطق والواجهة متطابقان ملفاً بملف.

---

## 🗂 بنية المشروع

```
TrainBookingSystem.sln
src/
  TrainBooking.Core/            ← قلب المزامنة (لا خادم هنا)
    Models.cs                   قطار/مقطورة/مقعد/حجز/انتظار + استثناءات المجال
    BookingService.cs           ★ المناطق الحرجة: lock لكل مقطورة، FIFO+Monitor، التحقق من الثوابت، إجهاد داخلي
    Statistics.cs               عدادات Interlocked + متوسط زمن تحت lock
    EventPipeline.cs            قناة Channel محدودة ← مستهلك سجل تدقيق (Producer/Consumer)
    Watchdog.cs                 كشف التعليق والتشبع كل 5 ثوانٍ
    SeedData.cs                 5 رحلات × 3 درجات (24/40/56 مقعداً)
  TrainBooking.Server/
    WebServer.cs                ★ خادم TcpListener + SemaphoreSlim(100) + REST + ملفات ثابتة
    SimulatedClients.cs         عملاء محاكاة يستخدمون Monitor.Wait حقيقياً
    HttpStressTest.cs           إجهاد HTTP خارجي (نمط المشروع النموذجي في المحاضرة)
    Program.cs                  نقطة الدخول: serve / --bots / --stress
    wwwroot/                    الواجهة: index.html + styles.css + app.js (عميل + لوحة خادم)
tests/TrainBooking.Tests/       9 اختبارات وحدوية (سباقات/جمود/عدالة/إحصاءات)
demo/server.js                  مرآة Node للمعاينة الفورية
REPORT.md                       تقرير المشروع بصيغة الدكتور المطلوبة
```

## 🔧 آليات المزامنة أين ولماذا؟

| الآلية | أين | لماذا (تبرير مختصر) |
|---|---|---|
| `lock` لكل مقطورة | `BookingService` (فحص+حجز المقعد) | أقل تنافس من قفل عام؛ الفحص والتغيير ذريّان ⟹ الحجز المزدوج مستحيل |
| `SemaphoreSlim(100)` | بوابة قبول الخادم + عميل الإجهاد | `lock` يسمح بـ 1 فقط؛ نحتاج N معالجات متزامنة مع Backpressure |
| `Monitor.Wait/PulseAll` + `while` | انتظار ترقية الطابور في المحاكاة | إيقاظ مشروط بلا Busy-Wait؛ `while` ضد الاستيقاظ الكاذب |
| `Channel` محدودة (1000) | أحداث الحجز ← سجل التدقيق | async أصلي + ضغط خلفي بدل BlockingCollection/قوائم غير محدودة |
| `Interlocked` | عدادات الإحصاءات والـ Watchdog | أسرع من lock للزيادات المفردة ولا تحديث مفقود |
| `ReaderWriterLockSlim` | كتالوج القطارات | قراءات كثيرة جداً وكتابة (Reset) نادرة |
| `CancellationTokenSource` | إيقاف الخادم/البوتات/الحلقات | إيقاف آمن يتيح للعمليات الجارية الانتهاء |
| Watchdog | مهمة خلفية كل 5 ثوانٍ | يرصد التوقف (لا تقدّم رغم نشاط) والتشبع |

**منع الجمود:** كل عملية تمسك قفلاً واحداً في اللحظة، وترتيب الأقفال ثابت
(كتالوج ⟹ مقطورة) ولا أحد يعكسه ⟹ لا انتظار دائري (تفصيل في `REPORT.md`).

## 🌐 REST API

| المسار | الوصف |
|---|---|
| `GET /api/trains` · `GET /api/trains/{id}` | الرحلات وخريطة مقاعد كل درجة |
| `POST /api/holds` | حجز مؤقت ذري (الكل أو لا شيء) — `409 taken` / `409 waitlist_ahead` |
| `POST /api/holds/{id}/confirm` | تأكيد نهائي — `410` عند انتهاء المهلة |
| `DELETE /api/holds/{id}` | إلغاء مؤقت وتحرير فوري + ترقية الطابور |
| `POST /api/bookings/{code}/cancel` | إلغاء حجز مؤكد |
| `POST /api/waitlist` · `GET /api/waitlist/{id}` · `DELETE` | طابور FIFO وترقيات |
| `GET /api/stats` · `GET /api/events` | إحصاءات حية وسجل الأحداث (للوحة الخادم) |
| `POST /api/admin/stress` · `/reset` · `/bots` | إجهاد / تصفير / محاكاة عملاء |

## 🎓 ملاحظات التسليم

- التقرير الكامل بصيغة المقرر: `REPORT.md` (يُصدَّر PDF من Word/Pandoc، وملحق العرض وأسئلة اللجنة داخله).
- أكمل خانات أسماء الفريق/المحاضر في أعلى التقرير.
- أرقام الأداء في التقرير مقيسة فعلياً من نسخة العرض؛ شغّل `--stress` على نسخة C#
  في جهازك وأضف أرقام .NET الحقيقية في جدول القسم 7 قبل التسليم.
