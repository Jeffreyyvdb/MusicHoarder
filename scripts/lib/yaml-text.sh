# shellcheck shell=bash
# In-place string helpers (set REPLY to avoid per-line subshell forks).
trim() {
  REPLY="$1"
  REPLY="${REPLY#"${REPLY%%[![:space:]]*}"}"
  REPLY="${REPLY%"${REPLY##*[![:space:]]}"}"
}

leading_spaces() {
  local s="$1"
  local rest="${s#"${s%%[^ ]*}"}"
  REPLY=$(( ${#s} - ${#rest} ))
}

strip_quotes() {
  REPLY="$1"
  if [[ "$REPLY" == \"*\" && "${#REPLY}" -ge 2 ]]; then
    REPLY="${REPLY#\"}"
    REPLY="${REPLY%\"}"
  elif [[ "$REPLY" == \'*\' && "${#REPLY}" -ge 2 ]]; then
    REPLY="${REPLY#\'}"
    REPLY="${REPLY%\'}"
  fi
}
