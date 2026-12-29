import { strict as assert } from 'node:assert';
import { verifiedVisit, verifiedOutbox, unmatchedLoyaltyOrders } from './s15-validator.mjs';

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

const attempt = { order_id: 'a', user_id: 'u', debit_key: 'debit', points_used: 50, debit_state: 2, refund_key: null,
  apply_gold_upgrade: true, month: '2026-12', refunded: false };
const debit = { order_id: 'a', user_id: 'u', amount: 50, event_id: 'debit', restored: false, valid: true, refund_key: null };
assert.deepEqual(unmatchedLoyaltyOrders([{...attempt, apply_gold_upgrade:false}], [{...debit, valid:false}], []), ['a']);
const refunded = {...attempt, refunded:true, debit_state:7, refund_key:'refund', apply_gold_upgrade:false};
const restored = {...debit, restored:true, refund_key:'refund'};
assert.deepEqual(unmatchedLoyaltyOrders([refunded], [restored], []), []);
assert.deepEqual(unmatchedLoyaltyOrders([refunded], [{...restored, refund_key:'wrong'}], []), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([{...refunded,debit_state:2}], [restored], []), ['a']);
const gold = { order_id: 'a', user_id: 'u', month: '2026-12' };
assert.deepEqual(unmatchedLoyaltyOrders([attempt], [debit], [gold]), []);
assert.deepEqual(unmatchedLoyaltyOrders([attempt], [], []), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([attempt], [debit, debit], [gold]), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([attempt], [debit], [{...gold, month:'2026-11'}]), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([{...attempt, debit_state:1}], [debit], [gold]), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([{...attempt, refunded:true}], [debit], [gold]), ['a']);
