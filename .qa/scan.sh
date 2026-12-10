#!/bin/bash
# usage: scan.sh <worktree>  -- lists file:line of possible secrets/PHI (never prints matched values)
cd "$1" || exit 2
echo "tracked files: $(git ls-files | wc -l)"
echo "--- secret-like patterns (file:line only)"
git grep -nIE -l 'sk_live_|sk-ant-|AKIA[0-9A-Z]{16}|ghp_[A-Za-z0-9]{20,}|gho_[A-Za-z0-9]{20,}|xox[bp]-[0-9A-Za-z-]{10,}|-----BEGIN (RSA |EC |OPENSSH )?PRIVATE KEY' | sed 's/^/FILE: /'
echo "--- assigned secret literals"
git grep -nIE '(password|secret|api[_-]?key|token)[A-Za-z_]*["'"'"']?\s*[:=]\s*["'"'"'][A-Za-z0-9/+_=-]{16,}["'"'"']' | cut -d: -f1,2 | sed 's/^/LOC: /'
echo "--- SSN-shaped"
git grep -nIE '\b[0-9]{3}-[0-9]{2}-[0-9]{4}\b' | cut -d: -f1,2 | sed 's/^/LOC: /'
echo "--- env/data files tracked"
git ls-files | grep -E '(^|/)\.env|\.(pem|key|pfx|p12|sqlite|db|csv|xlsx|xls|pdf)$' | sed 's/^/FILE: /'
echo "--- DOB-like with name context"
git grep -nIiE '(dob|birth ?date|date_of_birth)["'"'"']?\s*[:=]\s*["'"'"']?[0-9]{1,4}[-/][0-9]{1,2}[-/][0-9]{1,4}' | cut -d: -f1,2 | sed 's/^/LOC: /'
echo "--- done"
