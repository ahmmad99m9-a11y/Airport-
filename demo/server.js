#!/usr/bin/env node
/*
 * نسخة Node.js مرآة (Mirror) لخادم C# — تعمل لأغراض المعاينة والعرض الفوري.
 *
 * لماذا توجد؟ لأن بيئة المعاينة هنا لا تحوي .NET SDK، فهذه النسخة تنفذ
 * نفس الـ REST API ونفس منطق الحجز/العدالة/الإجهاد حرفياً، وتخدم
 * نفس ملفات الواجهة (wwwroot) دون أي تعديل.
 *
 * بدائل آليات C# في جافاسكربت (أحادية الخيط):
 *  - lock لكل مقطورة      ← Mutex بسلسلة Promises (يُمرّر التنفيذ بالتتابع داخل المنطقة الحرجة)
 *  - SemaphoreSlim(100)   ← Semaphore بعدّاد ومنتظرين FIFO
 *  - Channel              ← طابور محدود + مستهلك دوري يكتب سجل التدقيق
 *  - Interlocked          ← عدّادات (خيط واحد: لا تزاحم بطبيعته، والكود يحاكي البنية)
 *  - Monitor.Wait         ← استطلاع دوري لحالة الترقية في وضع المحاكاة (المسار HTTP أصلاً Polling)
 *
 * المشروع الأصلي المراد تقديمه للدكتور هو نسخة C# في ‎src/TrainBooking.Server‎
 * (dotnet run) — راجع README.md
 */
'use strict';
const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');

const PORT = parseInt(process.env.PORT || '8080', 10);
const MAX_CONCURRENCY = 100;
const HOLD_LIFETIME_MS = (parseInt(process.env.HOLD_SECONDS || '120', 10)) * 1000;
const PROMOTION_WINDOW_MS = 60_000;

/* ---------------- بدائيات تزامن (محاكاة وفيّة لبنية C#) ---------------- */
class Mutex {
  constructor() { this._tail = Promise.resolve(); }
  async run(fn) {
    let release;
    const mine = new Promise(r => { release = r; });
    const prev = this._tail;
    this._tail = prev.then(() => mine);
    await prev;
    try { return await fn(); } finally { release(); }
  }
}
class Semaphore {
  constructor(n) { this._n = n; this._waiters = []; }
  get available() { return this._n; }
  async acquire() {
    if (this._n > 0) { this._n--; return; }
    await new Promise(r => this._waiters.push(r));
    this._n--;
  }
  release() {
    this._n++;
    const next = this._waiters.shift();
    if (next) next();
  }
}
function mulberry32(seed) {
  let a = seed >>> 0;
  return function () {
    a |= 0; a = (a + 0x6D2B79F5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

/* ---------------- البيانات الأولية (مطابقة لـ SeedData.cs) ---------------- */
const CLASS_LABEL = { first: 'الدرجة الأولى', second: 'الدرجة الثانية', third: 'الدرجة الثالثة' };
function makeCarriage(klass, rows, price) {
  const seats = [];
  for (let r = 1; r <= rows; r++)
    for (const col of ['A', 'B', 'C', 'D'])
      seats.push({ id: `${r}${col}`, row: r, col, state: 'free', holdId: null, bookingCode: null });
  return { klass, labelAr: CLASS_LABEL[klass], price, seats, waitlist: [], mutex: new Mutex() };
}
function makeTrain(id, code, name, from, to, depart, arrive, durationMin, p1, p2, p3) {
  return {
    id, code, name, from, to, depart, arrive, durationMin,
    carriages: [makeCarriage('first', 6, p1), makeCarriage('second', 10, p2), makeCarriage('third', 14, p3)]
  };
}
function seedTrains() {
  return [
    makeTrain('T1', 'TR-101', 'قطار السلام السريع', 'صنعاء', 'عدن', '07:00', '13:30', 390, 15000, 9000, 5000),
    makeTrain('T2', 'TR-102', 'قطار السلام السريع', 'عدن', 'صنعاء', '08:00', '14:30', 390, 15000, 9000, 5000),
    makeTrain('T3', 'TR-103', 'قطار الحديدة الساحلي', 'صنعاء', 'الحديدة', '09:00', '12:00', 180, 9000, 5500, 3000),
    makeTrain('T4', 'TR-104', 'قطار الحديدة الساحلي', 'الحديدة', 'صنعاء', '15:00', '18:00', 180, 9000, 5500, 3000),
    makeTrain('T5', 'TR-105', 'قطار حضرموت', 'عدن', 'المكلا', '06:30', '11:00', 270, 12000, 7000, 4000)
  ];
}

/* ---------------- الحالة والإحصاءات والأحداث ---------------- */
let S;
function resetState() {
  S = {
    trains: seedTrains(),
    holds: new Map(), bookings: new Map(), waitlistById: new Map(),
    bookingSeq: 0, botsActive: 0,
    stats: { totalRequests: 0, activeRequests: 0, totalMs: 0, bookings: 0, holds: 0, conflictsBlocked: 0, cancellations: 0, waitlistJoins: 0, promotions: 0, droppedEvents: 0, startedAt: Date.now() },
    reqTimes: []
  };
}
resetState();

const channelQueue = [];
const audit = [];
function publish(type, message) {
  if (channelQueue.length >= 1000) { S.stats.droppedEvents++; return false; }
  channelQueue.push({ ts: new Date(), type, message });
  return true;
}
setInterval(() => {   // مستهلك القناة
  while (channelQueue.length) {
    const ev = channelQueue.shift();
    audit.push(ev);
    if (audit.length > 300) audit.shift();
    console.log(`[${ev.type}] ${ev.message}`);
  }
}, 200);

let lastWatchTotal = -1, staleStreak = 0;
setInterval(() => {   // Watchdog
  const st = S.stats;
  const msg = `[Watchdog] إجمالي=${st.totalRequests} | نشط=${st.activeRequests} | حجوزات=${st.bookings} | مزدوجة ممنوعة=${st.conflictsBlocked}`;
  console.log(msg); publish('watchdog', msg);
  if (st.activeRequests >= MAX_CONCURRENCY) publish('watchdog', `[Watchdog] ⚠️ تحذير: وصلنا للحد الأقصى من التزامن (${MAX_CONCURRENCY})`);
  if (st.activeRequests > 0 && st.totalRequests === lastWatchTotal) {
    if (++staleStreak >= 3) publish('watchdog', '[Watchdog] 🚨 اشتباه تعليق/جمود: نشاط موجود لكن لا تقدّم في إجمالي الطلبات!');
  } else staleStreak = 0;
  lastWatchTotal = st.totalRequests;
}, 5000);

/* ---------------- أخطاء المجال ---------------- */
class ApiError extends Error {
  constructor(status, error, message, extra = {}) { super(message); this.status = status; this.error = error; this.extra = extra; }
}
const notFound = what => new ApiError(404, 'not_found', `غير موجود: ${what}`);

/* ---------------- حلّ الكيانات ---------------- */
function resolveTrain(id) {
  const t = S.trains.find(x => x.id === id);
  if (!t) throw notFound(`القطار ${id}`);
  return t;
}
function resolveCarriage(train, klass) {
  if (!['first', 'second', 'third'].includes(klass)) throw new ApiError(400, 'bad_request', `درجة غير معروفة: ${klass}`);
  return train.carriages.find(c => c.klass === klass);
}
const findSeat = (car, id) => car.seats.find(s => s.id === id);
const newId = () => Math.random().toString(16).slice(2, 14);

/* ---------------- منطق الحجز (داخل قفل المقطورة always) ---------------- */
function releaseHoldLocked(hold, expired) {
  const car = hold.carriage;
  for (const seatId of hold.seatIds) {
    const seat = findSeat(car, seatId);
    if (seat && seat.state === 'held' && seat.holdId === hold.id) { seat.state = 'free'; seat.holdId = null; }
  }
  hold.status = expired ? 'expired' : 'released';
  if (hold.isPromotedHold) {
    const w = car.waitlist.find(x => x.promotedHoldId === hold.id && x.status === 'promoted');
    if (w) {
      w.promotedHoldId = null; w.promotedUntil = null;
      if (w.promotions >= 3) {
        w.status = 'expired';
        car.waitlist = car.waitlist.filter(x => x !== w);
        publish('waitlist', `انتهت فرص ${w.passengerName} في طابور الانتظار بعد 3 ترقيات دون تأكيد`);
      } else w.status = 'waiting';
    }
  }
}

function promoteHeadLocked(car) {
  let head = null;
  for (const w of car.waitlist) {
    if (w.status === 'promoted') return;
    if (w.status === 'waiting') { head = w; break; }
  }
  if (!head) return;
  const freeSeats = car.seats.filter(s => s.state === 'free');
  if (freeSeats.length < head.partySize) return;
  const chosen = freeSeats.slice(0, head.partySize).map(s => s.id);
  const hold = {
    id: newId(), trainId: head.trainId, trainCode: head.trainCode, klass: head.klass,
    seatIds: chosen, passengerName: head.passengerName,
    expiresAt: Date.now() + PROMOTION_WINDOW_MS, status: 'active',
    carriage: car, isPromotedHold: true
  };
  for (const seatId of chosen) { const seat = findSeat(car, seatId); seat.state = 'held'; seat.holdId = hold.id; }
  S.holds.set(hold.id, hold);
  head.status = 'promoted'; head.promotedHoldId = hold.id;
  head.promotedUntil = hold.expiresAt; head.promotions++;
  S.stats.holds++; S.stats.promotions++;
  publish('promote', `ترقية من الطابور: ${head.passengerName} حصل على [${chosen.join(',')}] في ${head.trainCode} ${car.labelAr} (مهلة ${PROMOTION_WINDOW_MS / 1000} ث)`);
}

async function placeHold(trainId, klass, seatIds, passengerName) {
  if (!Array.isArray(seatIds) || seatIds.length === 0) throw new ApiError(400, 'bad_request', 'يجب اختيار مقعد واحد على الأقل');
  if (new Set(seatIds).size !== seatIds.length) throw new ApiError(400, 'bad_request', 'قائمة المقاعد تحتوي تكراراً');
  const train = resolveTrain(trainId);
  const car = resolveCarriage(train, klass);
  return car.mutex.run(() => {
    for (const w of car.waitlist)
      if (w.status === 'waiting' || w.status === 'promoted')
        throw new ApiError(409, 'waitlist_ahead', 'يوجد منتظرون في الدرجة — العدالة تمنع تخطي الطابور (Anti-Barging)');
    const taken = [];
    const seats = [];
    for (const id of seatIds) {
      const seat = findSeat(car, id);
      if (!seat) throw notFound(`المقعد ${id}`);
      seats.push(seat);
      if (seat.state !== 'free') taken.push(id);
    }
    if (taken.length) {
      S.stats.conflictsBlocked++;
      publish('conflict', `منع حجز مزدوج: ${passengerName} حاول المقاعد [${taken.join(',')}] في ${train.code}/${car.labelAr}`);
      throw new ApiError(409, 'taken', 'المقاعد التالية محجوزة مسبقاً: ' + taken.join(', '), { takenSeats: taken });
    }
    const hold = {
      id: newId(), trainId, trainCode: train.code, klass, seatIds: [...seatIds],
      passengerName, expiresAt: Date.now() + HOLD_LIFETIME_MS, status: 'active', carriage: car, isPromotedHold: false
    };
    for (const s of seats) { s.state = 'held'; s.holdId = hold.id; }
    S.holds.set(hold.id, hold);
    S.stats.holds++;
    publish('hold', `حجز مؤقت ${hold.id} بواسطة ${passengerName}: [${seatIds.join(',')}] ${train.code} ${car.labelAr}`);
    return hold;
  });
}

async function confirmHold(holdId) {
  const hold = S.holds.get(holdId);
  if (!hold) throw notFound(`الحجز المؤقت ${holdId}`);
  const car = hold.carriage;
  return car.mutex.run(() => {
    if (hold.status === 'expired') throw new ApiError(410, 'expired', 'انتهت مهلة الحجز المؤقت');
    if (hold.status !== 'active') throw new ApiError(409, 'invalid_state', `الحجز المؤقت في حالة ${hold.status}`);
    if (Date.now() > hold.expiresAt) {
      releaseHoldLocked(hold, true);
      promoteHeadLocked(car);   // المقاعد حُرّرت ⟸ رقِّ رأس الطابور فوراً
      throw new ApiError(410, 'expired', 'انتهت مهلة الحجز المؤقت');
    }
    const code = `TRN-${100000 + (++S.bookingSeq)}`;
    for (const seatId of hold.seatIds) {
      const seat = findSeat(car, seatId);
      seat.state = 'booked'; seat.holdId = null; seat.bookingCode = code;
    }
    hold.status = 'confirmed'; hold.bookingCode = code;
    const booking = {
      code, holdId: hold.id, trainId: hold.trainId, trainCode: hold.trainCode, klass: hold.klass,
      seatIds: [...hold.seatIds], passengerName: hold.passengerName,
      totalPrice: car.price * hold.seatIds.length, createdAt: new Date(), cancelled: false, carriage: car
    };
    S.bookings.set(code, booking);
    S.stats.bookings++;
    if (hold.isPromotedHold) {
      const idx = car.waitlist.findIndex(w => w.promotedHoldId === hold.id);
      if (idx >= 0) car.waitlist.splice(idx, 1);
    }
    publish('confirm', `تأكيد حجز ${code} لـ ${booking.passengerName}: [${booking.seatIds.join(',')}] ${hold.trainCode} — الإجمالي ${booking.totalPrice} ر.ي`);
    return booking;
  });
}

async function cancelHold(holdId) {
  const hold = S.holds.get(holdId);
  if (!hold) return false;
  return hold.carriage.mutex.run(() => {
    if (hold.status !== 'active') return false;
    releaseHoldLocked(hold, false);
    publish('cancel', `إلغاء الحجز المؤقت ${hold.id} (${hold.passengerName}) ${hold.trainCode} ${CLASS_LABEL[hold.klass]}`);
    promoteHeadLocked(hold.carriage);
    return true;
  });
}

async function cancelBooking(code) {
  const booking = S.bookings.get(code);
  if (!booking || booking.cancelled) return false;
  const car = booking.carriage;
  return car.mutex.run(() => {
    booking.cancelled = true;
    for (const seatId of booking.seatIds) {
      const seat = findSeat(car, seatId);
      if (seat && seat.state === 'booked' && seat.bookingCode === code) { seat.state = 'free'; seat.bookingCode = null; }
    }
    S.stats.cancellations++;
    publish('cancel', `إلغاء الحجز ${code} (${booking.passengerName}): حُرّرت المقاعد [${booking.seatIds.join(',')}]`);
    promoteHeadLocked(car);
    return true;
  });
}

async function sweepExpired() {
  const now = Date.now();
  for (const hold of [...S.holds.values()]) {
    if (hold.status !== 'active' || now <= hold.expiresAt) continue;
    await hold.carriage.mutex.run(() => {
      if (hold.status !== 'active') return;
      releaseHoldLocked(hold, true);
      publish('expire', `انتهاء مهلة الحجز المؤقت ${hold.id} (${hold.passengerName}) وتحرير مقاعده`);
      promoteHeadLocked(hold.carriage);
    });
  }
}
setInterval(() => { sweepExpired().catch(() => {}); }, 1000);

async function joinWaitlist(trainId, klass, partySize, passengerName) {
  if (!Number.isInteger(partySize) || partySize < 1 || partySize > 8) throw new ApiError(400, 'bad_request', 'حجم المجموعة يجب أن يكون بين 1 و 8');
  const train = resolveTrain(trainId);
  const car = resolveCarriage(train, klass);
  const entry = {
    id: newId(), trainId, trainCode: train.code, klass, partySize, passengerName,
    status: 'waiting', enqueuedAt: new Date(), promotedUntil: null, promotedHoldId: null,
    promotions: 0, carriage: car
  };
  await car.mutex.run(() => {
    car.waitlist.push(entry);
    S.waitlistById.set(entry.id, entry);
    S.stats.waitlistJoins++;
    const pos = car.waitlist.filter(w => w.status === 'waiting' || w.status === 'promoted').length;
    publish('waitlist', `${passengerName} انضم لطابور ${train.code}/${car.labelAr} (مجموعة ${partySize}) — الموضع #${pos}`);
    promoteHeadLocked(car);
  });
  return entry;
}

function waitlistPosition(entry) {
  let pos = 0;
  for (const w of entry.carriage.waitlist) {
    if (w.status === 'cancelled' || w.status === 'expired') continue;
    pos++;
    if (w.id === entry.id) return pos;
  }
  return pos;
}

async function leaveWaitlist(id) {
  const entry = S.waitlistById.get(id);
  if (!entry) return false;
  const car = entry.carriage;
  return car.mutex.run(() => {
    if (entry.status === 'promoted' && entry.promotedHoldId) {
      const h = S.holds.get(entry.promotedHoldId);
      if (h && h.status === 'active') releaseHoldLocked(h, false);
    }
    entry.status = 'cancelled';
    car.waitlist = car.waitlist.filter(w => w !== entry);
    publish('waitlist', `${entry.passengerName} غادر طابور الانتظار`);
    promoteHeadLocked(car);
    return true;
  });
}

function verifyInvariants() {
  const problems = [];
  for (const train of S.trains) for (const car of train.carriages) {
    for (const seat of car.seats) {
      let bookings = 0, holds = 0;
      for (const b of S.bookings.values()) if (!b.cancelled && b.carriage === car && b.seatIds.includes(seat.id)) bookings++;
      for (const h of S.holds.values()) if (h.status === 'active' && h.carriage === car && h.seatIds.includes(seat.id)) holds++;
      if (seat.state === 'booked' && bookings !== 1) problems.push(`${train.id}/${car.klass} مقعد ${seat.id}: Booked لكن bookings=${bookings}`);
      if (seat.state === 'held' && holds !== 1) problems.push(`${train.id}/${car.klass} مقعد ${seat.id}: Held لكن holds=${holds}`);
      if (seat.state === 'free' && (bookings > 0 || holds > 0)) problems.push(`${train.id}/${car.klass} مقعد ${seat.id}: Free لكن له booking/hold`);
      if (bookings > 1) problems.push(`${train.id}/${car.klass} مقعد ${seat.id}: حجز مزدوج! bookings=${bookings}`);
    }
  }
  return problems;
}

/* ---------------- اختبار الإجهاد (داخل العملية) ---------------- */
async function runStress({ trainId, klass, attempts, concurrency }) {
  const train = resolveTrain(trainId);
  const car = resolveCarriage(train, klass);

  // المرحلة التسلسلية أولاً (مقاعد مختلفة)
  const freeInitially = car.seats.filter(s => s.state === 'free').map(s => s.id);
  const seqAttempts = Math.min(30, freeInitially.length);
  let seqOk = 0;
  const seqStart = Date.now();
  for (let i = 0; i < seqAttempts; i++) {
    try {
      const h = await placeHold(trainId, klass, [freeInitially[i]], `Seq-${i}`);
      await confirmHold(h.id);
      seqOk++;
    } catch (e) { if (e.error === 'waitlist_ahead') break; }
  }
  const seqMs = Math.max(1, Date.now() - seqStart);
  const sequentialRps = seqOk / (seqMs / 1000);

  // المرحلة المتوازية
  const gate = new Semaphore(Math.max(1, concurrency));
  const latencies = [];
  let succeeded = 0, conflicts = 0;
  const start = Date.now();
  const tasks = [];
  for (let i = 0; i < attempts; i++) {
    const idx = i;
    tasks.push((async () => {
      await gate.acquire();
      const opStart = Date.now();
      try {
        const rnd = mulberry32(12345 + idx * 7919);
        const freeNow = car.seats.filter(s => s.state === 'free');
        const seatId = freeNow.length
          ? freeNow[Math.floor(rnd() * freeNow.length)].id
          : car.seats[Math.floor(rnd() * car.seats.length)].id;
        const h = await placeHold(trainId, klass, [seatId], `Stress-${idx}`);
        await confirmHold(h.id);
        succeeded++;
      } catch (e) { conflicts++; }
      finally { latencies.push(Date.now() - opStart); gate.release(); }
    })());
  }
  await Promise.all(tasks);
  const elapsedMs = Math.max(1, Date.now() - start);
  latencies.sort((a, b) => a - b);
  const avg = latencies.length ? latencies.reduce((a, b) => a + b, 0) / latencies.length : 0;
  const p95 = latencies.length ? latencies[Math.min(latencies.length - 1, Math.floor(latencies.length * 0.95))] : 0;
  const rps = attempts / (elapsedMs / 1000);
  const problems = verifyInvariants();
  publish('stress', `اختبار إجهاد ${train.code}/${car.labelAr}: ${attempts} محاولة، نجاح ${succeeded}، منع مزدوج ${conflicts}، RPS=${Math.round(rps)}، سلامة الثوابت=${problems.length === 0}`);
  return {
    attempts, succeeded, conflicts, elapsedMs, rps,
    avgMs: avg, p95Ms: p95, sequentialRps,
    speedup: sequentialRps > 0 ? rps / sequentialRps : 0,
    invariantsOk: problems.length === 0, problems
  };
}

/* ---------------- مسافرون محاكون ---------------- */
const BOT_NAMES = ['مريم الحداد', 'خالد العمري', 'سارة بنت يحيى', 'محمد الشيباني', 'فاطمة الزهراء', 'عبدالله المطري', 'نور الهدى', 'يوسف الحوثي', 'ريم القباطي', 'أحمد السقاف', 'هند العولقي', 'عمر با حمدان', 'ليلى المشرقي', 'سامي الحضرمي', 'آية النجار'];
let botSeq = 0;
async function runBots(seconds) {
  const deadline = Date.now() + seconds * 1000;
  const workers = [];
  for (let w = 0; w < 6; w++) {
    workers.push((async () => {
      S.botsActive++;
      const rnd = mulberry32(1000 + w * 131);
      const pick = arr => arr[Math.floor(rnd() * arr.length)];
      while (Date.now() < deadline) {
        try {
          const id = ++botSeq;
          const name = `${pick(BOT_NAMES)}-${id}`;
          const train = pick(S.trains);
          const klass = pick(['first', 'second', 'third']);
          const car = resolveCarriage(train, klass);
          const free = car.seats.filter(s => s.state === 'free').map(s => s.id);
          if (!free.length) {
            const entry = await joinWaitlist(train.id, klass, 1, name);
            const until = Date.now() + 25000;
            while (Date.now() < until && Date.now() < deadline) {
              if (entry.status === 'promoted') {
                try { await confirmHold(entry.promotedHoldId); } catch (_) {}
                break;
              }
              await new Promise(r => setTimeout(r, 400));
            }
          } else {
            const party = 1 + Math.floor(rnd() * Math.min(3, free.length));
            const chosen = [...free].sort(() => rnd() - 0.5).slice(0, party);
            const hold = await placeHold(train.id, klass, chosen, name);
            if (rnd() < 0.8) await confirmHold(hold.id); else await cancelHold(hold.id);
          }
        } catch (e) { /* تعارضات متوقعة في المحاكاة */ }
        await new Promise(r => setTimeout(r, 300 + rnd() * 900));
      }
      S.botsActive--;
    })());
  }
  await Promise.all(workers);
}

/* ---------------- العروض (DTO) ---------------- */
const trainSummary = t => ({
  id: t.id, code: t.code, name: t.name, from: t.from, to: t.to,
  depart: t.depart, arrive: t.arrive, durationMin: t.durationMin,
  carriages: t.carriages.map(c => ({
    klass: c.klass, labelAr: c.labelAr, seatsTotal: c.seats.length,
    seatsFree: c.seats.filter(s => s.state === 'free').length, price: c.price
  }))
});
const trainDetail = t => ({
  id: t.id, code: t.code, name: t.name, from: t.from, to: t.to,
  depart: t.depart, arrive: t.arrive, durationMin: t.durationMin,
  carriages: t.carriages.map(c => ({
    klass: c.klass, labelAr: c.labelAr, price: c.price,
    seats: c.seats.map(s => ({ id: s.id, row: s.row, col: s.col, state: s.state }))
  }))
});
const holdJson = h => ({
  holdId: h.id, trainId: h.trainId, klass: h.klass, seatIds: h.seatIds,
  passengerName: h.passengerName, expiresAt: new Date(h.expiresAt).toISOString(),
  totalPrice: h.carriage.price * h.seatIds.length
});
const bookingJson = b => ({
  code: b.code, holdId: b.holdId, trainId: b.trainId, trainCode: b.trainCode, klass: b.klass,
  seatIds: b.seatIds, passengerName: b.passengerName, totalPrice: b.totalPrice,
  createdAt: b.createdAt.toTimeString().slice(0, 8)
});
const waitlistJson = e => ({
  waitlistId: e.id, trainId: e.trainId, trainCode: e.trainCode, klass: e.klass,
  partySize: e.partySize, passengerName: e.passengerName, status: e.status,
  position: waitlistPosition(e), promotedHoldId: e.promotedHoldId,
  promotedUntil: e.promotedUntil ? new Date(e.promotedUntil).toISOString() : null
});
function statsJson(gate) {
  const st = S.stats;
  const now = Date.now();
  S.reqTimes = S.reqTimes.filter(t => now - t < 10000);
  return {
    totalRequests: st.totalRequests, activeRequests: st.activeRequests,
    avgLatencyMs: st.totalRequests ? st.totalMs / st.totalRequests : 0,
    bookings: st.bookings, holds: st.holds, conflictsBlocked: st.conflictsBlocked,
    cancellations: st.cancellations, waitlistJoins: st.waitlistJoins,
    promotions: st.promotions, droppedEvents: st.droppedEvents,
    uptimeSec: (now - st.startedAt) / 1000,
    maxConcurrency: MAX_CONCURRENCY,
    semaphoreInUse: MAX_CONCURRENCY - gate.available,
    botsActive: S.botsActive,
    requestsPerSec: S.reqTimes.length / 10
  };
}

/* ---------------- HTTP ---------------- */
const gate = new Semaphore(MAX_CONCURRENCY);
const WWWROOT = [
  path.join(__dirname, '..', 'src', 'TrainBooking.Server', 'wwwroot'),
  path.join(process.cwd(), 'src', 'TrainBooking.Server', 'wwwroot'),
  path.join(__dirname, 'wwwroot')
].find(p => fs.existsSync(p)) || path.join(__dirname, 'wwwroot');

const MIME = { '.html': 'text/html; charset=utf-8', '.css': 'text/css; charset=utf-8', '.js': 'application/javascript; charset=utf-8', '.svg': 'image/svg+xml' };
function serveStatic(p) {
  if (p === '/') p = '/index.html';
  const rel = p.replace(/^\/+/, '').replace(/\.\./g, '');
  const full = path.resolve(path.join(WWWROOT, rel));
  const rootDir = path.resolve(WWWROOT);
  if (!(full === rootDir || full.startsWith(rootDir + path.sep)) || !fs.existsSync(full) || fs.statSync(full).isDirectory()) {
    const idx = path.join(WWWROOT, 'index.html');
    return { status: 404, type: 'text/html; charset=utf-8', body: fs.existsSync(idx) ? fs.readFileSync(idx) : Buffer.from('404') };
  }
  return { status: 200, type: MIME[path.extname(full).toLowerCase()] || 'application/octet-stream', body: fs.readFileSync(full) };
}

function readBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = []; let size = 0;
    req.on('data', c => { size += c.length; if (size > 1024 * 1024) { reject(new ApiError(400, 'bad_request', 'الجسم كبير جداً')); req.destroy(); } chunks.push(c); });
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
    req.on('error', reject);
  });
}

async function handleApi(req, res, url, bodyText) {
  const seg = url.pathname.split('/').filter(Boolean);
  const method = req.method;
  const json = (status, obj) => { res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(obj)); };
  const parseBody = () => { try { return JSON.parse(bodyText || '{}'); } catch (_) { throw new ApiError(400, 'bad_request', 'JSON غير صالح في جسم الطلب'); } };

  if (method === 'GET' && seg.length === 2 && seg[1] === 'trains') return json(200, S.trains.map(trainSummary));
  if (method === 'GET' && seg.length === 3 && seg[1] === 'trains') return json(200, trainDetail(resolveTrain(seg[2])));

  if (method === 'POST' && seg.length === 2 && seg[1] === 'holds') {
    const b = parseBody();
    const hold = await placeHold(b.trainId, b.klass, b.seatIds, b.passengerName);
    return json(201, holdJson(hold));
  }
  if (method === 'POST' && seg.length === 4 && seg[1] === 'holds' && seg[3] === 'confirm') {
    return json(200, bookingJson(await confirmHold(seg[2])));
  }
  if (method === 'DELETE' && seg.length === 3 && seg[1] === 'holds') {
    const ok = await cancelHold(seg[2]);
    return ok ? json(200, { cancelled: true }) : json(404, { error: 'not_found', message: 'الحجز المؤقت غير موجود أو منتهٍ' });
  }
  if ((method === 'POST' || method === 'DELETE') && seg[1] === 'bookings' && (seg.length === 3 || (seg.length === 4 && seg[3] === 'cancel'))) {
    const ok = await cancelBooking(seg[2]);
    return ok ? json(200, { cancelled: true }) : json(404, { error: 'not_found', message: 'الحجز غير موجود أو ملغى مسبقاً' });
  }
  if (method === 'POST' && seg.length === 2 && seg[1] === 'waitlist') {
    const b = parseBody();
    const entry = await joinWaitlist(b.trainId, b.klass, b.partySize, b.passengerName);
    return json(201, waitlistJson(entry));
  }
  if (method === 'GET' && seg.length === 3 && seg[1] === 'waitlist') {
    const e = S.waitlistById.get(seg[2]);
    if (!e) throw notFound('عنصر الطابور');
    return json(200, waitlistJson(e));
  }
  if (method === 'DELETE' && seg.length === 3 && seg[1] === 'waitlist') {
    const ok = await leaveWaitlist(seg[2]);
    return ok ? json(200, { left: true }) : json(404, { error: 'not_found', message: 'عنصر الطابور غير موجود' });
  }
  if (method === 'GET' && seg.length === 2 && seg[1] === 'stats') return json(200, statsJson(gate));
  if (method === 'GET' && seg.length === 2 && seg[1] === 'events') {
    const limit = Math.min(300, Math.max(1, parseInt(url.searchParams.get('limit') || '50', 10)));
    const evts = audit.slice(-limit).reverse().map(e => ({
      ts: e.ts.toTimeString().slice(0, 8), type: e.type, message: e.message
    }));
    return json(200, { events: evts });
  }
  if (method === 'POST' && seg.length === 3 && seg[1] === 'admin' && seg[2] === 'stress') {
    const b = parseBody();
    const r = await runStress({ trainId: b.trainId, klass: b.klass, attempts: Math.min(5000, Math.max(1, b.attempts | 0)), concurrency: Math.min(500, Math.max(1, b.concurrency | 0)) });
    return json(200, { ...r, rps: Math.round(r.rps * 10) / 10, avgMs: Math.round(r.avgMs * 100) / 100, p95Ms: Math.round(r.p95Ms * 100) / 100, sequentialRps: Math.round(r.sequentialRps * 10) / 10, speedup: Math.round(r.speedup * 100) / 100 });
  }
  if (method === 'POST' && seg.length === 3 && seg[1] === 'admin' && seg[2] === 'reset') {
    const keep = S.stats;
    resetState();
    S.stats = keep;   // الإحصاءات تراكمية (كـ C#)
    publish('admin', 'أُعيد تعيين بيانات العرض (Reseed) من لوحة الخادم');
    return json(200, { reset: true });
  }
  if (method === 'POST' && seg.length === 3 && seg[1] === 'admin' && seg[2] === 'bots') {
    const b = bodyText ? parseBody() : {};
    const seconds = Math.min(600, Math.max(1, (b.seconds | 0) || 30));
    runBots(seconds).catch(() => {});
    return json(200, { started: true, seconds });
  }
  return json(404, { error: 'not_found', message: 'المسار غير موجود' });
}

const server = http.createServer(async (req, res) => {
  const started = Date.now();
  S.stats.totalRequests++; S.stats.activeRequests++; S.reqTimes.push(started);
  await gate.acquire();
  try {
    const url = new URL(req.url, 'http://localhost');
    const pathname = decodeURIComponent(url.pathname);
    if (pathname.startsWith('/api/')) {
      const bodyText = (req.method === 'POST' || req.method === 'PUT') ? await readBody(req) : '';
      try { await handleApi(req, res, url, bodyText); }
      catch (e) {
        if (e instanceof ApiError) {
          res.writeHead(e.status, { 'Content-Type': 'application/json; charset=utf-8' });
          res.end(JSON.stringify({ error: e.error, message: e.message, ...e.extra }));
        } else { console.error(e); res.writeHead(500, { 'Content-Type': 'application/json' }); res.end(JSON.stringify({ error: 'server', message: String(e && e.message || e) })); }
      }
    } else {
      const f = serveStatic(pathname);
      res.writeHead(f.status, { 'Content-Type': f.type });
      res.end(f.body);
    }
  } catch (e) {
    try { res.writeHead(500); res.end('error'); } catch (_) {}
  } finally {
    S.stats.activeRequests--;
    S.stats.totalMs += Date.now() - started;
    gate.release();
  }
});

server.listen(PORT, '0.0.0.0', () => {
  console.log(`✅ خادم قطارنا (Node mirror) يعمل على المنفذ ${PORT}`);
  console.log(`   الواجهة: http://localhost:${PORT}  |  wwwroot: ${WWWROOT}`);
});
