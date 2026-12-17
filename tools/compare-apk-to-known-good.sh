#!/usr/bin/env bash
# Compare a candidate PhoneBox APK to a known-good baseline (default: gtech.19).
# Fails if the candidate advertises app-widget, differs in dangerous permissions,
# lacks v1+v2, or deflates resources.arsc.
set -euo pipefail

CAND="${1:?usage: $0 candidate.apk [known-good.apk]}"
GOOD="${2:-}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"

if [[ -z "$GOOD" ]]; then
  GOOD="$(mktemp /tmp/phonebox-good-XXXXXX.apk)"
  curl -fsSL -o "$GOOD" \
    "https://github.com/G-Tech-marksman/phonebox/releases/download/v0.9.29-gtech.19/PhoneBox.apk"
  TRAP_GOOD=1
fi

SDK="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}"
AAPT="$(ls -1 "$SDK"/build-tools/*/aapt 2>/dev/null | sort -V | tail -1 || true)"
[[ -n "$AAPT" ]] || { echo "FAIL: aapt not found" >&2; exit 1; }

cand_badging="$($AAPT dump badging "$CAND")"
good_badging="$($AAPT dump badging "$GOOD")"

echo "$cand_badging" | grep -q "provides-component:'app-widget'" && {
  echo "FAIL: candidate advertises provides-component:app-widget (known-good does not)" >&2
  exit 1
}
echo "$good_badging" | grep -q "provides-component:'app-widget'" && {
  echo "WARN: known-good unexpectedly has app-widget" >&2
}

# REQUEST_INSTALL_PACKAGES is allowed (gtech.34+): in-app Check/Update asks to install
# verified APKs. Still refuse permissions that change background/boot behaviour.
for perm in SCHEDULE_EXACT_ALARM RECEIVE_BOOT_COMPLETED; do
  echo "$cand_badging" | grep -q "$perm" && {
    echo "FAIL: candidate has $perm" >&2
    exit 1
  }
done

"$ROOT/tools/verify-phonebox-apk.sh" "$CAND"

python3 - "$CAND" "$GOOD" <<'PY'
import sys, zipfile, collections
cand, good = sys.argv[1], sys.argv[2]
def summary(path):
    z = zipfile.ZipFile(path)
    infos = list(z.infolist())
    hist = collections.Counter(i.compress_type for i in infos)
    sos = [i.filename for i in infos if i.filename.endswith('.so')]
    return len(infos), dict(hist), sos
ce, ch, cs = summary(cand)
ge, gh, gs = summary(good)
print(f"candidate entries={ce} compress={ch} native={cs or 'NONE'}")
print(f"known-good entries={ge} compress={gh} native={gs or 'NONE'}")
if cs or gs:
    print("FAIL: unexpected native libs", file=sys.stderr)
    sys.exit(1)
print("OK: no app-widget, permissions lean, signing pinned, no native ABIs")
PY

[[ "${TRAP_GOOD:-0}" == 1 ]] && rm -f "$GOOD"
