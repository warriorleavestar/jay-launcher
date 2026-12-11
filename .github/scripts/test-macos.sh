#!/usr/bin/env bash
set -euo pipefail

# Each named class belongs to one group. The remainder is the exact complement,
# including any new test classes, so all invocations cover the full suite.
handoff=(LauncherUpdateTests UpdateNotifierTests ActivityTests CurseForgePackImportTests)
toolchains=(BuildSettingsTests Idna2003Tests)
scripts=(InstallScriptTests ExitDnsScriptTests ExitRoutingScriptTests ExitTrafficPolicyScriptTests
  HotspotSharingScriptTests HotspotTrafficPolicyScriptTests MultiplayerTestLogRedactionTests)
guards=(ElevatedGuardTests EasyTierProcessGuardTests)
unixlan=(UnixFullLanTests UnixExitNetworkTests)
motion=(SystemMotionTests)
transport=(AdversarialTransportTests DirectInviteTests DirectMatrixNetworkTests DirectHelloTests
  SplitRoomTests SplitTransportTests RekeyTests PublicNetworkTests RemoteControlTests)

group=${1:?expected a test group}
case "$group" in
  handoff) classes=("${handoff[@]}") ;;
  toolchains) classes=("${toolchains[@]}") ;;
  scripts) classes=("${scripts[@]}") ;;
  guards) classes=("${guards[@]}") ;;
  unixlan) classes=("${unixlan[@]}") ;;
  motion) classes=("${motion[@]}") ;;
  transport) classes=("${transport[@]}") ;;
  remaining) classes=("${handoff[@]}" "${toolchains[@]}" "${scripts[@]}" "${guards[@]}" "${unixlan[@]}" "${motion[@]}" "${transport[@]}") ;;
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
