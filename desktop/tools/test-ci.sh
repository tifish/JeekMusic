#!/usr/bin/env bash
# Balance slow Avalonia classes across two runners. The solution-wide complement
# also runs Core and automatically includes new classes and test projects.
set -euo pipefail

ui_classes=(
  SmartTagTests PlayingVisibilityTests ResourceBatchTests SongOverflowTests
  PlayingAppearanceTests MainWindowLayoutTests ArtistListTests FolderNavigationTests
)
include=''
exclude=''
for class in "${ui_classes[@]}"; do
  prefix="JeekMusic.App.Tests.$class."
  include+="${include:+|}FullyQualifiedName~$prefix"
  exclude+="${exclude:+&}FullyQualifiedName!~$prefix"
done

case "${1:-}" in
  ui)
    dotnet test desktop/tests/JeekMusic.App.Tests -c Release --filter "$include"
    ;;
  remaining)
    python desktop/tools/test_build_workflow.py
    dotnet test desktop/JeekMusic.slnx -c Release --filter "$exclude"
    ;;
  *)
    echo "Usage: bash desktop/tools/test-ci.sh ui|remaining" >&2
    exit 2
    ;;
esac
