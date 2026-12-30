import { toolPath } from './tool-path.mjs';
import { spawnSync } from 'node:child_process';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { writeFileSync } from 'node:fs';

const root = fileURLToPath(new URL('../../', import.meta.url));
const project = 'tests/Cinema.OrdersTests';
const checks = {
  'REC-01': 'Concurrent_Payment_Facts_Checkouts_Commit_One_Charge_And_One_Fact',
  'REC-02': 'Successful_Gold_Checkout_Replay_Does_Not_Consume_Or_Discount_Again',
  'REC-03': 'SuccessThenCrash_Recovers_Single_Paid_Order_Within_Window_And_Replays_After_EndTime',
  'REC-04': 'DeductResponseLost_Defers_Payment_Retains_Intent_And_Completes_On_Applied_Resolution',
  'REC-05': 'Loyalty_Discount_Unavailable_Leaves_Order_Pending',
  'REC-06': 'ProviderContract_TimeoutAfterCommit_And_Outage_And_Restart_Persistence',
  'REC-07': 'Duplicate_webhook_recovers_a_single_charge_once',
  'REC-08': 'Stale_decline_webhook_preserves_confirmed_payment',
  'REC-09': 'Stale_decline_and_newer_success_require_reconciliation_in_either_order',
  'REC-10': 'SessionBoundary_Inclusive_Grace_Allows_191000_And_Blocks_191001_Preserving_Gold_And_Points',
  'REC-11': 'SuccessThenCrash_After_EndTime_Blocks_Issuance_And_Triggers_T028_Technical_Refund',
  'REC-12': 'Cancellation_Queries_The_Original_Refund_After_Lost_Response',
  'REC-13': 'Mixed_compensation_recovery_retains_money_and_completed_steps_with_original_loyalty_identity',
  'REC-14': 'Unknown_Payment_Outcome_Retains_Gold_Reservation_And_Points_For_Reconciliation',
  'REC-15': 'Pending_Cancellation_Production_Retry_Lost_Claim_Does_Not_Release_Checkout',
};
function dotnet(args) {
  const run = spawnSync(toolPath('dotnet', process.env.DOTNET_HOST_PATH), args, { cwd: root, encoding: 'utf8', timeout: 300000 });
  if (run.error) throw run.error;
  if (run.status !== 0) {
    process.stderr.write(run.stdout + run.stderr);
    throw new Error('Recovery checks failed or were skipped');
  }
  return run.stdout;
}
if (!process.env.CINEMA_TEST_POSTGRES_CONNECTION) throw new Error('Isolated cinema_orders_test_* database required');
dotnet(['build', project, '--no-restore', '-c', 'Release']);
const output = dotnet([project + '/bin/Release/net10.0/Cinema.OrdersTests.dll',
  '--filter-method', ...Object.values(checks).map(name => '*.' + name), '--output', 'Detailed', '--fail-skips', 'on']);
const results = Object.entries(checks).map(([id, method]) => ({
  id, method, passed: output.split(/\r?\n/).filter(line => line.startsWith('passed ') &&
    (line.includes('.' + method + ' ') || line.includes('.' + method + '('))).length,
}));
const missing = results.filter(row => row.passed === 0);
if (missing.length) throw new Error('Missing recovery evidence: ' + missing.map(row => row.id).join(', '));
const json = JSON.stringify({ scope: 'Platform isolated tests', results }, null, 2);
if (process.argv[2]) writeFileSync(resolve(process.argv[2]), json);
console.log(json);
