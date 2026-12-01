#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
for project in src/Ipc.Assembly src/Ipc.Fixture tests/Ipc.Verification src/Ipc.Desktop; do
    dotnet build "$project" -p:BusinessModule=Sportmaster -p:SelfContained=false -p:RestoreLockedMode=true -m:1 -nr:false
done
