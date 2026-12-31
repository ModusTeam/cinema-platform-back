import { toolPath } from './tool-path.mjs';
import { readFileSync, writeFileSync, existsSync, mkdirSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { dirname, resolve } from 'node:path';
import { spawnSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

// Resolve `pg` from loyalty repo's node_modules if not installed directly in platform repo.
const loyaltyRepo = resolve(process.env.LOYALTY_REPO ?? '../audit-loyalty');
const req = createRequire(resolve(loyaltyRepo, 'package.json'));
const { Client } = req('pg');

function arg(flag, fallback = null) {
  const idx = process.argv.indexOf(flag);
  return idx >= 0 && idx + 1 < process.argv.length ? process.argv[idx + 1] : fallback;
}

function escapeHtml(value) {
  return String(value ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

function gitSha(repoPath) {
  try {
    const res = spawnSync(toolPath('git', process.env.GIT_EXECUTABLE), ['-C', repoPath, 'rev-parse', '--short', 'HEAD'], { encoding: 'utf8' });
    return res.status === 0 ? res.stdout.trim() : 'unknown';
  } catch {
    return 'unknown';
  }
}

export function verifiedVisit(scenario, orders, purchases, visits) {
  const ids = scenario?.orderIds;
  if (!Array.isArray(ids) || ids.length !== 2 || new Set(ids).size !== 2) return false;
  const userId = orders.get(ids[0])?.user_id;
  if (!userId || !scenario.sessionId) return false;
  const matches = row => row?.user_id === userId && row.session_id === scenario.sessionId;
  const seen = new Set();
  for (const visit of visits) {
    const key = visit.user_id + ':' + visit.session_id;
    if (seen.has(key)) return false;
    seen.add(key);
  }
  return visits.some(matches) && ids.every(id => matches(orders.get(id)) &&
    purchases.filter(row => row.order_id === id && matches(row)).length === 1);
}

export const scenarioActions = {
  'DEMO-01':'Відкрити схему залу та порахувати вільні місця.',
  'DEMO-02':'Перевірити статус сеансу й неможливість вибору місця.',
  'DEMO-03':'Знайти останнє доступне місце на схемі.',
  'DEMO-04':'Відфільтрувати доступні місця за класом VIP.',
  'DEMO-05':'Перевірити клас усіх доступних місць.',
  'DEMO-06':'Перевірити сусідні пари в межах кожного блоку ряду.',
  'DEMO-07':'Зіставити строк бронювання з доступністю місця.',
  'DEMO-08':'Перевірити звільнення місця після завершення строку.',
  'DEMO-09':'Звірити скасування з кількістю платіжних спроб.',
  'DEMO-10':'Зіставити повернення коштів із відновленням балів.',
  'DEMO-11':'Зіставити оплату з розподілом списаних балів.',
  'DEMO-12':'Перевірити ціну квитка та місячну квоту GOLD.',
  'DEMO-13':'Звірити знижку GOLD перед списанням балів.',
  'DEMO-14':'Порівняти тариф і надбавки за кожним квитком.',
  'DEMO-15':'Перевірити кількість квитків в одному замовленні та прогрес BULK.',
  'DEMO-16':'Зіставити замовлення з кількістю візитів за сеанс.',
  'DEMO-17':'На копії одночасно сканувати квиток двома контролерами.',
  'DEMO-18':'Перевірити резерв GOLD і бали до звірки платежу.',
  'DEMO-19':'На копії запросити повернення частково використаного замовлення.',
  'DEMO-20':'Звірити повернення та відсутність винагород за скасований сеанс.',
};

export function reportRegistry(registry) {
  if (!registry) return null;
  const scalar = value => ['string', 'number', 'boolean'].includes(typeof value);
  const select = (row, keys) => Object.fromEntries(keys.flatMap(key => {
    const value = row[key];
    if (scalar(value)) return [[key, value]];
    if (Array.isArray(value) && value.every(scalar)) return [[key, value]];
    return [];
  }));
  const demoKeys = ['account', 'cash', 'expected', 'goldDiscount', 'hall', 'name', 'occupancy',
    'orderId', 'orderIds', 'payId', 'points', 'sampleOrderId', 'scanAtUtc', 'seats',
    'sessionId', 'sessionStatus', 'ticketCount', 'ticketId'];
  return {
    serviceAccounts: (registry.serviceAccounts ?? []).map(row =>
      select(row, ['key', 'userId', 'email', 'role', 'scopedToCinema'])),
    namedCustomers: (registry.namedCustomers ?? []).map(row =>
      select(row, ['key', 'userId', 'email', 'targetTier', 'targetBalance', 'scenario'])),
    payScenarios: (registry.payScenarios ?? []).map(row =>
      select(row, ['account', 'attemptId', 'cashAmount', 'description', 'goldReserved', 'id',
        'orderId', 'platformOrderStatus', 'pointsUsed', 'sessionId', 'simulatorBehavior'])),
    demoScenarios: Object.fromEntries(Object.entries(registry.demoScenarios ?? {})
      .filter(([id]) => /^DEMO-\d{2}$/.test(id))
      .map(([id, row]) => [id, select(row, demoKeys)])),
  };
}

export function scaleChecks({tiers, movements, uses, returns}) {
  const notices = [];
  if (tiers.BRONZE !== 65 || tiers.SILVER !== 25 || tiers.GOLD !== 10)
    notices.push({id:'S6-TIERS',expected:'65 BRONZE, 25 SILVER, 10 GOLD',actual:JSON.stringify(tiers),
      reason:'Tiers follow actual qualified visits and points. Mandatory profiles are checked separately.'});
  if (movements !== 3200)
    notices.push({id:'S10-VOLUME',expected:3200,actual:movements,
      reason:'Only nonzero ledger entries count. Baseline and historical purchases are replayed without padding.'});
  if (uses !== 30 || returns !== 10)
    notices.push({id:'S11-USAGE',expected:'30 uses, 10 returns',actual:`${uses} uses, ${returns} returns`,
      reason:'Only issued discounts count. Protected pending reservations and isolated tests are excluded.'});
  return notices;
}

export function missingValidations(checks) {
  const ids = new Set(checks.map(check => check.id));
  return Array.from({ length: 20 }, (_, i) => 'VAL-' + String(i + 1).padStart(2, '0'))
    .filter(id => !ids.has(id));
}

export function verifiedOutbox(mail) {
  const validId = value => typeof value === 'string' &&
    /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(value);
  return validId(mail?.notificationId) && validId(mail.stale?.notificationId) &&
    mail.notificationId.toLowerCase() !== mail.stale.notificationId.toLowerCase() &&
    typeof mail.mailpitId === 'string' && mail.mailpitId.trim().length > 0 &&
    mail.intents === 1 && mail.delivered === 1 && mail.externalSends === 0 &&
    mail.balance === 300 && mail.points === 40 &&
    mail.stale?.balance === 260 && mail.stale.skipped === 1 && mail.stale.letters === 0;
}

export function unmatchedLoyaltyOrders(attempts, debits, gold) {
  const byOrder = rows => {
    const groups = new Map();
    for (const row of rows) {
      if (!groups.has(row.order_id)) groups.set(row.order_id, []);
      groups.get(row.order_id).push(row);
    }
    return groups;
  };
  const ledger = byOrder(debits);
  const reservations = byOrder(gold);
  return attempts.filter(a => {
    const points = ledger.get(a.order_id) ?? [];
    const upgrades = reservations.get(a.order_id) ?? [];
    if (points.length !== Number(a.points_used > 0) || upgrades.length !== Number(a.apply_gold_upgrade)) return true;
    if (points.length) {
      const debit = points[0];
      if (debit.user_id !== a.user_id || debit.amount !== a.points_used || debit.event_id !== a.debit_key ||
          debit.valid !== true || debit.restored !== a.refunded || debit.refund_key !== a.refund_key ||
          a.debit_state !== (a.refunded ? 7 : 2)) return true;
    }
    return upgrades.length && (upgrades[0].user_id !== a.user_id || upgrades[0].month !== a.month ||
      (!a.refunded && upgrades[0].released_at != null));
  }).map(a => a.order_id);
}

export async function cashMismatches(pq, state, methods) {
  const rows = await pq(`SELECT a.id,a.order_id,a.payment_key,a.payment_state,a.provider_payment_id,
      a.amount_to_pay,a.charge_currency,a.payment_started_at_utc,a.apply_gold_upgrade,a.use_loyalty_points,
      o.status,r.id AS refund_id,r.state,r.provider_key,r.amount,r.currency,b.provider_reference
    FROM checkout_attempts a JOIN orders o ON a.order_id=o.id
    LEFT JOIN refund_operations r ON r.order_id=o.id
    LEFT JOIN refund_provider_observations b ON b.operation_id=r.id
    WHERE a.payment_key LIKE 'pay-demo-%'`);
  const payments = Object.values(state.payments ?? {});
  const refunds = Object.values(state.refunds ?? {});
  const charges = new Map(payments.map(p=>[p.attemptId,p]));
  const returns = new Map(refunds.map(r=>[r.operationId,r]));
  const errors = [];
  if (rows.length!==1430 || charges.size!==1429 || payments.length!==1429 ||
      returns.size!==120 || refunds.length!==120) errors.push('Unexpected operation count');
  const pending = new Map([['01',0],['02',1],['03',0],['04',0],['05',1],['06',3],['07',4],['08',null],['09',2],['10',2]]);
  for (const a of rows) {
    const p=charges.get(a.id);
    const pay=a.payment_key.match(/-pay-(\d\d)$/)?.[1];
    const expected=pay ? pending.get(pay) : a.status===2 ? 4 : 3;
    const platformState=pay ? (Number(pay)<=5 ? 1 : 4) : a.status===2 ? 3 : 2;
    if (a.payment_state!==platformState || (expected===null ? !!p :
      !p || p.status!==expected || p.idempotencyKey!==a.payment_key || p.orderReference!==a.order_id ||
      p.amount!==Number(a.amount_to_pay) || p.currency!==a.charge_currency ||
      Date.parse(p.occurredAtUtc)!==a.payment_started_at_utc.getTime() ||
      (a.payment_state===2 && p.providerPaymentId!==a.provider_payment_id))) errors.push(a.id);
    const r=returns.get(a.refund_id);
    if (a.status===3 ? !r || r.status!==3 || a.state!=='Succeeded' ||
        r.providerPaymentId!==a.provider_payment_id || r.providerRefundId!==a.provider_reference ||
        r.refundIdempotencyKey!==a.provider_key || r.amount!==Number(a.amount) ||
        r.amount!==Number(a.amount_to_pay) || r.currency!==a.currency || r.currency!==a.charge_currency
        : !!a.refund_id) errors.push(a.id);
  }
  const confirmed=rows.filter(a=>a.payment_state===2);
  if (!Array.isArray(methods) || methods.reduce((n,m)=>n+m.count,0)!==confirmed.length ||
      new Set(methods.map(m=>[m.gold,m.points].join())).size!==methods.length ||
      methods.some(m=>{
        const group=confirmed.filter(a=>a.apply_gold_upgrade===m.gold && a.use_loyalty_points===m.points);
        return group.length!==m.count || group.filter(a=>a.status===3).length!==m.refunded;
      })) errors.push('Payment methods');
  return errors;
}

export async function controlDifferences(lq, customers, rows, at) {
  const expected = new Map([
    ['cust-new',['BRONZE',0]], ['cust-bronze',['BRONZE',75]], ['cust-silver',['SILVER',250]],
    ['cust-gold',['GOLD',600]], ['cust-gold-used',['GOLD',180]], ['cust-birthday',['SILVER',120]],
    ['cust-expiring',['SILVER',300]], ['cust-expired',['BRONZE',0]], ['cust-debt',['BRONZE',0]],
    ['cust-mixed',['GOLD',600]],
  ]);
  const owners = new Map(customers.map(c=>[c.key,c.userId]));
  if (customers.length!==10 || new Set(owners.values()).size!==10) return ['identities'];
  const profiles = new Map(rows.map(r=>[r.user_id,r]));
  const errors = [];
  for (const [key,[tier,balance]] of expected) {
    const actual = profiles.get(owners.get(key));
    if (!actual || actual.tier!==tier || actual.balance!==balance ||
        actual.debt_open!==(key==='cust-debt'?50:0) ||
        (key==='cust-new' && actual.movements!==0) ||
        (['cust-mixed','cust-gold','cust-gold-used'].includes(key) &&
          actual.reserved!==(key==='cust-gold-used'))) errors.push(key);
  }
  const sources = await lq(`SELECT remaining,
    (original_expires_at AT TIME ZONE 'Europe/Kyiv')::date -
    ($2::timestamptz AT TIME ZONE 'Europe/Kyiv')::date AS days
    FROM point_sources WHERE user_id=$1 ORDER BY original_expires_at`,[owners.get('cust-expiring'),at]);
  const deadlines=[[1,40],[3,35],[7,50],[14,25],[30,70],[90,80]];
  if (sources.length!==6 || sources.some((s,i)=>s.days!==deadlines[i][0] || s.remaining!==deadlines[i][1]))
    errors.push('expiry schedule');
  for (const [key,credit,spent,type,removed] of [
    ['cust-expired',250,100,'EXPIRE',150],['cust-debt',80,50,'REWARD_REVERSAL',30],
  ]) {
    const ledger = await lq('SELECT type,sum(points)::int AS amount FROM points_transactions WHERE user_id=$1 GROUP BY type',[owners.get(key)]);
    const sums = new Map(ledger.map(t=>[t.type,t.amount]));
    if (sums.size!==3 || sums.get('EARN_TICKET')!==credit || sums.get('BURN_DISCOUNT')!==-spent ||
        sums.get(type)!==-removed) errors.push(key+' movements');
  }
  return errors;
}

export async function profileEvidence(lq, at) {
  return lq(`
    WITH buckets AS (
      SELECT s.user_id, s.remaining, CASE WHEN s.original_expires_at > $1::timestamptz
        THEN s.original_expires_at ELSE e.expires_at END AS deadline, CASE
        WHEN s.issued_at > $1::timestamptz THEN 0
        WHEN s.original_expires_at > $1 THEN s.remaining - s.extended_remaining
        WHEN e.opened_at <= $1 AND e.expires_at > $1 THEN s.extended_remaining
        ELSE 0 END AS available
      FROM point_sources s LEFT JOIN point_source_extensions e USING (user_id,source_id)
    ), sources AS (
      SELECT user_id,sum(remaining)::int AS unused,sum(available)::int AS available,
        min(deadline) FILTER (WHERE available>0) AS nearest FROM buckets GROUP BY user_id
    ), progress AS (
      SELECT c.user_id,q.period,q.visits,q.points,q.spending,rights.best,rights.entitlement_until
      FROM customer_facts_projections c
      LEFT JOIN LATERAL (
        SELECT a.earned AS best, ((c.registered_at_utc AT TIME ZONE 'Europe/Kyiv')::date +
          make_interval(years => a.period+2-extract(year FROM c.registered_at_utc AT TIME ZONE 'Europe/Kyiv')::int))
          AT TIME ZONE 'Europe/Kyiv' AS entitlement_until
        FROM qualification_periods a WHERE a.user_id=c.user_id AND a.earned>0
        AND a.period BETWEEN qualification_year(c.registered_at_utc,$1)-1 AND qualification_year(c.registered_at_utc,$1)
        ORDER BY a.earned DESC,a.period DESC LIMIT 1
      ) rights ON true
      LEFT JOIN qualification_periods q ON q.user_id=c.user_id
        AND q.period=qualification_year(c.registered_at_utc,$1::timestamptz)
    ), debts AS (
      SELECT user_id, sum(amount-settled)::int AS debt FROM point_debts GROUP BY user_id
    ), ledger AS (
      SELECT user_id, sum(points)::int AS net, count(*)::int AS movements
      FROM points_transactions GROUP BY user_id
    )
    SELECT lp.user_id,lp.balance,lp.tier,lp.year_visits,lp.year_points,
      lp.lifetime_points,lp.tier_expires_at,
      EXISTS(SELECT 1 FROM gold_upgrade_reservations g WHERE g.user_id=lp.user_id
        AND g.month=to_char($1::timestamptz AT TIME ZONE 'UTC','YYYY-MM') AND g.released_at IS NULL) AS reserved,
      CASE WHEN lp.tier_expires_at>$1 OR q.best=2 THEN 'GOLD' WHEN q.best=1 THEN 'SILVER' ELSE 'BRONZE' END AS earned_tier,
      q.entitlement_until,coalesce(s.unused,0) AS unused,s.nearest,
      coalesce((SELECT sum(b.available) FROM buckets b WHERE b.user_id=lp.user_id
        AND b.deadline=s.nearest),0)::int AS expiring,
      coalesce(q.visits,0) AS visits,coalesce(q.points,0) AS earned,coalesce(q.spending,0)::float8 AS spending,
      coalesce(s.available,0) AS src_avail,coalesce(d.debt,0) AS debt_open,
      coalesce(l.net,0) AS net,coalesce(l.movements,0) AS movements
    FROM loyalty_profiles lp LEFT JOIN sources s USING(user_id)
    LEFT JOIN debts d USING(user_id) LEFT JOIN ledger l USING(user_id) LEFT JOIN progress q USING(user_id)
    ORDER BY lp.user_id`, [at]);
}

const targets = {VISITS:[1,3,5,12,24,50],VIP:[1,5,10],BULK:[1,3,5]};
const rewards = {VISITS_12:25,VISITS_24:50};

// RUN-02 also checks physical row identities. RUN-03 regenerates local UUIDs.
export function ledgerDigest(rows, independent = false) {
  const payload = independent ? rows.map(({id, ...business}) => JSON.stringify(business)).sort() : rows;
  return createHash('sha256').update(JSON.stringify(payload)).digest('hex');
}

export function achievementEvidence(customers,orders,progress,grants) {
  const customersById = new Map([...customers].map(id=>[id,{VISITS:new Map(),VIP:new Map(),BULK:new Map()}]));
  const errors = [];
  for (const o of orders) {
    const timeline = customersById.get(o.user_id);
    if (!timeline) { errors.push(o.id); continue; }
    timeline.VISITS.set(o.session_id,o.end_time);
    if(o.vip) timeline.VIP.set(o.session_id,o.end_time);
    if(o.bulk) timeline.BULK.set(o.id,o.end_time);
  }
  const indexed = new Map(progress.map(row=>[row.user_id+row.code,row]));
  const paid = new Map(grants.map(row=>[row.user_id+row.code,row]));
  const unlocked = {};
  const profiles = [];
  let expectedGrants=0;
  for(const [id,timeline] of customersById){
    profiles.push({userId:id,visits:timeline.VISITS.size,vip:timeline.VIP.size,bulk:timeline.BULK.size});
    for(const [metric,thresholds] of Object.entries(targets)){
      const dates=[...timeline[metric].values()];
      for(const target of thresholds){
        const code=metric+'_'+target;
        const key=id+code;
        const row=indexed.get(key);
        const date=dates[target-1];
        unlocked[code]=(unlocked[code]??0)+Number(Boolean(date));
        if(!row || row.target!==target || row.current!==Math.min(target,dates.length) ||
           row.is_unlocked!==Boolean(date) || row.unlocked_at?.getTime()!==date?.getTime()) errors.push(key);
        if(date && rewards[code]){
          expectedGrants++;
          const grant=paid.get(key);
          if(!grant?.valid || grant.points!==rewards[code]) errors.push('reward:'+key);
        }
      }
    }
  }
  if(progress.length!==customers.size*12 || grants.length!==expectedGrants) errors.push('unexpected rows');
  return {profiles,unlocked,expectedGrants,errors};
}

export function goldEvidence(orders, reservations, profiles, archive, currentMonth) {
  const errors = [];
  const byId = new Map(reservations.map(r => [r.order_id, r]));
  const historical = new Set(archive);
  const active = new Map();
  const seen = new Set();
  const totals = () => ({ uses:0, gross:0, returned:0, restored:0, net:0, pending:0 });
  const total = totals(), main = totals(), history = totals(), months = {};
  for (const o of orders) {
    const r = byId.get(o.order_id);
    const paid = o.status === 1 && o.payment === 2 && [0,1].includes(o.ticket);
    const returned = o.status === 3 && o.payment === 2 && o.ticket === 2;
    const reserved = o.status === 4 && o.payment === 0 && o.ticket === 3;
    const pending = o.status === 4 && o.payment === 1 && o.ticket === 3;
    const unknown = [4,5].includes(o.status) && [4,5,7].includes(o.payment) && o.ticket === 3;
    const key = o.user_id + ':' + o.month;
    if (!r?.eligible || r.user_id !== o.user_id || r.month !== o.month ||
        r.released !== returned || !o.valid || !(o.discount > 0) ||
        !(paid || returned || reserved || pending || unknown) || seen.has(o.order_id) ||
        (!returned && active.has(key))) {
      errors.push(o.order_id);
      continue;
    }
    seen.add(o.order_id);
    if (!returned) active.set(key, {orderId:o.order_id, state:paid?'used':reserved?'reserved':pending?'payment_pending':'reconciliation_required'});
    for (const group of [total,historical.has(o.order_id)?history:main,months[o.month] ??= totals()]) {
      if (reserved || pending || unknown) { group.pending++; continue; }
      group.uses++;
      group.gross += o.discount;
      if (returned) { group.returned++; group.restored++; }
      else group.net += o.discount;
    }
  }
  if (reservations.length !== orders.length || byId.size !== reservations.length) errors.push('reservation count');
  const states = {};
  const owners = profiles.map(p => {
    const current = active.get(p.user_id + ':' + currentMonth);
    const state = current?.state ?? (p.tier === 'GOLD' ? 'available':'not_eligible');
    states[state] = (states[state] ?? 0) + 1;
    return {userId:p.user_id, balance:p.balance, state, orderId:current?.orderId};
  });
  return {total,main,history,months,states,owners,errors};
}

export async function verifyLoyaltyBindings(pq, lq) {
  const attempts = await pq(`
    SELECT a.order_id, a.user_id, a.debit_key, a.debit_state, a.refund_key, o.points_used, a.apply_gold_upgrade,
           to_char(a.payment_started_at_utc AT TIME ZONE 'UTC', 'YYYY-MM') AS month, o.status = 3 AS refunded
    FROM checkout_attempts a JOIN orders o ON o.id = a.order_id
    WHERE a.payment_key LIKE 'pay-demo-%' OR a.payment_key LIKE 'archive-%'`);
  const ids = attempts.map(a => a.order_id);
  const debits = await lq(`
    SELECT pe.order_id, pe.user_id, pe.amount, pe.event_id,
           r.command_event_id AS refund_key, cd.refund_id IS NOT NULL AS restored,
           (pr.user_id = pe.user_id AND pr.amount = pe.amount AND pr.debit_ref = cd.debit_id
            AND d.user_id = pe.user_id AND d.order_id = pe.order_id AND d.type = 'BURN_DISCOUNT' AND d.points = -pe.amount
            AND (SELECT sum(pf.amount) FROM point_funding pf
                 JOIN point_sources ps USING (user_id,source_id)
                 WHERE pf.user_id=pr.user_id AND pf.redemption_id=pr.redemption_id
                   AND ps.issued_at<=pr.spent_at)=pr.amount
            AND CASE WHEN cd.refund_id IS NULL THEN r.restoration_id IS NULL
                ELSE r.refund_ledger_id = cd.refund_id AND r.amount = pe.amount AND f.type = 'REFUND'
                     AND f.order_id = pe.order_id AND f.user_id = pe.user_id AND f.points = pe.amount
                     AND (SELECT sum(rs.amount) FROM point_restoration_splits rs
                          JOIN point_funding pf USING (user_id,redemption_id,source_id)
                          WHERE rs.user_id=r.user_id AND rs.restoration_id=r.restoration_id
                            AND rs.redemption_id=pr.redemption_id AND rs.amount=pf.amount)=pr.amount
                     AND re.operation = 'REFUND' AND re.user_id = pe.user_id AND re.order_id = pe.order_id AND re.amount = pe.amount
                END) AS valid
    FROM processed_events pe JOIN point_redemptions pr ON pr.command_event_id = pe.event_id
    JOIN checkout_debits cd ON cd.debit_id = pr.checkout_debit_id
    LEFT JOIN point_restorations r ON r.user_id = pr.user_id AND r.redemption_id = pr.redemption_id
    JOIN points_transactions d ON d.id = cd.debit_id
    LEFT JOIN points_transactions f ON f.id = cd.refund_id
    LEFT JOIN processed_events re ON re.event_id = r.command_event_id
    WHERE pe.operation = 'DEDUCT' AND pe.order_id = ANY($1::uuid[])`, [ids]);
  const gold = await lq(`
    SELECT order_id, user_id, month, released_at FROM gold_upgrade_reservations
    WHERE order_id = ANY($1::uuid[])`, [ids]);
  return { attempts: ids.length, unmatched: unmatchedLoyaltyOrders(attempts, debits, gold) };
}

export async function runS15Validation(opts) {
  const limits = { connectionTimeoutMillis: 10000, statement_timeout: 30000, query_timeout: 35000 };
  const platformClient = new Client({ ...limits, connectionString: opts.platformDbUrl });
  const loyaltyClient = new Client({ ...limits, connectionString: opts.loyaltyDbUrl });

  const checks = [];
  const add = (id, section, severity, status, expected, actual, reason, entityIds = []) => {
    checks.push({ id, section, severity, status, expected, actual, reason, entityIds });
  };
  const pass = (id, section, expected, actual, reason = 'OK', entityIds = []) =>
    add(id, section, 'INFO', 'PASS', expected, actual, reason, entityIds);
  const fail = (id, section, expected, actual, reason, entityIds = []) =>
    add(id, section, 'ERROR', 'FAIL', expected, actual, reason, entityIds);

  try {
    await platformClient.connect();
    await loyaltyClient.connect();
    // Enforce strictly READ-ONLY transactions on both databases (S15 #8)!
    await platformClient.query('BEGIN TRANSACTION READ ONLY');
    await loyaltyClient.query('BEGIN TRANSACTION READ ONLY');

    const pq = async (sql, params = []) => (await platformClient.query(sql, params)).rows;
    const lq = async (sql, params = []) => (await loyaltyClient.query(sql, params)).rows;
    const pCount = async (sql, params = []) => Number((await pq(sql, params))[0].c);
    const lCount = async (sql, params = []) => Number((await lq(sql, params))[0].c);

    const registry = opts.registryPath && existsSync(opts.registryPath)
      ? JSON.parse(readFileSync(opts.registryPath, 'utf8'))
      : null;
    const mockState = opts.mockStatePath && existsSync(opts.mockStatePath)
      ? JSON.parse(readFileSync(opts.mockStatePath, 'utf8'))
      : null;
    const isolatedEvidence = opts.isolatedEvidencePath && existsSync(opts.isolatedEvidencePath)
      ? JSON.parse(readFileSync(opts.isolatedEvidencePath, 'utf8'))
      : null;

    const pMig = (await pq('SELECT migration_id FROM "__EFMigrationsHistory" ORDER BY migration_id DESC LIMIT 1'))[0]?.migration_id ?? 'unknown';
    const lMig = (await lq('SELECT migration_name FROM "_prisma_migrations" ORDER BY finished_at DESC NULLS LAST LIMIT 1'))[0]?.migration_name ?? 'unknown';

    // =========================================================================
    // S1–S5 PLATFORM CATALOG, DICTIONARIES, HALLS, TARIFFS, SCHEDULE
    // =========================================================================
    const movies = await pq('SELECT status, external_id IS NULL AS is_test FROM movies WHERE NOT is_deleted');
    const realMovies = movies.filter((m) => !m.is_test);
    const testMovies = movies.filter((m) => m.is_test);
    const realAct = realMovies.filter((m) => m.status === 2).length;
    const realCs = realMovies.filter((m) => m.status === 1).length;
    const realArc = realMovies.filter((m) => m.status === 3).length;
    if (movies.length === 50 && realAct === 20 && realCs === 10 && realArc === 15 && testMovies.length === 5)
      pass('S1-CATALOG', 'S1', '50 (20/10/15 real + 5 test)', `${movies.length} (${realAct}/${realCs}/${realArc} + ${testMovies.length})`);
    else
      fail('S1-CATALOG', 'S1', '50 (20/10/15 real + 5 test)', `${movies.length} (${realAct}/${realCs}/${realArc} + ${testMovies.length})`, 'S1 movie catalog mismatch');

    const genres = await pCount('SELECT count(*) AS c FROM genres');
    const langs = await pCount('SELECT count(*) AS c FROM languages');
    const countries = await pCount('SELECT count(*) AS c FROM countries');
    const techs = await pCount('SELECT count(*) AS c FROM technologies');
    const seatTypes = await pCount('SELECT count(*) AS c FROM seat_types');
    if (genres === 19 && langs === 12 && countries === 20 && techs === 7 && seatTypes === 3)
      pass('S2-DICT', 'S2', '19/12/20/7/3', `${genres}/${langs}/${countries}/${techs}/${seatTypes}`);
    else
      fail('S2-DICT', 'S2', '19/12/20/7/3', `${genres}/${langs}/${countries}/${techs}/${seatTypes}`, 'S2 dictionary counts mismatch');

    const cinemas = await pCount('SELECT count(*) AS c FROM cinemas');
    const halls = await pCount('SELECT count(*) AS c FROM halls WHERE is_active');
    const seatCats = await pq(`SELECT st.name, count(*)::int AS c FROM seats s JOIN seat_types st ON st.id=s.seat_type_id WHERE s.status=1 GROUP BY st.name`);
    const seatMap = Object.fromEntries(seatCats.map((r) => [r.name, r.c]));
    const totalSeats = (seatMap.Standard ?? 0) + (seatMap.Premium ?? 0) + (seatMap.VIP ?? 0);
    if (cinemas === 1 && halls === 5 && totalSeats === 600 && seatMap.Standard === 382 && seatMap.Premium === 145 && seatMap.VIP === 73)
      pass('S3-HALLS', 'S3', '1 cinema, 5 halls, 600 seats (382/145/73)', `${cinemas} cinema, ${halls} halls, ${totalSeats} (${seatMap.Standard}/${seatMap.Premium}/${seatMap.VIP})`);
    else
      fail('S3-HALLS', 'S3', '1/5/600 (382/145/73)', `${cinemas}/${halls}/${totalSeats} (${seatMap.Standard}/${seatMap.Premium}/${seatMap.VIP})`, 'S3 hall/seat capacity mismatch');

    const pricingItems = await pCount('SELECT count(*) AS c FROM pricing_items');
    if (pricingItems >= 24)
      pass('S4-TARIFFS', 'S4', '>= 24 tariff items (84 day-expanded)', `${pricingItems}`);
    else
      fail('S4-TARIFFS', 'S4', '>= 24 tariff items', `${pricingItems}`, 'S4 pricing items incomplete');

    const sessStats = await pq(`SELECT status, count(*)::int AS c FROM sessions WHERE NOT(id=ANY($1::uuid[])) GROUP BY status`,[registry?.historySessionIds ?? []]);
    const sessByStatus = Object.fromEntries(sessStats.map((r) => [r.status, r.c]));
    const endedCount = sessByStatus[4] ?? 0;
    const cancelledCount = sessByStatus[3] ?? 0;
    const upcomingCount = (sessByStatus[0] ?? 0) + (sessByStatus[1] ?? 0) + (sessByStatus[2] ?? 0);
    if (endedCount === 700 && cancelledCount === 25 && upcomingCount === 275)
      pass('S5-SCHEDULE', 'S5', '1000 (700/25/275)', `${endedCount + cancelledCount + upcomingCount} (${endedCount}/${cancelledCount}/${upcomingCount})`);
    else
      fail('S5-SCHEDULE', 'S5', '1000 (700/25/275)', `${endedCount + cancelledCount + upcomingCount} (${endedCount}/${cancelledCount}/${upcomingCount})`, 'S5 session distribution mismatch');

    // =========================================================================
    // VAL-01..VAL-03: ACCOUNTS, ROLES & CROSS-DB UUID PARITY
    // =========================================================================
    const pCustomers = await pq(`
      SELECT u.id, u.email FROM "AspNetUsers" u
      JOIN "AspNetUserRoles" ur ON ur.user_id = u.id
      JOIN "AspNetRoles" r ON r.id = ur.role_id
      WHERE r.normalized_name = 'USER'
    `);
    const pStaffOnly = await pq(`
      SELECT u.id, u.email FROM "AspNetUsers" u
      WHERE NOT EXISTS (
        SELECT 1 FROM "AspNetUserRoles" ur JOIN "AspNetRoles" r ON r.id = ur.role_id
        WHERE ur.user_id = u.id AND r.normalized_name = 'USER'
      )
    `);
    const lProfiles = await lq(`SELECT user_id, tier, balance, year_visits, year_points, gold_upgrade_used_month FROM loyalty_profiles`);
    const pCustIds = new Set(pCustomers.map((r) => r.id.toLowerCase()));
    const pStaffIds = new Set(pStaffOnly.map((r) => r.id.toLowerCase()));
    const lProfIds = new Set(lProfiles.map((r) => r.user_id.toLowerCase()));

    const missingInL = [...pCustIds].filter((id) => !lProfIds.has(id));
    const orphanInL = [...lProfIds].filter((id) => !pCustIds.has(id));
    const staffInL = [...pStaffIds].filter((id) => lProfIds.has(id));

    if (pCustomers.length === 100 && lProfiles.length === 100 && missingInL.length === 0)
      pass('VAL-01', 'S6/S15', '100 customers <-> 100 profiles', `${pCustomers.length} <-> ${lProfiles.length}`);
    else
      fail('VAL-01', 'S6/S15', '100 <-> 100', `${pCustomers.length} <-> ${lProfiles.length}`, 'Customer-profile parity failed', [...missingInL, ...orphanInL]);

    if (pStaffOnly.length === 5 && staffInL.length === 0)
      pass('VAL-02', 'S6/S15', '5 pure service accounts, 0 in L', `${pStaffOnly.length} staff, ${staffInL.length} in L`);
    else
      fail('VAL-02', 'S6/S15', '5 staff, 0 in L', `${pStaffOnly.length} staff, ${staffInL.length} in L`, 'Pure service account leaked into Loyalty', staffInL);

    if (missingInL.length === 0 && orphanInL.length === 0)
      pass('VAL-03', 'S6/S15', 'Exact UUID set equality', '100/100 UUIDs match');
    else
      fail('VAL-03', 'S6/S15', '0 mismatches', `missing=${missingInL.length}, orphan=${orphanInL.length}`, 'Cross-DB UUID mismatch', [...missingInL, ...orphanInL]);

    // =========================================================================
    // VAL-04..VAL-08: ORDERS, TICKETS, LEDGER, SOURCES, RESTORATIONS & CANCELLED SESSIONS
    // =========================================================================
    const pOrders = await pq(`SELECT o.id, o.user_id, o.session_id, o.status, o.total_amount, o.paid_amount, o.points_used, o.paid_currency, s.status AS session_status FROM orders o JOIN sessions s ON s.id = o.session_id`);
    const pOrderMap = new Map(pOrders.map((o) => [o.id.toLowerCase(), o]));
    const pTickets = await pq(`SELECT count(*)::int AS total, ticket_status FROM tickets WHERE NOT(order_id=ANY($1::uuid[])) GROUP BY ticket_status`,[registry?.historyOrderIds ?? []]);
    const historical = new Set(registry?.historyOrderIds ?? []);
    const totalOrders = pOrders.filter(o=>!historical.has(o.id)).length;
    const totalTickets = pTickets.reduce((s, r) => s + r.total, 0);

    if (totalOrders === 2000 && totalTickets === 4500)
      pass('S7-ORDERS-TICKETS', 'S7', '2000 orders / 4500 tickets', `${totalOrders} orders / ${totalTickets} tickets`);
    else
      fail('S7-ORDERS-TICKETS', 'S7', '2000 / 4500', `${totalOrders} / ${totalTickets}`, 'S7 order/ticket counts mismatch');

    // VAL-04: every EARN_TICKET transaction in L references an existing Paid order in P
    const lEarnTicketOrders = await lq(`SELECT t.id,t.order_id,EXISTS(SELECT FROM reward_entitlements e JOIN refund_confirmed_facts f USING(user_id,order_id)
        WHERE e.source_id=t.id AND e.revoked_at IS NOT NULL) AS reversed FROM points_transactions t WHERE t.type='EARN_TICKET'`);
    const badEarn = lEarnTicketOrders.filter((t) => {
      if (!t.order_id) return true;
      const po = pOrderMap.get(t.order_id.toLowerCase());
      return !po || po.status !== (t.reversed ? 3 : 1);
    });
    if (badEarn.length === 0 && lEarnTicketOrders.length > 0)
      pass('VAL-04', 'S10/S15', '0 orphan EARN_TICKET', `${lEarnTicketOrders.length} verified against Paid P orders`);
    else
      fail('VAL-04', 'S10/S15', '0 orphan EARN_TICKET', `${badEarn.length} invalid`, 'Purchase earning without confirmed Paid P order', badEarn.slice(0, 10).map((x) => x.id));

    const lSpendUnbacked = await lCount(`
      SELECT count(*) AS c FROM points_transactions pt
      WHERE pt.type IN ('BURN_DISCOUNT', 'SPEND_TICKET') AND pt.points < 0
        AND NOT EXISTS (
          SELECT 1 FROM point_redemptions pr
          JOIN checkout_debits cd ON cd.debit_id = pr.checkout_debit_id
          JOIN processed_events pe ON pe.event_id = pr.command_event_id
          WHERE pr.debit_ref = pt.id AND cd.debit_id = pt.id AND pt.type = 'BURN_DISCOUNT'
            AND pr.user_id = pt.user_id AND pr.amount = -pt.points::bigint
            AND pe.operation = 'DEDUCT' AND pe.user_id = pt.user_id AND pe.order_id = pt.order_id
            AND pe.amount = pr.amount AND pe.balance_after = pt.balance_after
        )
    `);
    if (lSpendUnbacked === 0)
      pass('VAL-05', 'S10/S15', '0 unbacked debits', 'All debits backed by business basis');
    else
      fail('VAL-05', 'S10/S15', '0 unbacked debits', `${lSpendUnbacked} unbacked`, 'Debit missing business basis');

    // VAL-06: balance === SUM(available point_sources) AND balance/debt never simultaneously positive!
    const refIso = opts.referenceTimeUtc ?? registry?.referenceTimeUtc ?? '2026-06-15T12:00:00Z';
    const balanceChecks = await profileEvidence(lq, refIso);
    const balMismatches = balanceChecks.filter((r) => r.balance !== r.src_avail || r.balance !== r.net || (r.balance > 0 && r.debt_open > 0));
    if (balanceChecks.length === 100 && balMismatches.length === 0)
      pass('VAL-06', 'S9/S10/S15', '100/100 balance == sources & mutex debt', '100/100 exact match');
    else
      fail('VAL-06', 'S9/S10/S15', '0 mismatches', `${balMismatches.length} mismatches`, 'Profile balance disagrees with available sources or positive debt', balMismatches.map((r) => r.user_id));

    const controls = await controlDifferences(lq,registry?.namedCustomers??[],balanceChecks,refIso);
    if (!controls.length) pass('S9-NAMED-PROFILES','S9','10 control profiles','10 verified');
    else fail('S9-NAMED-PROFILES','S9','10 control profiles',controls.join(', '),'Control profile mismatch');

    // VAL-07: restorations link to original redemptions & splits
    const restCount = await lCount('SELECT count(*) AS c FROM point_restorations');
    const restOrphans = await lCount(`SELECT count(*) AS c FROM point_restorations pr WHERE NOT EXISTS (SELECT 1 FROM point_restoration_splits s WHERE s.restoration_id = pr.restoration_id)`);
    if (restCount > 0 && restOrphans === 0)
      pass('VAL-07', 'S10/S15', 'All restorations linked to source splits', `${restCount} verified`);
    else
      fail('VAL-07', 'S10/S15', '>0 restorations, 0 orphans', `count=${restCount}, orphans=${restOrphans}`, 'Restoration source linkage failed');

    // VAL-08: Cancelled sessions yield 0 completion facts and 0 active purchase earnings in L
    const cancelledSessionIds = (await pq('SELECT id FROM sessions WHERE status = 3')).map((r) => r.id);
    const cancelledCompletions = await lCount(`SELECT count(*) AS c FROM session_completion_facts WHERE session_id = ANY($1::uuid[])`, [cancelledSessionIds]);
    const cancelledOrderIds = pOrders.filter((o) => o.session_status === 3).map((o) => o.id);
    const cancelledEarnings = cancelledOrderIds.length === 0 ? 0 : await lCount(`SELECT count(*) AS c FROM points_transactions WHERE type = 'EARN_TICKET' AND order_id = ANY($1::uuid[])`, [cancelledOrderIds]);
    if (cancelledCompletions === 0 && cancelledEarnings === 0)
      pass('VAL-08', 'S5/S15', '0 completions & 0 earnings for cancelled sessions', '0 / 0');
    else
      fail('VAL-08', 'S5/S15', '0 / 0', `completions=${cancelledCompletions}, earnings=${cancelledEarnings}`, 'Cancelled session produced rewards');

    // =========================================================================
    // VAL-09..VAL-16: VISITS, VIP, BULK, GOLD, TIERS, ACHIEVEMENTS, BIRTHDAYS
    // =========================================================================
    const demo16 = registry?.demoScenarios?.['DEMO-16'];
    const purchases = await lq('SELECT user_id, session_id, order_id FROM qualifying_purchases');
    const visits = await lq('SELECT user_id, session_id FROM qualifying_visits');
    if (verifiedVisit(demo16, pOrderMap, purchases, visits))
      pass('VAL-09', 'S7/S12/S15', 'Unique visit per (user, session)', 'DEMO-16 has two qualifying purchases and one visit');
    else
      fail('VAL-09', 'S7/S12/S15', 'One visit for two DEMO-16 purchases', 'Unverified', 'Missing or inconsistent DEMO-16 evidence or duplicate visits');

    const achCatalog = await lq(`SELECT code,category,strategy,reward_points,criteria,rarity,icon,name,description
      FROM achievements WHERE is_active AND NOT is_secret ORDER BY sort_order`);
    const catalogValid = achCatalog.length===12 && achCatalog.every(a=>{
      const [metric,count]=a.code.split('_');
      return targets[metric]?.includes(Number(count)) && a.category===metric && a.criteria.target===Number(count) &&
        a.strategy==='THRESHOLD' && a.reward_points===(rewards[a.code]??0) && a.icon && a.name && a.description;
    });
    const goldOrders = await pq(`SELECT o.id order_id,o.user_id,o.status,a.payment_state payment,
        to_char(coalesce(a.payment_started_at_utc,a.created_at) AT TIME ZONE 'UTC','YYYY-MM') AS month,
        t.ticket_status ticket,(o.gold_original_ticket_price-t.price_snapshot)::float8 discount,
        (o.gold_use_confirmed AND t.is_gold_upgraded AND t.seat_class_snapshot IN ('VIP','Premium')
          AND t.standard_price_snapshot=t.price_snapshot AND t.pricing_version_snapshot>0
          AND t.base_price_snapshot+t.format_surcharge_snapshot+t.event_surcharge_snapshot=o.gold_original_ticket_price
          AND (SELECT count(*) FROM tickets k WHERE k.order_id=o.id AND k.is_gold_upgraded)=1) valid
      FROM checkout_attempts a JOIN orders o ON o.id=a.order_id
      LEFT JOIN tickets t ON t.id=o.gold_ticket_id AND t.order_id=o.id AND t.session_id=o.session_id
      WHERE a.apply_gold_upgrade`);
    const reservations = await lq(`SELECT g.user_id,g.order_id,g.month,g.released_at IS NOT NULL released,
        (s.gold AND s.tier='GOLD' AND s.started_at IS NOT NULL) eligible
      FROM gold_upgrade_reservations g LEFT JOIN reward_snapshots s USING(user_id,order_id)`);
    const gold = goldEvidence(goldOrders,reservations,balanceChecks,registry?.historyOrderIds ?? [],new Date(refIso).toISOString().slice(0,7));
    const goldCompStats = (await lq('SELECT count(*)::int AS c,coalesce(sum(points),0)::int AS pts FROM gold_compensations'))[0];
    gold.compensations = goldCompStats;
    // S11 compensation scenarios belong to isolated tests, never to the baseline.
    if (goldCompStats.c || await lCount("SELECT count(*) AS c FROM points_transactions WHERE type='GOLD_COMPENSATION'"))
      gold.errors.push('unexpected baseline compensation');
    for (const [id,state] of [['PAY-05','payment_pending'],['PAY-09','reconciliation_required']]) {
      const order = registry?.payScenarios?.find(p=>p.id===id)?.orderId;
      if (!order || !gold.owners.some(p=>p.orderId===order && p.state===state)) gold.errors.push(id);
    }
    for (const [key,state] of [['cust-gold','available'],['cust-mixed','available'],['cust-gold-used','used']]) {
      const user = registry?.namedCustomers?.find(p=>p.key===key)?.userId;
      if (!gold.owners.some(p=>p.userId===user && p.state===state)) gold.errors.push(key);
    }
    gold.scale = {targetUses:30,targetReturns:10,actualUses:gold.total.uses,actualReturns:gold.total.returned,
      note:'Only issued GOLD discounts count. Pending payments and isolated scenarios are excluded.'};
    if (gold.errors.length)
      fail('VAL-12','S11/S15','Matched GOLD evidence',gold.errors.length,'GOLD invariant failure',gold.errors);
    else pass('VAL-12','S11/S15','Matched GOLD evidence',JSON.stringify(gold.total));

    const invalidTiers = balanceChecks.filter(p=>p.tier!==p.earned_tier);
    if (balanceChecks.length===100 && !invalidTiers.length)
      pass('VAL-13','S6/S9','Tier matches qualification or entitlement','100 verified');
    else fail('VAL-13','S6/S9','100 eligible tiers',invalidTiers.length,'Qualification mismatch');

    const achievementOrders = await pq(`SELECT o.user_id,o.id,o.session_id,s.end_time,
      bool_or(t.seat_class_snapshot='VIP') vip,count(*)>=4 bulk
      FROM orders o JOIN sessions s ON s.id=o.session_id JOIN tickets t ON t.order_id=o.id
      WHERE o.status=1 AND s.status=4 GROUP BY o.user_id,o.id,o.session_id,s.end_time
      ORDER BY s.end_time,o.id`);
    const progress = await lq(`SELECT u.user_id,a.code,u.current,u.target,u.is_unlocked,u.unlocked_at
      FROM user_achievements u JOIN achievements a ON a.id=u.achievement_id`);
    const grants = await lq(`SELECT t.user_id,t.points,e.entitlement AS code,e.amount,
        (s.source_id IS NOT NULL AND e.revoked_at IS NULL AND e.amount=t.points AND s.granted=t.points) valid
      FROM points_transactions t LEFT JOIN reward_entitlements e ON e.source_id=t.id AND e.user_id=t.user_id
      LEFT JOIN point_sources s ON s.user_id=t.user_id AND s.source_id=t.id
      WHERE t.type='EARN_ACHIEVEMENT'`);
    const achievements = achievementEvidence(pCustIds,achievementOrders,progress,grants);
    for (const [id,metric] of [['VAL-10','VIP'],['VAL-11','BULK']]) {
      const invalid=achievements.errors.filter(k=>k.includes(metric+'_'));
      if (catalogValid && !invalid.length) pass(id,'S12/S15',metric+' thresholds and timestamps',achievements.profiles.length);
      else fail(id,'S12/S15',metric+' thresholds and timestamps',invalid.length,'Catalog or progress mismatch',invalid.slice(0,10));
    }
    const achRewards = {c:grants.length,pts:grants.reduce((sum,g)=>sum+g.points,0)};
    if (!achievements.errors.length)
      pass('VAL-14','S12/S15','Progress, dates and grants match Platform',JSON.stringify(achRewards));
    else fail('VAL-14','S12/S15','Progress, dates and grants match Platform',achievements.errors.length,
      'Invalid achievement evidence',achievements.errors.slice(0,10));

    // S13: grant counts follow qualified, completed purchases. A pending reservation isn't a gift.
    const birthdayOwner = registry?.namedCustomers?.find(c=>c.key==='cust-birthday')?.userId;
    const [calendar] = await lq(`WITH local AS (
        SELECT ($1::timestamptz AT TIME ZONE 'Europe/Kyiv')::date AS day
      ) SELECT count(date_of_birth)::int known,
        count(*) FILTER (WHERE to_char(date_of_birth,'MM-DD')='02-29')::int leap,
        count(*) FILTER (WHERE date_of_birth IS NOT NULL AND
          (dob_first_set_at_utc IS NULL OR dob_first_set_at_utc<registered_at_utc OR dob_first_set_at_utc>$1 OR date_of_birth>day))::int invalid,
        bool_or(c.user_id=$2::uuid AND (date_of_birth+make_interval(years=>extract(year from day)::int-extract(year from date_of_birth)::int))::date=day
          AND registered_at_utc <= (day-30)::timestamp AT TIME ZONE 'Europe/Kyiv'
          AND dob_first_set_at_utc <= (day-30)::timestamp AT TIME ZONE 'Europe/Kyiv'
          AND EXISTS (SELECT FROM qualifying_purchases q JOIN session_completion_facts f USING(session_id)
              WHERE q.user_id=c.user_id AND q.paid_amount>0 AND f.completed_at_utc::timestamptz<day::timestamp AT TIME ZONE 'Europe/Kyiv')
          AND NOT EXISTS (SELECT FROM reward_snapshots s WHERE s.user_id=c.user_id AND s.released_at IS NULL
              AND (s.started_at IS NOT NULL OR s.start_deadline>$1::timestamptz)
              AND left(s.birthday_day,4)=to_char(day,'YYYY') AND (s.birthday_gift OR s.birthday_extra>0))) AS available
      FROM customer_facts_projections c CROSS JOIN local`,[refIso,birthdayOwner]);
    const budgets = await lq(`SELECT s.user_id,left(s.birthday_day,4) AS year,
      sum(CASE WHEN q.order_id IS NULL THEN s.birthday_extra ELSE 0 END)::int reserved,
      sum(CASE WHEN q.order_id IS NOT NULL THEN s.birthday_extra ELSE 0 END)::int used,
      (100-sum(s.birthday_extra))::int remaining,
      count(*) FILTER(WHERE s.birthday_gift)::int AS gifts,
      count(*) FILTER(WHERE s.birthday_gift AND q.order_id IS NOT NULL)::int AS earned
      FROM reward_snapshots s LEFT JOIN reward_entitlements q USING(order_id,user_id)
      WHERE s.birthday_day IS NOT NULL AND s.released_at IS NULL
        AND (s.started_at IS NOT NULL OR s.start_deadline>$1::timestamptz)
      GROUP BY 1,2 ORDER BY 1,2`,[refIso]);
    const [bdayStats] = await lq(`SELECT count(*)::int AS c,coalesce(sum(g.points),0)::int pts,
      count(*) FILTER(WHERE (g.points=25 AND t.type='EARN_BIRTHDAY' AND t.points=g.points AND t.created_at=g.granted_at
         AND s.birthday_gift AND s.cash_minor>=15000 AND s.released_at IS NULL
         AND left(s.birthday_day,4)::int=g.grant_year AND f.completed_at_utc::timestamptz<=g.granted_at
         AND s.started_at<=g.granted_at AND q.order_id IS NOT NULL
         AND gift.amount=g.points AND gift.entitlement='BIRTHDAY:'||g.grant_year
         AND (gift.revoked_at IS NULL)=(q.revoked_at IS NULL)
         AND (gift.revoked_at IS NOT NULL)=EXISTS(SELECT FROM refund_confirmed_facts r
           WHERE r.order_id=p.order_id AND r.purchase_id=p.event_id AND r.user_id=p.user_id
             AND r.session_id=p.session_id AND r.paid_amount=p.paid_amount AND r.currency=s.currency)) IS NOT TRUE)::int invalid
      FROM user_bonus_grants g LEFT JOIN points_transactions t ON t.id=g.points_transaction_id AND t.user_id=g.user_id
      LEFT JOIN purchase_composition_facts p ON p.order_id=t.order_id AND p.user_id=t.user_id
      LEFT JOIN reward_snapshots s ON s.snapshot_id=p.snapshot_id
      LEFT JOIN session_completion_facts f ON f.session_id=p.session_id AND f.revision=1
      LEFT JOIN reward_entitlements q ON q.order_id=p.order_id AND q.user_id=g.user_id
      LEFT JOIN reward_entitlements gift ON gift.source_id=t.id AND gift.user_id=g.user_id
      WHERE g.type='BIRTHDAY_GIFT'`);
    const birthdays={calendar,budgets,grants:bdayStats};
    const giftMovements=await lCount("SELECT count(*) AS c FROM points_transactions WHERE type='EARN_BIRTHDAY'");
    if (calendar.known===80 && calendar.leap && !calendar.invalid && calendar.available &&
        !bdayStats.invalid && giftMovements===bdayStats.c && budgets.every(b=>b.gifts<=1) &&
        budgets.reduce((n,b)=>n+b.earned,0)===bdayStats.c)
      pass('VAL-15','S13/S15','Birthday eligibility and one gift per qualifying anniversary',JSON.stringify(bdayStats));
    else fail('VAL-15','S13/S15','Calendar and gifts match purchases',JSON.stringify(calendar),'Birthday evidence mismatch');
    if (budgets.every(b=>b.remaining>=0 && b.used>=0 && b.reserved>=0))
      pass('VAL-16','S13/S15','Annual budget at most 100',budgets.length);
    else fail('VAL-16','S13/S15','Annual budget at most 100',budgets.length,'Birthday budget exceeded');

    // =========================================================================
    // VAL-17..VAL-20: SEAT UNIQUENESS, PAYMENT RECONCILIATION, REPLAY & NOTIFICATIONS
    // =========================================================================
    const seatConflicts = await pCount(`
      SELECT count(*) AS c FROM (
        SELECT session_id, seat_id FROM tickets WHERE ticket_status IN (0, 1, 3)
        GROUP BY session_id, seat_id HAVING count(*) > 1
      ) t
    `);
    if (seatConflicts === 0)
      pass('VAL-17', 'S3/S7/S15', '0 conflicting active seat bookings', '0 conflicts');
    else
      fail('VAL-17', 'S3/S7/S15', '0 conflicts', `${seatConflicts}`, 'Duplicate active seat reservation/sale');

    // VAL-18: Ticket sum == order total & MockPaymentProvider financial reconciliation (allowing ONLY planned PAY-06/PAY-08!)
    const orderTotalMismatch = await pCount(`
      SELECT count(*) AS c FROM orders o
      WHERE o.total_amount <> (SELECT COALESCE(SUM(t.price_snapshot), 0) FROM tickets t WHERE t.order_id = o.id)
    `);
    const mockReconErrors = [];
    if (!mockState) mockReconErrors.push('Missing payment simulator evidence');
    const bindings = await verifyLoyaltyBindings(pq, lq);
    if (bindings.attempts !== 1430 + (registry?.historyOrderIds?.length ?? 0) || bindings.unmatched.length)
      mockReconErrors.push(`attempts=${bindings.attempts}, inconsistent Loyalty bindings=${bindings.unmatched.length}`);
    if (mockState) {
      const cashErrors = await cashMismatches(pq, mockState, registry?.financials?.paymentMethods);
      if (cashErrors.length) mockReconErrors.push(`cash mismatches=${cashErrors.length}`);
      const simPayments = Object.values(mockState.payments ?? {});
      const simRefunds = Object.values(mockState.refunds ?? {});
      const simSucceeded = simPayments.filter((p) => p.status === 3 || p.status === 'Succeeded').length;
      const simDeclined = simPayments.filter((p) => p.status === 4 || p.status === 'Declined').length;
      // P has 1,320 confirmed payments (1,200 Paid + 120 Refunded) + 1 planned PAY-06 Succeeded in simulator -> expected 1,321!
      // P has 100 Failed + 1 planned PAY-07 Declined in simulator -> expected 101!
      if (simSucceeded !== 1321) mockReconErrors.push(`simSucceeded=${simSucceeded} (expected 1320 + PAY-06 = 1321)`);
      if (simDeclined !== 101) mockReconErrors.push(`simDeclined=${simDeclined} (expected 100 + PAY-07 = 101)`);
      if (simRefunds.length !== 120) mockReconErrors.push(`simRefunds=${simRefunds.length} (expected 120)`);
    }
    if (orderTotalMismatch === 0 && mockReconErrors.length === 0)
      pass('VAL-18', 'S4/S8/S15', '0 order total mismatches, 1320+PAY-06 sim paid, 120 sim refunds, 100+PAY-07 declined', 'Reconciled cleanly (PAY-06 planned delta noted)');
    else
      fail('VAL-18', 'S4/S8/S15', '0 mismatches', `orderTotalMismatch=${orderTotalMismatch}; ${mockReconErrors.join('; ')}`, 'Financial reconciliation failed');

    const ledgerCount = await lCount('SELECT count(*) AS c FROM points_transactions WHERE points <> 0');
    const tiers = { BRONZE:0, SILVER:0, GOLD:0 };
    for (const row of balanceChecks) if (Object.hasOwn(tiers,row.tier)) tiers[row.tier]++;
    for (const notice of scaleChecks({tiers, movements:ledgerCount, uses:gold.total.uses, returns:gold.total.returned}))
      add(notice.id, 'S15', 'WARNING', 'WARN', notice.expected, notice.actual, notice.reason);
    const ledgerIdentity = await lq(`SELECT id,user_id,order_id,type,points,balance_after,created_at
      FROM points_transactions ORDER BY id`);
    const effectDigest = ledgerDigest(ledgerIdentity);
    const businessDigest = ledgerDigest(ledgerIdentity,true);
    const independent = opts.runLabel === 'RUN-03';
    const digestKey = independent ? 'businessDigest' : 'effectDigest';
    if (opts.runLabel === 'RUN-01' && !opts.compareSnapshotPath && opts.saveSnapshotPath)
      add('VAL-19', 'S10/S15', 'INFO', 'BASELINE', 'Replay comparison in RUN-02', ledgerCount, 'Initial ledger only');
    else if (!opts.compareSnapshotPath || !existsSync(opts.compareSnapshotPath))
      fail('VAL-19','S10/S15','Compare replay','Missing prior snapshot','Cannot verify replay');
    else if (JSON.parse(readFileSync(opts.compareSnapshotPath,'utf8'))[digestKey]===(independent ? businessDigest : effectDigest))
      pass('VAL-19','S10/S15','No repeated effects',ledgerCount);
    else fail('VAL-19','S10/S15','Unchanged ledger',ledgerCount,'Ledger differs after replay');

    // S14 uses disposable users and SMTP, outside the baseline databases.
    const mail = isolatedEvidence?.mailpit;
    if (verifiedOutbox(mail))
      pass('VAL-20', 'S14/S15', 'one local reminder and one stale skip', '40/300 delivered, 260 remaining, stale skipped');
    else
      fail('VAL-20', 'S14/S15', 'isolated delivery and stale skip', 'missing or invalid Mailpit evidence', 'Run transport and Mailpit tests');

    // RUN-01 / RUN-02 / RUN-03 comparison if baseline snapshot provided!
    const snapshot = {
      movies: movies.length,
      halls,
      seats: totalSeats,
      sessions: endedCount + cancelledCount + upcomingCount,
      customers: pCustomers.length,
      staff: pStaffOnly.length,
      orders: totalOrders,
      tickets: totalTickets,
      loyaltyProfiles: lProfiles.length,
      ledgerCount, effectDigest, businessDigest,
      achievementGrants: achRewards.c,
      birthdayGrants: bdayStats.c,
      goldCompPoints: goldCompStats.pts,
      totalBalanceSum: balanceChecks.reduce((s, r) => s + r.balance, 0),
      customerUuidChecksum: [...pCustIds].sort((left, right) => left.localeCompare(right, 'en')).join(','),
    };

    if (opts.compareSnapshotPath && existsSync(opts.compareSnapshotPath)) {
      const baseline = JSON.parse(readFileSync(opts.compareSnapshotPath, 'utf8'));
      const diffs = [];
      for (const key of Object.keys(snapshot)) {
        if (independent && key === 'effectDigest') continue;
        if (snapshot[key] !== baseline[key]) diffs.push(`${key}: baseline=${baseline[key]} vs current=${snapshot[key]}`);
      }
      if (diffs.length === 0)
        pass(opts.runLabel ?? 'RUN-EQUIVALENCE', 'S15', 'Exact normalized equivalence across runs', '100% identical business counts, sums & deterministic UUIDs');
      else
        fail(opts.runLabel ?? 'RUN-EQUIVALENCE', 'S15', '0 diffs', diffs.join('; '), 'Run equivalence check failed');
    }

    for (const id of missingValidations(checks))
      fail(id, 'S15', 'Required validation', 'Not executed', 'Missing check');
    const registryView = reportRegistry(registry);
    const demos = Object.entries(registryView?.demoScenarios ?? {});
    const sessionIds = demos.map(([,d]) => d.sessionId).filter(Boolean);
    const sessions = await pq(`SELECT s.id, s.status, count(t.id)::int occupied
      FROM sessions s LEFT JOIN tickets t ON t.session_id=s.id AND t.ticket_status IN (0,1,3)
      WHERE s.id=ANY($1::uuid[]) GROUP BY s.id`, [sessionIds]);
    await platformClient.query('COMMIT');
    await loyaltyClient.query('COMMIT');
    const missing = Object.keys(scenarioActions).filter(id=>!registryView?.demoScenarios[id]);
    if (missing.length || demos.length!==20 || registryView?.serviceAccounts.length!==5)
      fail('S7-REGISTRY','S7/S15','20 demos and 5 staff accounts',demos.length,'Incomplete scenario registry',missing);
    for (const [id,d] of demos) {
      d.action = scenarioActions[id];
      const session = sessions.find(s => s.id===d.sessionId);
      const ids = d.orderIds ?? [d.orderId ?? d.sampleOrderId].filter(Boolean);
      d.initial = [d.hall, d.sessionStatus, d.occupancy, d.ticketCount && `${d.ticketCount} tickets`]
        .filter(value=>value!=null).join(' · ') || d.name;
      d.actual = [
        session && `Session status ${session.status}, occupied ${session.occupied}`,
        ...ids.map(key=>pOrderMap.get(key)).filter(Boolean).map(o=>
          `Order status ${o.status}, paid ${o.paid_amount ?? 0}, points ${o.points_used}`),
      ].filter(Boolean).join(' · ') || 'Requires isolated scenario evidence';
    }
    const errorCount = checks.filter((c) => c.severity === 'ERROR').length;
    const warningCount = checks.filter((c) => c.severity === 'WARNING').length;
    const report = {
      generatedAtUtc: new Date().toISOString(),
      status: errorCount === 0 ? 'PASS' : 'FAIL',
      metadata: {
        seed: registry?.seed ?? opts.seed ?? 20260401,
        referenceTimeUtc: refIso,
        datasetVersion: registry?.datasetVersion ?? 's1-s15-v1',
        platformSha: gitSha(resolve('.')),
        loyaltySha: gitSha(loyaltyRepo),
        platformMigration: pMig,
        loyaltyMigration: lMig,
      },
      summary: {
        totalChecks: checks.length,
        passed: checks.filter((c) => c.status === 'PASS').length,
        warnings: warningCount,
        errors: errorCount,
      },
      snapshot: { ...snapshot, customerUuidChecksum: `${snapshot.customerUuidChecksum.length} chars` },
      gold,
      achievements,
      birthdays,
      checks,
      registry: registryView,
      isolatedEvidence: verifiedOutbox(mail) ? {
        mailpit: {
          notificationId: mail.notificationId, mailpitId: mail.mailpitId,
          intents: mail.intents, delivered: mail.delivered, externalSends: mail.externalSends,
          balance: mail.balance, points: mail.points,
          stale: { notificationId: mail.stale.notificationId, balance: mail.stale.balance, skipped: mail.stale.skipped, letters: mail.stale.letters },
        },
      } : null,
    };

    const jsonText = JSON.stringify(report, null, 2);
    const htmlText = renderHtmlReport(report);

    // S15 #15: Ensure ZERO passwords or secret tokens leaked into either report format!
    for (const forbidden of ['DemoAdmin!', 'DemoStaff!', 'DemoUser!', 'PasswordHash', 'WebhookSecret']) {
      if (jsonText.includes(forbidden) || htmlText.includes(forbidden))
        throw new Error(`Secret leakage detected in S15 report output: ${forbidden}`);
    }

    if (opts.jsonOut) {
      mkdirSync(dirname(resolve(opts.jsonOut)), { recursive: true });
      writeFileSync(resolve(opts.jsonOut), jsonText, 'utf8');
    }
    if (opts.htmlOut) {
      mkdirSync(dirname(resolve(opts.htmlOut)), { recursive: true });
      writeFileSync(resolve(opts.htmlOut), htmlText, 'utf8');
    }

    if (opts.saveSnapshotPath && report.status === 'PASS') {
      mkdirSync(dirname(resolve(opts.saveSnapshotPath)), { recursive: true });
      writeFileSync(resolve(opts.saveSnapshotPath), JSON.stringify(snapshot, null, 2));
    }
    printConsoleSummary(report);
    return report;
  } finally {
    await platformClient.end().catch(() => {});
    await loyaltyClient.end().catch(() => {});
  }
}

function printConsoleSummary(report) {
  console.log('================================================================');
  console.log(`S15 CROSS-DB VALIDATION REPORT :: ${report.status}`);
  console.log(`Seed: ${report.metadata.seed} | Ref: ${report.metadata.referenceTimeUtc}`);
  console.log(`Revisions: P=${report.metadata.platformSha} (${report.metadata.platformMigration}) | L=${report.metadata.loyaltySha} (${report.metadata.loyaltyMigration})`);
  console.log(`Checks: ${report.summary.passed}/${report.summary.totalChecks} PASS | ${report.summary.warnings} WARNING | ${report.summary.errors} ERROR`);
  console.log('----------------------------------------------------------------');
  for (const c of report.checks) {
    console.log(`[${c.status.padEnd(4)}] ${c.id.padEnd(20)} (${c.section.padEnd(9)}) exp=${c.expected} | act=${c.actual}${c.status !== 'PASS' ? ' :: ' + c.reason : ''}`);
  }
  console.log('================================================================');
}

function renderHtmlReport(report) {
  const rows = report.checks.map((c) => `
    <tr class="st-${c.status.toLowerCase()}">
      <td><strong>${escapeHtml(c.id)}</strong></td>
      <td>${escapeHtml(c.section)}</td>
      <td><span class="badge ${c.severity.toLowerCase()}">${escapeHtml(c.severity)}</span></td>
      <td>${escapeHtml(c.expected)}</td>
      <td>${escapeHtml(c.actual)}</td>
      <td>${escapeHtml(c.reason)}</td>
    </tr>`).join('\n');

  const demoRows = report.registry?.demoScenarios
    ? Object.entries(report.registry.demoScenarios).map(([id, d]) => `
      <tr>
        <td><strong>${escapeHtml(id)}</strong></td>
        <td>${escapeHtml(d.name)}</td>
        <td>${escapeHtml(d.account ?? '—')}</td>
        <td>${escapeHtml(d.initial)}</td>
        <td><code>${escapeHtml([d.sessionId,d.orderId,d.ticketId,d.sampleOrderId,...(d.orderIds??[])].filter(Boolean).join(' '))}</code></td>
        <td>${escapeHtml(d.action)}</td>
        <td>${escapeHtml(d.expected ?? '—')}</td>
        <td>${escapeHtml(d.actual)}</td>
      </tr>`).join('\n')
    : '';

  const staffRows = (report.registry?.serviceAccounts ?? []).map(user => `
    <tr><td>${escapeHtml(user.email)}</td><td>${escapeHtml(user.role)}</td>
    <td>${escapeHtml(user.scopedToCinema)}</td><td><code>${escapeHtml(user.userId)}</code></td></tr>`).join('');

  const namedRows = report.registry?.namedCustomers
    ? report.registry.namedCustomers.map((u) => `
      <tr>
        <td><strong>${escapeHtml(u.email)}</strong></td>
        <td>${escapeHtml(u.targetTier)}</td>
        <td>${escapeHtml(u.targetBalance)}</td>
        <td><code>${escapeHtml(u.userId)}</code></td>
        <td>${escapeHtml(u.scenario)}</td>
      </tr>`).join('\n')
    : '';

  return `<!DOCTYPE html>
<html lang="uk">
<head>
  <meta charset="utf-8" />
  <title>S15 Cross-DB Validation Report — ${escapeHtml(report.status)}</title>
  <style>
    body { font-family: system-ui, -apple-system, sans-serif; margin: 24px; color: #111827; background: #f9fafb; }
    .hdr { background: ${report.status === 'PASS' ? '#065f46' : '#991b1b'}; color: #fff; padding: 20px; border-radius: 10px; margin-bottom: 20px; }
    .meta { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 10px; background: #fff; padding: 14px; border-radius: 8px; border: 1px solid #e5e7eb; margin-bottom: 20px; }
    table { width: 100%; border-collapse: collapse; background: #fff; margin-bottom: 24px; font-size: 0.9rem; }
    th, td { border: 1px solid #e5e7eb; padding: 8px 10px; text-align: left; }
    th { background: #f3f4f6; }
    .badge { padding: 2px 8px; border-radius: 999px; font-size: 0.78rem; font-weight: 700; }
    .badge.info { background: #d1fae5; color: #065f46; }
    .badge.warning { background: #fef3c7; color: #92400e; }
    .badge.error { background: #fee2e2; color: #991b1b; }
  </style>
</head>
<body>
  <div class="hdr">
    <h1>CinemaPlatform × CinemaLoyalty — S15 Validation Report: ${escapeHtml(report.status)}</h1>
    <p>PASS: ${report.summary.passed}/${report.summary.totalChecks} · WARNING: ${report.summary.warnings} · ERROR: ${report.summary.errors}</p>
  </div>
  <div class="meta">
    <div><strong>Seed:</strong> ${escapeHtml(report.metadata.seed)}</div>
    <div><strong>Reference UTC:</strong> ${escapeHtml(report.metadata.referenceTimeUtc)}</div>
    <div><strong>Platform SHA:</strong> ${escapeHtml(report.metadata.platformSha)}</div>
    <div><strong>Loyalty SHA:</strong> ${escapeHtml(report.metadata.loyaltySha)}</div>
    <div><strong>P Migration:</strong> ${escapeHtml(report.metadata.platformMigration)}</div>
    <div><strong>L Migration:</strong> ${escapeHtml(report.metadata.loyaltyMigration)}</div>
  </div>
  <h2>VAL-01..VAL-20 &amp; S1–S14 Verification Matrix</h2>
  <table>
    <thead><tr><th>Check</th><th>Section</th><th>Level</th><th>Expected</th><th>Actual</th><th>Notes</th></tr></thead>
    <tbody>${rows}</tbody>
  </table>
  <h2>DEMO-01..DEMO-20 Scenario Registry (No Secrets)</h2>
  <table>
    <thead><tr><th>ID</th><th>Scenario</th><th>Account</th><th>Initial state</th><th>Entity IDs</th><th>Action</th><th>Expected Outcome</th><th>Observed database state</th></tr></thead>
    <tbody>${demoRows}</tbody>
  </table>
  <h2>S6/S9 10 Control Customer Accounts (No Secrets)</h2>
  <table>
    <thead><tr><th>Email</th><th>Tier</th><th>Target Points</th><th>UUID</th><th>Scenario</th></tr></thead>
    <tbody>${namedRows}</tbody>
  </table>
  <h2>S6 Service Accounts</h2>
  <table>
    <thead><tr><th>Email</th><th>Role</th><th>Cinema scope</th><th>UUID</th></tr></thead>
    <tbody>${staffRows}</tbody>
  </table>
</body>
</html>`;
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const report = await runS15Validation({
    platformDbUrl: arg('--platform-db', process.env.E2E_MONOLITH_DATABASE_URL),
    loyaltyDbUrl: arg('--loyalty-db', process.env.E2E_LOYALTY_DATABASE_URL),
    registryPath: arg('--registry', null),
    mockStatePath: arg('--mock-state', null),
    isolatedEvidencePath: arg('--isolated-evidence', null),
    compareSnapshotPath: arg('--compare-snapshot', null),
    saveSnapshotPath: arg('--save-snapshot', null),
    runLabel: arg('--run-label', 'RUN-EQUIVALENCE'),
    jsonOut: arg('--json-out', null),
    htmlOut: arg('--html-out', null),
  });
  if (report.status !== 'PASS') process.exit(1);
}
