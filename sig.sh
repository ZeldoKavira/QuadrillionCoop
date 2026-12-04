#!/usr/bin/env bash
# Compact member list of a decompiled type: ./sig.sh TypeName [more...]
cd "$(dirname "$0")/decomp/cs"
for t in "$@"; do
  f=$(find . -name "$t.cs" | head -1); [[ -z "$f" ]] && { echo "?? $t"; continue; }
  echo "=== $f"
  grep -E "^\s*(public|private|internal|protected)[^=]*" "$f" | grep -v -E "IAsyncStateMachine|SetStateMachine|^\s*(private|public) void MoveNext|k__BackingField|<>|__autoCleanup" | sed -E 's/^\s+/  /' | awk '!seen[$0]++'
done
