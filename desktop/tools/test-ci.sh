#!/usr/bin/env bash
# Run after a single Release build. Each process gets its own Avalonia dispatcher
# and test data directory. Keep new classes in the solution-wide group by default.
set -euo pipefail

exclude=''
pids=()
run_ui_group() {
  local include='' class prefix
  for class in "$@"; do
    prefix="JeekMusic.App.Tests.$class."
    include+="${include:+|}FullyQualifiedName~$prefix"
    exclude+="${exclude:+&}FullyQualifiedName!~$prefix"
  done
  dotnet test desktop/tests/JeekMusic.App.Tests -c Release --no-build --filter "$include" &
  pids+=("$!")
}

# Balance the slow headless collections by elapsed time, leaving xUnit's
# process-local serialization intact.
run_ui_group SmartTagTests PlayingVisibilityTests ResourceBatchTests SongOverflowTests PlayingAppearanceTests
run_ui_group NavigationOverflowTests MainWindowLayoutTests SourceSwitchTests ArtistListTests

status=0
dotnet test desktop/JeekMusic.slnx -c Release --no-build --filter "$exclude" || status=$?
for pid in "${pids[@]}"; do
  wait "$pid" || status=$?
done
exit "$status"
