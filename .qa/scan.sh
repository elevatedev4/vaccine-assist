#!/bin/bash
# Whole-tree scan for secret-like strings and PHI-like patterns. Prints file:line only, never the match.
cd "$HOME/claude/va-wt-find-bag" || exit 2
files=$(git ls-files; git ls-files --others --exclude-standard)
echo "files: $(echo "$files" | wc -l)"
echo "--- secrets"
echo "$files" | grep -v '^\.qa/' | xargs grep -InEl 'sk-[A-Za-z0-9]{20,}|eyJ[A-Za-z0-9_-]{30,}|AKIA[0-9A-Z]{16}|-----BEGIN [A-Z ]*PRIVATE KEY|ghp_[A-Za-z0-9]{30,}|service_role' 2>/dev/null
echo "--- ssn / dob / phone-like"
echo "$files" | grep -v '^\.qa/' | xargs grep -InE '\b[0-9]{3}-[0-9]{2}-[0-9]{4}\b|\b(19|20)[0-9]{2}-[0-9]{2}-[0-9]{2}\b.*(dob|birth)|\b\(?[0-9]{3}\)?[ -][0-9]{3}-[0-9]{4}\b' 2>/dev/null | cut -d: -f1,2
echo "--- env files"
echo "$files" | grep -E '(^|/)\.env|\.pem$|\.pfx$|\.p12$|credentials'
echo "--- data files"
echo "$files" | grep -iE '\.(csv|xlsx|xls|sqlite|db|bak)$'
echo done
