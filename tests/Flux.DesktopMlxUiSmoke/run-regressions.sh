#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
bash run.sh
bash ../Flux.DesktopManagedUiSmoke/run-models.sh
bash ../Flux.DesktopFlmUiSmoke/run.sh
bash ../Flux.DesktopRemoteUiSmoke/run.sh
