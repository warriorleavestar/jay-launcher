#!/usr/bin/env bash
set -euo pipefail

# The two process-lifecycle fixtures get their own host so hangs are attributable.
# The last group includes every other class, including all newly added tests.
guards=(EasyTierProcessGuardTests)
motion=(SystemMotionTests)
group=${1:?expected a test group}
case "$group" in
  guards) classes=("${guards[@]}") ;;
  motion) classes=("${motion[@]}") ;;
  remaining) classes=("${guards[@]}" "${motion[@]}") ;;
  *) echo "Unknown test group: $group" >&2; exit 2 ;;
esac

op='~'
join='|'
if [[ $group == remaining ]]; then op='!~'; join='&'; fi
predicates=()
for class in "${classes[@]}"; do
  predicates+=("FullyQualifiedName${op}Amber.Core.Tests.${class}.")
done
filter=$(IFS="$join"; echo "${predicates[*]}")
results="${MAC_TEST_RESULTS:-../out/security-tests}/$group"
mkdir -p "$results"
# Keep test processes in a group distinct from the Actions worker. The supervising
# shell stays in the same session so the foreground test group is not orphaned.
set -m
dotnet test Amber.Core.Tests -c Release --no-build --filter "$filter" \
  --blame-hang-timeout 3m --blame-hang-dump-type none \
  --logger "console;verbosity=normal" --logger "trx;LogFileName=security.trx" \
  --results-directory "$results" --diag "$results/vstest.log" \
  -- RunConfiguration.TestSessionTimeout=600000 xUnit.MaxParallelThreads=2 \
  xUnit.LongRunningTestSeconds=60 xUnit.DiagnosticMessages=true
