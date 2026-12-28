import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { strict as assert } from 'node:assert';

const [directory, baseline] = process.argv.slice(2);
if (!directory) throw new Error('Usage: bun tests/checkout-e2e/check-demo.mjs <directory> [baseline-directory]');
const read = (dir, name) => JSON.parse(readFileSync(resolve(dir, name + '.json'), 'utf8'));
const facts = read(directory, 'facts');
const { demoScenarios: scenarios } = read(directory, 'registry');
const orders = new Map(facts.orders.map(order => [order.orderId, order]));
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

if (baseline) {
  assert.deepEqual(facts, read(baseline, 'facts'));
  assert.deepEqual(scenarios, read(baseline, 'registry').demoScenarios);
}
