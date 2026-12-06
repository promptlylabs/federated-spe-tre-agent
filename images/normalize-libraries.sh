#!/bin/sh
# Usage: images/normalize-libraries.sh <name==version lines >normalized lines
# Writes each library as pip compares names: lowercase, with runs of '-', '_' and '.' as one '-'. Comments are dropped.
grep -v '^#' | sed -E 's/^([^=]+)==/\1 /' | awk 'NF { n = tolower($1); gsub(/[-_.]+/, "-", n); print n "==" $2 }'
