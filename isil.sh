#!/usr/bin/env bash
# Print the ISIL (readable pseudo-asm) of methods matching a name: ./isil.sh Type MethodRegex [--asm]
cd "$(dirname "$0")/decomp/isil/IsilDump"
f=$(find . -name "$1.txt" | head -1); [[ -z "$f" ]] && { echo "?? $1"; exit 1; }
awk -v rx="$2" -v asm="$3" '
/^Method: /{ show = ($0 ~ rx); sec=""; if (show) print "\n" $0; next }
/^Disassembly:/{ sec="asm"; next } /^ISIL:/{ sec="isil"; next }
show && $0 !~ /^	[0-9]+ Nop$/ && (sec=="isil" || (asm=="--asm" && sec=="asm")) && NF { print }' "$f"
