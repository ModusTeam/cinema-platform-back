import { strict as assert } from 'node:assert';
import { verifiedVisit, verifiedOutbox } from './s15-validator.mjs';

const scenario = { sessionId: 's', orderIds: ['a', 'b'] };
const purchases = scenario.orderIds.map(order_id => ({ user_id: 'u', session_id: 's', order_id }));
const orders = new Map(purchases.map(row => [row.order_id, row]));
const visits = [{ user_id: 'u', session_id: 's' }];
assert.equal(verifiedVisit(scenario, orders, purchases, visits), true);
assert.equal(verifiedVisit(undefined, orders, purchases, visits), false);
assert.equal(verifiedVisit(scenario, orders, purchases.slice(1), visits), false);
assert.equal(verifiedVisit(scenario, orders, purchases, []), false);
assert.equal(verifiedVisit(scenario, orders, purchases, visits.concat(visits)), false);
assert.equal(verifiedVisit(scenario, orders, purchases, [{ ...visits[0], user_id: 'other' }]), false);
assert.equal(verifiedOutbox(1, undefined), false);
assert.equal(verifiedOutbox(1, 1), false);
assert.equal(verifiedOutbox(1, 0), true);
