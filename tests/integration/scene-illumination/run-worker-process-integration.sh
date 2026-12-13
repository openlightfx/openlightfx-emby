#!/usr/bin/env bash
set -euo pipefail

root="$(git rev-parse --show-toplevel)"
worker_source="${OLFX_ILLUMINATION_WORKER_SOURCE:-}"
if [[ -z "$worker_source" ]]; then
  echo "UNAVAILABLE: set OLFX_ILLUMINATION_WORKER_SOURCE to an explicit illumination-worker source checkout." >&2
  exit 77
fi
if ! command -v realpath >/dev/null 2>&1 || ! worker_source="$(realpath "$worker_source" 2>/dev/null)"; then
  echo "UNAVAILABLE: the explicit worker source path cannot be resolved." >&2
  exit 77
fi
if [[ ! -f "$worker_source/src/olfx_worker/server.py" || ! -f "$worker_source/src/olfx_worker/pairing.py" || ! -f "$worker_source/src/olfx_worker/ledger.py" ]]; then
  echo "UNAVAILABLE: OLFX_ILLUMINATION_WORKER_SOURCE does not contain the worker server/pairing/ledger source." >&2
  exit 77
fi
for command in python3 ffmpeg dotnet; do
  if ! command -v "$command" >/dev/null 2>&1; then
    echo "UNAVAILABLE: required command '$command' is not on PATH." >&2
    exit 77
  fi
done
if ! python3 -c 'import sys; import fcntl; assert sys.version_info >= (3, 11)' >/dev/null 2>&1; then
  echo "UNAVAILABLE: worker process integration requires Unix Python 3.11+ with fcntl." >&2
  exit 77
fi

fence_ready="$(python3 - "$worker_source" <<'PY'
from pathlib import Path
import sys
root = Path(sys.argv[1])
readme = (root / "README.md").read_text(encoding="utf-8")
start = readme.find("3. `POST /v1/pair/cancel`")
end = readme.find("\n4.", start)
section = readme[start:end if end >= 0 else None]
server = (root / "src/olfx_worker/server.py").read_text(encoding="utf-8")
pairing = (root / "src/olfx_worker/pairing.py").read_text(encoding="utf-8")
ledger = (root / "src/olfx_worker/ledger.py").read_text(encoding="utf-8")
ready = ("bootstrapCode" in section and 'request.get("bootstrapCode")' in server
         and "bootstrap_code" in pairing and "pairing_cancel_fences" in ledger
         and "generation_hash" in ledger)
print("yes" if ready else "no")
PY
)"
fence_args=()
if [[ "$fence_ready" == "yes" ]]; then
  fence_args+=(--worker-cancel-fence-v2)
else
  echo "UNAVAILABLE: worker source has not published the bootstrap-proof cancellation fence contract; unrecorded/wrong-code/delayed-pair assertions will not run." >&2
fi

cd "$root"
DOTNET_ROLL_FORWARD=Major dotnet run --project tests/integration/scene-illumination/SceneIlluminationWorkerProcessIntegration.csproj \
  -c Release -- "$worker_source" "${fence_args[@]}"
