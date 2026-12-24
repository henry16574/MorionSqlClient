#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
PROJECT="${REPO_ROOT}/samples/Morion.SqlClient.AndroidSmoke/Morion.SqlClient.AndroidSmoke.csproj"
ARTIFACTS_DIR="${MORION_ANDROID_ARTIFACTS:-/tmp/morion-sqlclient-android-artifacts}"
ANDROID_SDK_DIR="${ANDROID_SDK_ROOT:-${ANDROID_HOME:-/opt/android-sdk}}"
JAVA_SDK_DIR="${JAVA_HOME:-/usr/lib/jvm/java-17-openjdk-amd64}"
CONFIGURATION="${CONFIGURATION:-Release}"
AOT_FLAG="${MORION_ANDROID_AOT:-true}"

export ANDROID_HOME="${ANDROID_SDK_DIR}"
export ANDROID_SDK_ROOT="${ANDROID_SDK_DIR}"
export JAVA_HOME="${JAVA_SDK_DIR}"
export PATH="${ANDROID_SDK_DIR}/platform-tools:${ANDROID_SDK_DIR}/emulator:${JAVA_SDK_DIR}/bin:${PATH}"

build_apk() {
  local rid="$1"
  echo "=== Building Morion.SqlClient.AndroidSmoke (${CONFIGURATION}, ${rid}, RunAOTCompilation=${AOT_FLAG}, TrimMode=full) ==="
  dotnet publish "${PROJECT}" \
    -c "${CONFIGURATION}" \
    -r "${rid}" \
    -p:RunAOTCompilation="${AOT_FLAG}" \
    -p:TrimMode=full \
    -p:AndroidSdkDirectory="${ANDROID_SDK_DIR}" \
    -p:JavaSdkDirectory="${JAVA_SDK_DIR}" \
    --artifacts-path "${ARTIFACTS_DIR}" \
    --nologo
}

inspect_apk() {
  local rid="$1"
  local apk
  apk="$(find "${ARTIFACTS_DIR}/publish/Morion.SqlClient.AndroidSmoke" "${ARTIFACTS_DIR}/bin/Morion.SqlClient.AndroidSmoke" -name "*-Signed.apk" -path "*${rid}*" 2>/dev/null | head -n 1 || true)"
  if [[ -z "${apk}" ]]; then
    apk="$(find "${ARTIFACTS_DIR}" -name "*.apk" -path "*${rid}*" 2>/dev/null | head -n 1 || true)"
  fi
  if [[ -z "${apk}" ]]; then
    echo "ERROR: APK not found for ${rid}" >&2
    exit 1
  fi
  echo "APK (${rid}): ${apk} ($(stat -c '%s' "${apk}") bytes)"
  local sni_hits
  sni_hits="$(unzip -l "${apk}" | grep -i 'sni\.so\|libmsal\|libsqlclient' || true)"
  if [[ -n "${sni_hits}" ]]; then
    echo "ERROR: Forbidden native SNI library found in ${apk}:" >&2
    echo "${sni_hits}" >&2
    exit 1
  fi
  echo "SNI check (${rid}): 0 native SNI libraries."
  echo "Sample AOT/Morion .so entries (${rid}):"
  unzip -l "${apk}" | grep -iE 'Morion|libaot-' | head -n 15 || true
}

build_apk "android-x64"
inspect_apk "android-x64"

if [[ "${MORION_ANDROID_SKIP_ARM64:-0}" != "1" ]]; then
  build_apk "android-arm64"
  inspect_apk "android-arm64"
fi

if [[ "${MORION_ANDROID_RUN_LIVE:-0}" == "1" ]]; then
  X64_APK="$(find "${ARTIFACTS_DIR}/publish/Morion.SqlClient.AndroidSmoke" "${ARTIFACTS_DIR}/bin/Morion.SqlClient.AndroidSmoke" -name "*-Signed.apk" -path "*android-x64*" 2>/dev/null | head -n 1 || true)"
  if [[ -z "${X64_APK}" ]]; then
    echo "ERROR: Signed android-x64 APK not found for live run." >&2
    exit 1
  fi

  echo "=== Installing ${X64_APK} onto adb device ==="
  adb install -r "${X64_APK}"
  adb logcat -c

  echo "=== Launching com.morion.sqlclient.androidsmoke/.MainActivity ==="
  AM_ARGS=(-W -n "com.morion.sqlclient.androidsmoke/com.morion.sqlclient.androidsmoke.MainActivity")
  if [[ -n "${MORION_TEST_EXPRESS_SERVER:-}" ]]; then
    AM_ARGS+=(--es express "${MORION_TEST_EXPRESS_SERVER}")
  fi
  if [[ -n "${MORION_TEST_LOCALDB_SERVER:-}" ]]; then
    AM_ARGS+=(--es localdb "${MORION_TEST_LOCALDB_SERVER}")
  fi
  if [[ -n "${MORION_TEST_SQL_USER:-}" ]]; then
    AM_ARGS+=(--es user "${MORION_TEST_SQL_USER}")
  fi
  if [[ -n "${MORION_TEST_SQL_PASSWORD:-}" ]]; then
    AM_ARGS+=(--es password "${MORION_TEST_SQL_PASSWORD}")
  fi
  if [[ -n "${MORION_TEST_SKIP_LIVE:-}" ]]; then
    AM_ARGS+=(--es skip_live "${MORION_TEST_SKIP_LIVE}")
  fi

  adb shell am start "${AM_ARGS[@]}"

  echo "=== Waiting for MorionAndroidSmoke completion (timeout 180s) ==="
  DEADLINE=$((SECONDS + 180))
  STATUS=""
  while (( SECONDS < DEADLINE )); do
    LOGS="$(adb logcat -d -s MorionAndroidSmoke:I 2>/dev/null || true)"
    if echo "${LOGS}" | grep -q "MORION_ANDROID_DONE:PASS"; then
      STATUS="PASS"
      break
    fi
    if echo "${LOGS}" | grep -q "MORION_ANDROID_DONE:FAIL"; then
      STATUS="FAIL"
      break
    fi
    sleep 1
  done

  echo "=== Android logcat (MorionAndroidSmoke) ==="
  adb logcat -d -s MorionAndroidSmoke:I

  if [[ "${STATUS}" != "PASS" ]]; then
    echo "ERROR: Android smoke suite did not pass (status='${STATUS:-TIMEOUT}')." >&2
    exit 1
  fi
  echo "=== ANDROID SMOKE SUITE PASSED ==="
fi
