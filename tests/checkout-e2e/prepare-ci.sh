#!/usr/bin/env bash
set -euo pipefail

# Each job owns a fresh PostgreSQL service. Neither test uses the shared orders database.
docker exec "${POSTGRES_CONTAINER:?}" createdb -U postgres cinema_pay06_copy_ci
base="${CINEMA_CATALOG_TEST_CONNECTION:?}"
[[ "$base" == 'Host=localhost;Port=5432;Database=postgres;'* ]]
base="${base/Host=localhost/Host=127.0.0.1}"
export ConnectionStrings__DefaultConnection="${base/Database=postgres/Database=cinema_pay06_copy_ci}"
export DOTNET_ENVIRONMENT=Testing
export DEMO_ADMIN_PASSWORD="Aa1!$(openssl rand -hex 24)"
export DEMO_STAFF_PASSWORD="Aa1!$(openssl rand -hex 24)"
export DEMO_CUSTOMER_PASSWORD="Aa1!$(openssl rand -hex 24)"
dir="$(mktemp -d "${RUNNER_TEMP:?}/cinema.XXXXXXXX")"
runner=(dotnet)
if [[ "${1:-}" == --coverage ]]; then
  runner=(dotnet-coverage collect -f xml -o seed-coverage.xml dotnet)
fi
"${runner[@]}" src/Tools/Cinema.DbUpdater/bin/Release/net10.0/Cinema.DbUpdater.dll --seed-demo \
  --ref-time 2026-12-30T16:00:00Z --mock-state "$dir/state.json" \
  --registry-out "$dir/registry.json" --facts-out "$dir/facts.json"
node tests/checkout-e2e/check-demo.mjs "$dir"
{
  echo "CINEMA_PAY06_COPY=$ConnectionStrings__DefaultConnection"
  echo "CINEMA_PAY06_STATE=$dir/state.json"
  echo "CINEMA_DEMO_REGISTRY=$dir/registry.json"
} >> "${GITHUB_ENV:?}"
