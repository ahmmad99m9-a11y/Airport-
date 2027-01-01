/* قطارنا — واجهة المسافر + لوحة الخادم
   تتصل بـ REST API على نفس الأصل: GET /api/trains, POST /api/holds, ... */
'use strict';

const CLASS_INFO = {
  first:  { label: 'الدرجة الأولى', icon: '👑', feats: ['مقاعد جلدية واسعة بمساحة أرجل كبيرة', 'وجبات ومشروبات مجانية', 'واي فاي سريع + شاشات ترفيه', 'أولوية الصعود'] },
  second: { label: 'الدرجة الثانية', icon: '💼', feats: ['مقاعد مريحة قابلة للإمالة', 'تكييف ممتاز ومنفذ شحن لكل مقعد', 'وجبة خفيفة ومشروب', 'مساحة أمتعة علوية'] },
  third:  { label: 'الدرجة الثالثة', icon: '🌿', feats: ['السعر الأكثر اقتصاداً', 'تكييف وتهوية جيدة', 'مقاعد عائلية متقاربة', 'أمتعة كبيرة مجانية'] }
};

const state = {
  trains: [],
  filter: null,               // {from,to} أو null
  selectedTrainId: null,
  selectedClass: 'second',
  detail: null,               // TrainDetailDto
  selectedSeats: new Set(),
  hold: null,                 // {holdId, expiresAt}
  holdTimer: null,
  waitlist: null,             // {waitlistId, status, promotedHoldId}
  waitlistTimer: null,
  adminTimer: null,
  eventsTimer: null,
  lastStats: null,
  rpsHistory: [],             // {t, rps}
  lastTotalRequests: null,
  lastStatsAt: null
};

const $ = id => document.getElementById(id);
const fmt = n => Number(n).toLocaleString('en-US');
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));

async function api(path, opts = {}) {
  const res = await fetch(path, {
    headers: { 'Content-Type': 'application/json' },
    ...opts,
    body: opts.body ? JSON.stringify(opts.body) : undefined
  });
  let data = null;
  try { data = await res.json(); } catch (_) { /* جسم فارغ */ }
  if (!res.ok) {
    const err = new Error((data && data.message) || `خطأ ${res.status}`);
    err.status = res.status;
    err.data = data;
    throw err;
  }
  return data;
}

function toast(msg, type = 'info') {
  const el = document.createElement('div');
  el.className = 'toast ' + type;
  el.textContent = msg;
  $('toasts').appendChild(el);
  setTimeout(() => { el.style.opacity = '0'; el.style.transition = '.4s'; setTimeout(() => el.remove(), 420); }, 4200);
}

/* ================= التبديل بين العرضين ================= */
function showView(which) {
  const client = which === 'client';
  $('viewClient').classList.toggle('hidden', !client);
  $('viewAdmin').classList.toggle('hidden', client);
  $('tabClient').classList.toggle('active', client);
  $('tabAdmin').classList.toggle('active', !client);
  stopAdminPolling();
  if (!client) startAdminPolling();
  window.scrollTo({ top: 0, behavior: 'smooth' });
}
$('tabClient').addEventListener('click', () => showView('client'));
$('tabAdmin').addEventListener('click', () => showView('admin'));

/* ================= تحميل الرحلات ================= */
async function loadTrains(keepSelection = true) {
  try {
    state.trains = await api('/api/trains');
    markServerAlive(true);
  } catch (e) {
    markServerAlive(false);
    toast('تعذر الاتصال بالخادم: ' + e.message, 'error');
    return;
  }
  fillCitySelects();
  fillStressTrains();
  renderTrains();
  updateHero();
  if (keepSelection && state.selectedTrainId) {
    const stillThere = state.trains.some(t => t.id === state.selectedTrainId);
    if (stillThere) selectTrain(state.selectedTrainId, false);
  }
}

function markServerAlive(ok) {
  $('serverLiveChip').classList.toggle('off', !ok);
  $('serverLiveText').textContent = ok ? 'الخادم متصل' : 'الخادم غير متصل';
}

function fillCitySelects() {
  const cities = [...new Set(state.trains.flatMap(t => [t.from, t.to]))];
  const fromEl = $('fromSelect'), toEl = $('toSelect');
  const curFrom = fromEl.value, curTo = toEl.value;
  fromEl.innerHTML = '<option value="">كل المدن</option>' + cities.map(c => `<option>${esc(c)}</option>`).join('');
  toEl.innerHTML = '<option value="">كل المدن</option>' + cities.map(c => `<option>${esc(c)}</option>`).join('');
  if (cities.includes(curFrom)) fromEl.value = curFrom;
  if (cities.includes(curTo)) toEl.value = curTo;
  // قيم افتراضية ملائمة للمستخدم في صنعاء
  if (!fromEl.value && cities.includes('صنعاء')) fromEl.value = 'صنعاء';
  if (!toEl.value && cities.includes('عدن')) toEl.value = 'عدن';
}

function updateHero() {
  $('heroTrains').textContent = state.trains.length;
  const free = state.trains.reduce((a, t) => a + t.carriages.reduce((x, c) => x + c.seatsFree, 0), 0);
  $('heroFree').textContent = fmt(free);
}

function renderTrains() {
  const grid = $('trainsGrid');
  let list = state.trains;
  if (state.filter) {
    list = list.filter(t =>
      (!state.filter.from || t.from === state.filter.from) &&
      (!state.filter.to || t.to === state.filter.to));
  }
  $('trainsCount').textContent = list.length + ' رحلة';
  $('trainsEmpty').classList.toggle('hidden', list.length > 0);
  $('filterInfo').classList.toggle('hidden', !state.filter);
  if (state.filter) $('filterInfo').textContent = `🔎 عرض: ${state.filter.from || 'كل المدن'} ← ${state.filter.to || 'كل المدن'} (${list.length})`;

  grid.innerHTML = list.map(t => {
    const chips = t.carriages.map(c =>
      `<div class="tc-chip">${CLASS_INFO[c.klass].icon} ${CLASS_INFO[c.klass].label}<b>${fmt(c.seatsFree)} / ${c.seatsTotal}</b><span>${fmt(c.price)} ر.ي</span></div>`).join('');
    const freeTotal = t.carriages.reduce((a, c) => a + c.seatsFree, 0);
    return `<article class="train-card ${t.id === state.selectedTrainId ? 'selected' : ''}" data-train="${t.id}">
      <div class="tc-top"><span class="tc-code">${esc(t.code)}</span><span class="tc-name">${esc(t.name)}</span></div>
      <div class="tc-route">
        <span class="tc-city">${esc(t.from)}</span>
        <span class="tc-line">──── 🚆 ${fmt(t.durationMin)} د ────</span>
        <span class="tc-city">${esc(t.to)}</span>
      </div>
      <div class="tc-times"><span>🕖 الانطلاق: <b>${esc(t.depart)}</b></span><span>🕜 الوصول: <b>${esc(t.arrive)}</b></span></div>
      <div class="tc-classes">${chips}</div>
      <div class="tc-refill">${freeTotal > 0 ? `✅ متاح الآن ${freeTotal} مقعد` : 'ممتلئ — قائمة الانتظار مفتوحة'}</div>
    </article>`;
  }).join('');

  grid.querySelectorAll('.train-card').forEach(el =>
    el.addEventListener('click', () => selectTrain(el.dataset.train, true)));
}

$('searchBtn').addEventListener('click', () => {
  state.filter = { from: $('fromSelect').value, to: $('toSelect').value };
  renderTrains();
});
$('clearSearchBtn').addEventListener('click', () => {
  state.filter = null; $('fromSelect').value = ''; $('toSelect').value = '';
  renderTrains();
});
$('swapBtn').addEventListener('click', () => {
  const f = $('fromSelect').value;
  $('fromSelect').value = $('toSelect').value;
  $('toSelect').value = f;
});

/* ================= اختيار قطار ودرجة ================= */
async function selectTrain(trainId, scroll) {
  state.selectedTrainId = trainId;
  clearHold(false);
  state.selectedSeats.clear();
  stopWaitlistPolling(); state.waitlist = null;
  $('wlStatusWrap').classList.add('hidden');
  try {
    state.detail = await api(`/api/trains/${trainId}`);
  } catch (e) { toast(e.message, 'error'); return; }
  $('trainDetail').classList.remove('hidden');
  const t = state.detail;
  $('detailTitle').textContent = `${t.code} · ${t.name}`;
  $('detailMeta').textContent = `الانطلاق ${t.depart} ← الوصول ${t.arrive} · المدة ${fmt(t.durationMin)} دقيقة`;
  $('detailRoute').textContent = `${t.from} ← ${t.to}`;
  renderClassCards();
  renderSeatMap();
  renderTrains(); // لإبراز البطاقة المختارة
  if (scroll) $('trainDetail').scrollIntoView({ behavior: 'smooth', block: 'start' });
}

function currentCarriage() {
  if (!state.detail) return null;
  return state.detail.carriages.find(c => c.klass === state.selectedClass) || null;
}

function renderClassCards() {
  const wrap = $('classCards');
  wrap.innerHTML = state.detail.carriages.map(c => {
    const info = CLASS_INFO[c.klass];
    const free = c.seats.filter(s => s.state === 'free').length;
    const pct = c.seatsTotal ? Math.round(free / c.seatsTotal * 100) : 0;
    return `<div class="class-card ${c.klass === state.selectedClass ? 'selected' : ''} ${free === 0 ? 'full' : ''}" data-class="${c.klass}">
      <div class="cc-icon">${info.icon}</div>
      <div class="cc-name">${info.label}</div>
      <div class="cc-price">${fmt(c.price)} ر.ي <small>/ مقعد</small></div>
      <ul class="cc-feats">${info.feats.map(f => `<li>✓ ${f}</li>`).join('')}</ul>
      <div class="cc-bar"><div class="cc-fill ${pct <= 20 ? 'low' : ''}" style="width:${pct}%"></div></div>
      <div class="cc-avail">${free > 0 ? `متاح <b>${free}</b> من ${c.seatsTotal} مقعداً` : '<b class="none">ممتلئ</b> — قائمة انتظار متاحة'}</div>
    </div>`;
  }).join('');
  wrap.querySelectorAll('.class-card').forEach(el =>
    el.addEventListener('click', () => {
      if (state.hold) { toast('أنهِ أو ألغِ الحجز المؤقت الحالي أولاً', 'error'); return; }
      state.selectedClass = el.dataset.class;
      state.selectedSeats.clear();
      stopWaitlistPolling(); state.waitlist = null;
      $('wlStatusWrap').classList.add('hidden');
      $('wlJoinWrap').classList.remove('hidden');
      hideHoldPanel();
      renderClassCards(); renderSeatMap();
    }));
}

function renderSeatMap() {
  const car = currentCarriage();
  const wrap = $('seatMap');
  if (!car) { wrap.innerHTML = ''; return; }
  $('seatMapTitle').innerHTML = `خريطة مقاعد ${CLASS_INFO[car.klass].icon} ${CLASS_INFO[car.klass].label} <span class="pill">${fmt(car.price)} ر.ي</span>`;
  const rows = [...new Set(car.seats.map(s => s.row))].sort((a, b) => a - b);
  wrap.innerHTML = rows.map(r => {
    const rowSeats = car.seats.filter(s => s.row === r).sort((a, b) => a.col.localeCompare(b.col));
    const cells = rowSeats.map(s => {
      const disabled = s.state !== 'free';
      const sel = state.selectedSeats.has(s.id);
      return `<button class="seat ${s.state} ${sel ? 'selected' : ''}" data-seat="${s.id}" title="مقعد ${s.id} — ${s.state}" ${disabled ? 'disabled' : ''}>${s.id}</button>`;
    });
    // A B | ممر | C D
    return `<div class="seats-row"><span class="row-num">${r}</span>${cells[0]}${cells[1]}<span class="aisle"></span>${cells[2]}${cells[3]}</div>`;
  }).join('');
  wrap.querySelectorAll('.seat:not(:disabled)').forEach(btn =>
    btn.addEventListener('click', () => toggleSeat(btn.dataset.seat)));

  const free = car.seats.filter(s => s.state === 'free').length;
  $('fullHint').classList.toggle('hidden', free > 0);
  $('waitlistPanel').classList.toggle('hidden', free > 0 && !state.waitlist);
  updateSelectionBar();
}

function toggleSeat(seatId) {
  if (state.hold) { toast('لديك حجز مؤقت جارٍ — أكّده أو ألغِه أولاً', 'error'); return; }
  if (state.selectedSeats.has(seatId)) state.selectedSeats.delete(seatId);
  else state.selectedSeats.add(seatId);
  renderSeatMap();
}

function updateSelectionBar() {
  const car = currentCarriage();
  const n = state.selectedSeats.size;
  $('selectionBar').classList.toggle('hidden', n === 0 || !!state.hold);
  $('selCount').textContent = n;
  $('selSeats').textContent = n ? [...state.selectedSeats].join(' ، ') : '—';
  $('selTotal').textContent = car ? fmt(car.price * n) + ' ر.ي' : '0 ر.ي';
}
$('clearSelBtn').addEventListener('click', () => { state.selectedSeats.clear(); renderSeatMap(); });

/* ================= الحجز المؤقت والتأكيد ================= */
function hideHoldPanel() {
  $('holdPanel').classList.add('hidden');
  $('holdCountdown').classList.add('hidden');
}

$('holdBtn').addEventListener('click', () => {
  const car = currentCarriage();
  if (!car || state.selectedSeats.size === 0) return;
  $('holdPanel').classList.remove('hidden');
  $('holdActionBtn').textContent = 'حجز مؤقت للمقاعد';
  $('holdInfo').textContent = `اخترتَ ${state.selectedSeats.size} مقعداً (${[...state.selectedSeats].join('، ')}) — أدخل أسماء المسافرين ثم احجز مؤقتاً؛ ستُحجز المقاعد باسمك حتى انتهاء المهلة.`;
  $('passengerInputs').innerHTML = [...state.selectedSeats].map(id =>
    `<label class="field"><span>🚶 مسافر — مقعد ${id}</span><input class="pax-name" data-seat="${id}" type="text" placeholder="الاسم الكامل"></label>`).join('');
  $('holdPanel').scrollIntoView({ behavior: 'smooth', block: 'center' });
  const first = document.querySelector('.pax-name');
  if (first) first.focus();
});

function readPassengerNames() {
  const names = [...document.querySelectorAll('.pax-name')].map(i => i.value.trim());
  return names;
}

$('holdActionBtn').addEventListener('click', async () => {
  if (state.hold) return confirmCurrentHold();
  const names = readPassengerNames();
  if (names.some(n => !n)) { toast('فضلاً أدخل أسماء جميع المسافرين', 'error'); return; }
  const btn = $('holdActionBtn');
  btn.disabled = true; btn.textContent = 'جارٍ الحجز…';
  try {
    const seatIds = [...state.selectedSeats];
    const hold = await api('/api/holds', {
      method: 'POST',
      body: {
        trainId: state.selectedTrainId,
        klass: state.selectedClass,
        seatIds,
        passengerName: names[0]
      }
    });
    state.hold = hold;
    btn.disabled = false;
    btn.textContent = '✓ تأكيد الحجز نهائياً';
    $('holdCountdown').classList.remove('hidden');
    $('holdInfo').textContent = `تم الحجز المؤقت بنجاح للمقاعد (${seatIds.join('، ')}) — أكّد الآن أو ألغِ؛ بعد انتهاء العدّاد ستُحرَّر المقاعد تلقائياً وتعود لغيرك.`;
    document.querySelectorAll('.pax-name').forEach(i => i.disabled = true);
    startHoldCountdown(new Date(hold.expiresAt).getTime());
    toast('تم الحجز المؤقت — مقاعدك محجوزة الآن لوقت محدود', 'success');
    await refreshDetail(false);
  } catch (e) {
    btn.disabled = false; btn.textContent = 'حجز مؤقت للمقاعد';
    if (e.status === 409 && e.data && e.data.error === 'taken') {
      toast('⚠️ ' + e.message + ' — حدّثنا الخريطة؛ أعد اختيار مقاعد متاحة', 'error');
      (e.data.takenSeats || []).forEach(id => {
        const el = document.querySelector(`.seat[data-seat="${id}"]`);
        if (el) el.classList.add('flash');
        state.selectedSeats.delete(id);
      });
      await refreshDetail(false);
      setTimeout(() => renderSeatMap(), 1600);
    } else if (e.status === 409 && e.data && e.data.error === 'waitlist_ahead') {
      toast('⏳ ' + e.message + ' — انضم لقائمة الانتظار بالأسفل لتصلك ترقية عادلة.', 'error');
      await refreshDetail(false);
      $('waitlistPanel').classList.remove('hidden');
      $('waitlistPanel').scrollIntoView({ behavior: 'smooth' });
    } else {
      toast(e.message, 'error');
    }
  }
});

async function confirmCurrentHold() {
  const btn = $('holdActionBtn');
  btn.disabled = true; btn.textContent = 'جارٍ التأكيد…';
  try {
    const booking = await api(`/api/holds/${state.hold.holdId}/confirm`, { method: 'POST' });
    clearHold(true);
    showTicket(booking);
    toast('🎉 تم تأكيد حجزك بنجاح!', 'success');
    await loadTrains(false); await refreshDetail(false);
  } catch (e) {
    btn.disabled = false; btn.textContent = '✓ تأكيد الحجز نهائياً';
    if (e.status === 410) {
      toast('انتهت مهلة الحجز المؤقت وتحررت المقاعد', 'error');
      clearHold(true); await loadTrains(false); await refreshDetail(false);
    } else toast(e.message, 'error');
  }
}

$('holdCancelBtn').addEventListener('click', async () => {
  if (state.hold) {
    try { await api(`/api/holds/${state.hold.holdId}`, { method: 'DELETE' }); } catch (_) {}
    toast('أُلغي الحجز المؤقت وتحررت المقاعد', 'info');
  }
  clearHold(true);
  state.selectedSeats.clear();
  await refreshDetail(false);
  renderSeatMap();
});

function clearHold(resetPanel) {
  if (state.holdTimer) { clearInterval(state.holdTimer); state.holdTimer = null; }
  state.hold = null;
  if (resetPanel) { hideHoldPanel(); $('holdActionBtn').disabled = false; $('holdActionBtn').textContent = 'حجز مؤقت للمقاعد'; }
}

function startHoldCountdown(expiresAtMs) {
  clearInterval(state.holdTimer);
  const tick = () => {
    const left = expiresAtMs - Date.now();
    const box = $('holdCountdown');
    if (left <= 0) {
      clearInterval(state.holdTimer);
      toast('انتهت مهلة الحجز المؤقت — حُرّرت المقاعد', 'error');
      clearHold(true); state.selectedSeats.clear();
      refreshDetail(false).then(() => renderSeatMap());
      return;
    }
    const m = Math.floor(left / 60000), s = Math.floor((left % 60000) / 1000);
    $('countdownText').textContent = `${m}:${String(s).padStart(2, '0')}`;
    box.classList.toggle('urgent', left < 15000);
  };
  tick();
  state.holdTimer = setInterval(tick, 500);
}

async function refreshDetail(scroll) {
  if (!state.selectedTrainId) return;
  try {
    state.detail = await api(`/api/trains/${state.selectedTrainId}`);
    renderClassCards();
    renderSeatMap();
  } catch (_) {}
}

/* ================= قائمة الانتظار ================= */
$('wlJoinBtn').addEventListener('click', async () => {
  const name = $('wlName').value.trim();
  const party = Math.min(4, Math.max(1, parseInt($('wlParty').value || '1', 10)));
  if (!name) { toast('أدخل اسم المسافر', 'error'); return; }
  try {
    const entry = await api('/api/waitlist', {
      method: 'POST',
      body: { trainId: state.selectedTrainId, klass: state.selectedClass, partySize: party, passengerName: name }
    });
    state.waitlist = entry;
    toast('تمت إضافتك لقائمة الانتظار', 'success');
    showWaitlistStatus(entry);
    startWaitlistPolling();
  } catch (e) { toast(e.message, 'error'); }
});

function showWaitlistStatus(e) {
  $('wlJoinWrap').classList.add('hidden');
  $('wlStatusWrap').classList.remove('hidden');
  const btn = $('wlPromotedBtn');
  if (e.status === 'promoted') {
    $('wlStatusText').innerHTML = '🎉 <b>حان دورك!</b> رقّيناك وحجزنا لك المقاعد مؤقتاً — أكّد بسرعة قبل انتهاء نافذة الترقية.';
    btn.classList.remove('hidden');
  } else if (e.status === 'waiting') {
    $('wlStatusText').innerHTML = `⏳ موقعك في الطابور: <b>#${e.position}</b> — سنرقّيك فور توفر ${e.partySize} مقاعد (الأول أولاً).`;
    btn.classList.add('hidden');
  } else {
    $('wlStatusText').textContent = 'انتهى طلب الانتظار (أُلغي أو انقضت فرص الترقية).';
    btn.classList.add('hidden');
  }
}

function startWaitlistPolling() {
  stopWaitlistPolling();
  state.waitlistTimer = setInterval(async () => {
    if (!state.waitlist) return;
    try {
      const e = await api(`/api/waitlist/${state.waitlist.waitlistId}`);
      state.waitlist = e;
      showWaitlistStatus(e);
      if (e.status === 'promoted') toast('🎉 تمت ترقيتك من قائمة الانتظار!', 'success');
      if (e.status !== 'waiting' && e.status !== 'promoted') stopWaitlistPolling();
      await refreshDetail(false);
    } catch (_) {}
  }, 2500);
}
function stopWaitlistPolling() { if (state.waitlistTimer) { clearInterval(state.waitlistTimer); state.waitlistTimer = null; } }

$('wlCancelBtn').addEventListener('click', async () => {
  if (state.waitlist) {
    try { await api(`/api/waitlist/${state.waitlist.waitlistId}`, { method: 'DELETE' }); } catch (_) {}
  }
  stopWaitlistPolling(); state.waitlist = null;
  $('wlStatusWrap').classList.add('hidden');
  $('wlJoinWrap').classList.remove('hidden');
  toast('غادرت قائمة الانتظار', 'info');
  await refreshDetail(false);
});

$('wlPromotedBtn').addEventListener('click', async () => {
  const holdId = state.waitlist && state.waitlist.promotedHoldId;
  if (!holdId) { toast('لم تعد الترقية صالحة — حدّث الحالة', 'error'); return; }
  try {
    const booking = await api(`/api/holds/${holdId}/confirm`, { method: 'POST' });
    stopWaitlistPolling(); state.waitlist = null;
    $('wlStatusWrap').classList.add('hidden');
    $('wlJoinWrap').classList.remove('hidden');
    showTicket(booking);
    toast('🎉 تم تأكيد حجوزات الترقية بنجاح!', 'success');
    await loadTrains(false); await refreshDetail(false);
  } catch (e) {
    toast(e.message, 'error');
    if (e.status === 410) { stopWaitlistPolling(); state.waitlist = null; await refreshDetail(false); }
  }
});

/* ================= التذكرة ================= */
function showTicket(b) {
  const train = state.trains.find(t => t.id === b.trainId);
  $('tCode').textContent = b.code;
  $('tPassenger').textContent = b.passengerName;
  $('tRoute').textContent = train ? `${train.from} ← ${train.to} (${train.code})` : b.trainCode;
  $('tClass').textContent = CLASS_INFO[b.klass] ? `${CLASS_INFO[b.klass].icon} ${CLASS_INFO[b.klass].label}` : b.klass;
  $('tSeats').textContent = b.seatIds.join(' ، ');
  $('tTime').textContent = train ? `${train.depart} ← ${train.arrive}` : '—';
  $('tTotal').textContent = fmt(b.totalPrice) + ' ر.ي';
  drawFakeQr(b.code + b.seatIds.join(''));
  $('ticketModal').classList.remove('hidden');
}
$('closeTicketBtn').addEventListener('click', () => $('ticketModal').classList.add('hidden'));
$('ticketBackdrop').addEventListener('click', () => $('ticketModal').classList.add('hidden'));
$('printTicketBtn').addEventListener('click', () => window.print());

function drawFakeQr(seedText) {
  const cv = $('ticketQr'); if (!cv) return;
  const ctx = cv.getContext && cv.getContext('2d');
  if (!ctx) return;
  const N = 21, cell = cv.width / N;
  let h = 2166136261;
  const rnd = () => { h ^= h << 13; h ^= h >> 17; h ^= h << 5; return ((h >>> 0) / 4294967295); };
  for (const ch of seedText) { h ^= ch.charCodeAt(0); h = Math.imul(h, 16777619); }
  ctx.fillStyle = '#fff'; ctx.fillRect(0, 0, cv.width, cv.height);
  ctx.fillStyle = '#0f172a';
  const finder = (x, y) => {
    ctx.fillRect(x * cell, y * cell, 7 * cell, 7 * cell);
    ctx.fillStyle = '#fff'; ctx.fillRect((x + 1) * cell, (y + 1) * cell, 5 * cell, 5 * cell);
    ctx.fillStyle = '#0f172a'; ctx.fillRect((x + 2) * cell, (y + 2) * cell, 3 * cell, 3 * cell);
  };
  for (let y = 0; y < N; y++) for (let x = 0; x < N; x++) {
    const inFinder = (x < 8 && y < 8) || (x > N - 9 && y < 8) || (x < 8 && y > N - 9);
    if (!inFinder && rnd() > 0.52) ctx.fillRect(x * cell, y * cell, cell, cell);
  }
  finder(0, 0); finder(N - 7, 0); finder(0, N - 7);
}

/* ================= لوحة الخادم ================= */
function fillStressTrains() {
  const sel = $('stressTrain');
  const cur = sel.value;
  sel.innerHTML = state.trains.map(t => `<option value="${t.id}">${esc(t.code)} · ${esc(t.from)} ← ${esc(t.to)}</option>`).join('');
  if (cur) sel.value = cur;
}

function startAdminPolling() {
  loadStats(); loadEvents(); loadOccupancy();
  state.adminTimer = setInterval(() => { loadStats(); }, 2000);
  state.eventsTimer = setInterval(() => { loadEvents(); loadOccupancy(); }, 4000);
}
function stopAdminPolling() {
  clearInterval(state.adminTimer); clearInterval(state.eventsTimer);
  state.adminTimer = state.eventsTimer = null;
}

async function loadStats() {
  try {
    const s = await api('/api/stats');
    markServerAlive(true);
    // RPS من دلتا إجمالي الطلبات زمنياً
    const now = Date.now();
    if (state.lastTotalRequests !== null && state.lastStatsAt) {
      const dt = (now - state.lastStatsAt) / 1000;
      if (dt > 0) {
        const rps = Math.max(0, (s.totalRequests - state.lastTotalRequests) / dt);
        state.rpsHistory.push({ t: now, rps });
        state.rpsHistory = state.rpsHistory.filter(p => now - p.t < 60000);
      }
    }
    state.lastTotalRequests = s.totalRequests;
    state.lastStatsAt = now;
    state.lastStats = s;

    $('kpiTotal').textContent = fmt(s.totalRequests);
    $('kpiActiveSub').textContent = `نشط الآن: ${s.activeRequests} طلب`;
    const recentRps = state.rpsHistory.length ? state.rpsHistory[state.rpsHistory.length - 1].rps : 0;
    $('kpiRps').textContent = fmt(Math.round(recentRps));
    $('kpiBookings').textContent = fmt(s.bookings);
    $('kpiHoldsSub').textContent = `حجوزات مؤقتة أُنشئت: ${fmt(s.holds)}`;
    $('kpiConflicts').textContent = fmt(s.conflictsBlocked);
    $('kpiAvg').textContent = s.avgLatencyMs.toFixed(1) + ' ms';
    $('kpiUptime').textContent = `زمن التشغيل: ${Math.round(s.uptimeSec)} ث`;
    $('kpiWaitlist').textContent = fmt(s.waitlistJoins);
    $('kpiPromSub').textContent = `ترقيات تمت: ${fmt(s.promotions)} · إلغاءات: ${fmt(s.cancellations)}`;
    $('botsStatus').textContent = `عملاء محاكون نشطون: ${s.botsActive ?? 0}`;

    const inUse = s.semaphoreInUse, max = s.maxConcurrency;
    $('semText').textContent = `${inUse} / ${max}`;
    $('semFill').style.width = (max ? Math.round(inUse / max * 100) : 0) + '%';
    drawChart();
  } catch (e) { markServerAlive(false); }
}

function drawChart() {
  const cv = $('rpsChart'); if (!cv) return;
  const ctx = cv.getContext && cv.getContext('2d');
  if (!ctx) return;
  const W = cv.width, H = cv.height;
  ctx.clearRect(0, 0, W, H);
  ctx.strokeStyle = 'rgba(255,255,255,.08)'; ctx.lineWidth = 1;
  for (let i = 1; i < 4; i++) { ctx.beginPath(); ctx.moveTo(0, H * i / 4); ctx.lineTo(W, H * i / 4); ctx.stroke(); }
  const data = state.rpsHistory.slice(-40);
  if (data.length < 2) {
    ctx.fillStyle = '#94a3b8'; ctx.font = '15px Tajawal';
    ctx.fillText('بانتظار بيانات… شغّل اختبار الإجهاد أو المسافرين المحاكاين', 20, 30);
    return;
  }
  const max = Math.max(10, ...data.map(d => d.rps)) * 1.15;
  const stepX = W / 39;
  ctx.beginPath();
  data.forEach((d, i) => {
    const x = W - i * stepX, y = H - 14 - (d.rps / max) * (H - 40);
    i === 0 ? ctx.moveTo(x, y) : ctx.lineTo(x, y);
  });
  ctx.strokeStyle = '#f5b942'; ctx.lineWidth = 3; ctx.stroke();
  ctx.lineTo(W - (data.length - 1) * stepX, H - 8); ctx.lineTo(W, H - 8); ctx.closePath();
  const grad = ctx.createLinearGradient(0, 0, 0, H);
  grad.addColorStop(0, 'rgba(245,185,66,.35)'); grad.addColorStop(1, 'rgba(245,185,66,0)');
  ctx.fillStyle = grad; ctx.fill();
  ctx.fillStyle = '#f5b942'; ctx.font = 'bold 16px Tajawal';
  ctx.fillText('RPS الآن: ' + Math.round(data[data.length - 1].rps), 16, 26);
}

async function loadOccupancy() {
  try {
    const trains = await api('/api/trains');
    $('occupancyList').innerHTML = trains.map(t =>
      t.carriages.map(c => {
        const occ = c.seatsTotal ? Math.round((c.seatsTotal - c.seatsFree) / c.seatsTotal * 100) : 0;
        return `<div class="occ-row">
          <div class="occ-head"><span>${esc(t.code)} · ${CLASS_INFO[c.klass].label}</span><b>${occ}% مشغول (${fmt(c.seatsTotal - c.seatsFree)}/${fmt(c.seatsTotal)})</b></div>
          <div class="occ-bar"><div class="occ-fill ${occ >= 100 ? 'full' : ''}" style="width:${occ}%"></div></div>
        </div>`;
      }).join('')
    ).join('');
  } catch (_) {}
}

const EVENT_STYLE = {
  hold: 'حجز مؤقت', confirm: 'تأكيد', cancel: 'إلغاء', conflict: 'منع مزدوج',
  waitlist: 'انتظار', promote: 'ترقية', expire: 'انتهاء', watchdog: 'Watchdog', stress: 'إجهاد', admin: 'إدارة'
};
async function loadEvents() {
  try {
    const data = await api('/api/events?limit=45');
    $('eventsList').innerHTML = (data.events || []).map(e =>
      `<div class="event"><span class="ev-type ev-${esc(e.type)}">${esc(EVENT_STYLE[e.type] || e.type)}</span><span class="ev-msg">${esc(e.message)}</span><span class="ev-time">${esc(e.ts)}</span></div>`
    ).join('') || '<div class="muted">لا أحداث بعد — احجز مقعداً من بوابة المسافر.</div>';
    const wd = (data.events || []).find(e => e.type === 'watchdog');
    if (wd) $('lastWatchdog').textContent = wd.message;
  } catch (_) {}
}

/* ---- اختبار الإجهاد ---- */
$('stressAttempts').addEventListener('input', e => $('stressAttemptsVal').textContent = e.target.value);
$('stressConc').addEventListener('input', e => $('stressConcVal').textContent = e.target.value);

$('stressRunBtn').addEventListener('click', async () => {
  const btn = $('stressRunBtn');
  btn.disabled = true; btn.textContent = '⏳ جارٍ الإجهاد…';
  $('stressResult').innerHTML = '<span class="muted">تشغيل محاولات متوازية والتحقق من سلامة الثوابت…</span>';
  try {
    const r = await api('/api/admin/stress', {
      method: 'POST',
      body: {
        trainId: $('stressTrain').value,
        klass: $('stressClass').value,
        attempts: parseInt($('stressAttempts').value, 10),
        concurrency: parseInt($('stressConc').value, 10)
      }
    });
    $('stressResult').innerHTML = `
      <div class="stress-verdict ${r.invariantsOk ? 'ok' : 'bad'}">
        ${r.invariantsOk ? '✅ سلامة الثوابت سليمة — لا حجز مزدوج رغم السباقات' : '🚨 وُجدت مشاكل: ' + esc((r.problems || []).join(' | '))}
      </div>
      <div class="stress-stats">
        <div class="sstat"><b>${fmt(r.attempts)}</b><span>محاولة</span></div>
        <div class="sstat"><b>${fmt(r.succeeded)}</b><span>نجاح (حجز مؤكد)</span></div>
        <div class="sstat"><b>${fmt(r.conflicts)}</b><span>منع مزدوج</span></div>
        <div class="sstat"><b>${fmt(Math.round(r.rps))}</b><span>RPS متوازٍ</span></div>
        <div class="sstat"><b>${fmt(Math.round(r.sequentialRps))}</b><span>RPS تسلسلي</span></div>
        <div class="sstat"><b>${Number(r.speedup).toFixed(2)}x</b><span>تسريع تقريبي</span></div>
        <div class="sstat"><b>${Number(r.avgMs).toFixed(1)}ms</b><span>متوسط زمن</span></div>
        <div class="sstat"><b>${Number(r.p95Ms).toFixed(1)}ms</b><span>P95</span></div>
        <div class="sstat"><b>${fmt(r.elapsedMs)}ms</b><span>الزمن الكلي</span></div>
      </div>
      <p class="muted" style="margin-top:10px">ملاحظة: النجاحات تستهلك مقاعد حقيقية في العرض — أعد التعيين لاستعادة المقاعد.</p>`;
    toast(r.invariantsOk ? 'انتهى الإجهاد: الثوابت سليمة ✅' : 'تنبيه: فشل التحقق من الثوابت', r.invariantsOk ? 'success' : 'error');
    loadStats(); loadEvents(); loadOccupancy(); loadTrains(false);
  } catch (e) {
    $('stressResult').innerHTML = `<span class="muted">خطأ: ${esc(e.message)}</span>`;
    toast(e.message, 'error');
  } finally {
    btn.disabled = false; btn.textContent = '▶ تشغيل الإجهاد';
  }
});

/* ---- مسافرون محاكون + إعادة تعيين ---- */
$('botsRunBtn').addEventListener('click', async () => {
  const seconds = Math.min(300, Math.max(5, parseInt($('botsSeconds').value || '30', 10)));
  try {
    await api('/api/admin/bots', { method: 'POST', body: { seconds } });
    toast(`🤖 بدأ المسافرون المحاكون لمدة ${seconds} ثانية — راقب السجل والإحصاءات!`, 'success');
    loadStats(); loadEvents();
  } catch (e) { toast(e.message, 'error'); }
});

$('resetBtn').addEventListener('click', async () => {
  if (!confirm('إعادة تعيين جميع الحجوزات والمقاعد للوضع الابتدائي؟')) return;
  try {
    await api('/api/admin/reset', { method: 'POST' });
    clearHold(true); state.selectedSeats.clear(); state.waitlist = null;
    stopWaitlistPolling();
    hideHoldPanel();
    $('wlStatusWrap').classList.add('hidden');
    $('wlJoinWrap').classList.remove('hidden');
    toast('أُعيد تعيين بيانات العرض', 'success');
    await loadTrains(false);
    if (state.selectedTrainId) await refreshDetail(false);
    loadEvents(); loadOccupancy(); loadStats();
  } catch (e) { toast(e.message, 'error'); }
});

/* ================= بدء التشغيل ================= */
window.addEventListener('DOMContentLoaded', async () => {
  await loadTrains(false);
  // افتح أول رحلة تلقائياً لتسهيل العرض
  if (state.trains.length && !$('fromSelect').value) {
    selectTrain(state.trains[0].id, false);
  } else if (state.trains.length) {
    const match = state.trains.find(t => t.from === $('fromSelect').value && t.to === $('toSelect').value) || state.trains[0];
    selectTrain(match.id, false);
  }
});
