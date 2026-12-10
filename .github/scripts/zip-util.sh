#!/usr/bin/env bash
# Zip helpers for package-inspection scripts. Uses unzip when the runner has it,
# otherwise Python's zipfile (some Windows runner images ship no unzip).
# Source this file; do not execute it. Output uses LF line endings on every
# platform: callers match entries with `grep -x`.

_zip_python() {
  if command -v python3 >/dev/null 2>&1; then echo python3
  elif command -v python >/dev/null 2>&1; then echo python
  else echo "ERROR: neither unzip nor python is available to read zip archives" >&2; return 1
  fi
}

# zip_list ARCHIVE: one entry name per line (like `unzip -Z1`).
zip_list() {
  if command -v unzip >/dev/null 2>&1; then
    unzip -Z1 "$1"
  else
    local py; py="$(_zip_python)" || return 1
    "$py" -c 'import sys, zipfile
sys.stdout.buffer.write("".join(n + "\n" for n in zipfile.ZipFile(sys.argv[1]).namelist()).encode("utf-8"))' "$1"
  fi
}

# zip_cat ARCHIVE ENTRY: write the entry's bytes to stdout (like `unzip -p`).
zip_cat() {
  if command -v unzip >/dev/null 2>&1; then
    unzip -p "$1" "$2"
  else
    local py; py="$(_zip_python)" || return 1
    "$py" -c 'import sys, zipfile
sys.stdout.buffer.write(zipfile.ZipFile(sys.argv[1]).read(sys.argv[2]))' "$1" "$2"
  fi
}
