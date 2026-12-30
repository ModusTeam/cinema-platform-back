import { spawnSync } from 'node:child_process';
import { resolve } from 'node:path';
import { mkdirSync, writeFileSync, rmSync } from 'node:fs';

const selection = process.argv.slice(2);
if (selection.length > 1 || selection.length === 1 && selection[0] !== '--customer-facts')
  throw new Error('Usage: bun tests/checkout-e2e/run.mjs [--customer-facts]');
const customerFactsRequested = selection[0] === '--customer-facts';

const project = `loyalty-e2e-${process.pid}`;
const loyaltyRepo = resolve(process.env.LOYALTY_REPO ?? '../cinema-loyalty-service');
const env = {
  ...process.env,
  GIT_CONFIG_COUNT: '2',
  GIT_CONFIG_KEY_0: 'safe.directory', GIT_CONFIG_VALUE_0: resolve('.'),
  GIT_CONFIG_KEY_1: 'safe.directory', GIT_CONFIG_VALUE_1: loyaltyRepo,
  E2E_PROJECT: project,
  LOYALTY_REPO: loyaltyRepo,
  MONOLITH_REPO: resolve('.'),
  E2E_DOCKER_EXECUTABLE: process.env.E2E_DOCKER_EXECUTABLE ?? (process.platform === 'win32'
    ? resolve(process.env.ProgramFiles ?? 'C:/Program Files', 'Docker/Docker/resources/bin/docker.exe')
    : '/usr/bin/docker'),
};
const compose = [
  'compose',
  '-p',
  project,
  '-f',
  resolve('docker-compose.yaml'),
  '-f',
  resolve(loyaltyRepo, 'test/e2e/compose.override.yml'),
];
function capture(command, args) {
  const result = spawnSync(command, args, { env, encoding: 'utf8' });
  if (result.error) throw result.error;
  if (result.status !== 0)
    throw new Error(result.stderr || `${command} exited ${result.status}`);
  return result.stdout.trim();
}
function run(command, args, childEnv = env) {
  const result = spawnSync(command, args, { env: childEnv, stdio: 'inherit', cwd: args.includes('prisma') || args.includes('--runTestsByPath') ? env.LOYALTY_REPO : undefined });
  if (result.error) throw result.error;
  if (result.status !== 0)
    throw new Error(`${command} exited ${result.status}`);
}
function endpoint(service, port) {
  const address = capture('docker', [
    ...compose,
    'port',
    service,
    String(port),
  ]);
  if (!/^127\.0\.0\.1:\d+$/.test(address))
    throw new Error(`Nonlocal endpoint: ${address}`);
  return address;
}
mkdirSync('.tools/e2e', { recursive: true });
for (const name of ['transports-results.json', 'transports-logs.txt', 'checkout-evidence.json', 'customer-facts-evidence.json']) {
  rmSync(resolve('.tools/e2e', name), { force: true });
}
for (const repo of [env.LOYALTY_REPO, env.MONOLITH_REPO]) {
  if (capture('git', ['-C', repo, 'status', '--porcelain']))
    throw new Error(`Integration requires a clean committed checkout: ${repo}`);
}
const versions = {
  loyalty: capture('git', ['-C', env.LOYALTY_REPO, 'rev-parse', 'HEAD']),
  monolith: capture('git', ['-C', env.MONOLITH_REPO, 'rev-parse', 'HEAD']),
};
writeFileSync(
  '.tools/e2e/transports-versions.json',
  JSON.stringify(versions, null, 2),
);
try {
  const config = JSON.parse(
    capture('docker', [...compose, 'config', '--format', 'json']),
  );
  const smtp = config.services['monolith-api'].environment;
  const sink = config.services.mailpit;
  if (smtp.SmtpSettings__Host !== 'mailpit' || String(smtp.SmtpSettings__Port) !== '1025' ||
      sink.command || sink.entrypoint || Object.keys(sink.environment ?? {}).length)
    throw new Error('S14 requires local Mailpit without forwarding');
  for (const [name, service] of Object.entries(config.services)) {
    if (service.profiles?.includes('manual-seed')) continue;
    if (service.volumes?.length)
      throw new Error(`Unexpected volume mount on ${name}`);
    if (
      service.ports?.some(
        (port) => port.host_ip !== '127.0.0.1' || port.published,
      )
    ) {
      throw new Error(`Ports must use random loopback bindings: ${name}`);
    }
  }
  run('docker', [...compose, 'build', 'monolith-api', 'loyalty-service']);
  run('docker', [
    ...compose,
    'up',
    '-d',
    '--wait',
    'cinema-db',
    'cinema-redis',
    'cinema-rabbitmq',
    'loyalty-db',
    'loyalty-redis',
    'mailpit',
  ]);
  run('docker', [...compose, 'run', '--rm', '--no-deps', 'monolith-migrate']);
  const databaseUrl = `postgresql://postgres:postgres@${endpoint('loyalty-db', 5432)}/cinema_loyalty_db`;
  const testEnv = {
    ...env,
    DATABASE_URL: databaseUrl,
    E2E_LOYALTY_DATABASE_URL: databaseUrl,
    E2E_MAILPIT_URL: `http://${endpoint('mailpit', 8025)}`,
    E2E_MONOLITH_DATABASE_URL: `postgresql://postgres:postgres_password@${endpoint('cinema-db', 5432)}/cinema_local_db`,
    E2E_MONOLITH_REDIS_PORT: endpoint('cinema-redis', 6379).split(':')[1],
    E2E_RABBIT_URL: `amqp://guest:guest@${endpoint('cinema-rabbitmq', 5672)}`,
    E2E_RABBIT_HTTP: `http://${endpoint('cinema-rabbitmq', 15672)}`,
    E2E_COMPOSE_ARGS: JSON.stringify(compose),
    E2E_TEST_JWT_SETTINGS: JSON.stringify({
      secret: config.services['monolith-api'].environment.JwtSettings__Secret,
      issuer: config.services['monolith-api'].environment.JwtSettings__Issuer,
      audience: config.services['monolith-api'].environment.JwtSettings__Audience,
    }),
    E2E_CHECKOUT_EVIDENCE_FILE: resolve('.tools/e2e/checkout-evidence.json'),
    NODE_OPTIONS:
      `${process.env.NODE_OPTIONS ?? ''} --experimental-vm-modules`.trim(),
  };
  run(process.execPath, ['x', 'prisma', 'migrate', 'deploy'], testEnv);
  run('docker', [...compose, 'up', '-d', 'loyalty-service', 'monolith-api']);
  testEnv.E2E_MONOLITH_URL = `http://${endpoint('monolith-api', 8080)}`;
  testEnv.E2E_LOYALTY_URL = `http://${endpoint('loyalty-service', 3000)}`;
  run('node', [resolve(env.LOYALTY_REPO, 'node_modules/jest/bin/jest.js'),
    '--config', resolve(loyaltyRepo, 'test/e2e/jest-transports.json'),
    '--runTestsByPath', resolve(loyaltyRepo, 'test/e2e/checkout.transport-spec.ts'),
    '--runInBand', '--json',
    `--outputFile=${resolve('.tools/e2e/transports-results.json')}`], testEnv);
  // S14 restarts the applications in source-accounting mode with new loopback ports.
  testEnv.E2E_MONOLITH_URL = `http://${endpoint('monolith-api', 8080)}`;
  testEnv.E2E_LOYALTY_URL = `http://${endpoint('loyalty-service', 3000)}`;
  run('node', [resolve('tests/checkout-e2e/seat-availability.mjs')], testEnv);
  if (customerFactsRequested) {
    // The customer-facts compatibility probe asserts a legacy 100-point calendar grant.
    run('docker', [...compose, 'up', '-d', '--no-deps', '--force-recreate', '--wait',
      'loyalty-service', 'monolith-api'], { ...env, E2E_TARGET_ECONOMY: 'false' });
    testEnv.E2E_MONOLITH_URL = `http://${endpoint('monolith-api', 8080)}`;
    testEnv.E2E_LOYALTY_URL = `http://${endpoint('loyalty-service', 3000)}`;
    run('node', [resolve('tests/checkout-e2e/customer-facts-probe.mjs')], testEnv);
  }
} catch (error) {
  console.error(error instanceof Error ? error.message : error);
  const logs = spawnSync(
    'docker',
    [...compose, 'logs', '--no-color', '--tail', '120'],
    { env, encoding: 'utf8' },
  );
  writeFileSync('.tools/e2e/transports-logs.txt', logs.stdout ?? '');
  process.exitCode = 1;
} finally {
  const result = spawnSync(
    'docker',
    [...compose, 'down', '--volumes', '--remove-orphans'],
    { env, stdio: 'inherit' },
  );
  if (result.status !== 0) process.exitCode = 1;
}
