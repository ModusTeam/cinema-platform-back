import { readFileSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { resolve } from 'node:path';
import { strict as assert } from 'node:assert';
import {
  controlDifferences,
  verifyLoyaltyBindings,
  profileEvidence,
  cashMismatches,
} from './s15-validator.mjs';

async function checkScenarios(pq, lq, scenarios, profiles) {
  assert.equal(Object.keys(scenarios).length, 20);
  const sessions = ['01', '02', '03', '04', '05', '06', '14', '07'].map(
    (n) => scenarios['DEMO-' + n].sessionId,
  );
  const seats = await pq(
    `SELECT s.id,s.status,x.id AS seat_id,x.grid_x,x.grid_y,st.name,
      NOT EXISTS (SELECT 1 FROM tickets t WHERE t.session_id=s.id AND t.seat_id=x.id
          AND t.ticket_status IN (0,1,3)) AS free
    FROM sessions s JOIN seats x ON x.hall_id=s.hall_id JOIN seat_types st ON st.id=x.seat_type_id
    WHERE s.id=ANY($1::uuid[]) AND x.status=1`,
    [sessions],
  );
  const free = sessions.map((id) => seats.filter((x) => x.id === id && x.free));
  assert.deepEqual(
    free.slice(0, 6).map((group) => group.length),
    [120, 0, 1, 20, 60, 50],
  );
  assert.equal(seats.find((s) => s.id === sessions[1]).status, 2);
  assert.equal(free[7].length, 0);
  assert.equal(seats.find((s) => s.id === sessions[7]).status, 1);
  assert(
    free[3].every((x) => x.name === 'VIP') &&
      free[4].every((x) => x.name === 'Standard'),
  );
  assert(
    !free[5].some((x) =>
      free[5].some((y) => x.grid_y === y.grid_y && x.grid_x === y.grid_x + 1),
    ),
  );
  const mixed = scenarios['DEMO-14'];
  assert(
    mixed.seats.every((x) =>
      free[6].some((y) => y.seat_id === x.seatId && y.name === x.category),
    ),
  );
  const buyer = profiles.find((c) => c.key === 'cust-mixed');
  assert(buyer.tier === 'GOLD' && buyer.balance >= mixed.points);
  const held = await lq(
    `SELECT order_id FROM gold_upgrade_reservations WHERE user_id=$1
      AND month=$2 AND released_at IS NULL`,
    [buyer.user_id, facts.referenceTimeUtc.slice(0, 7)],
  );
  assert.equal(held.length, 0);
  const sample = [
    '07',
    '08',
    '09',
    '10',
    '11',
    '12',
    '13',
    '15',
    '17',
    '18',
    '19',
  ];
  const rows = await pq(
    `SELECT o.id,o.status,o.points_used,a.apply_gold_upgrade,a.id AS attempt,
      array_agg(t.ticket_status ORDER BY t.ticket_status) AS tickets
    FROM orders o JOIN tickets t ON t.order_id=o.id LEFT JOIN checkout_attempts a ON a.order_id=o.id
    WHERE o.id=ANY($1::uuid[]) GROUP BY o.id,a.id`,
    [sample.map((n) => scenarios['DEMO-' + n].orderId)],
  );
  const order = (n) =>
    rows.find((o) => o.id === scenarios['DEMO-' + n].orderId);
  assert.equal(order('07').tickets.length, 5);
  assert(order('07').status === 0 && order('07').tickets.every((t) => t === 3));
  assert(order('08').status === 6 && order('08').tickets.every((t) => t === 4));
  assert(
    order('09').status === 3 &&
      !order('09').attempt &&
      order('09').tickets.every((t) => t === 4),
  );
  assert(
    order('10').points_used > 0 && order('10').tickets.every((t) => t === 2),
  );
  assert(order('11').points_used > 0 && !order('11').apply_gold_upgrade);
  assert(order('12').apply_gold_upgrade && order('12').points_used === 0);
  assert(order('13').apply_gold_upgrade && order('13').points_used > 0);
  assert(order('15').tickets.length >= 4);
  const visit = scenarios['DEMO-16'];
  const qualifying = await lq(
    'SELECT user_id FROM qualifying_purchases WHERE session_id=$1 AND order_id=ANY($2::uuid[])',
    [visit.sessionId, visit.orderIds],
  );
  assert.equal(qualifying.length, 2);
  assert.equal(qualifying[0].user_id, qualifying[1].user_id);
  const visits = await lq(
    'SELECT period FROM qualifying_visits WHERE session_id=$1 AND user_id=$2',
    [visit.sessionId, qualifying[0].user_id],
  );
  assert.equal(visits.length, 1);
  assert(order('17').tickets.includes(0));
  assert(
    order('18').status === 5 &&
      order('18').apply_gold_upgrade &&
      order('18').points_used > 0,
  );
  assert(order('19').tickets.includes(0) && order('19').tickets.includes(1));
  const cancellation = scenarios['DEMO-20'];
  const sampleRefund = orders.get(cancellation.sampleOrderId);
  assert(
    sampleRefund.refunded && sampleRefund.sessionId === cancellation.sessionId,
  );
  const rewards = await lq(
    'SELECT order_id FROM qualifying_purchases WHERE session_id=$1',
    [cancellation.sessionId],
  );
  assert.equal(rewards.length, 0);
}

const [dir, mode, ...extra] = process.argv.slice(2);
assert(dir && !extra.length && [undefined, '--confirm'].includes(mode));
assert.equal(process.env.NODE_ENV, 'test');
const { Client } = createRequire(
  resolve(process.env.LOYALTY_REPO ?? '../audit-loyalty', 'package.json'),
)('pg');
function localClient(value, database) {
  const url = new URL(value);
  assert(
    url.protocol === 'postgresql:' &&
      url.hostname === '127.0.0.1' &&
      url.port &&
      !url.search &&
      database.test(url.pathname),
    'Expected isolated loopback test database',
  );
  return new Client({ connectionString: value });
}
const platform = localClient(
  process.env.PLATFORM_TEST_URL,
  /^\/cinema_demo_test$/,
);
const loyalty = localClient(
  process.env.DATABASE_URL,
  /^\/loyalty_demo_test\d*$/,
);
const facts = JSON.parse(readFileSync(resolve(dir, 'facts.json'), 'utf8'));
const orders = new Map(
  [...facts.orders, ...facts.history]
    .filter((o) => o.attemptId)
    .map((o) => [o.orderId, o]),
);
assert.equal(orders.size, 1430 + facts.history.length);
const pq = async (sql, args) => (await platform.query(sql, args)).rows;
const lq = async (sql, args) => (await loyalty.query(sql, args)).rows;
try {
  await platform.connect();
  await loyalty.connect();
  await lq('BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY');
  await pq(
    mode
      ? 'BEGIN ISOLATION LEVEL SERIALIZABLE'
      : 'BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY',
  );
  const attempts =
    await pq(`SELECT a.id, a.order_id, a.user_id, a.payment_key, a.debit_key, a.debit_state,
      a.apply_gold_upgrade, o.points_used, o.status=3 AS refunded
      FROM checkout_attempts a JOIN orders o ON o.id=a.order_id
      WHERE a.payment_key LIKE 'pay-demo-%' OR a.payment_key LIKE 'archive-%' ${mode ? 'FOR UPDATE' : ''}`);
  assert.equal(attempts.length, orders.size);
  const pending = [];
  for (const a of attempts) {
    const o = orders.get(a.order_id);
    assert(
      o &&
        o.attemptId === a.id &&
        o.paymentKey === a.payment_key &&
        o.userId === a.user_id &&
        o.pointsUsed === a.points_used &&
        o.debitKey === a.debit_key &&
        o.goldApplied === a.apply_gold_upgrade &&
        o.refunded === a.refunded,
      'Seed does not match Platform',
    );
    if (a.debit_state === 1) {
      assert(o.pointsUsed > 0 && (!o.refunded || o.refundKey));
      pending.push({ id: a.id, refund: o.refundKey });
    } else if (!o.pointsUsed) assert.equal(a.debit_state, 0);
  }
  // Only the disposable seed can acknowledge a pending debit. No state is
  // committed unless every ledger entry, restoration and GOLD binding matches.
  if (mode && pending.length) {
    const updates = await pq(
      `UPDATE checkout_attempts a SET
        debit_state=CASE WHEN v.refund IS NULL THEN 2 ELSE 7 END, refund_key=v.refund
      FROM jsonb_to_recordset($1::jsonb) v(id uuid, refund text)
      WHERE a.id=v.id AND a.debit_state=1 AND a.refund_key IS NULL RETURNING a.id`,
      [JSON.stringify(pending)],
    );
    assert.equal(updates.length, pending.length);
  }
  const registry = JSON.parse(
    readFileSync(resolve(dir, 'registry.json'), 'utf8'),
  );
  const state = JSON.parse(readFileSync(resolve(dir, 'state.json'), 'utf8'));
  assert.deepEqual(
    await cashMismatches(pq, state, registry.financials.paymentMethods),
    [],
  );
  const archive = JSON.parse(
    readFileSync(resolve(dir, 'state.json.history'), 'utf8'),
  );
  const payments = new Map(
    Object.values(archive.payments).map((p) => [p.attemptId, p]),
  );
  const refunds = new Map(
    Object.values(archive.refunds).map((r) => [r.operationId, r]),
  );
  assert.equal(payments.size, facts.history.length);
  assert.equal(refunds.size, 1);
  const archived =
    await pq(`SELECT o.id,a.id AS attempt,a.provider_payment_id,a.amount_to_pay,a.payment_key,
      a.payment_state,a.charge_currency,r.state,r.amount,r.currency,r.provider_key,r.id AS refund_id,b.provider_reference,s.id AS session_id,s.end_time,m.status
    FROM orders o JOIN checkout_attempts a ON a.order_id=o.id JOIN sessions s ON o.session_id=s.id
    JOIN movies m ON m.id=s.movie_id LEFT JOIN refund_operations r ON r.order_id=o.id
    LEFT JOIN refund_provider_observations b ON b.operation_id=r.id
    WHERE a.payment_key LIKE 'archive-%'`);
  assert.equal(archived.length, facts.history.length);
  for (const row of archived) {
    const payment = payments.get(row.attempt);
    const fact = orders.get(row.id);
    assert(
      row.status === 3 &&
        row.session_id === fact.sessionId &&
        row.end_time.getTime() === Date.parse(fact.sessionEndUtc),
    );
    assert(
      row.payment_state === 2 &&
        row.charge_currency === payment.currency &&
        payment.status === 3 &&
        payment.idempotencyKey === row.payment_key &&
        payment.orderReference === row.id &&
        payment.currency === 'UAH' &&
        payment.amount === Number(row.amount_to_pay) &&
        payment.amount === fact.cashPaid &&
        payment.providerPaymentId === row.provider_payment_id,
    );
    assert.equal(row.refund_id, fact.refundOperationId);
    if (row.refund_id) {
      const refund = refunds.get(row.refund_id);
      assert(
        row.state === 'Succeeded' &&
          row.currency === refund.currency &&
          Number(row.amount) === refund.amount &&
          row.provider_key === refund.refundIdempotencyKey &&
          refund.status === 3 &&
          refund.providerPaymentId === payment.providerPaymentId &&
          refund.providerRefundId === row.provider_reference &&
          refund.currency === 'UAH' &&
          refund.amount === payment.amount,
      );
    }
  }
  const bindings = await verifyLoyaltyBindings(pq, lq);
  const purchases = await lq(
    `
    SELECT p.order_id, p.user_id, p.session_id, p.ticket_count, p.paid_amount, rs.points_used,
           q.reward, t.points, f.refund_operation_id
    FROM purchase_composition_facts p
    JOIN reward_snapshots rs USING (snapshot_id,order_id,user_id,session_id)
    LEFT JOIN qualifying_purchases q USING (order_id,user_id,session_id)
    LEFT JOIN points_transactions t ON t.order_id=p.order_id AND t.user_id=p.user_id AND t.type='EARN_TICKET'
    LEFT JOIN refund_confirmed_facts f ON f.order_id=p.order_id AND f.user_id=p.user_id
    WHERE p.order_id=ANY($1::uuid[])`,
    [[...orders.keys()]],
  );
  assert.equal(purchases.length, 1320 + facts.history.length);
  assert.equal(
    new Set(purchases.map((p) => p.order_id)).size,
    1320 + facts.history.length,
  );
  for (const p of purchases) {
    const o = orders.get(p.order_id);
    assert(
      o && ['paid_completed', 'paid_future', 'refunded'].includes(o.category),
    );
    assert.equal(p.user_id, o.userId);
    assert.equal(p.session_id, o.sessionId);
    assert.equal(p.ticket_count, o.ticketCount);
    assert.equal(Number(p.paid_amount), o.cashPaid);
    assert.equal(p.points_used, o.pointsUsed);
    assert.equal(p.refund_operation_id, o.refundOperationId);
    assert.equal(p.reward !== null, o.category === 'paid_completed');
    if (o.key.startsWith('history-') && o.refunded) assert.equal(p.points, 80);
    else assert.equal(p.points, p.reward);
  }
  const rows = await profileEvidence(lq, facts.referenceTimeUtc);
  const independent = await lq(
    `
    WITH actual AS (
      SELECT c.user_id,count(DISTINCT p.session_id)::int visits,
        sum(p.paid_amount)::float8 spending,sum(rs.reward)::int earned
      FROM customer_facts_projections c JOIN purchase_composition_facts p USING(user_id)
      JOIN reward_snapshots rs ON rs.snapshot_id=p.snapshot_id
      JOIN session_completion_facts s ON s.session_id=p.session_id AND s.revision=1
      WHERE NOT EXISTS(SELECT FROM refund_confirmed_facts f WHERE f.order_id=p.order_id)
      AND qualification_year(c.registered_at_utc,s.completed_at_utc::timestamptz)=qualification_year(c.registered_at_utc,$1::timestamptz)
      GROUP BY c.user_id
    ), lifetime AS (
      SELECT user_id,sum(amount)::int points FROM reward_entitlements WHERE revoked_at IS NULL GROUP BY user_id
    )
    SELECT c.user_id,coalesce(a.visits,0) visits,coalesce(a.spending,0) spending,
      coalesce(a.earned,0) earned,coalesce(l.points,0) lifetime_points
    FROM customer_facts_projections c LEFT JOIN actual a USING(user_id) LEFT JOIN lifetime l USING(user_id)`,
    [facts.referenceTimeUtc],
  );
  const expected = new Map(independent.map((r) => [r.user_id, r]));
  assert.equal(expected.size, 100);
  const byUser = new Map(rows.map((r) => [r.user_id, r]));
  assert.equal(byUser.size, 100);
  assert.equal(new Set(facts.customers.map((c) => c.userId)).size, 100);
  const profiles = facts.customers.map((c) => {
    const row = byUser.get(c.userId);
    assert(row);
    const next =
      row.tier === 'BRONZE'
        ? [12, 3600]
        : row.tier === 'SILVER'
          ? [24, 7200]
          : null;
    const progress = next
      ? {
          visitsNeeded: Math.max(0, next[0] - row.visits),
          spendingNeeded: Math.max(0, next[1] - row.spending),
        }
      : null;
    return { key: c.key, control: c.isControl, progress, ...row };
  });
  await checkScenarios(pq, lq, registry.demoScenarios, profiles);
  const inconsistent = profiles.filter(
    (r) =>
      ['visits', 'spending', 'earned', 'lifetime_points'].some(
        (k) => r[k] !== expected.get(r.user_id)?.[k],
      ) ||
      r.year_visits !== r.visits ||
      r.year_points !== r.earned ||
      r.balance !== r.src_avail ||
      r.balance !== r.net ||
      r.tier !== r.earned_tier ||
      (r.balance > 0 && r.debt_open > 0),
  );
  const namedDifferences = await controlDifferences(
    lq,
    registry.namedCustomers,
    profiles,
    facts.referenceTimeUtc,
  );
  const [totals] =
    await lq(`SELECT count(*)::int AS debits, sum(-d.points)::int AS spent,
      count(f.id)::int AS refunds, sum(f.points)::int AS restored
    FROM checkout_debits cd JOIN points_transactions d ON d.id=cd.debit_id
    LEFT JOIN points_transactions f ON f.id=cd.refund_id`);
  const [gold] = await lq(
    'SELECT count(*)::int AS reservations FROM gold_upgrade_reservations',
  );
  const profileAcceptance = !namedDifferences.length && !inconsistent.length;
  const boundaries = [0, 24, 99, 249, 499, 999, Infinity];
  const distribution = boundaries.map((max, i) => ({
    range: i === 0 ? '0' : boundaries[i - 1] + 1 + '–' + max,

    actual: profiles.filter(
      (p) => p.balance > (boundaries[i - 1] ?? -1) && p.balance <= max,
    ).length,
  }));
  const movements = await lq(
    `
    SELECT CASE WHEN t.order_id=ANY($1::uuid[]) THEN 'archive'
                WHEN t.order_id IS NULL THEN 'account' ELSE 'main' END AS scope,
      CASE WHEN t.type='EARN_TICKET' THEN CASE rs.event_type
        WHEN 'PREMIERE' THEN 'EARN_PREMIERE' WHEN 'SPECIAL' THEN 'EARN_SPECIAL'
        ELSE 'EARN_PURCHASE' END ELSE t.type END AS category,
      count(*)::int AS entries,sum(t.points)::int AS points
    FROM points_transactions t
    LEFT JOIN purchase_composition_facts p USING(user_id,order_id)
    LEFT JOIN reward_snapshots rs ON rs.snapshot_id=p.snapshot_id
    WHERE t.points<>0 GROUP BY 1,2 ORDER BY 1,2`,
    [facts.history.map((o) => o.orderId)],
  );
  const entries = movements.reduce((sum, m) => sum + m.entries, 0);
  const history = {};
  for (const m of movements) {
    const group = (history[m.category] ??= { entries: 0, points: 0 });
    group.entries += m.entries;
    group.points += m.points;
  }
  const sets = {};
  for (const [scope, group] of [
    ['main', facts.orders],
    ['archive', facts.history],
    ['total', [...facts.orders, ...facts.history]],
  ]) {
    const ids = new Set(group.map((o) => o.orderId));
    sets[scope] = {
      platformOrders: group.length,
      attempts: attempts.filter((a) => ids.has(a.order_id)).length,
      purchases: purchases.filter((p) => ids.has(p.order_id)).length,
      refunds: group.filter((o) => o.refunded).length,
      movements: movements
        .filter((m) => scope === 'total' || m.scope === scope)
        .reduce((sum, m) => sum + m.entries, 0),
    };
  }
  sets.account = {
    movements: entries - sets.main.movements - sets.archive.movements,
  };
  const tiers = ['BRONZE', 'SILVER', 'GOLD'].map((tier) => {
    const group = profiles.filter((p) => p.tier === tier);
    return {
      tier,
      customers: group.length,
      averageBalance: group.length
        ? group.reduce((s, p) => s + p.balance, 0) / group.length
        : null,
    };
  });
  const summary = {
    sets,
    tiers,
    entries,
    scaleNote:
      entries < 3200
        ? 'Лише основний зріз, необхідні покупки S6 та похідні рухи. Ізольовані сценарії й повтори виключено.'
        : null,
    available: profiles.reduce((s, p) => s + p.balance, 0),
    debt: profiles.reduce((s, p) => s + p.debt_open, 0),
    expired: -(history.EXPIRE?.points ?? 0),
    nearUpgrade: profiles.filter(
      (p) =>
        p.progress &&
        (p.progress.visitsNeeded <= 1 || p.progress.spendingNeeded <= 100),
    ).length,
    ...totals,
    ...gold,
    profileAcceptance,
    namedDifferences: namedDifferences.length,
    attempts: bindings.attempts,
    unmatched: bindings.unmatched.length,
    pendingBefore: pending.length,
    inconsistent: inconsistent.length,
  };
  writeFileSync(
    resolve(dir, 'financial-check.json'),
    JSON.stringify(
      {
        summary,
        bindings,
        profiles,
        namedDifferences,
        distribution,
        history,
        movements,
        independent,
      },
      null,
      2,
    ),
  );
  console.log(summary);
  assert.equal(bindings.unmatched.length, 0);
  assert.equal(inconsistent.length, 0);
  const spent = [...orders.values()].filter((o) => o.pointsUsed > 0);
  assert.equal(totals.debits, spent.length);
  assert.equal(totals.refunds, spent.filter((o) => o.refunded).length);
  assert.equal(
    gold.reservations,
    [...orders.values()].filter((o) => o.goldApplied).length,
  );
  assert(profileAcceptance, 'Mandatory S6 profiles differ');
  await lq('COMMIT');
  await pq('COMMIT');
} catch (error) {
  await Promise.allSettled([pq('ROLLBACK'), lq('ROLLBACK')]);
  throw error;
} finally {
  await Promise.allSettled([platform.end(), loyalty.end()]);
}
