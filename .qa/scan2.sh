#!/bin/bash
# Classify scan hits without printing values.
cd "$HOME/claude/va-wt-find-bag" || exit 2
echo "--- secret pattern kinds per file"
for f in bootstrap-fresh.ps1 desktop/VaccineAssist.Desktop.Tests/HttpSupabaseTokenEndpointTests.cs supabase/migrations/0013_session_management.sql; do
  for p in 'sk-[A-Za-z0-9]{20,}' 'eyJ[A-Za-z0-9_-]{30,}' 'AKIA[0-9A-Z]{16}' 'BEGIN [A-Z ]*PRIVATE KEY' 'ghp_[A-Za-z0-9]{30,}' 'service_role'; do
    n=$(grep -cE -- "$p" "$f")
    [ "$n" != "0" ] && echo "$f: pattern '$p' lines=$n"
  done
done
echo "--- phone-like hits NOT using 555 / 000 / 123 test prefixes"
git ls-files | xargs grep -InE '\b[0-9]{3}-[0-9]{2}-[0-9]{4}\b|\b\(?[0-9]{3}\)?[ -][0-9]{3}-[0-9]{4}\b' 2>/dev/null | grep -vE '555|000-|123-|\(000|\(123' | cut -d: -f1,2
echo done
