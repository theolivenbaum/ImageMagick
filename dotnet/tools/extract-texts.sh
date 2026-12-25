#!/usr/bin/env bash
# Takes the usage texts of all programs and the names of option values from the reference build into the library's resources.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); magick=${IMREF_HOME:-/opt/im-ref}/install/bin/magick; to=$here/../src/MagickSharp/Cli
{
  for program in magick usage animate compare composite conjure convert display identify import mogrify montage stream; do
    echo "== $program"
    case $program in
      magick) "$magick" -help ;;
      usage) "$magick" -usage ;;
      *) "$magick" "$program" -help 2> /dev/null ;;
    esac | tail -n +7
  done
} > "$to/usage.txt"
{
  for name in $("$magick" -list list); do
    # These describe the machine or the installation, are empty, or come from tables that the library has anyway.
    case ${name,,} in coder|color|configure|delegate|font|format|locale|log|mime|module|policy|resource|threshold) continue ;; esac
    echo "== $name"
    "$magick" -list "$name"
  done
} > "$to/lists.txt"
