#!/usr/bin/env bash
# A disposable debug-signed update for instrumentation, never a release artifact.
# Reuses Gradle's existing development identity, never reads a production signing key.
set -euo pipefail
cd "$(dirname "$0")"
args=(--console=plain --max-workers=2 "$@")
build=service/build
if [[ -n ${CLOVER_ANDROID_BUILD_ROOT:-} ]]; then build="$CLOVER_ANDROID_BUILD_ROOT/service"; fi
bash gradlew :service:assembleDebug -PcloverCommitCount=2 "${args[@]}"
mkdir -p "$build/update-fixtures/updates"
cp "$build/outputs/apk/debug/service-debug.apk" "$build/update-fixtures/updates/Service.apk"
# Restore code 1 and package the fixture only into instrumentation assets.
bash gradlew :service:assembleDebug :service:assembleDebugAndroidTest "${args[@]}"
