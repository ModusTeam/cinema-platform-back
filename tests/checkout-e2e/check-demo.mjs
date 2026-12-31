import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { strict as assert } from 'node:assert';

const [directory, baseline] = process.argv.slice(2);
if (!directory) throw new Error('Usage: bun tests/checkout-e2e/check-demo.mjs <directory> [baseline-directory]');
const read = (dir, name) => JSON.parse(readFileSync(resolve(dir, name + '.json'), 'utf8'));
const facts = read(directory, 'facts');
const { demoScenarios: scenarios } = read(directory, 'registry');
const orders = new Map(facts.orders.map(order => [order.orderId, order]));
assert.equal(facts.customers.filter(c=>c.isControl).length,10);
assert.ok(facts.history.length>0);
const debtOrigins = facts.history.filter(o => o.key.startsWith('history-debt-') && o.refunded);
assert.equal(debtOrigins.length, 1);
assert.equal(Math.floor(debtOrigins[0].cashPaid * 45 / 1000), 80,
  'The refunded BRONZE premiere must earn 80 before spending 50');
assert.ok(facts.history.every(o=>Date.parse(o.sessionEndUtc)<Date.parse(facts.orders[0].bookingTimeUtc)));
const customers = new Map(facts.customers.map(user => [user.userId, user.key]));
const issues = [];
function check(ok, message) {
  if (!ok) issues.push(message);
}
check(orders.size === 2000 && facts.orders.length === 2000, 'Order count');
check(facts.orders.reduce((n, order) => n + order.ticketCount, 0) === 4500, 'Ticket count');
check(facts.customers.every(c => !('email' in c)), 'Customer email in Loyalty export');
for (let i = 1; i <= 20; ++i) {
  const id = 'DEMO-' + String(i).padStart(2, '0');
  const scenario = scenarios[id];
  check(scenario?.name && scenario.expected, id + ' missing');
  if (!scenario) continue;
  const order = orders.get(scenario.orderId ?? scenario.sampleOrderId);
  if (scenario.orderId || scenario.sampleOrderId) {
    check(order && (!scenario.sessionId || order.sessionId === scenario.sessionId), id + ' order/session');
    if (scenario.account && !scenario.account.includes('/'))
      check(customers.get(order?.userId) === 'cust-' + scenario.account.split('@')[0], id + ' buyer');
  }
  if ([12, 13, 18].includes(i)) check(order?.goldApplied && order.goldDiscount > 0, id + ' GOLD');
  if ([11, 13, 18].includes(i)) check(order?.pointsUsed >= 25 && order.cashPaid >= order.pointsUsed, id + ' points');
  if (i === 15) check(order?.ticketCount >= 4, 'DEMO-15 BULK');
  if (i === 16) {
    const pair = scenario.orderIds.map(id => orders.get(id));
    check(new Set(scenario.orderIds).size === 2 && pair.every(o => o && o.sessionId === scenario.sessionId &&
      o.userId === pair[0].userId && o.category === 'paid_completed'), 'DEMO-16 visit');
  }
}
const emergency = facts.orders.filter(o => o.refundReason === 'emergency_interruption');
const prestart = facts.orders.filter(o => o.refundReason === 'cinema_prestart_cancel');
const emergencyIds = new Set(emergency.map(o => o.sessionId));
check(emergency.length === 10 && emergencyIds.size === 10 && emergency.every(o =>
  facts.cancelledSessionIds.includes(o.sessionId) && Date.parse(o.sessionStartUtc) < Date.parse(facts.referenceTimeUtc)), 'Emergency timeline');
check(prestart.length === 30 && new Set(prestart.map(o => o.sessionId)).size === 15 &&
  prestart.every(o => facts.cancelledSessionIds.includes(o.sessionId) && !emergencyIds.has(o.sessionId)), 'Cancellation reason');
assert.deepEqual(issues, []);
const expectedEvents = new Map(facts.customers.flatMap(c => [
  [c.eventId, [c.userId, 1]],
  ...(c.dobEventId ? [[c.dobEventId, [c.userId, 2]]] : []),
]));
assert.equal(expectedEvents.size, 180);
for (const event of facts.customerEvents ?? []) {
  assert.deepEqual(expectedEvents.get(event.eventId), [event.userId, event.revision]);
  expectedEvents.delete(event.eventId);
}
assert.equal(expectedEvents.size, 0, 'Missing Platform customer events');

const registry = read(directory, 'registry');
const report = registry.distributions;
assert.ok(report, 'Missing persisted S7 distribution report');
assert.deepEqual(report.sizes, {1:550,2:900,3:250,4:200,5:80,10:20});
assert.deepEqual(report.tickets, {Used:1250,Valid:1450,Reserved:65,Released:1465,Refunded:270});
assert.equal(report.classes.reduce((n,c)=>n+c.actual,0),4500);
assert.equal(report.completedByTargetTier.reduce((n,c)=>n+c.actual,0),650);
for (const row of [...report.classes, ...report.completedByTargetTier])
  assert.equal(row.actual, row.target, row.name);
assert.ok(scenarios['DEMO-17'].ticketId);
const temporary = facts.orders.filter(o => o.sessionId === scenarios['DEMO-07'].sessionId);
assert.equal(temporary.filter(o => o.category === 'paid_future').reduce((n,o)=>n+o.ticketCount,0),45);
assert.equal(temporary.filter(o => o.category === 'pending').reduce((n,o)=>n+o.ticketCount,0),5);
assert.equal(scenarios['DEMO-07'].sessionStatus,'OpenForSales');
const mixed = scenarios['DEMO-14'];
assert.equal(new Set(mixed.seats.map(s=>s.seatId)).size,4);
assert.deepEqual(mixed.seats.map(s=>s.price),[320,400,490,490]);
assert.equal(mixed.cash,930);
assert.equal(mixed.goldDiscount,170);
assert.equal(mixed.points,600);
assert.ok(facts.orders.every(o => o.sessionId !== mixed.sessionId));
assert.ok(facts.orders.every((o,i) => !i || o.bookingTimeUtc >= facts.orders[i-1].bookingTimeUtc));
assert.equal(new Set(facts.orders.filter(o=>o.refunded).flatMap(o=>o.seatIds.map(id=>o.sessionId+id))).size,270);
const goldMonths = new Set();
for (const order of facts.orders.filter(o=>o.goldApplied)) {
  const month = order.userId + order.bookingTimeUtc.slice(0,7);
  const customer = facts.customers.find(c => c.userId === order.userId);
  assert.ok(customer && (!customer.isControl || customer.targetTier === 'GOLD'), order.key);
  assert.ok(!goldMonths.has(month),order.key + ' repeated GOLD');
  goldMonths.add(month);
}
const registration = new Map(facts.customers.map(c => [c.userId,Date.parse(c.registeredAtUtc)]));
for (const order of facts.orders) {
  assert.ok(Date.parse(order.bookingTimeUtc) >= registration.get(order.userId), order.key + ' before registration');
  assert.ok(Date.parse(order.bookingTimeUtc) <= Date.parse(facts.referenceTimeUtc), order.key + ' after snapshot');
}
assert.equal(registry.payScenarios.length,10);
assert.equal(new Set(registry.payScenarios.map(p => p.attemptId)).size,10);
assert.equal(registry.financials.attempts,1430);
assert.equal(registry.financials.confirmed,1320);
assert.equal(registry.financials.declined,100);
assert.equal(registry.financials.open,10);
assert.equal(registry.financials.refunds,120);
assert.equal(registry.financials.providerOnlySuccess,1);
assert.equal(registry.financials.providerOnlyDecline,1);
assert.equal(registry.financials.unavailable,1);
const mock = read(directory, 'state');
const byAttempt = new Map(Object.values(mock.payments).map(p=>[p.attemptId,p]));
for (const order of facts.orders.filter(o=>o.attemptId)) {
  const payment = byAttempt.get(order.attemptId);
  if (order.key === 'pay-08') { assert.equal(payment,undefined); continue; }
  assert.equal(Date.parse(payment.occurredAtUtc), Date.parse(order.bookingTimeUtc)+60000, order.key);
}
for (const refund of Object.values(mock.refunds)) {
  assert.ok(Date.parse(refund.occurredAtUtc) <= Date.parse(facts.referenceTimeUtc));
}
const demoRefund = orders.get(scenarios['DEMO-10'].orderId);
assert.ok(demoRefund.refunded && demoRefund.pointsUsed > 0 && demoRefund.refundKey, 'DEMO-10 must restore points');
assert.equal(customers.get(demoRefund.userId), 'cust-refund');
const debits = facts.orders.filter(o => o.pointsUsed > 0);
assert.ok(debits.length > 0);
for (const order of debits) {
  assert.ok(order.debitKey, order.key + ' missing debit key');
  if (order.refunded) assert.ok(order.refundKey && order.refundOperationId && order.refundAtUtc);
}
for (const order of facts.orders.filter(o => o.goldApplied)) {
  const past = [...facts.history,...facts.orders].filter(p => p.userId === order.userId && p.category === 'paid_completed' && p.sessionEndUtc < order.bookingTimeUtc);
  assert.ok(new Set(past.map(p => p.sessionId)).size >= 24 || past.reduce((n,p) => n+p.cashPaid,0) >= 7200,
    order.key + ' has no GOLD history');
}
if (baseline) {
  assert.deepEqual(facts, read(baseline, 'facts'));
  assert.deepEqual(scenarios, read(baseline, 'registry').demoScenarios);
}
