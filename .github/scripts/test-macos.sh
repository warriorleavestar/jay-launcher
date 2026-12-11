#!/usr/bin/env bash
set -euo pipefail

# Each named class belongs to one group. The remainder is the exact complement,
# including any new test classes, so the four invocations cover the full suite.
handoff=(LauncherUpdateTests UpdateNotifierTests ActivityTests CurseForgePackImportTests)
helpers=(BuildSettingsTests Idna2003Tests InstallScriptTests SystemMotionTests
  ExitDnsScriptTests ExitRoutingScriptTests ExitTrafficPolicyScriptTests
  HotspotSharingScriptTests HotspotTrafficPolicyScriptTests MultiplayerTestLogRedactionTests
  UnixFullLanTests UnixExitNetworkTests ElevatedGuardTests EasyTierProcessGuardTests)
transport=(AdversarialTransportTests DirectInviteTests DirectMatrixNetworkTests DirectHelloTests
  SplitRoomTests SplitTransportTests RekeyTests PublicNetworkTests RemoteControlTests)

group=${1:?expected a test group}
case "$group" in
  handoff) classes=("${handoff[@]}") ;;
  helpers) classes=("${helpers[@]}") ;;
  transport) classes=("${transport[@]}") ;;
  remaining) classes=("${handoff[@]}" "${helpers[@]}" "${transport[@]}") ;;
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
dotnet test Amber.Core.Tests -c Release --no-build --filter "$filter" \
  --blame-hang-timeout 3m --blame-hang-dump-type none \
  --logger "console;verbosity=normal" --logger "trx;LogFileName=security.trx" \
  --results-directory "$results" --diag "$results/vstest.log" \
  -- RunConfiguration.TestSessionTimeout=600000 xUnit.MaxParallelThreads=2 \
  xUnit.LongRunningTestSeconds=60 xUnit.DiagnosticMessages=true
