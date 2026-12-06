#!/usr/bin/env bash
# Builds and tests the proxy inside the .NET 10 SDK container; no local SDK needed.
#
#   scripts/test.sh                 all tests
#   scripts/test.sh unit            unit tests only
#   scripts/test.sh integration     integration tests only (fake ArcGIS server, no internet)
#   scripts/test.sh regression      the regression suite
#   scripts/test.sh live            end-to-end against a real secured service (needs network and
#                                   PROXY_LIVE_* variables in your shell; see docs part 05)
#
# Steps:
#   1. Build the proxy with no network, to prove it needs no NuGet packages.
#   2. Restore the test packages (xUnit etc.). This is the only step with network access.
#   3. Build and run the tests with no network.
# Results (.trx) go to TestResults/. Packages are cached in .cache/nuget between runs.
set -euo pipefail

suite="${1:-all}"
case "$suite" in
  all)         filter="Category!=Live" ;;
  unit)        filter="Category=Unit" ;;
  integration) filter="Category=Integration" ;;
  regression)  filter="Category=Regression" ;;
  live)        filter="Category=Live" ;;
  *) echo "usage: $0 [all|unit|integration|regression|live]" >&2; exit 2 ;;
esac

root="$(cd "$(dirname "$0")/.." && pwd)"
image="mcr.microsoft.com/dotnet/sdk:10.0"
mkdir -p "$root/.cache/nuget" "$root/TestResults"

# Run as the current user, so bin/, obj/ and results are not owned by root.
run() {
  local network="$1"; shift
  # PROXY_LIVE_* are passed by name only, so their values never appear on the command line
  local live_env=()
  for v in $(compgen -e | grep '^PROXY_LIVE_' || true); do live_env+=(-e "$v"); done
  docker run --rm --network "$network" "${live_env[@]}" \
    --user "$(id -u):$(id -g)" \
    -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp -e NUGET_PACKAGES=/src/.cache/nuget \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    -v "$root":/src -w /src "$image" "$@"
}

echo "== 1/3 offline build of the proxy (no NuGet packages allowed)"
run none dotnet build src/ArcGISResourceProxy/ArcGISResourceProxy.csproj -c Release -warnaserror

echo "== 2/3 restore test packages"
run bridge dotnet restore ArcGISResourceProxy.sln

test_network=none
[ "$suite" = live ] && test_network=bridge   # the live suite has to reach the real server
echo "== 3/3 test run ($test_network network): $suite"
run "$test_network" dotnet test ArcGISResourceProxy.sln -c Release --no-restore -warnaserror \
  ${filter:+--filter "$filter"} \
  --logger "trx;LogFileName=$suite.trx" --results-directory TestResults \
  --logger "console;verbosity=normal"
