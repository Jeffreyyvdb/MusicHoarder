#!/usr/bin/env bash
# Median Lighthouse performance score of 3 mobile and 3 desktop runs. Needs Node, jq and Chrome.
#   ./lh.sh <url>        reports land in .lh/, the last mobile run's fixes are printed
set -euo pipefail
cd "$(dirname "$0")"
URL=$1
export CHROME_PATH=${CHROME_PATH:-$(command -v chromium || command -v google-chrome)}
mkdir -p .lh

# Other work on the machine lands straight in TBT, so each run waits (up to 10 minutes in all) until
# Linux reports that tasks spent under 5% of the last 10 seconds waiting for a CPU.
deadline=$((SECONDS + 600))
quiet() {
  [ -r /proc/pressure/cpu ] || return 0
  until awk -F'[= ]' '/^some/ { exit !($3 < 5) }' /proc/pressure/cpu; do
    if [ $SECONDS -ge $deadline ]; then
      echo "machine still busy: $(head -1 /proc/pressure/cpu)" >&2
      exit 1
    fi
    sleep 2
  done
}

for f in mobile desktop; do
  flags=(--only-categories=performance --quiet)
  if [ "$f" = desktop ]; then flags+=(--preset=desktop); fi
  for i in 1 2 3; do
    quiet
    # The self-signed certificate is edge.mjs's; the flag changes nothing on a real site.
    npx -y lighthouse@13.9.1 "$URL" "${flags[@]}" \
      --chrome-flags="--headless=new --ignore-certificate-errors" \
      --output=json --output-path=".lh/$f-$i.json"
  done
  echo "$f median: $(for i in 1 2 3; do jq '.categories.performance.score*100|round' .lh/$f-$i.json; done | sort -n | sed -n 2p)"
  jq -r '.audits | "  FCP \(.["first-contentful-paint"].numericValue|round)  LCP \(.["largest-contentful-paint"].numericValue|round)  TBT \(.["total-blocking-time"].numericValue|round)  CLS \(.["cumulative-layout-shift"].numericValue)  SI \(.["speed-index"].numericValue|round)"' .lh/$f-{1,2,3}.json
done
echo "--- mobile fixes, biggest first ---"
jq -r '[.audits[] | select(.score!=null and .score<1 and .metricSavings!=null)]
  | sort_by(-((.metricSavings.LCP//0)+(.metricSavings.FCP//0)+(.metricSavings.TBT//0)))
  | .[] | "\(.id)  \(.metricSavings)  \(.title)"' .lh/mobile-3.json
