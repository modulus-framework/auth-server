#!/usr/bin/env bash
# One-off terminology migration (ADR-021): Organization (old sub-unit) -> Unit, then Realm -> Organization.
# Run from the repository root. DRY=1 lists the files that would change. Frozen/generated files are skipped:
# BRS-v1.0-original.md (frozen), lock files, build output, node_modules, dist, .git.
set -euo pipefail
cd "$(dirname "$0")/.."

files() {
  find . -type f \
    -not -path './.git/*' -not -path '*/bin/*' -not -path '*/obj/*' -not -path '*/node_modules/*' -not -path '*/dist/*' \
    -not -name 'packages.lock.json' -not -name 'package-lock.json' \
    -not -name 'BRS-v1.0-original.md' -not -name 'rename-realm-to-organization.sh' \
    -print0 | xargs -0 grep -Il . 2>/dev/null || true
}

if [ "${DRY:-0}" = "1" ]; then
  files | xargs grep -lEi 'organi[sz]ation|realm|\borgs?\b|\bOrg\b' | sort; exit 0
fi

KEEP='@@KEEP_CUSTOMER_ORGANIZATION@@'
# Sentence in ADR-019 where "organization" already means the customer company (the new Organization concept); keep it.
perl -pi -e "s/the organization has authorised/the ${KEEP} has authorised/g" docs/architecture/adr/ADR-019-device-bound-access.md

# Pass 1: the old sub-unit concept.
files | xargs perl -pi -e '
  s/\b([Aa])n (organi[sz]ation)/$1 unit/g;
  s/\bper-org\b/per-unit/g;
  s/\borg_id\b/unit_id/g;
  s/(?<![.\w\/-])orgs\b/units/g;
  s/(?<![.\w\/-])org\b/unit/g;
  s/(?<![.\w\/-])Org\b/Unit/g;
  s/Organi[sz]ations/Units/g; s/organi[sz]ations/units/g;
  s/Organi[sz]ation(?!al)/Unit/g; s/organi[sz]ation(?!al)/unit/g;
'
perl -pi -e "s/${KEEP}/organization/g" docs/architecture/adr/ADR-019-device-bound-access.md

# Pass 2: realm -> organization.
files | xargs perl -pi -e '
  s/\b(A) (Realm|realm)/An $2/g; s/\b(a) (realm|Realm)/an $2/g;
  s/REALM/ORGANIZATION/g; s/Realm/Organization/g; s/realm/organization/g;
'

# Renames of files and directories (deepest first). Pass 1 names, then pass 2 names.
rename_paths() {
  local from="$1" to="$2"
  find . -depth -iname "*${from}*" -not -path './.git/*' -not -path '*/bin/*' -not -path '*/obj/*' -not -path '*/node_modules/*' -not -path '*/dist/*' -not -name 'rename-realm-to-organization.sh' | while read -r p; do
    d=$(dirname "$p"); b=$(basename "$p"); nb=$(printf '%s' "$b" | perl -pe "s/${from}/${to}/g")
    [ "$b" = "$nb" ] || mv "$p" "$d/$nb"
  done
}
rename_paths 'organizations' 'units'
rename_paths 'Organizations' 'Units'
rename_paths 'realms' 'organizations'
rename_paths 'Realms' 'Organizations'
rename_paths 'realm' 'organization'
rename_paths 'Realm' 'Organization'
echo "done"
