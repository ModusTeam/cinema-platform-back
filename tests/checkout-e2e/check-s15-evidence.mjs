import { strict as assert } from 'node:assert';
import { scenarioActions, controlDifferences, achievementEvidence, scaleChecks, reportRegistry, missingValidations, ledgerDigest, goldEvidence, verifiedVisit, verifiedOutbox, unmatchedLoyaltyOrders } from './s15-validator.mjs';

assert.deepEqual(await controlDifferences(() => assert.fail('unexpected query'), [], [], new Date()), ['identities']);

const required = Array.from({length:20}, (_, i) => ({id: 'VAL-' + String(i+1).padStart(2,'0')}));
assert.deepEqual(missingValidations(required), []);
assert.deepEqual(missingValidations([...required.slice(1), required[1]]), ['VAL-01']);

const exact = { tiers: { BRONZE:65, SILVER:25, GOLD:10 }, movements:3200, uses:30, returns:10 };
assert.deepEqual(scaleChecks(exact), []);
assert.deepEqual(scaleChecks({...exact,movements:700,uses:2,returns:0}).map(c=>c.id), ['S10-VOLUME','S11-USAGE']);
assert.equal(scaleChecks({...exact,tiers:{BRONZE:66,SILVER:24,GOLD:10}})[0].id,'S6-TIERS');
const visits12 = Array.from({length:12}, (_,i)=>({user_id:'buyer',id:String(i),
  session_id:String(i),end_time:new Date(Date.UTC(2026,0,i+1))}));
const progress12 = Object.entries({VISITS:[1,3,5,12,24,50], VIP:[1,5,10], BULK:[1,3,5]})
  .flatMap(([metric,levels])=>levels.map(target=>{
    const earned = metric==='VISITS' && target<=12;
    return {user_id:'buyer', code:metric+'_'+target,target,current:metric==='VISITS'?Math.min(target,12):0,
      is_unlocked:earned,unlocked_at:earned?visits12[target-1].end_time:null};
  }));
const grant12 = {user_id:'buyer',code:'VISITS_12',valid:true,points:25};
const validation = grants=>achievementEvidence(new Set(['buyer']), visits12,progress12,grants);
assert.deepEqual(validation([grant12]).errors,[]);
assert.ok(validation([grant12,grant12]).errors.length);
assert.ok(validation([]).errors.length);

assert.equal(Object.keys(scenarioActions).length,20);
assert.match(scenarioActions['DEMO-17'], /скан/i);
const safe = reportRegistry({
  namedCustomers: [{ key: 'test', password: 'private' }],
  serviceAccounts: [{ role: 'admin', token: 'private' }],
  demoScenarios: { 'DEMO-01': { name: 'test', sessionId: 'a', auth: 'private' } },
  payScenarios: [{ orderId: 'a', secret: 'private' }],
});
assert.equal(JSON.stringify(safe).includes('private'), false);
assert.equal(safe.demoScenarios['DEMO-01'].sessionId, 'a');
assert.equal(safe.serviceAccounts[0].role, 'admin');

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
const reminder = {
  notificationId: 'deef890b-be62-59b6-a1ad-1dcfa442a8bf', mailpitId: 'local',
  balance: 300, points: 40, intents: 1, delivered: 1, externalSends: 0,
  stale: { balance: 260, skipped: 1, letters: 0, notificationId: '82151bc7-3e3a-4536-b157-298215aab483' },
};
assert.equal(verifiedOutbox(reminder), true);
assert.equal(verifiedOutbox(undefined), false);
for (const change of [{ points: 300 }, { intents: 2 }, { delivered: 0 }, { externalSends: 1 },
  { mailpitId: '' }, { notificationId: undefined }, { stale: null }, { stale: {...reminder.stale, notificationId:reminder.notificationId} }, { stale: { ...reminder.stale, letters: 2 } }])
  assert.equal(verifiedOutbox({ ...reminder, ...change }), false);

const attempt = { order_id: 'a', user_id: 'u', debit_key: 'debit', points_used: 50, debit_state: 2, refund_key: null,
  apply_gold_upgrade: true, month: '2026-12', refunded: false };
const debit = { order_id: 'a', user_id: 'u', amount: 50, event_id: 'debit', restored: false, valid: true, refund_key: null };
assert.deepEqual(unmatchedLoyaltyOrders([{...attempt, apply_gold_upgrade:false}], [{...debit, valid:false}], []), ['a']);
const refunded = {...attempt, refunded:true, debit_state:7, refund_key:'refund', apply_gold_upgrade:false};
const restored = {...debit, restored:true, refund_key:'refund'};
assert.deepEqual(unmatchedLoyaltyOrders([refunded], [restored], []), []);
assert.deepEqual(unmatchedLoyaltyOrders([refunded], [{...restored, refund_key:'wrong'}], []), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([{...refunded,debit_state:2}], [restored], []), ['a']);
const sale = {order_id:'1',user_id:'u',month:'2026-01',status:1,payment:2,ticket:0,discount:80,valid:true};
const hold = {...sale,ticket:3,status:5,payment:4};
const quota = {order_id:'1',user_id:'u',month:'2026-01',eligible:true,released:false};
const owners = [{user_id:'u',tier:'GOLD',balance:180}];
const reportGold = (order,reservation=quota)=>goldEvidence([order],[reservation],owners,[],'2026-01');
assert.equal(reportGold(sale).total.net,80);
assert.equal(reportGold(hold).total.uses,0);
assert.equal(reportGold({...hold,status:4,payment:0}).owners[0].state,'reserved');
assert.equal(reportGold(hold).owners[0].state,'reconciliation_required');
assert.equal(reportGold(hold,{...quota,released:true}).errors.length,1);
assert.equal(reportGold(sale,{...quota,eligible:false}).errors.length,1);
assert.equal(reportGold({...sale,ticket:3}).errors.length,1);
const returned=reportGold({...sale,status:3,ticket:2},{...quota,released:true});
assert.equal(returned.total.net,0);
assert.equal(returned.total.returned,1);
assert.equal(returned.owners[0].state,'available');

const gold = { order_id: 'a', user_id: 'u', month: '2026-12' };
assert.deepEqual(unmatchedLoyaltyOrders([attempt], [debit], [gold]), []);
assert.deepEqual(unmatchedLoyaltyOrders([attempt], [], []), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([attempt], [debit, debit], [gold]), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([attempt], [debit], [{...gold, month:'2026-11'}]), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([{...attempt, debit_state:1}], [debit], [gold]), ['a']);
assert.deepEqual(unmatchedLoyaltyOrders([{...attempt, refunded:true}], [debit], [gold]), ['a']);

const movement = {id:'local', user_id:'u',order_id:'o',type:'EARN_TICKET',points:10,balance_after:10,created_at:'2026-01-01'};
const independent = {...movement,id:'another'};
assert.notEqual(ledgerDigest([movement]),ledgerDigest([independent]));
assert.equal(ledgerDigest([movement],true),ledgerDigest([independent],true));
for(const change of [{points:5},{order_id:'other'},{created_at:'2026-01-02'}]){
  assert.notEqual(ledgerDigest([movement],true),ledgerDigest([{...independent,...change}],true));
}
