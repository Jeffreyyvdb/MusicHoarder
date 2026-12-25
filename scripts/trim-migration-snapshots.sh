#!/usr/bin/env bash
#
# Empties the model snapshot (BuildTargetModel) in the .Designer.cs file of every EF Core migration
# except the newest ones and those EF still needs to write a migration's SQL.
#
# `dotnet ef migrations add` writes the whole model into each of those files, about 4,500 lines a time,
# and every build of the API compiles all of them. The [DbContext] and [Migration] attributes stay,
# because EF finds and orders migrations by them. What still reads a snapshot keeps it:
# - `dotnet ef migrations remove` reads the one before the migration it removes, so the newest two stay.
# - InsertData, UpdateData and DeleteData take their column types from it. Without it a fresh install
#   fails with "There is no entity type mapped to the table".
# - AlterColumn compares with it, and writes a needless ALTER without it.
# - Undoing either of those reads the snapshot of the migration before, so that one stays as well.
#
# To see that a trim changes nothing, compare `dotnet ef migrations script` from before and after it.
#
# Usage:
#   bash scripts/trim-migration-snapshots.sh [migrations-dir]
set -euo pipefail

KEEP=2
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dir="${1:-$root/MusicHoarder.Api/Persistence/Migrations}"

shopt -s nullglob
files=("$dir"/*.Designer.cs)
trimmed=0
for ((i = 0; i < ${#files[@]} - KEEP; i++)); do
  file="${files[i]}"
  grep -q 'void BuildTargetModel' "$file" || continue
  grep -qE '\.((Insert|Update|Delete)Data|AlterColumn)' \
    "${file%.Designer.cs}.cs" "${files[i + 1]%.Designer.cs}.cs" && continue
  # The class holds nothing but this method, so its body goes and every open brace is closed. The older
  # files put the class inside a braced namespace.
  awk '
    { print }
    /^ *partial class / { in_class = 1 }
    /^ *\{/ { indents[++depth] = $0; sub(/\{.*/, "", indents[depth]) }
    in_class && /^ *\{/ { while (depth > 0) print indents[depth--] "}"; exit }
  ' "$file" >"$file.tmp"
  mv "$file.tmp" "$file"
  trimmed=$((trimmed + 1))
done
echo "Emptied $trimmed of ${#files[@]} migration snapshots."
